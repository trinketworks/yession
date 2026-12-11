module Yession.Tests.Support

// The headless client that used to live here is `Yession.Peer` now — one wiring, shared with
// the probe that investigates real sessions. What stayed is what only a suite wants: the
// connectors over an in-memory channel (they take a `SessionHost`, which no tool has), the SSR
// render, the fixtures and the waiters. `open Yession.Peer` below keeps every call site here
// unchanged.

// Shared test infrastructure: a headless Elmish runner with event-driven model waiters,
// and a full-client connector (WebRTC channel + Yjs doc + withYlmish program + drivers)
// parameterized by host, so every E2E suite composes the same way. A model change is waited on
// by event and never polled; what a model cannot show — a condition outside it, an absence, a
// turn of the event loop — is waited on through the helpers under "Waiting on a signal that is
// not a model change", never by a sleep.

open System
open Elmish
open Fable.Core
open Fable.NodeExtras
open Fable.Pyxpecto
open Yjs
open Yession.Domain
open Yession.Domain.Chat
open Yession.Domain.Sandboxes
open Yession.Domain.Link
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.App
open Yession.Host
open Yession.Peer

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

let expect =
    function
    | Ok v -> v
    | Error e -> failwith e

let user msg = Ylmish.Program.Message.User msg

// --- Ports, handed out rather than chosen ------------------------------------------------

/// A Manager's public origin, bound before the Manager is: a loopback HTTP server on a port the
/// OS chose at `:0`, forwarding every request — path, method, headers and body unchanged — to
/// the port it is pointed at (`PointAt`) once the Manager behind it has bound one.
///
/// For the case whose Manager has to be TOLD its origin at creation: it is the OIDC issuer a
/// session it launches fetches discovery against, so it must answer, and it is fixed before the
/// Manager listens. It used to be a port taken at `:0`, released, and handed to the Manager to
/// bind — and whatever took the number in between (a listener beside it, an outgoing
/// connection's source port) failed that bind with EADDRINUSE. Here the origin is a listener
/// that is already bound, so there is no number for anything to take.
///
/// Fronted is also the deployment's own shape: a Manager behind a proxy answers at the proxy's
/// origin and not at its own port.
type FrontOrigin =
    { Origin : string
      /// Forward to the Manager on this loopback port. Asked before it is told, it answers 502.
      PointAt : int -> unit
      Close : unit -> unit }

let frontOrigin () : Async<FrontOrigin> =
    async {
        let mutable behind : int option = None
        let handler (req: IncomingMessage) (res: ServerResponse) =
            match behind with
            | None ->
                res.writeHead (502, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "nothing stands behind this origin yet"
            | Some port ->
                let up =
                    httpRequest (sprintf "http://127.0.0.1:%d%s" port req.url) req.``method`` (req.headerEntries ()) (fun answer ->
                        res.relayHead (answer.statusCode, answer.headerEntries ())
                        answer.pipe res)
                up.onError (fun _ -> res.destroy ())
                req.pipe up
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) ->
                server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return
            { Origin = sprintf "http://127.0.0.1:%d" (serverPort listening)
              PointAt = fun port -> behind <- Some port
              Close = fun () -> listening.close ignore }
    }

// --- The sandbox seam's deterministic test double ----------------------------------------

/// Counts sandbox lifecycle calls so tests can assert an operation happened (or was
/// prevented) at the seam.
type SandboxRecorder () =
    member val Created = 0 with get, set
    member val Disposed = 0 with get, set
    member val Spawned = 0 with get, set

/// A policy with nothing in it — for scripted sandboxes that ignore it.
let emptyPolicy : SandboxPolicy =
    { ReadPaths = []
      WritePaths = []
      AllowedDomains = None
      Sockets = []
      Binds = []
      Volumes = []
      SeatbeltRules = []
      Devices = []
      LinuxCapabilities = []
      Realisation = []
      Env = Map.empty
      WorkingDirectory = None
      Filesystem = Confined
      Derived = Map.empty }

let preparedEmptyPolicy : unit -> Async<Result<SandboxPolicy, string>> =
    fun () -> async { return Ok emptyPolicy }

/// A Session as production composes it — `Host.startFull`'s own wiring: its shell,
/// its nonce, its drain, its command path — over ONE sandbox built by `createSandbox`
/// under `policy`, standing as the session's default.
///
/// For the tests that ask "does what ships work?" rather than "does this seam hold?".
/// Nothing here re-lists a collaborator the Host already chooses, and that is the point:
/// a fixture that composes `SessionTerminals` itself has to name a nonce and a shell, and
/// the ones it names are the ones it tests. Every pty case in the suite minted a short
/// nonce; production mints a UUID; the `sh` dialect's prompt broke at exactly that width,
/// on every terminal of a deployed host, with the suite green.
let hostOver
    (createSandbox: CreateSandbox)
    (policy: SandboxPolicy)
    (name: string)
    : Async<Host.SessionHost> =
    let makeSandboxes (log: Yession.Session.EventLog<SessionEvent>) =
        async {
            return
                Yession.Session.SessionEnvironment.create
                    log
                    createSandbox
                    (fun () -> async { return Ok policy })
                    None
                    name
                    name
                |> WorkSandboxes.singleton name
        }
    Host.startWithEnvironment None (Some makeSandboxes) None (SessionId.create name |> expect) 0

/// A deterministic in-memory sandbox: creations/disposals are counted, spawns are
/// delegated to an injected script. The seam analogue of the old InMemoryBackend.
let scriptedSandbox
    (recorder: SandboxRecorder)
    (script: SandboxExec -> (OutputStream * string -> unit) -> Async<SandboxRun>)
    : CreateSandbox =
    fun _policy ->
        async {
            recorder.Created <- recorder.Created + 1
            let ref = sprintf "scripted-%d" recorder.Created
            return
                Ok
                    { Ref = ref
                      Spawn =
                        fun exec onChunk ->
                            async {
                                recorder.Spawned <- recorder.Spawned + 1
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = script exec onChunk }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = None
                      Shell = None
                      WriteScope = None
                      Dispose = fun () -> async { recorder.Disposed <- recorder.Disposed + 1 } }
        }

/// The standard scripted spawn: one stdout chunk, exit 0.
let echoSandboxScript : SandboxExec -> (OutputStream * string -> unit) -> Async<SandboxRun> =
    fun _ onChunk ->
        async {
            onChunk (Stdout, "ok")
            return SandboxExited 0
        }

/// Run one command in a sandbox and wait for its end, accumulating stdout/stderr —
/// the execute path without an event log, for backend-level tests.
let runInSandbox
    (sandbox: Sandbox)
    (executable: string)
    (args: string list)
    (env: Map<string, string>)
    (workingDirectory: string option)
    : Async<SandboxRun * string * string> =
    async {
        let out = System.Text.StringBuilder ()
        let err = System.Text.StringBuilder ()
        let! spawned =
            sandbox.Spawn
                { Executable = executable
                  Arguments = args
                  Env = env
                  WorkingDirectory = workingDirectory
                  Via = Entrypoint }
                (fun (stream, text) ->
                    (match stream with
                     | Stdout -> out
                     | Stderr -> err)
                        .Append text
                    |> ignore)
        match spawned with
        | Error reason -> return SandboxRunFailed reason, out.ToString (), err.ToString ()
        | Ok handle ->
            let! run = handle.Exited
            return run, out.ToString (), err.ToString ()
    }

/// Bytes that a text stream changes: each byte value one time, then characters that are two,
/// three and four bytes in UTF-8, then three bytes that are not UTF-8.
let bytesThatTextChanges : byte [] =
    Array.concat [ Array.init 256 byte; System.Text.Encoding.UTF8.GetBytes "é€😀"; [| 0xFFuy; 0xFEuy; 0x80uy |] ]

/// Run one command in a sandbox with bytes on its streams (`Sandbox.SpawnBytes`). The pieces
/// go to its input in order, and then the input closes. The answer is its end and the bytes
/// of each output.
let runBytesInSandbox
    (sandbox: Sandbox)
    (executable: string)
    (args: string list)
    (pieces: byte [] list)
    : Async<SandboxRun * byte list * byte list> =
    async {
        let out = ResizeArray<byte> ()
        let err = ResizeArray<byte> ()
        let! spawned =
            sandbox.SpawnBytes
                { Executable = executable
                  Arguments = args
                  Env = Map.empty
                  WorkingDirectory = None
                  Via = Entrypoint }
                (fun (stream, bytes) ->
                    match stream with
                    | Stdout -> out.AddRange bytes
                    | Stderr -> err.AddRange bytes)
        match spawned with
        | Error reason -> return SandboxRunFailed reason, [], []
        | Ok handle ->
            for piece in pieces do
                handle.WriteBytes piece
            handle.CloseInput ()
            let! run = handle.Exited
            return run, List.ofSeq out, List.ofSeq err
    }

/// The case that each backend runs for its byte spawn: `head` reads the bytes of
/// `bytesThatTextChanges` from its input, in two pieces that cut a character, and writes
/// them to its output. `head` ends after that count of bytes, so the case does not need the
/// end of the input to reach the process.
let bytesGoThroughUnchanged (sandbox: Sandbox) : Async<unit> =
    async {
        let sent = bytesThatTextChanges
        // 256 byte values, the two bytes of the first character, and one byte of the second.
        let cut = 259
        let! run, out, _ =
            runBytesInSandbox
                sandbox
                "/bin/sh"
                [ "-c"; sprintf "head -c %d" sent.Length ]
                [ sent.[.. cut - 1]; sent.[cut ..] ]
        Expect.equal (run, out) (SandboxExited 0, List.ofArray sent) "each byte came back as it went in"
    }

// --- Who holds a terminal's keyboard ------------------------------------------------------

/// A pty on `sandbox`, kept open until the case kills it — `cat` on a terminal waits for
/// input that never comes. What it is FOR is its master, which lives in this process for as
/// long as the terminal does: the keyboard a program started afterwards must not be holding.
let holdTerminal (sandbox: Sandbox) : Async<PtyHandle> =
    async {
        match sandbox.SpawnPty with
        | None -> return failwith "this backend opens no pty, so there is no terminal to hold"
        | Some spawnPty ->
            let exec = { Executable = "/bin/cat"; Arguments = []; Env = Map.empty; WorkingDirectory = None; Via = Entrypoint }
            match! spawnPty exec 80 24 ignore with
            | Error reason -> return failwithf "the terminal did not open: %s" reason
            | Ok pty -> return pty
    }

/// `executable arguments` on a pty of its own, to the end, answering everything it printed.
let runOnTerminal (sandbox: Sandbox) (executable: string) (arguments: string list) : Async<string> =
    async {
        match sandbox.SpawnPty with
        | None -> return failwith "this backend opens no pty"
        | Some spawnPty ->
            let output = System.Text.StringBuilder ()
            let exec = { Executable = executable; Arguments = arguments; Env = Map.empty; WorkingDirectory = None; Via = Entrypoint }
            // Wide, so no line of the listing is wrapped across two.
            match! spawnPty exec 400 24 (fun text -> output.Append text |> ignore) with
            | Error reason -> return failwithf "the terminal did not open: %s" reason
            | Ok pty ->
                let! _ = pty.Exited
                return output.ToString ()
    }

/// What `ls -l` makes of a process's descriptors: one line each, naming what it is open on.
/// `/proc/self` is `ls` itself, which holds whatever the shell running it was handed.
let descriptorListing : string list = [ "-c"; "ls -l /proc/self/fd/" ]

/// The lines of a `descriptorListing` that are a pty MASTER — `/dev/ptmx`, or `/dev/pts/ptmx`
/// where the descriptor was opened through devpts' own. A far end (`/dev/pts/3`) is not one:
/// a terminal's own program holds its own far end as all three of its streams.
let ptyMasters (listing: string) : string list =
    listing.Split '\n'
    |> Array.filter (fun line -> line.Contains "ptmx")
    |> Array.map (fun line -> line.Trim ())
    |> List.ofArray

/// Render the client view to an HTML string for markup assertions — through the very
/// renderer the served bootstrap uses (`Ssr`), so tests exercise the shipped SSR path.
/// The view's `ViewActions` are no-ops (handlers fire on live browser events only).
/// A log without the session's own account of its life: that it started, and that it came
/// back after being away. Every case asking "what did this peer append?" or "what did that
/// turn write?" means this — a fresh session's log opens with `SessionStarted` before anybody
/// could have appended anything, so a case comparing whole logs would be pinning the session's
/// lifecycle in the middle of an assertion about something else.
///
/// Deliberately not a filter over kinds in general: these two are the only events nothing in
/// the session asked for, and a case that wanted to ignore anything more would be saying it
/// does not know what it is asserting.
let appended (events: SessionEvent list) : SessionEvent list =
    events
    |> List.filter (fun event ->
        match event with
        | SessionStarted _
        | SessionResumed _ -> false
        | _ -> true)

/// This client's timeline without the session's own notes that it started or came back —
/// `appended`'s rule on the other side of the wire. Only those two acts are dropped, never acts
/// in general: a repo added or a command refused is something that happened in the session,
/// and a case listing the timeline wants to see it.
let timelineOf (model: ClientModel) : Chat.ConversationItem list =
    model.Conversation.Items
    |> List.filter (fun item ->
        match item.Content with
        | ItemContent.Act (Act.SessionResumed _)
        | ItemContent.Act (Act.SessionStarted _) -> false
        | _ -> true)

/// What was said on it, in order — the form most cases want.
let saidOn (model: ClientModel) : string list =
    timelineOf model |> List.map Chat.ConversationItem.said

let render (model: ClientModel) : string = Ssr.renderModel model

/// Whether the client is fetching the log: the session has said it runs past what is folded,
/// and the client is reading towards it. What a case waiting for a catch-up to finish waits on
/// the end of.
let fetching (model: ClientModel) : bool =
    match model.Link with
    | SessionLink.Fetching _ -> true
    | SessionLink.Connecting _
    | SessionLink.Reconnecting _
    | SessionLink.Stalled _
    | SessionLink.Current
    | SessionLink.Refused _ -> false

/// The model after one message, for a case that asserts on state. What the message asked of
/// the world outside the model is `ClientModel.update`'s other half, and a case about that
/// reads it there.
let step (msg: ClientMsg) (model: ClientModel) : ClientModel = ClientModel.update msg model |> fst

/// Open one fold, and answer only what is behind it.
///
/// A shut fold builds NOTHING (`View.foldBodyIn`): the wrapper is always there, so every
/// hook and `aria-controls` resolves, but its contents exist only while it is open. That is
/// what keeps a session of two thousand shut disclosures from building forty thousand
/// elements nobody asked to see.
///
/// So a case about what a disclosure HOLDS opens it, and a case about what a LINE says reads
/// the line. Said once, here, because it was said five times in five slightly different
/// hand-rolled `IndexOf` walks — and each of those broke on the day the body stopped being
/// rendered, in a way that read as "the content is gone" rather than "you have to open it".
///
/// The answer is scoped to the fold, which the hand-rolled versions were not: a bare
/// `.Contains` over the whole page is satisfied by any other surface that happens to say the
/// same words, and one of them was — the act's own headline, one line above the disclosure
/// quoting it.
let behindFold (key: FoldKey) (model: ClientModel) : string =
    let html = render (step (ToggleFoldMsg key) model)
    let hook = sprintf "data-fold-body=\"%s\"" (FoldKey.value key)
    match html.IndexOf hook with
    | -1 ->
        failwithf
            "no fold is drawn for %s — `behindFold` opens a disclosure that exists, and this \
             model has none by that key"
            (FoldKey.value key)
    | at ->
        // The element's own subtree, balanced rather than cut at the first `</div>`: a fold's
        // body holds divs, so the naive cut returns the first line of it and an assertion
        // about the rest passes or fails by accident.
        let opensAt = html.LastIndexOf ('<', at)
        let bodyFrom = html.IndexOf ('>', at) + 1
        let mutable depth = 1
        let mutable i = bodyFrom
        let mutable endsAt = -1
        while endsAt < 0 && i < html.Length do
            if i + 4 <= html.Length && html.Substring (i, 4) = "<div" then depth <- depth + 1
            elif i + 6 <= html.Length && html.Substring (i, 6) = "</div>" then
                depth <- depth - 1
                if depth = 0 then endsAt <- i
            i <- i + 1
        ignore opensAt
        if endsAt < 0 then html.Substring bodyFrom else html.Substring (bodyFrom, endsAt - bodyFrom)

/// The words a reader READS in some markup, with the tags taken out.
let readable (markup: string) : string =
    let words = System.Text.RegularExpressions.Regex.Replace (markup, "<[^>]*>", " ")
    System.Text.RegularExpressions.Regex.Replace(words, "\\s+", " ").Trim ()

/// One template, rendered the same way — for a piece of the view that can be asked about
/// on its own (an entity, a phrase) without standing up the whole page around it.
let renderTemplate (template: Lit.TemplateResult) : string = Ssr.render template

/// Drive the OIDC authorization flow over plain HTTP, the way a browser would: a cookie
/// jar plus MANUAL redirect following. Manual matters twice — an auto-following fetch
/// drops intermediate `Set-Cookie` headers, and the hops cross ports (session → manager
/// → session), which must share this jar, not the runtime's.
module OidcHttp =

    type Jar = { mutable Cookies : Map<string, string> }

    let newJar () : Jar = { Cookies = Map.empty }

    /// The jar as a `cookie` request header. Public because a caller that has been through
    /// the sign-in bounce and then wants a plain request — an SSE stream, say — needs the
    /// same string this module sends, not its own spelling of it.
    let cookieHeader (jar: Jar) : string =
        jar.Cookies |> Map.toList |> List.map (fun (k, v) -> sprintf "%s=%s" k v) |> String.concat "; "

    /// Every `Set-Cookie` the reply carried, one string each — `Headers.get` joins repeated
    /// headers with a comma, and a cookie's `Expires` date contains one, so the joined form
    /// cannot be taken apart again. A runtime with no `getSetCookie` cannot run these cases at
    /// all, which is a failure to report rather than a reply that set nothing.
    let private setCookiesOf (headers: Fetch.Types.Headers) : string [] =
        Fable.FetchExtras.setCookies headers
        |> Option.defaultWith (fun () -> failwith "this runtime's Headers has no getSetCookie")

    /// One GET that does not follow redirects, as the parts of the reply the OIDC cases read.
    ///
    /// The `cookie` header goes on LAST, so a caller that asserts its own headers cannot
    /// displace the jar this module is here to carry.
    let private fetchManualWith
        (url: string)
        (cookie: string)
        (headers: (string * string) [])
        : Async<{| Status : int
                   Location : string
                   SetCookies : string []
                   CacheControl : string
                   Body : string |}> =
        async {
            let! attempt =
                Http.attempt
                    (fun response -> response.text ())
                    url
                    [ Fetch.Types.RequestProperties.Redirect Fetch.Types.RedirectMode.Manual
                      Http.headers (List.ofArray headers @ [ "cookie", cookie ]) ]

            match attempt with
            // A request that produced no reply at all is what the promise behind this used to
            // reject with, and every caller here reads a reply: there is nothing to return.
            | Http.Unreachable reason -> return failwithf "%s did not answer: %s" url reason
            | Http.Answered (response, body) ->
                return
                    {| Status = response.Status
                       Location = Http.headerOf "location" response
                       SetCookies = setCookiesOf response.Headers
                       CacheControl = Http.headerOf "cache-control" response
                       Body = body |}
        }

    let private store (jar: Jar) (setCookies: string []) =
        for header in setCookies do
            match header.Split ';' |> Array.tryHead with
            | Some pair ->
                match pair.IndexOf '=' with
                | i when i > 0 -> jar.Cookies <- Map.add (pair.Substring (0, i)) (pair.Substring (i + 1)) jar.Cookies
                | _ -> ()
            | None -> ()

    /// GET with the jar and extra request headers (what an authenticating proxy would
    /// assert on every hop — Plan 07), storing any cookies; no redirect following.
    let getWithJarAs (headers: (string * string) list) (jar: Jar) (url: string) : Async<{| Status: int; Location: string; CacheControl: string; Body: string |}> =
        async {
            let! reply = fetchManualWith url (cookieHeader jar) (Array.ofList headers)
            store jar reply.SetCookies
            return {| Status = reply.Status; Location = reply.Location; CacheControl = reply.CacheControl; Body = reply.Body |}
        }

    /// GET with the jar, storing any cookies; no redirect following.
    let getWithJar (jar: Jar) (url: string) : Async<{| Status: int; Location: string; CacheControl: string; Body: string |}> =
        getWithJarAs [] jar url

    /// Follow a redirect chain (capped) with the jar and extra headers on every hop,
    /// returning the final non-3xx reply.
    let followWithJarAs (headers: (string * string) list) (jar: Jar) (startUrl: string) : Async<{| Status: int; Location: string; CacheControl: string; Body: string |}> =
        // Resolve a `Location` against the request URI the way RFC 3986 (and every
        // browser) does. It used to graft the location onto `scheme://host:port`, which
        // only handles a location that is already absolute or root-anchored — so the
        // callback's `./`, and every redirect a session mounted under a path emits,
        // resolved to nonsense.
        let rec go (url: string) (hops: int) =
            async {
                let! reply = getWithJarAs headers jar url
                if reply.Status >= 300 && reply.Status < 400 && hops < 10 then
                    return! go (Fable.BrowserExtras.Urls.resolve reply.Location url) (hops + 1)
                else
                    return reply
            }
        go startUrl 0

    /// Follow a redirect chain (capped) with the jar, returning the final non-3xx reply.
    let followWithJar (jar: Jar) (startUrl: string) : Async<{| Status: int; Location: string; CacheControl: string; Body: string |}> =
        followWithJarAs [] jar startUrl

    /// Log in to a session the way the browser client does — start at `loginPath`, ride
    /// the hops to the manager and back with `headers` on every hop (what an
    /// authenticating proxy would assert, Plan 07) — and return the jar plus a minted
    /// peer token from `/me`. Fails loudly on any non-success step.
    let openSessionVia (headers: (string * string) list) (loginPath: string) (sessionBaseUrl: string) : Async<{| Jar: Jar; PeerToken: string |}> =
        async {
            let jar = newJar ()
            let! landed = followWithJarAs headers jar (sessionBaseUrl + loginPath)
            if landed.Status <> 200 then
                failwithf "OIDC login chain ended with %d: %s" landed.Status landed.Body
            let! me = getWithJar jar (sessionBaseUrl + "/me")
            if me.Status <> 200 then failwithf "/me after login answered %d: %s" me.Status me.Body
            let token =
                match Decode.fromString (Decode.field "peerToken" Decode.string) me.Body with
                | Ok token -> token
                | Error e -> failwithf "malformed /me body: %s" e
            return {| Jar = jar; PeerToken = token |}
        }

    /// `openSessionVia` with no extra headers from `/login` — the plain localhost bounce.
    let openSession (sessionBaseUrl: string) : Async<{| Jar: Jar; PeerToken: string |}> =
        openSessionVia [] "/login" sessionBaseUrl

// --- The process env, taken and given back ------------------------------------------------
//
// A test that plants a variable and DELETES it on the way out has not restored the
// environment, it has cleared it — and the suite is one process, so everything compiled
// after it runs without. `Phase2`'s credential-leak regression did exactly that with
// `ANTHROPIC_API_KEY`: every `LiveAgent` suite after it got a session with no credential,
// which `SessionMain` answers by starting NO AGENT — so a turn simply never got a reply
// and nothing said why. Take-then-restore is one verb because the half that gives it back
// is the half a caller forgets.

// Runtime-aware, because this file is compiled for BOTH runtimes: a bare `jsNative` here is a
// trap that springs the first time a browser-tier suite reaches for the environment.

let private setEnvRaw (name: string) (value: string) : unit =
    if Compiler.isDotnet then System.Environment.SetEnvironmentVariable (name, value) else Fable.NodeExtras.ProcessEnv.set name value

let private unsetEnvRaw (name: string) : unit =
    if Compiler.isDotnet then System.Environment.SetEnvironmentVariable (name, null) else Fable.NodeExtras.ProcessEnv.unset name

let private getEnvRaw (name: string) : string option =
    if Compiler.isDotnet then
        match System.Environment.GetEnvironmentVariable name with
        | null -> None
        | v -> Some v
    else Fable.NodeExtras.ProcessEnv.get name

/// Run `body` with these environment variables replaced (`None` removes one), then put back
/// exactly what was there — including absence — whether the body returns or throws.
let withEnv (bindings: (string * string option) list) (body: unit -> Async<'a>) : Async<'a> =
    async {
        let saved = bindings |> List.map (fun (name, _) -> name, getEnvRaw name)
        let apply (name, value) =
            match value with
            | Some v -> setEnvRaw name v
            | None -> unsetEnvRaw name
        bindings |> List.iter apply
        try
            return! body ()
        finally
            saved |> List.iter apply
    }

// --- Waiting on a signal that is not a model change ---------------------------------------
//
// For the few signals a model waiter cannot see (a file appearing, an SSE frame arriving, a hub
// publishing) — a model waiter is `Runner.WaitFor` and needs no polling.

/// Marks a binding whose JOB is to wait in real time — or a module or type, for everything in
/// it: a poll, a deadline raced against an event, a window an absence is seen in. `lint`
/// refuses a real-time sleep anywhere else in the suite (YES014,
/// `analyzers/Yession.Analyzers/Sleeps.fs`), so this is where waiting is spent, in plain sight.
/// A case never wears it: a case says what it waits FOR by calling one of the helpers that do.
[<AttributeUsage(AttributeTargets.Method ||| AttributeTargets.Property ||| AttributeTargets.Class)>]
type WaitsAttribute () =
    inherit Attribute ()

let private pollMs = 50

/// The whole run's budget, as `check` computed it from the capabilities this run declared
/// (`tasks.fsx` `nodeBudgetMs` on Node, `clrBudgetMs` on the CLR). Read per call rather than at
/// module init so a test can drive it.
/// `None` when the bundle was started by hand, which is not an error — nothing is being spent.
let private runBudgetMs () : int option =
    getEnvRaw "YESSION_TEST_BUDGET_MS"
    |> Option.bind (fun raw ->
        match System.Int32.TryParse raw with
        | true, ms when ms > 0 -> Some ms
        | _ -> None)

/// `settledWithin`, for a condition that has to be ASKED rather than looked at: an event log is
/// read, a container is exec'd into, a delivery is posted again until one arrives. It is the
/// poll loop itself: `settledWithin` is this over a condition that answers at once.
///
/// The deadline counts looks, as `settledWithin`'s does, so a condition that takes time to
/// answer stretches the wait rather than cutting it short: slower to fail, never flakier.
[<Waits>]
let settledWithinAsync (timeoutMs: int) (condition: unit -> Async<bool>) : Async<bool> =
    let rec go (remaining: int) =
        async {
            let! held = condition ()
            if held then return true
            elif remaining <= 0 then return false
            else
                do! Async.Sleep pollMs
                return! go (remaining - 1)
        }
    async {
        match runBudgetMs () with
        | Some budget when timeoutMs >= budget ->
            return
                failwithf
                    "a case asked to wait up to %dms, but this whole run's budget is %dms — reaching that deadline would kill every other suite with it. Narrow the run (`check --only \"<part of a test name>\"`), or give the tier a bigger allowance in tasks.fsx."
                    timeoutMs
                    budget
        | _ -> return! go (max 1 (timeoutMs / pollMs))
    }

/// Poll until the condition holds or `timeoutMs` elapses, ANSWERING which — for the few cases
/// that have something to say about not settling (the live clone case prints what the session
/// actually did before it fails). `waitUntilWithin` is this plus the failure, and is what
/// almost every wait wants.
///
/// A case's deadline is spent out of the whole run's budget, so one that exceeds it is refused
/// before it waits at all, naming both numbers. A 180s deadline under a 240s run budget once
/// took the runner down four minutes later, killing every other suite and naming none of them —
/// discovering that at the deadline rather than at the wait cost two red release runs.
let settledWithin (timeoutMs: int) (condition: unit -> bool) : Async<bool> =
    settledWithinAsync timeoutMs (fun () -> async.Return (condition ()))

/// Let `ms` pass, and nothing else: the one way a case can see that something did NOT happen.
///
/// An absence has no event to wait on. "The second fold has not reached the gate", "no further
/// notification arrives after the cancel", "the retraction never went" are each true at the
/// instant the action returns and are only worth asserting once whatever WOULD have broken them
/// has had its chance — so a case waits on purpose, and says so by calling this rather than a
/// sleep. A positive condition never comes here: that is `waitUntil`, which ends the moment it
/// holds.
///
/// The window is the claim's whole width, so pick it from what a regression would take, not
/// from what the green run takes: a fault slower than the window passes. The same is true of a
/// stub that has to stay quiet between two things it says (two writes that must arrive as two
/// reads), which is the other thing a real-time window is for.
[<Waits>]
let quietFor (ms: int) : Async<unit> = Async.Sleep ms

/// One turn of the event loop: everything already queued runs before the case goes on — the
/// microtasks an `async` that never awaits resolves on, and a continuation Fable's trampoline
/// moved onto a timer (timers due at once fire in the order they were set). Not a duration: no
/// amount of time decides anything here, only the order of what is already queued.
///
/// It is also the honest way to make work REALLY asynchronous — an await that crosses a turn,
/// for a case about what survives one.
[<Waits>]
let nextTurn () : Async<unit> = Async.Sleep 0

/// Count Node's unhandled-rejection reports, until the returned stop is called. Registering
/// a listener is also what stops Node from killing the process over one, so the count is
/// observable rather than fatal. The count is per-watch rather than a module-level tally:
/// the cases that watch are several, and Expecto is free to run them at once.
let watchUnhandledRejections () : (unit -> int) * (unit -> unit) =
    let mutable reported = 0
    // One closure, registered and removed by reference: `removeListener` only removes the
    // very function `on` was given.
    let listener = fun () -> reported <- reported + 1
    Node.Api.``process``.on ("unhandledRejection", listener) |> ignore
    (fun () -> reported), (fun () -> Node.Api.``process``.removeListener ("unhandledRejection", listener) |> ignore)

/// Poll until the condition holds, failing loudly with `label` if it never does.
let waitUntilWithin (timeoutMs: int) (label: string) (condition: unit -> bool) : Async<unit> =
    async {
        let! held = settledWithin timeoutMs condition
        if not held then failwithf "timed out waiting for %s" label
    }

/// A gate a case opens once: `release ()` resumes whoever awaits `released`, and a release
/// before anyone waits is remembered. For work that ends when the case says so.
let latch () : (unit -> unit) * Async<unit> =
    let mutable fired = false
    let mutable resume : unit -> unit = ignore
    (fun () ->
        if not fired then
            fired <- true
            resume ()),
    Async.FromContinuations (fun (cont, _, _) -> if fired then cont () else resume <- cont)

/// A clock a test turns by hand.
///
/// `After` parks the caller until `Advance` has carried the clock past its due time. A turn
/// moves `Now` to its target FIRST and then fires what is due, in due order — so a waiter
/// that wakes reads the time the case turned to, and a wait it re-arms from there is due
/// later and stays parked for the next turn. (Stepping `Now` through each due time instead
/// looked more faithful and hung the gate's deadline case: its tick re-arms itself every
/// hundred milliseconds, and a continuation Fable defers registers its next wait after the
/// turn has already looked.) Nothing fires on its own: a window that has to pass is a call
/// to `Advance`, and a case takes the time it takes to do its I/O rather than the time its
/// windows are wide.
type VirtualClock =
    { Clock : Clock
      /// Move the clock forward, firing every timer that comes due on the way.
      Advance : TimeSpan -> unit
      /// How many waits are parked — what a case asserts when it expects a component to
      /// have armed (or not armed) a timer.
      Pending : unit -> int
      /// Resolve once at least one wait is parked. A component started as a child may not
      /// have reached its wait by the time the case turns the clock, and a turn that
      /// nothing was waiting on moves `Now` under a `startedAt` taken afterwards — so a
      /// case turns the clock only once something is on it.
      Armed : unit -> Async<unit> }

let virtualClock (start: DateTimeOffset) : VirtualClock =
    let mutable now = start
    let timers = ResizeArray<DateTimeOffset * (unit -> unit)> ()
    let advance (by: TimeSpan) =
        now <- now + by
        let rec fire () =
            let due =
                timers
                |> Seq.indexed
                |> Seq.filter (fun (_, (at, _)) -> at <= now)
                |> Seq.sortBy (fun (_, (at, _)) -> at)
                |> Seq.tryHead
            match due with
            | Some (index, (_, resume)) ->
                timers.RemoveAt index
                resume ()
                fire ()
            | None -> ()
        fire ()
    { Clock =
        { Now = fun () -> now
          After =
            fun delay ->
                Async.FromContinuations (fun (cont, _, _) -> timers.Add ((now + delay), (fun () -> cont ()))) }
      Advance = advance
      Pending = fun () -> timers.Count
      Armed = fun () -> waitUntilWithin 5000 "a wait to be parked on the clock" (fun () -> timers.Count > 0) }

/// The everyday wait: 5s, a hang detector for a signal that normally arrives in milliseconds.
let waitUntil (label: string) (condition: unit -> bool) : Async<unit> = waitUntilWithin 5_000 label condition

/// Connect one full client to a host over an IN-MEMORY channel pair — the same drivers as
/// the WebRTC path (`Client.makeProgram` + `Client.connect` on one end, the Host's real per-peer
/// pump on the other via `host.Connect`), but with no WebRTC, HTTP, or native addon, so it
/// runs in the cheap tier. The peer token is minted from the host — what `/me` would serve
/// an authorized browser. Resolves once the model reaches `Connected`.
///
/// The options are built FROM the client's dispatch, mirroring the browser's `dispatchRef`:
/// a transport composed against dispatch (the event feed's resilience policy reports its
/// interim health that way) is therefore wired before the first frame moves, with no window
/// in which reports are dropped.
let connectInMemoryClientVia
    (makeOptions: (ClientMsg -> unit) -> Client.ConnectOptions)
    (host: Host.SessionHost)
    (id: string)
    (name: string)
    : Async<Client> =
    async {
        let carrier, serverEnd = Yession.Session.InMemoryChannel.createPair<string> ()
        // The Host drives the server end exactly as it would a WebRTC connection.
        host.Connect serverEnd
        // ...and this end is supervised exactly as the browser supervises its own. Not
        // decoration: the Host now holds every peer to a heartbeat, so a client that did not
        // answer one would be evicted three seconds into any test that sat still.
        let clientEnd = Link.supervise Link.LinkPolicy.shipped carrier
        let doc = Y.Doc.Create ()
        let local = peer id name
        let registry = BodyRegistry doc
        let texts = TextRegistry doc
        // Read through a getter, for the reason `connectClientWith` gives.
        let wired : Client.Connection option ref = ref None
        let runner = Harness.run (Client.makeProgram { Client.Ports.Connection = (fun () -> wired.Value); Client.Ports.Launch = None; Client.Ports.Panels = None; Client.Ports.Moves = ignore; Client.Ports.Clipboard = (fun _ -> async.Return false); Client.Ports.Retry = ignore; Client.Ports.Keyframe = (fun _ _ -> async.Return None); Client.Ports.ContentText = (fun _ -> async.Return None); Client.Ports.Remember = ignore; Client.Ports.Uploads = None } doc (ClientModel.init local))
        // As the browser wires it (see `connectClientWith`).
        DraftSlot.follow doc registry local.PeerId (user >> runner.Dispatch) |> ignore
        let hello = { PeerId = local.PeerId; DisplayName = name; Token = host.MintPeerToken () }
        let dispatch = user >> runner.Dispatch
        let carets = Carets ()
        let connection = Client.connect (makeOptions dispatch) doc registry texts carets hello dispatch clientEnd
        wired.Value <- Some connection
        Async.StartImmediate connection.Run
        do! runner.WaitFor (fun m -> SessionLink.live m.Link)
        return { Runner = runner; Connection = connection; Registry = registry; Texts = texts; Channel = clientEnd; Doc = doc; Hello = hello; Carets = carets; Wire = fun c -> wired.Value <- Some c }
    }

/// `connectInMemoryClientVia` with options that do not depend on dispatch.
let connectInMemoryClientWith (options: Client.ConnectOptions) : Host.SessionHost -> string -> string -> Async<Client> =
    connectInMemoryClientVia (fun _ -> options)

/// `connectInMemoryClientWith` under the default options (events over frames).
let connectInMemoryClient : Host.SessionHost -> string -> string -> Async<Client> =
    connectInMemoryClientWith Client.ConnectOptions.defaults

/// Reconnect an existing client on a fresh channel, resuming event consumption from its
/// model's processed offset (E2E-4's catch-up path). Small pages force multi-page reads.
let reconnectClient (signalUrl: string) (client: Client) : Async<Client> =
    async {
        let! channel = WebRtc.connect signalUrl
        let options = { Client.ConnectOptions.defaults with PageSize = 2 }
        let connection = Client.connect options client.Doc client.Registry client.Texts client.Carets client.Hello (user >> client.Runner.Dispatch) channel
        // What the program asks of the session now goes over the new channel — the reads that
        // catch it up first among them.
        client.Wire connection
        Async.StartImmediate connection.Run
        do! client.Runner.WaitFor (fun m -> SessionLink.live m.Link)
        return { client with Connection = connection; Channel = channel }
    }

/// The body-agnostic seam. These helpers are the ONLY test code that touches a body
/// fragment; every suite drives drafts/queues through them, so no test outside the seam
/// knows the body is a `Y.XmlFragment`. Bodies are markdown strings at this boundary.
///
/// Body fragments are top-level doc roots (`BodyKey`), created idempotently by
/// `BodyRegistry.Fragment` (`doc.getXmlFragment`), so they are always available — no waiting to
/// anchor. Reading a peer's fragment before its content has synced yields the empty string
/// until the owner's update arrives (an empty root merges with the incoming one by name).
module Body =

    type Runner = Harness.Runner<ClientModel, Ylmish.Program.Message<ClientMsg>>

    /// Author a peer's draft body on a bare runner under an EXPLICIT queue key: publish the slot
    /// carrying that key, then write the markdown into its top-level body fragment. A bare runner
    /// has no `DraftSlot.follow` on its doc (that is client composition, `connectClientWith`), so
    /// the slot is dispatched here — the same slot the rule would publish, with the key named so a
    /// test can assert the queue entry it becomes.
    let authorAs (queueId: QueueId) (registry: BodyRegistry) (runner: Runner) (peer: PeerId) (markdown: string) : unit =
        runner.Dispatch (user (EnsureDraftMsg (peer, queueId)))
        Markdown.intoFragment markdown (registry.Fragment (BodyKey.draft peer))

    /// `authorAs` under a minted key — for tests that never name the queue entry.
    let author (registry: BodyRegistry) (runner: Runner) (peer: PeerId) (markdown: string) : unit =
        authorAs (QueueId.create (string (System.Guid.NewGuid ())) |> expect) registry runner peer markdown

    /// The queue key a peer's published draft carries, as any co-editor's send would read it.
    let queueKeyOf (runner: Runner) (peer: PeerId) : QueueId option =
        (runner.Model ()).Synced.Drafts |> Map.tryFind peer |> Option.map (fun draft -> draft.QueueId)

    /// Write a peer's draft body and NOTHING else — what typing into the composer does. The slot
    /// is whatever the publication rule makes of the content (`DraftSlot.follow`), so this is how
    /// a test drives that rule; `author` is the bare-runner shortcut that dispatches the slot too.
    /// The empty string empties the composer.
    /// The shared one (`Yession.Peer.writeBody`), named here so the seam still reads as one
    /// thing and no suite has to know which half of it moved.
    let write (registry: BodyRegistry) (peer: PeerId) (markdown: string) : unit =
        writeBody registry peer markdown

    /// Read a peer's draft body as markdown (the empty string before any content exists).
    let draft (registry: BodyRegistry) (peer: PeerId) : string option =
        Some (Markdown.ofFragment (registry.Fragment (BodyKey.draft peer)))

    /// The bare-runner analogue of `Connection.SendDraft`: capture the draft body, seed the queue
    /// fragment under the key the SLOT carries (the draft->queue content copy that shared Y types
    /// cannot do by re-parenting), then dispatch the enqueue. Returns the key it went in under, so
    /// a caller can assert the entry. A no-op returning `None` when nothing is published.
    let send (registry: BodyRegistry) (runner: Runner) (peer: PeerId) : QueueId option =
        match queueKeyOf runner peer with
        | None -> None
        | Some queueId ->
            // Seed the queue body BEFORE the entry (mirrors `Connection.SendDraft`): over an
            // ordered transport the body update reaches a draining Session before the
            // entry, so the drain never snapshots an entry whose body has not yet landed. Only
            // when there IS body text — an absent or empty draft fragment has nothing to copy.
            match draft registry peer with
            | Some md when md <> "" -> Markdown.intoFragment md (registry.Fragment (BodyKey.queued queueId))
            | _ -> ()
            runner.Dispatch (user (SendDraftMsg peer))
            // The composer empties after send (the body root is durable, not removed with the slot).
            Markdown.intoFragment "" (registry.Fragment (BodyKey.draft peer))
            Some queueId

    /// One queue entry's markdown, read straight from the doc (exactly the drain's read).
    let queued (doc: Y.Doc) (queueId: QueueId) : string =
        SyncedStateSync.queuedBodyMarkdown doc queueId

/// Empty a peer's composer on a full Client (select-all-delete, or the ✕), and wait for the
/// slot to go: publication follows the body, so an empty composer has no draft slot.
let clearComposer (client: Client) (peer: PeerId) : Async<unit> =
    async {
        Body.write client.Registry peer ""
        do! client.Runner.WaitFor (fun m -> not (Map.containsKey peer m.Synced.Drafts))
    }

/// Read a peer's draft body as markdown (the empty string until content has synced). Replaces
/// the old `bodyOf`.
let draftBody (client: Client) (peer: PeerId) : string option =
    Body.draft client.Registry peer

/// Read one queued entry's body as markdown, straight from the doc (the same read the
/// drain uses). Replaces the old `queueBodyOf`.
let queueBody (client: Client) (queueId: QueueId) : string =
    Body.queued client.Doc queueId

/// Every queued entry as `(queueId, markdown)`, in consumption order. Replaces `queueView`.
let queueBodies (client: Client) : (string * string) list =
    (client.Runner.Model ()).Synced.Queue
    |> QueueOrder.sorted
    |> List.map (fun entry -> QueueId.value entry.QueueId, queueBody client entry.QueueId)
