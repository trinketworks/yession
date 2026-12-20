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
            match forwardApi true SrtBackend with
            | WorkSandboxes.CredentialForwarding.Unforwardable reason ->
                Expect.stringContains reason "container" "says where the API is had instead"
            | WorkSandboxes.CredentialForwarding.Forwarded _ -> failwith "srt was given the api route"

        testCase "a container is given the api route, with nothing set up on its behalf" <| fun () ->
            match forwardApi false DockerBackend with
            | WorkSandboxes.CredentialForwarding.Forwarded provision ->
                Expect.equal provision WorkSandboxes.Provision.empty "what it reaches the proxy by is what it declared"
            | WorkSandboxes.CredentialForwarding.Unforwardable reason -> failwithf "a container was refused: %s" reason

        testCase "a seatbelt sandbox is given the api route when the credential proxy is its egress" <| fun () ->
            match forwardApi true SeatbeltBackend with
            | WorkSandboxes.CredentialForwarding.Forwarded provision ->
                Expect.equal provision WorkSandboxes.Provision.empty "its egress is the door already"
            | WorkSandboxes.CredentialForwarding.Unforwardable reason -> failwithf "seatbelt was refused: %s" reason

        testCase "a seatbelt sandbox behind srt's proxy is refused the api route, naming the setting" <| fun () ->
            match forwardApi false SeatbeltBackend with
            | WorkSandboxes.CredentialForwarding.Unforwardable reason ->
                Expect.stringContains reason "YESSION_SESSION_SEATBELT_EGRESS=yession" "says what gives it the route"
            | WorkSandboxes.CredentialForwarding.Forwarded _ -> failwith "seatbelt behind srt was given the api route"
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


// --- cheap: the policy of a confined sandbox ------------------------------------------------

let private policyOf (entries: string list) : EgressPolicy = EgressPolicy.ofEntries entries |> expect

/// What the policy says of one address that `host` resolved to, with `own` as this host's.
let private deniedTo (entries: string list) (host: string) (port: int) (own: string list) (address: string) =
    EgressPolicy.denial (policyOf entries) host port own address

let private policyTests =
    testList "the policy of a confined sandbox" [
        testCase "an entry is a name, a name under '*.', or an address, with an optional port" <| fun () ->
            Expect.equal (EgressPolicy.entry "Docs.RS") (Ok (EgressEntry.Named ("docs.rs", None))) "a name, lower-cased"
            Expect.equal (EgressPolicy.entry "*.python.org:443") (Ok (EgressEntry.Below ("python.org", Some 443))) "a name under '*.', at a port"
            Expect.equal (EgressPolicy.entry "localhost:3000") (Ok (EgressEntry.Named ("localhost", Some 3000))) "localhost is a name"
            Expect.isOk (EgressPolicy.entry "10.1.2.3:9418") "an IPv4 address"
            Expect.isOk (EgressPolicy.entry "[::1]:8080") "an IPv6 address in brackets"
        testCase "an entry that srt would refuse is refused" <| fun () ->
            for raw in [ "*"; "*.com"; "https://docs.rs"; "docs.rs/path"; "nodot"; "docs.rs:0"; "docs.rs:65536"; "docs.rs:080"; "::1"; "*.*.example.com"; "a*.example.com" ] do
                Expect.isError (EgressPolicy.entry raw) (sprintf "'%s' is refused" raw)
        testCase "a name is allowed by its own entry, in any case, and at the port of the entry" <| fun () ->
            let policy = policyOf [ "docs.rs"; "crates.io:443" ]
            Expect.isTrue (EgressPolicy.admits policy "DOCS.rs" 8443) "a name with no port, at any port"
            Expect.isTrue (EgressPolicy.admits policy "crates.io" 443) "a name at its port"
            Expect.isFalse (EgressPolicy.admits policy "crates.io" 80) "and not at another port"
            Expect.isFalse (EgressPolicy.admits policy "static.crates.io" 443) "a name allows no name below it"
        testCase "an entry under '*.' allows each name below its name, and not its name" <| fun () ->
            let policy = policyOf [ "*.python.org" ]
            Expect.isTrue (EgressPolicy.admits policy "pypi.python.org" 443) "one label below"
            Expect.isTrue (EgressPolicy.admits policy "a.b.python.org" 443) "two labels below"
            Expect.isFalse (EgressPolicy.admits policy "python.org" 443) "the name itself"
            Expect.isFalse (EgressPolicy.admits policy "notpython.org" 443) "a name that only ends with the same letters"
        testCase "an address is allowed by an entry for that address and by nothing else" <| fun () ->
            let policy = policyOf [ "*.example.com"; "127.0.0.1:9000"; "[::1]" ]
            Expect.isTrue (EgressPolicy.admits policy "127.0.0.1" 9000) "the address at its port"
            Expect.isFalse (EgressPolicy.admits policy "127.0.0.1" 9001) "not at another port"
            Expect.isTrue (EgressPolicy.admits policy "[::1]" 22) "an IPv6 address, in brackets as a CONNECT names it"
            Expect.isFalse (EgressPolicy.admits policy "10.0.0.1" 443) "no name entry allows an address"
        testCase "an empty policy allows nothing" <| fun () ->
            Expect.isFalse (EgressPolicy.admits (policyOf []) "docs.rs" 443) "nothing"
        testCase "an allowed name may not resolve to loopback, link-local or a metadata address" <| fun () ->
            let entries = [ "docs.rs" ]
            Expect.equal (deniedTo entries "docs.rs" 443 [] "127.0.0.1") (Some "a loopback address") "loopback"
            Expect.equal (deniedTo entries "docs.rs" 443 [] "::ffff:127.0.0.1") (Some "a loopback address") "loopback, in an IPv6 address"
            Expect.equal (deniedTo entries "docs.rs" 443 [] "169.254.169.254") (Some "a link-local address") "the metadata address of most clouds"
            Expect.equal (deniedTo entries "docs.rs" 443 [] "168.63.129.16") (Some "a cloud metadata address") "Azure's"
            Expect.equal (deniedTo entries "docs.rs" 443 [] "0.0.0.0") (Some "an unspecified address") "unspecified"
            Expect.equal (deniedTo entries "docs.rs" 443 [] "ff02::1") (Some "a multicast address") "multicast"
        // srt lets a name of an intranet resolve to a private range. A policy that this proxy
        // holds keeps that meaning.
        testCase "an allowed name may resolve to a private range" <| fun () ->
            Expect.isNone (deniedTo [ "cache.lan.example" ] "cache.lan.example" 443 [] "192.168.1.20") "RFC 1918"
            Expect.isNone (deniedTo [ "home.tailnet.example" ] "home.tailnet.example" 443 [] "100.101.102.103") "CGNAT"
        testCase "an allowed name may not resolve to an address of this host" <| fun () ->
            Expect.equal (deniedTo [ "box.example" ] "box.example" 443 [ "203.0.113.7" ] "203.0.113.7") (Some "one of this host's addresses") "this host"
        testCase "an address that an entry lists at the port is let, as the name's answer too" <| fun () ->
            let entries = [ "box.example"; "203.0.113.7:9418" ]
            Expect.isNone (deniedTo entries "box.example" 9418 [ "203.0.113.7" ] "203.0.113.7") "the listed address at its port"
            Expect.isSome (deniedTo entries "box.example" 22 [ "203.0.113.7" ] "203.0.113.7") "and not at another port"
        testCase "localhost resolves to loopback and to nothing else" <| fun () ->
            Expect.isNone (deniedTo [ "localhost" ] "localhost" 3000 [] "127.0.0.1") "loopback"
            Expect.equal (deniedTo [ "localhost" ] "localhost" 3000 [] "93.184.215.14") (Some "a non-loopback address") "an address on the internet"
        testCase "a name is dialled at an address it may resolve to, and the others are said once each" <| fun () ->
            let kept, whys = EgressPolicy.judge (policyOf [ "docs.rs" ]) "docs.rs" 443 [] [ "127.0.0.2"; "93.184.215.14"; "127.0.0.1"; "fe80::1" ]
            Expect.equal kept [ "93.184.215.14" ] "the one address it may resolve to"
            Expect.equal whys [ "a loopback address"; "a link-local address" ] "each reason once, in a fixed order"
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
                  Refuse = fun _ _ -> None
                  Own = fun () -> [] }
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

        // A confined sandbox reaches what its policy allows through the door, and nothing else.
        // The suite's upstream is on loopback, so its entry is the address at its port: srt's
        // way to allow an address that a name could not resolve to.
        testCaseAsync "a confined sandbox is tunnelled to a host its policy allows" <| async {
            let! upstream = startUpstream ()
            let port = upstream.Origin.Substring (upstream.Origin.LastIndexOf ':' + 1)
            do!
                withProxyTo Egress.internet upstream (fun proxy ->
                    async {
                        let capability = proxy.Confine admitted (policyOf [ sprintf "127.0.0.1:%s" port ])
                        match! connectThrough proxy (Some capability) (sprintf "127.0.0.1:%s" port) with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "200" "tunnelled"
                    })
        }

        testCaseAsync "a confined sandbox is refused a host its policy does not allow, in words" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Confine admitted (policyOf [ "docs.rs" ])
                        match! connectThrough proxy (Some capability) "example.com:443" with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "403" "refused"
                    })
        }

        // The name answers an address of this host and the suite's loopback upstream. The
        // policy lists the loopback address at its port, so the door drops the first answer
        // and dials the second.
        testCaseAsync "a confined sandbox's allowed name is dialled at the address that was judged" <| async {
            let! upstream = startUpstream ()
            let port = upstream.Origin.Substring (upstream.Origin.LastIndexOf ':' + 1)
            let judged : Egress =
                { Resolve = fun _ -> async { return Ok [ "203.0.113.9"; "127.0.0.1" ] }
                  Refuse = fun _ _ -> Some "a confined sandbox is judged by its policy alone"
                  Own = fun () -> [ "203.0.113.9" ] }
            do!
                withProxyTo judged upstream (fun proxy ->
                    async {
                        let capability = proxy.Confine admitted (policyOf [ "box.example"; sprintf "127.0.0.1:%s" port ])
                        match! connectThrough proxy (Some capability) (sprintf "box.example:%s" port) with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "200" "this host's address was dropped, and the listed one dialled"
                    })
        }

        testCaseAsync "a confined sandbox's name that resolves only to this host is refused, saying why" <| async {
            let! upstream = startUpstream ()
            let judged : Egress =
                { Resolve = fun _ -> async { return Ok [ "203.0.113.9" ] }
                  Refuse = fun _ _ -> None
                  Own = fun () -> [ "203.0.113.9" ] }
            do!
                withProxyTo judged upstream (fun proxy ->
                    async {
                        let capability = proxy.Confine admitted (policyOf [ "box.example" ])
                        match! connectThrough proxy (Some capability) "box.example:443" with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "403" "refused"
                    })
        }

        // A client sends plain HTTP to its proxy in absolute form. The door carries it for a
        // confined sandbox, by its policy, and for no other sandbox.
        testCaseAsync "a confined sandbox's plain HTTP is carried to a host its policy allows" <| async {
            let! upstream = startUpstream ()
            let target = upstream.Origin.Substring "http://".Length
            do!
                withProxyTo Egress.internet upstream (fun proxy ->
                    async {
                        let capability = proxy.Confine admitted (policyOf [ target ])
                        let raw, credentials = dial proxy (Some capability)
                        let! answer =
                            Async.FromContinuations (fun (cont, _, _) ->
                                let said = Text.StringBuilder ()
                                raw.onError (fun error -> cont (Error (StreamError.describe error)))
                                Readables.text raw (fun text -> said.Append text |> ignore)
                                raw.onEnd (fun () -> cont (Ok (said.ToString ())))
                                raw.writeText (
                                    sprintf "GET %s/user HTTP/1.1\r\nHost: %s\r\n%sAuthorization: token own\r\nConnection: close\r\n\r\n" upstream.Origin target credentials
                                ))
                        match answer with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok text ->
                            Expect.isTrue (text.StartsWith "HTTP/1.1 200") (sprintf "carried and answered: %s" text)
                            Expect.equal (List.ofSeq upstream.Authorizations) [ Some "token own" ] "the client's own authorization, as it came"
                    })
        }

        testCaseAsync "a container's plain HTTP is still refused" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Admit DockerBackend admitted |> expect
                        let raw, credentials = dial proxy (Some capability)
                        let! answer =
                            Async.FromContinuations (fun (cont, _, _) ->
                                let said = Text.StringBuilder ()
                                raw.onError (fun error -> cont (Error (StreamError.describe error)))
                                Readables.text raw (fun text -> said.Append text |> ignore)
                                raw.onEnd (fun () -> cont (Ok (said.ToString ())))
                                raw.writeText (sprintf "GET %s/user HTTP/1.1\r\nHost: x\r\n%sConnection: close\r\n\r\n" upstream.Origin credentials))
                        match answer with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok text -> Expect.isTrue (text.StartsWith "HTTP/1.1 405") (sprintf "refused as before: %s" text)
                        Expect.isEmpty upstream.Authorizations "nothing went up"
                    })
        }

        // A seatbelt sandbox that asked for `${proxy.ca-file}` trusts the authority, so the door
        // can terminate a route's host for it (`Proxy.Intercept`), as for a container.
        testCaseAsync "a confined sandbox that trusts the authority has its stand-in swapped on a route's host" <| async {
            let! upstream = startUpstream ()
            let lend = { Token = Some "ghu_real"; Refusals = 0 }
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Confine admitted (policyOf [])
                        proxy.Intercept admitted
                        let standIn = proxy.Lend route terminal (lenderOf lend)
                        let! answered = requestThrough proxy (Some capability) "api.example.test" (Some ("token " + standIn))
                        Expect.equal (reply answered).Status 200 "answered by the provider"
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some "token ghu_real" ] "the lender's credential, not the stand-in"
                    })
        }

        // A client that does not trust the authority would fail its handshake if the door
        // terminated the host. So the door treats the host as each other host, by the policy.
        testCaseAsync "a confined sandbox that does not trust the authority goes to a route's host by its policy" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let capability = proxy.Confine admitted (policyOf [ "docs.rs" ])
                        match! connectThrough proxy (Some capability) "api.example.test:443" with
                        | Error e -> failwithf "the door did not answer: %s" e
                        | Ok (status, raw) ->
                            raw.destroy ()
                            Expect.stringContains status "403" "the policy names no such host"
                        Expect.isEmpty upstream.Authorizations "nothing went up"
                    })
        }

        // `Confine` makes the door the sandbox's way out. A sandbox that the door admitted
        // first keeps its capability, so the proxy URL that the session gave it still works.
        testCaseAsync "a sandbox the door admitted keeps its capability when it is confined" <| async {
            let! upstream = startUpstream ()
            do!
                withProxy upstream (fun proxy ->
                    async {
                        let first = proxy.Admit SeatbeltBackend admitted |> expect
                        let confined = proxy.Confine admitted (policyOf [ "docs.rs" ])
                        Expect.equal confined first "the same capability"
                        Expect.equal (proxy.Admit SeatbeltBackend admitted) (Ok first) "and asked again, the same"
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
        policyTests
        Tag.needs "The credential proxy, driven by a client" [ Tag.Ports ] (fun () -> portsTests)
    ]
