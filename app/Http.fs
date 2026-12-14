module Yession.Host.Http

// One request, made the same way every time this host talks to something over HTTP.
//
// `Fable.Fetch` (https://github.com/fable-compiler/fable-fetch) is the binding — a typed
// one, not a hand-rolled `Emit` string, which is what `Directory.Packages.props` already
// says of it. What used to live in those strings was the same small program written seven
// times: assemble some headers, await a fetch, read the body, and turn a rejection into a
// record saying the request never arrived. None of it was type-checked, none of it was
// reachable from a test, and each copy had drifted a little from its neighbours.
//
// What is left here is the part that is genuinely shared: the await, the catch, and the
// two shapes a request can settle into. What each CALLER does with an answer — which
// status means what, which headers it sends, what it calls a failure — stays with the
// caller, because that is the part a test should be able to ask about on its own.
//
// The await goes through `Interop.awaitPromise` rather than `Async.AwaitPromise`, and that
// is load-bearing rather than a house style: a `fetch` that rejects before the workflow
// reaches its await has no handler attached when Node checks at the end of the turn, and
// Node kills the process. `Interop.awaitPromise` settles the promise in the tick that
// created it. The JS this replaced was safe for the same reason from the other side — its
// `try/catch` was inside the promise — so moving the catch into F# without moving the
// await with it would have introduced exactly that fault.

open System
open Fable.Core

/// Why a request never produced a response.
///
/// The message where the rejection has one — a `TypeError` from the socket, an
/// `AbortError` from a deadline — and the value's own string form where it does not, which
/// is what `String((err && err.message) || err)` said in every copy of this.
///
/// Then what caused it, where the rejection carries a cause. Node's `fetch` rejects every
/// request that met no reply with the same `fetch failed` and keeps the account that tells
/// them apart one level down: the address that refused, the name that did not resolve, the
/// proxy's status. A request sent to a proxy that had gone once said only `fetch failed`, the
/// same words as one sent to a host that never existed.
let rec reasonOf (error: exn) : string =
    let message = error.Message
    let said = if String.IsNullOrEmpty message then string error else message
    match Fable.FetchExtras.causeOf error with
    | Some cause -> sprintf "%s: %s" (said.TrimEnd '.') (reasonOf cause)
    | None -> said

/// How one request settled.
///
/// `Answered` is an HTTP reply WHATEVER its status: a 404 or a 500 is the server answering,
/// and every caller here distinguishes that from silence. `Unreachable` is a request that
/// produced no reply at all — nothing listening, DNS, a dropped socket, a deadline.
type Attempt<'body> =
    | Answered of Fetch.Types.Response * 'body
    | Unreachable of string

/// Request headers as the plain pairs they are on the wire.
///
/// Every header set in this host is assembled as a `(name, value) list` and handed here,
/// which is the whole reason "is this header sent, and when" is a question the cheap tier
/// can ask: the assembly is an ordinary F# function over ordinary values, and only this one
/// line knows how `Fable.Fetch` wants them.
let headers (pairs: (string * string) list) : Fetch.Types.RequestProperties =
    pairs
    |> List.map (fun (name, value) -> Fetch.Types.HttpRequestHeaders.Custom (name, box value))
    |> Fetch.requestHeaders

/// A request that must finish inside a bound, whatever the far end is doing.
///
/// The signal comes from `Fable.FetchExtras`, which binds the part of the fetch surface
/// `Fable.Fetch` leaves out. `AbortSignal.timeout` is a global in browsers and in Node
/// alike, so the browser client's copy of it (`app/browser/Browser.fs`) is the same binding
/// rather than a second one that happens to agree.
let deadline (afterMs: float) : Fetch.Types.RequestProperties =
    Fetch.Types.RequestProperties.Signal (Fable.FetchExtras.timeoutSignal afterMs)

/// A response header, or `""` when the reply did not carry one — the shape every caller
/// here wants, because each of them puts the value straight into a record whose empty
/// string already means "not said".
let headerOf (name: string) (response: Fetch.Types.Response) : string =
    match response.Headers.get name with
    | null -> ""
    | value -> value

/// A value on its way into a query string.
let urlPart (value: string) : string = JS.encodeURIComponent value

/// The variables Node's proxy support reads: a proxy for each scheme and the hosts that skip
/// it, in both spellings, because Node reads both.
let private proxyVariables = [ "https_proxy"; "HTTPS_PROXY"; "http_proxy"; "HTTP_PROXY"; "no_proxy"; "NO_PROXY" ]

/// What requests follow now: the proxy variables as they stood when it was set up, and how to
/// put back the dispatcher it replaced.
let mutable private followed : (string option list * (unit -> unit)) option = None

/// Send what follows through the proxy the environment names, as it names it NOW.
///
/// Node's `fetch` ignores `HTTPS_PROXY` unless asked, while every child this host runs (git,
/// the agent CLI) honours it — so on a proxied network the host's own requests were the one
/// thing that went out direct: refused at the edge, or, where the proxy is what holds the
/// real credential, arriving with a placeholder GitHub rejects as a dead sign-in. Loopback
/// stays direct either way, so the Manager and its sessions still reach each other.
///
/// Process-wide, because Node's dispatcher is, and asked before EVERY request rather than
/// once: the environment is the only input, so changing it is all it takes to change where
/// requests go, and putting it back is all it takes to put them back. That holds only
/// because the dispatcher a follow replaced is put back before the next follow. Following an
/// environment that names no proxy changes nothing (`setGlobalProxyFromEnv` answers a
/// no-op), so reading the environment again never undid a proxy followed earlier. That is
/// how a test's proxy, closed when the test ended, outlived it: where the environment names
/// none, as on CI's runners, every later request to the internet went to the closed port.
let private followEnvironmentProxy () : unit =
    let named = proxyVariables |> List.map Fable.NodeExtras.ProcessEnv.get
    match followed with
    | Some (already, _) when already = named -> ()
    | previous ->
        previous |> Option.iter (fun (_, putBack) -> putBack ())
        followed <- Some (named, Fable.NodeExtras.Proxies.setGlobalProxyFromEnv ())

/// The proxy the host's requests follow now, as `McpRoute` asks it: each variable in the
/// spelling Node reads first (lower case), the other where that one is unset or empty, and
/// empty as unset. Read here, beside the follow, so what a dial is told a proxy carries and
/// what the follow sends through one come from the same read of the same variables.
let proxyEnvironment () : Yession.Domain.Access.ProxyEnvironment =
    let read = proxyVariables |> List.map (fun name -> name, Fable.NodeExtras.ProcessEnv.get name) |> Map.ofList
    let either (lower: string) (upper: string) =
        [ lower; upper ]
        |> List.tryPick (fun name -> Map.find name read |> Option.filter (fun value -> value <> ""))
    { HttpProxy = either "http_proxy" "HTTP_PROXY"
      HttpsProxy = either "https_proxy" "HTTPS_PROXY"
      NoProxy = either "no_proxy" "NO_PROXY" }

/// One request, with its body read by `read`.
///
/// `fetchUnsafe`, not `fetch`: the plain binding throws on a non-2xx status, which would
/// fold "the server refused" back into the same channel as "the server is not there" —
/// and telling those apart is what every caller of this does first.
let attempt
    (read: Fetch.Types.Response -> JS.Promise<'body>)
    (url: string)
    (init: Fetch.Types.RequestProperties list)
    : Async<Attempt<'body>> =
    async {
        followEnvironmentProxy ()
        try
            let! response = Fetch.fetchUnsafe url init |> Interop.awaitPromise
            let! body = read response |> Interop.awaitPromise
            return Answered (response, body)
        with error ->
            return Unreachable (reasonOf error)
    }

/// The common case: the body as text, whatever the status said.
let text (url: string) (init: Fetch.Types.RequestProperties list) : Async<Attempt<string>> =
    attempt (fun response -> response.text ()) url init

/// How a request reaches its server.
///
/// A unix socket is the door of a server that must know who dialled it: the Manager under
/// `--auth trusted-headers` listens on one, so that only what the socket's permissions admit
/// can speak to it (`ProcessManager.Listener`). Node's `fetch` cannot dial a socket, so a
/// request to one goes through `node:http`, and comes back as the same `Response`.
[<RequireQualifiedAccess>]
type Transport =
    /// TCP, to the host and port the URL names.
    | Tcp
    /// The unix socket at this path. The URL's path and query are the request target, and its
    /// host is the `host` header and nothing more.
    | UnixSocket of path: string
    /// TCP to these addresses and no others, never resolving the URL's host, which is still
    /// the `host` header and the name TLS checks. Direct, never through the environment's
    /// proxy, which would resolve the name itself. For a dial whose addresses were judged
    /// before it (`McpRoute.Pinned`).
    | Pinned of addresses: string list

/// One request as a transport carries it: the four things any caller here sets.
type Request =
    { Method : Fetch.Types.HttpMethod
      Headers : (string * string) list
      Body : string option
      Signal : Fetch.Types.AbortSignal option }

/// The method as `node:http` takes it: the name on the wire.
let private methodName (verb: Fetch.Types.HttpMethod) : string =
    match verb with
    | Fetch.Types.HttpMethod.CONNECT -> "CONNECT"
    | Fetch.Types.HttpMethod.DELETE -> "DELETE"
    | Fetch.Types.HttpMethod.GET -> "GET"
    | Fetch.Types.HttpMethod.HEAD -> "HEAD"
    | Fetch.Types.HttpMethod.OPTIONS -> "OPTIONS"
    | Fetch.Types.HttpMethod.PATCH -> "PATCH"
    | Fetch.Types.HttpMethod.POST -> "POST"
    | Fetch.Types.HttpMethod.PUT -> "PUT"
    | Fetch.Types.HttpMethod.TRACE -> "TRACE"

/// `fetchUnsafe` over a transport: a non-2xx status is an answer, and only a request that met
/// no reply rejects.
let fetchOver (transport: Transport) (url: string) (request: Request) : JS.Promise<Fetch.Types.Response> =
    match transport with
    | Transport.Tcp ->
        Fetch.fetchUnsafe
            url
            [ yield Fetch.Types.RequestProperties.Method request.Method
              yield headers request.Headers
              match request.Body with
              | Some body -> yield Fetch.Types.RequestProperties.Body (U3.Case3 body)
              | None -> ()
              match request.Signal with
              | Some signal -> yield Fetch.Types.RequestProperties.Signal signal
              | None -> () ]
    | Transport.Pinned addresses ->
        Promise.create (fun resolve reject ->
            let sent =
                Fable.NodeExtras.HttpClient.httpRequestPinned
                    url
                    (Array.ofList addresses)
                    (methodName request.Method)
                    (request.Headers
                     |> List.map (fun (name, value) -> name, Fable.NodeExtras.HeaderValue.Single value)
                     |> Array.ofList)
                    request.Signal
                    (fun answer -> resolve (Fable.NodeExtras.HttpClient.responseOf answer))
            sent.onError (fun error -> reject (exn (Fable.NodeExtras.StreamError.describe error)))
            request.Body |> Option.iter (sent.writeText >> ignore)
            sent.finish ())
    | Transport.UnixSocket path ->
        let target = Interop.requestUrl url
        Promise.create (fun resolve reject ->
            let sent =
                Fable.NodeExtras.HttpClient.httpRequestOverSocket
                    path
                    (target.pathname + target.search)
                    (methodName request.Method)
                    (request.Headers
                     |> List.map (fun (name, value) -> name, Fable.NodeExtras.HeaderValue.Single value)
                     |> Array.ofList)
                    request.Signal
                    (fun answer -> resolve (Fable.NodeExtras.HttpClient.responseOf answer))
            sent.onError (fun error -> reject (exn (Fable.NodeExtras.StreamError.describe error)))
            request.Body |> Option.iter (sent.writeText >> ignore)
            sent.finish ())

/// `text` over a transport: how a request whose way to its server was decided before it
/// (`Transport.Pinned`) settles, in the same two shapes.
let textOver (transport: Transport) (url: string) (request: Request) : Async<Attempt<string>> =
    async {
        try
            let! response = fetchOver transport url request |> Interop.awaitPromise
            let! body = response.text () |> Interop.awaitPromise
            return Answered (response, body)
        with error ->
            return Unreachable (reasonOf error)
    }
