module Yession.Tests.CredentialProxy

// The credential proxy: a sandbox's tools hold a stand-in, and the provider's credential is
// swapped in here on the way to the provider's host. The pure half (what a CONNECT names, what
// goes up and what comes down) runs in the cheap tier. The [Ports] half drives a real client
// the way a container's does — CONNECT through the proxy's TCP door with the capability its
// proxy URL carried, TLS trusting only the bundle it was handed, one request — at a recording stand-in for the provider, because the
// thing under test is what arrives at the far end, and only a real handshake gets there.

open System
open Fable.Core.JsInterop
open Fable.NodeExtras
open Fable.Pyxpecto
open Node.Buffer
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Terminals
open Yession.Host
open Yession.Host.CredentialProxy
open Yession.Host.Interop
open Yession.Tests.Support

let private ada = Principal.User (UserId.create "ada" |> expect)
let private terminal = TerminalId.create "term-a" |> expect
/// The sandbox the TCP door cases admit.
let private admitted = SandboxRef.parse "octo/hello:dev" |> expect

let private route : CredentialRoute =
    { Provider = "example"
      Hosts = [ "api.example.test"; "uploads.example.test" ] }

/// The variables a declaration lends `route`'s token in, for the cases that lend one.
let private lentInto = [ "EXAMPLE_TOKEN"; "EXAMPLE_API_TOKEN" ]

/// A second provider, for the one invariant that needs two.
let private other : CredentialRoute =
    { Provider = "other"; Hosts = [ "api.other.test" ] }

let private headers (pairs: (string * string) list) : (string * HeaderValue)[] =
    pairs |> List.map (fun (name, value) -> name, HeaderValue.Single value) |> List.toArray

let private names (pairs: (string * HeaderValue)[]) = pairs |> Array.map fst |> Array.toList

// --- cheap: what a CONNECT names, and what is carried ---------------------------------------

let private carryTests =
    testList "what the proxy carries" [

        testCase "a CONNECT target is a host and a port" <| fun () ->
            Expect.equal (authority "api.github.com:443") (Some ("api.github.com", 443)) "a name"
            Expect.equal (authority "[::1]:8443") (Some ("::1", 8443)) "a bracketed v6 address"

        testCase "anything else is not a CONNECT target" <| fun () ->
            for target in [ "api.github.com"; ":443"; "api.github.com:"; "api.github.com:0"; "api.github.com:https"; "h:70000" ] do
                Expect.isNone (authority target) (sprintf "%s is not a target" target)

        testCase "a route is found by any host it declares, however it is cased" <| fun () ->
            Expect.equal (routeFor [ other; route ] "UPLOADS.example.test") (Some route) "DNS names are not case-sensitive"

        testCase "a host no route declares has no route" <| fun () ->
            Expect.isNone (routeFor [ route; other ] "example.test") "the parent domain is not declared"

        // What a client's proxy URL becomes: `Basic` over `user:password`, and the password
        // is the capability. Anything else presents none.
        testCase "the capability a CONNECT presents is the password its proxy URL carried" <| fun () ->
            let basic (credentials: string) = "Basic " + Convert.ToBase64String (Text.Encoding.UTF8.GetBytes credentials)
            Expect.equal (presentedCapability (basic "yession:c4p")) (Some "c4p") "the password"
            Expect.equal (presentedCapability (basic ":c4p")) (Some "c4p") "whatever the user was"
            for other in [ basic "yession:"; basic "no-colon"; "Bearer c4p"; "Basic !!!"; "" ] do
                Expect.isNone (presentedCapability other) (sprintf "%s presents none" other)

        // OpenSSL finds a certificate in a directory store only under this name; the value is
        // what `openssl x509 -noout -subject_hash` answers for a certificate with this subject.
        testCase "the authority is named as OpenSSL looks it up in a directory" <| fun () ->
            Expect.equal (subjectHashName "yession credential proxy") "15eb50ae.0" "OpenSSL's subject hash"

        // The word a stand-in replaces, under both schemes a provider's API takes a token in.
        testCase "the credential an authorization header presents is its last word" <| fun () ->
            Expect.equal (presented "token ysn_1") (Some "ysn_1") "gh's scheme"
            Expect.equal (presented "Bearer  ysn_1 ") (Some "ysn_1") "the standard one, spaced carelessly"
            Expect.isNone (presented "  ") "nothing presented"

        testCase "what a client said about its connection to the proxy does not go up" <| fun () ->
            let sent =
                headers
                    [ "host", "api.example.test"
                      "user-agent", "GitHub CLI 2.101.0"
                      "accept", "application/vnd.github+json"
                      "connection", "keep-alive"
                      "proxy-authorization", "Basic cHJveHk="
                      "transfer-encoding", "chunked" ]
            Expect.equal (names (upstreamHeaders [] sent None)) [ "user-agent"; "accept" ] "only what describes the request"

        // Whatever arrived in `authorization` is replaced, never joined: two would leave the
        // provider to choose, and the one it chose might be the stand-in.
        testCase "the authorization that goes up is the one decided, and it is the only one" <| fun () ->
            let carried = upstreamHeaders [] (headers [ "authorization", "token ysn_1" ]) (Some "token ghu_real")
            Expect.equal (Array.toList carried) [ "authorization", HeaderValue.Single "token ghu_real" ] "one, decided here"

        // A handled host's handler can name something in a header (the git gateway's loan),
        // and what it leaves to the proxy goes up without it, however the client cased it.
        testCase "a header a handled route withholds does not go up" <| fun () ->
            let sent = headers [ "x-held", "secret"; "accept", "*/*" ]
            Expect.equal (names (upstreamHeaders [ "X-Held" ] sent None)) [ "accept" ] "the rest, as it came"

        testCase "the answer keeps every header but the three that described the upstream hop" <| fun () ->
            let received =
                headers
                    [ "content-type", "application/json"
                      "x-ratelimit-remaining", "4999"
                      "link", "<https://api.example.test/user?page=2>; rel=\"next\""
                      "connection", "keep-alive"
                      "keep-alive", "timeout=5"
                      "transfer-encoding", "chunked" ]
            Expect.equal
                (names (downstreamHeaders received))
                [ "content-type"; "x-ratelimit-remaining"; "link" ]
                "the provider's answer, less the connection it came over"

        // `gh` prints a failed call as `HTTP <status>: <message>` off exactly this field.
        testCase "a refusal is said in the field a provider's client prints" <| fun () ->
            Expect.equal (refusalBody "run it again") """{"message":"run it again"}""" "JSON, with a message"

        testCase "gh's requests reach the swap" <| fun () ->
            Expect.equal (routeFor [ GitHubAccess.route ] "api.github.com") (Some GitHubAccess.route) "the host gh calls"

        // The session's `default` is srt, and it takes a connection by git alone: the API is
        // a container's. Refused rather than given nothing, so a `uses:` of it says why.
        testCase "an srt sandbox is refused the api route, pointed at a container" <| fun () ->
            match forwardApi SrtBackend with
            | WorkSandboxes.CredentialForwarding.Unforwardable reason ->
                Expect.stringContains reason "container" "says where the API is had instead"
            | WorkSandboxes.CredentialForwarding.Forwarded _ -> failwith "srt was given the api route"

        testCase "a container is given the api route, with nothing set up on its behalf" <| fun () ->
            match forwardApi DockerBackend with
            | WorkSandboxes.CredentialForwarding.Forwarded provision ->
                Expect.equal provision WorkSandboxes.Provision.empty "what it reaches the proxy by is what it declared"
            | WorkSandboxes.CredentialForwarding.Unforwardable reason -> failwithf "a container was refused: %s" reason
    ]

// --- where a tunnel may go -----------------------------------------------------------------
//
// The TCP door tunnels a host no route declares, and this process reaches what a container
// must not: the Manager, every session's port, the tailnet. One case per range, so a red
// names the range.

let private refused (address: string) = refusedTunnel "target.test" [ address ] []

let private egressTests =
    testList "where a tunnel may go" [
        testCase "a public address is tunnelled" <| fun () ->
            Expect.isNone (refused "140.82.112.3") "the internet"
        testCase "a public IPv6 address is tunnelled" <| fun () ->
            Expect.isNone (refused "2606:50c0:8000::153") "the internet"
        testCase "loopback is refused" <| fun () ->
            Expect.isSome (refused "127.0.0.1") "the Manager and every session live here"
        testCase "all of 127/8 is refused" <| fun () ->
            Expect.isSome (refused "127.0.0.2") "loopback on Linux is the whole /8"
        testCase "IPv6 loopback is refused" <| fun () ->
            Expect.isSome (refused "::1") "loopback"
        testCase "an IPv4-mapped loopback is refused" <| fun () ->
            Expect.isSome (refused "::ffff:127.0.0.1") "the same address, spelled as IPv6"
        testCase "a NAT64 spelling of a private address is refused" <| fun () ->
            Expect.isSome (refused "64:ff9b::a00:1") "10.0.0.1 inside"
        testCase "RFC 1918 is refused" <| fun () ->
            for address in [ "10.1.2.3"; "172.16.0.1"; "172.31.255.255"; "192.168.1.1" ] do
                Expect.isSome (refused address) address
        testCase "CGNAT, which holds the tailnet, is refused" <| fun () ->
            Expect.isSome (refused "100.101.102.103") "a tailnet address"
        testCase "link-local, which holds the cloud metadata address, is refused" <| fun () ->
            Expect.isSome (refused "169.254.169.254") "metadata"
        testCase "IPv6 link-local is refused, zone and all" <| fun () ->
            Expect.isSome (refused "fe80::1%en0") "link-local"
        testCase "a ULA is refused" <| fun () ->
            Expect.isSome (refused "fd7a:115c:a1e0::1") "a tailnet's IPv6"
        testCase "the unspecified address is refused" <| fun () ->
            Expect.isSome (refused "0.0.0.0") "this host, on Linux"
        testCase "an address of this host is refused, public or not" <| fun () ->
            Expect.isSome (refusedTunnel "target.test" [ "203.0.113.7" ] [ "203.0.113.7" ]) "a listener on every interface answers there"
        testCase "a name with one internal answer among public ones is refused" <| fun () ->
            Expect.isSome (refusedTunnel "target.test" [ "140.82.112.3"; "127.0.0.1" ] []) "the next lookup may pick the second"
        testCase "a name with no answer is refused" <| fun () ->
            Expect.isSome (refusedTunnel "target.test" [] []) "nothing to dial"
    ]

// --- [Ports]: a real client, through a real proxy -------------------------------------------

/// A stand-in for a provider's API: records the `authorization` of every request that
/// reaches it, and answers with the status a case sets.
type private Upstream =
    { Origin : string
      Authorizations : ResizeArray<string option>
      Answer : int ref
      Close : unit -> Async<unit> }

let private startUpstream () : Async<Upstream> =
    let authorizations = ResizeArray<string option> ()
    let answer = ref 200
    let server =
        createServer (fun req res ->
            authorizations.Add (headerOf req "authorization")
            res.writeHead (answer.Value, [ ResponseHeader.ContentType "application/json" ])
            res.``end`` """{"login":"octo"}""")
    async {
        do! Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont ()) |> ignore)
        return
            { Origin = sprintf "http://127.0.0.1:%d" (serverPort server)
              Authorizations = authorizations
              Answer = answer
              Close = fun () -> Async.FromContinuations (fun (cont, _, _) -> server.close (fun _ -> cont ())) }
    }

/// What one request came back with: the status line's code and everything after the head.
type private Reply = { Status : int; Text : string }

/// The connection a client dials, and the `proxy-authorization` line its `CONNECT` carries —
/// the capability its proxy URL held, or none.
let private dial (proxy: Proxy) (capability: string option) : Duplex * string =
    connectTcp (proxy.PortAt "127.0.0.1" |> Option.get, "127.0.0.1"),
    capability
    |> Option.map (fun held ->
        sprintf "Proxy-Authorization: Basic %s\r\n" (Convert.ToBase64String (Text.Encoding.UTF8.GetBytes ("yession:" + held))))
    |> Option.defaultValue ""

/// A `CONNECT` to `target` with `capability`, and the status line it was answered with, over
/// the connection that is now the tunnel when that line says so.
let private connectThrough (proxy: Proxy) (capability: string option) (target: string) : Async<Result<string * Duplex, string>> =
    Async.FromContinuations (fun (cont, _, _) ->
        let mutable settled = false
        let finish outcome =
            if not settled then
                settled <- true
                cont outcome
        let raw, credentials = dial proxy capability
        raw.onError (fun error -> finish (Error (StreamError.describe error)))
        raw.writeText (sprintf "CONNECT %s HTTP/1.1\r\nHost: %s\r\n%s\r\n" target target credentials)
        raw.onceData (fun chunk ->
            let head = chunk.toString BufferEncoding.Utf8
            finish (Ok (head.Split("\r\n").[0], raw))))

/// What a container's client does: `CONNECT` with `capability`, TLS to `host` trusting the
/// proxy's bundle and nothing else, one `GET`. `Error` carries what refused it — the proxy's
/// answer to the `CONNECT`, or the TLS failure.
let private requestThrough (proxy: Proxy) (capability: string option) (host: string) (authorization: string option) : Async<Result<Reply, string>> =
    Async.FromContinuations (fun (cont, _, _) ->
        let mutable settled = false
        let finish outcome =
            if not settled then
                settled <- true
                cont outcome
        let raw, credentials = dial proxy capability
        raw.onError (fun error -> finish (Error (StreamError.describe error)))
        raw.writeText (sprintf "CONNECT %s:443 HTTP/1.1\r\nHost: %s:443\r\n%s\r\n" host host credentials)
        raw.onceData (fun chunk ->
            let head = chunk.toString BufferEncoding.Utf8
            let statusLine = head.Split("\r\n").[0]
            if not (statusLine.StartsWith "HTTP/1.1 200") then
                finish (Error statusLine)
            else
                let secure =
                    Tls.connect (
                        jsOptions<TlsClientOptions> (fun o ->
                            o.socket <- raw
                            o.servername <- host
                            o.ca <- [| proxy.TrustBundle |])
                    )
                secure.onError (fun error -> finish (Error (StreamError.describe error)))
                let said = Text.StringBuilder ()
                Readables.text secure (fun text -> said.Append text |> ignore)
                secure.onEnd (fun () ->
                    let text = said.ToString ()
                    match text.Split(' ') |> Array.tryItem 1 |> Option.map Int32.TryParse with
                    | Some (true, status) -> finish (Ok { Status = status; Text = text.Substring (max 0 (text.IndexOf "\r\n\r\n")) })
                    | _ -> finish (Error (sprintf "not an HTTP answer: %s" text)))
                let auth = authorization |> Option.map (sprintf "Authorization: %s\r\n") |> Option.defaultValue ""
                secure.writeText (sprintf "GET /user HTTP/1.1\r\nHost: %s\r\n%sConnection: close\r\n\r\n" host auth)))

/// The same, as an admitted container — what every case below but the door's own makes.
let private request (proxy: Proxy) (host: string) (authorization: string option) : Async<Result<Reply, string>> =
    requestThrough proxy (proxy.Admit DockerBackend admitted |> Result.toOption) host authorization

/// A lender whose answers a case controls, and which counts the provider's refusals.
type private Lend =
    { mutable Token : string option
      mutable Refusals : int }

/// What the proxy provided for `value`, as the sandbox is given it: written over `host`, the
/// address its backend has for this host.
let private written (host: string option) (value: ProxyValue) (values: Map<ProxyValue, EnvTemplate>) : string option =
    values |> Map.tryFind value |> Option.map (EnvTemplate.resolve host (fun _ -> None))

let private lenderOf (lend: Lend) : Lender =
    { Owner = CredentialFor.Person ada
      Resolve = fun () -> async { return lend.Token }
      Refused = fun () -> async { lend.Refusals <- lend.Refusals + 1 } }

/// Egress that resolves as the session's does and refuses nothing: the suite's upstream is on
/// loopback, which `Egress.internet` refuses.
let private anywhere : Egress = { Egress.internet with Refuse = fun _ _ -> None }

/// A proxy for both routes in front of `upstream`, on a port of its own, for `body`, with
/// `egress` as its tunnel policy.
let private withProxyHandling (handled: HandledRoute list) (egress: Egress) (upstream: Upstream) (body: Proxy -> Async<unit>) : Async<unit> =
    async {
        // Canonical, as the session's own is (`SessionLayout.prepareTrustBundle`).
        let dir =
            let made = TestFiles.tempDir "yession-credproxy-"
            Fs.canonical made |> Option.defaultValue made
        let! proxy = CredentialProxy.start [ [ "127.0.0.1" ] ] [ route; other ] handled egress (fun _ -> upstream.Origin) (dir + "/trust.pem") ignore
        try
            do! body proxy
        finally
            Async.StartImmediate (
                async {
                    do! proxy.Close ()
                    do! upstream.Close ()
                    TestFiles.removeTree dir
                }
            )
    }

let private withProxyTo (egress: Egress) (upstream: Upstream) (body: Proxy -> Async<unit>) : Async<unit> =
    withProxyHandling [] egress upstream body

/// The same, tunnelling anywhere.
let private withProxy (upstream: Upstream) (body: Proxy -> Async<unit>) : Async<unit> = withProxyTo anywhere upstream body

/// A host whose provider takes every request (`takes`), answering with the sandbox it was
/// told, or leaves every one to the proxy.
let private handledBy (takes: bool) : HandledRoute =
    { Host = "git.example.test"
      Serve =
        fun sandbox _ res ->
            if takes then
                res.writeHead (200, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` ("handled for " + SandboxRef.render sandbox)
            takes
      Withheld = [] }

let private reply (outcome: Result<Reply, string>) : Reply =
    match outcome with
    | Ok answered -> answered
    | Error refused -> failwithf "the request was refused before it was answered: %s" refused

let private portsTests =
    testList "a real client through the proxy" [

        // The invariant the rest rest on: a client that holds only the stand-in, and trusts
        // only the bundle, reaches the provider — and the credential it never had is what
        // arrives there.
        testCaseAsync "a lent stand-in arrives at the provider as the lender's credential" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let standIn = proxy.Lend route terminal (lenderOf { Token = Some "ghu_real"; Refusals = 0 })
                        let! answered = request proxy "api.example.test" (Some ("token " + standIn))
                        Expect.equal (reply answered).Status 200 "answered"
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some "token ghu_real" ] "the lender's credential, under the client's scheme"
                    })
        }

        // The TCP door binds every interface, so what keeps it this session's is the
        // capability: a client with none is refused before anything is carried.
        testCaseAsync "the TCP door refuses a CONNECT that carries no live capability" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        for door in [ None; Some "not-one-it-minted" ] do
                            match! connectThrough proxy door "api.example.test:443" with
                            | Ok (status, raw) ->
                                raw.destroy ()
                                Expect.stringContains status "407" (sprintf "%A is asked to authenticate" door)
                            | Error e -> failwithf "the door did not answer: %s" e
                    })
        }

        testCaseAsync "an admitted sandbox's stand-in arrives through the TCP door as the lender's credential" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Admit DockerBackend admitted |> expect
                        let standIn = proxy.Lend route terminal (lenderOf { Token = Some "ghu_real"; Refusals = 0 })
                        let! answered = requestThrough proxy ((Some capability)) "api.example.test" (Some ("token " + standIn))
                        Expect.equal (reply answered).Status 200 "answered"
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some "token ghu_real" ] "the lender's credential"
                    })
        }

        // A sandbox with direct egress loses nothing by going through the proxy, and a tool
        // that honours HTTPS_PROXY sends every host this way — so a host no route declares is
        // carried, and carried as it was: nothing read, nothing swapped.
        testCaseAsync "an admitted client's CONNECT to any other host is tunnelled untouched" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Admit DockerBackend admitted |> expect
                        let target = upstream.Origin.Replace ("http://", "")
                        match! connectThrough proxy ((Some capability)) target with
                        | Error e -> failwithf "the tunnel did not open: %s" e
                        | Ok (status, raw) ->
                            Expect.stringContains status "200" "the tunnel opens"
                            let! said =
                                Async.FromContinuations (fun (cont, _, _) ->
                                    let text = Text.StringBuilder ()
                                    Readables.text raw (fun chunk -> text.Append chunk |> ignore)
                                    raw.onEnd (fun () -> cont (text.ToString ()))
                                    raw.writeText (
                                        sprintf "GET /x HTTP/1.1\r\nHost: %s\r\nAuthorization: token ysn_passing\r\nConnection: close\r\n\r\n" target
                                    ))
                            Expect.stringContains said "octo" "the other host answered, through the tunnel"
                            Expect.equal (List.ofSeq upstream.Authorizations) [ Some "token ysn_passing" ] "and nothing was swapped on the way"
                    })
        }

        // The audit's route A: a container holding the capability asked the door for the
        // Manager's loopback port, and the door dialled it. The session's own policy refuses.
        testCaseAsync "a CONNECT to this host's loopback is refused, and nothing is dialled" <| async {
            let! upstream = startUpstream ()
            do!
                withProxyTo Egress.internet upstream (fun proxy ->
                    async {
                        let capability = proxy.Admit DockerBackend admitted |> expect
                        match! connectThrough proxy (Some capability) (upstream.Origin.Replace ("http://", "")) with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "403" "refused"
                    })
        }

        // Resolved once and dialled by the address that was judged: a name nothing else can
        // resolve reaches the upstream only if the tunnel dialled the policy's answer.
        testCaseAsync "a tunnel dials the address the policy judged, not the name again" <| async {
            let! upstream = startUpstream ()
            let port = upstream.Origin.Substring (upstream.Origin.LastIndexOf ':' + 1)
            let judged : Egress =
                { Resolve = fun _ -> async { return Ok [ "127.0.0.1" ] }
                  Refuse = fun _ _ -> None }
            do!
                withProxyTo judged upstream (fun proxy ->
                    async {
                        let capability = proxy.Admit DockerBackend admitted |> expect
                        match! connectThrough proxy (Some capability) (sprintf "nowhere.invalid:%s" port) with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "200" "the judged address answered"
                    })
        }

        // The door tunnels any host, so admitting a sandbox srt confines would hand it a way
        // round its own egress policy.
        testCaseAsync "a sandbox srt confines is never admitted through the TCP door" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        match proxy.Admit SrtBackend admitted with
                        | Ok _ -> failwith "an srt sandbox was admitted"
                        | Error reason -> Expect.stringContains reason "srt" "refused, saying why"
                    })
        }

        // A seatbelt sandbox's git reaches github.com through this door (`GitHubAccess.gitDoor`).
        testCaseAsync "a seatbelt sandbox is admitted through the TCP door" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        Expect.isOk (proxy.Admit SeatbeltBackend admitted) "admitted, to be carried to the handled hosts"
                    })
        }

        // Its egress is its own proxy's policy. A tunnel here would be a way round that policy,
        // and this proxy's egress refuses nothing in this suite.
        testCaseAsync "a seatbelt sandbox's CONNECT to a host no route handles is refused" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Admit SeatbeltBackend admitted |> expect
                        match! connectThrough proxy (Some capability) (upstream.Origin.Replace ("http://", "")) with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.equal status "HTTP/1.1 403 Forbidden" "refused, where a container's is tunnelled"
                    })
        }

        // A declared host swaps a stand-in for a credential. A seatbelt sandbox takes github by
        // git alone (`forwardApi`), so the door carries it to no declared host.
        testCaseAsync "a seatbelt sandbox's CONNECT to a declared host is refused" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let! answered = requestThrough proxy (proxy.Admit SeatbeltBackend admitted |> Result.toOption) "api.example.test" None
                        Expect.equal answered (Error "HTTP/1.1 403 Forbidden") "refused at the CONNECT"
                    })
        }

        testCaseAsync "a seatbelt sandbox's request on a handled host its provider takes is answered by it" <| async {
            let! upstream = startUpstream ()
            do!
                withProxyHandling [ handledBy true ] anywhere upstream (fun proxy ->
                    async {
                        let! answered = requestThrough proxy (proxy.Admit SeatbeltBackend admitted |> Result.toOption) "git.example.test" None
                        Expect.stringContains (reply answered).Text (SandboxRef.render admitted) "the handler answered"
                    })
        }

        // What the provider leaves would go up as it came for a container: the web, archives,
        // LFS. The door carries a seatbelt sandbox to what the provider takes, and to nothing
        // else.
        testCaseAsync "a seatbelt sandbox's request on a handled host its provider leaves is refused in words, and nothing goes up" <| async {
            let! upstream = startUpstream ()
            do!
                withProxyHandling [ handledBy false ] anywhere upstream (fun proxy ->
                    async {
                        let! answered = requestThrough proxy (proxy.Admit SeatbeltBackend admitted |> Result.toOption) "git.example.test" None
                        Expect.equal ((reply answered).Status, upstream.Authorizations.Count) (403, 0) "refused, and the host was never asked"
                        Expect.stringContains (reply answered).Text "to nothing else there" "saying why"
                    })
        }

        // The profile admits a loopback port and not a name, so the URL names loopback.
        testCaseAsync "a seatbelt sandbox is given the proxy at loopback, and the rule that dials that port" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let port = proxy.PortAt "127.0.0.1" |> Option.get
                        let values, provision =
                            provide proxy SeatbeltBackend (Some { Host = "box.local"; Port = 1 }) admitted [ ProxyValue.Https ] |> expect
                        let capability = proxy.Admit SeatbeltBackend admitted |> expect
                        Expect.equal
                            (written None ProxyValue.Https values, provision.SeatbeltRules)
                            (Some (sprintf "http://yession:%s@127.0.0.1:%d" capability port), [ SeatbeltAllow.dialLoopback port ])
                            "its own URL at loopback, and the one rule its profile needs for it"
                    })
        }

        // Its profile confines reads, and the trust bundle is a file of the session's.
        testCaseAsync "a seatbelt sandbox is given the reads of the trust it is told" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let values, provision = provide proxy SeatbeltBackend None admitted [ ProxyValue.CaFile; ProxyValue.CaDir ] |> expect
                        Expect.equal
                            (List.sort provision.Reads)
                            (List.sort [ proxy.TrustFile; proxy.AuthorityDir ])
                            (sprintf "a read for each path it is told: %A" values)
                    })
        }

        testCaseAsync "a dismissed sandbox's capability no longer opens the door" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Admit DockerBackend admitted |> expect
                        proxy.Dismiss admitted
                        match! connectThrough proxy ((Some capability)) "api.example.test:443" with
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "407" "dismissed is refused"
                        | Error e -> failwithf "the door did not answer: %s" e
                    })
        }

        // What each reference comes to depends on where the sandbox stands: a container sees
        // the proxy's files where they are mounted, and reaches this host at the address its
        // backend writes in when it starts the container.
        testCaseAsync "a container is given the proxy's URL, and its trust where it is mounted" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let values, provision =
                            provide proxy DockerBackend (Sandboxes.hostDoorFrom "box" Node.Base.Platform.Linux proxy.PortAt DockerBackend) admitted [ ProxyValue.Https; ProxyValue.CaFile ]
                            |> expect
                        let capability = proxy.Admit DockerBackend admitted |> expect
                        Expect.equal
                            (written (Some "172.20.0.1") ProxyValue.Https values)
                            (Some (sprintf "http://yession:%s@172.20.0.1:%d" capability (proxy.PortAt "127.0.0.1" |> Option.get)))
                            "its own URL, with the capability that admits it, at the address its backend writes in"
                        Expect.equal (written None ProxyValue.CaFile values) (Some "/run/yession/proxy/bundle.pem") "the bundle, where it is mounted"
                        Expect.equal
                            provision.Binds
                            [ { From = proxy.TrustFile; At = "/run/yession/proxy/bundle.pem"; Mode = ResourceMountMode.Read } ]
                            "mounted read-only"
                    })
        }

        testCaseAsync "an unconfined sandbox is given the proxy's own paths" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let values, provision = provide proxy HostBackend (Some { Host = "127.0.0.1"; Port = 1 }) admitted [ ProxyValue.CaDir ] |> expect
                        Expect.equal (written None ProxyValue.CaDir values) (Some proxy.AuthorityDir) "the directory itself"
                        Expect.isEmpty provision.Binds "nothing to mount"
                        Expect.isTrue
                            (Fs.exists (proxy.AuthorityDir + "/" + subjectHashName "yession credential proxy"))
                            "and the authority is in it, under the name OpenSSL looks for"
                    })
        }

        // srt is not given the api route, so nothing should ask the proxy on its behalf; one
        // that did is told so, rather than handed paths to a proxy it has no way to.
        testCaseAsync "srt is refused the proxy, any of it, pointed at a container" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        for asked in [ ProxyValue.Https; ProxyValue.CaFile; ProxyValue.CaDir ] do
                            match provide proxy SrtBackend (Some { Host = "127.0.0.2"; Port = 1 }) admitted [ asked ] with
                            | Ok _ -> failwithf "an srt sandbox was given %A" asked
                            | Error reason -> Expect.stringContains reason "container" (sprintf "%A refused, saying where it is had" asked)
                    })
        }

        testCaseAsync "a stand-in is never swapped on another route's host" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let standIn = proxy.Lend route terminal (lenderOf { Token = Some "ghu_real"; Refusals = 0 })
                        let! _ = request proxy "api.other.test" (Some ("token " + standIn))
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some ("token " + standIn) ] "the stand-in, not the credential"
                    })
        }

        testCaseAsync "a handled host's request its provider takes is answered by it, for the admitted sandbox" <| async {
            let! upstream = startUpstream ()
            do!
                withProxyHandling [ handledBy true ] anywhere upstream (fun proxy ->
                    async {
                        let! answered = request proxy "git.example.test" None
                        Expect.stringContains (reply answered).Text (SandboxRef.render admitted) "the handler answered, naming the sandbox the capability admitted"
                    })
        }

        testCaseAsync "a handled host's request its provider takes is not carried up" <| async {
            let! upstream = startUpstream ()
            do!
                withProxyHandling [ handledBy true ] anywhere upstream (fun proxy ->
                    async {
                        let! _ = request proxy "git.example.test" None
                        Expect.isEmpty upstream.Authorizations "the host was never asked"
                    })
        }

        // The handler's scope is the whole of what a credential reaches on its host: what it
        // leaves goes up as it came, and a stand-in in it is the worthless value it looks like.
        testCaseAsync "a handled host's request its provider leaves goes up with no stand-in swapped" <| async {
            let! upstream = startUpstream ()
            do!
                withProxyHandling [ handledBy false ] anywhere upstream (fun proxy ->
                    async {
                        let standIn = proxy.Lend route terminal (lenderOf { Token = Some "ghu_real"; Refusals = 0 })
                        let! _ = request proxy "git.example.test" (Some ("token " + standIn))
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some ("token " + standIn) ] "the stand-in, not the credential"
                    })
        }

        testCaseAsync "a returned stand-in is refused in words, and nothing goes up" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let standIn = proxy.Lend route terminal (lenderOf { Token = Some "ghu_real"; Refusals = 0 })
                        proxy.Retire terminal
                        let! answered = request proxy "api.example.test" (Some ("token " + standIn))
                        Expect.equal (reply answered).Status 401 "refused"
                        Expect.stringContains (reply answered).Text "has been returned" "saying why"
                        Expect.isEmpty upstream.Authorizations "the provider was never asked"
                    })
        }

        testCaseAsync "a lender with no credential is refused in words" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let standIn = proxy.Lend route terminal (lenderOf { Token = None; Refusals = 0 })
                        let! answered = request proxy "api.example.test" (Some ("token " + standIn))
                        Expect.stringContains (reply answered).Text "has not connected example" "saying what to do"
                        Expect.isEmpty upstream.Authorizations "the provider was never asked"
                    })
        }

        // Nothing lent, nothing decided: the proxy is transparent to a credential it did not mint.
        testCaseAsync "a credential the client brought itself goes up untouched" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let! _ = request proxy "api.example.test" (Some "token mine")
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some "token mine" ] "as it came"
                    })
        }

        testCaseAsync "a provider refusing the lent credential is told to the lender" <| async {
            let! upstream = startUpstream ()
            upstream.Answer.Value <- 401
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let lend = { Token = Some "ghu_stale"; Refusals = 0 }
                        let standIn = proxy.Lend route terminal (lenderOf lend)
                        let! answered = request proxy "api.example.test" (Some ("token " + standIn))
                        Expect.equal (reply answered).Status 401 "the provider's refusal, relayed"
                        Expect.equal lend.Refusals 1 "and reported"
                    })
        }

        // Whichever variable a tool reads its token from, it holds the same loan — and that
        // loan is what spends.
        testCaseAsync "every variable a block is lent holds one stand-in, and it spends as the lender" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let lent = CredentialProxy.lend proxy route lentInto terminal (lenderOf { Token = Some "ghu_real"; Refusals = 0 })
                        match lent.Vars |> List.choose snd |> List.distinct with
                        | [ standIn ] ->
                            let! _ = request proxy "api.example.test" (Some ("token " + standIn))
                            Expect.equal (List.ofSeq upstream.Authorizations) [ Some "token ghu_real" ] "the lender's credential"
                        | other -> failwithf "expected one stand-in in %A, got %A" lentInto other
                    })
        }
    ]

let tests =
    testList "The credential proxy" [
        carryTests
        egressTests
        Tag.needs "The credential proxy, driven by a client" [ Tag.Ports ] (fun () -> portsTests)
    ]
