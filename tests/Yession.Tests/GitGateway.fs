module Yession.Tests.GitGateway

// The git gateway: a sandbox's git reaches github.com through this session, which lends the
// credential per request, so the sandbox never holds one. The pure half (what the gateway
// admits, and what a sandbox is told) runs in the cheap tier. The [Ports] suite drives a
// REAL git at a real gateway in front of a stand-in github.com — a recording upstream for the
// credential, and `git http-backend` over a bare repo for the push — because the thing under
// test is a wire git speaks, and the only reader of that wire worth believing is git.

open System
open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Fable.Pyxpecto
open Node.Api
open Node.Buffer
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Terminals
open Yession.Host
open Yession.Host.Interop
open Yession.Tests.Support

let private sandbox (raw: string) = SandboxRef.parse raw |> expect
let private ada = Principal.User (UserId.create "ada" |> expect)
/// Two terminals in one sandbox — the shape a loan has to tell apart.
let private terminal = TerminalId.create "term-a" |> expect
let private terminalB = TerminalId.create "term-b" |> expect

// --- cheap: what is admitted, and what a sandbox is told ------------------------------------

let private routeTests =
    testList "what the gateway admits" [

        testCase "the advertisement and the two service posts, and nothing else" <| fun () ->
            let cap = "3f0a"
            let adv = GitGateway.route "GET" (sprintf "/git/%s/github.com/octo/hello.git/info/refs" cap) (Some "git-upload-pack")
            Expect.equal
                (adv |> Option.map (fun (_, r) -> r.Path, r.Service))
                (Some ("octo/hello.git/info/refs", "git-upload-pack"))
                "the fetch advertisement"
            let push = GitGateway.route "POST" (sprintf "/git/%s/github.com/octo/hello.git/git-receive-pack" cap) None
            Expect.equal
                (push |> Option.map (fun (_, r) -> r.Path, r.Service))
                (Some ("octo/hello.git/git-receive-pack", "git-receive-pack"))
                "the push"
            // A cap admits git to a repository, not a person to github.com.
            for method, path, service in
                [ "GET", sprintf "/git/%s/github.com/octo/hello.git/info/refs" cap, None
                  "GET", sprintf "/git/%s/github.com/octo/hello.git/info/refs" cap, Some "git-anything"
                  "GET", sprintf "/git/%s/github.com/octo/hello.git/HEAD" cap, None
                  "GET", sprintf "/git/%s/github.com/octo" cap, None
                  "GET", sprintf "/git/%s/api.github.com/octo/hello.git/info/refs" cap, Some "git-upload-pack"
                  "POST", sprintf "/git/%s/github.com/octo/hello.git/info/refs" cap, Some "git-upload-pack"
                  "GET", sprintf "/git/%s/github.com/../hello.git/info/refs" cap, Some "git-upload-pack"
                  "GET", "/git//github.com/octo/hello.git/info/refs", Some "git-upload-pack"
                  "GET", "/", None ] do
                Expect.isNone (GitGateway.route method path service) (sprintf "%s %s is not admitted" method path)

        testCase "a sandbox is told one insteadOf, and it names the real host" <| fun () ->
            match GitGateway.gitConfig { Host = "host.docker.internal"; Port = 4321 } "3f0a" with
            | [ key, value ] ->
                Expect.equal key "url.http://host.docker.internal:4321/git/3f0a/github.com/.insteadOf" "the rewrite"
                Expect.equal value "https://github.com/" "of the address a remote is written as"
            | other -> failwithf "expected one entry, got %A" other

        testCase "a block is told one extraheader, scoped to the gateway, carrying its loan" <| fun () ->
            let key, value = GitGateway.loanConfig (GitGateway.Door.Listener { Host = "host.docker.internal"; Port = 4321 }) "s3cret"
            Expect.equal key "http.http://host.docker.internal:4321/.extraheader" "on requests to this gateway and to no other host"
            Expect.equal value "X-Yession-Loan: s3cret" "the loan, as the header git will send"

        // Through the proxy git keeps github.com's own address. A rewrite to another host is
        // what apm refuses, so the door is said in config git applies to that address only.
        testCase "a sandbox behind the proxy is told no insteadOf" <| fun () ->
            let config = GitGateway.proxiedGitConfig "http://yession:c4p@host.docker.internal:4322" "/run/yession/proxy/bundle.pem"
            Expect.isFalse (config |> List.exists (fun (key, _) -> key.EndsWith ".insteadOf")) (sprintf "no rewrite in %A" config)

        testCase "a sandbox behind the proxy reaches github.com through it, trusting its bundle" <| fun () ->
            Expect.equal
                (GitGateway.proxiedGitConfig "http://yession:c4p@host.docker.internal:4322" "/run/yession/proxy/bundle.pem")
                [ "http.https://github.com/.proxy", "http://yession:c4p@host.docker.internal:4322"
                  "http.https://github.com/.sslCAInfo", "/run/yession/proxy/bundle.pem" ]
                "both scoped to github.com, so git's other hosts are as they were"

        // Which door is the proxy's admission, nothing else: a backend the proxy admits gets
        // no `insteadOf`, and one it never admits (srt, whose one way out is srt's proxy)
        // keeps one.
        testCase "a container's git reaches the gateway through the credential proxy" <| fun () ->
            Expect.equal
                (GitHubAccess.gitDoor DockerBackend (Some { Host = "host.docker.internal"; Port = 4321 }))
                (Some GitGateway.Door.Proxy)
                "through the proxy, whatever listener it could reach"

        // A client that refuses a rewrite of github.com (apm) runs in the default sandbox,
        // which is a seatbelt sandbox on a Mac.
        testCase "a seatbelt sandbox's git reaches the gateway through the credential proxy" <| fun () ->
            Expect.equal
                (GitHubAccess.gitDoor SeatbeltBackend (Some { Host = "box.local"; Port = 4321 }))
                (Some GitGateway.Door.Proxy)
                "through the proxy, whatever listener it could reach"

        testCase "an srt sandbox's git reaches the gateway's own listener" <| fun () ->
            let listener : Sandboxes.HostDoor = { Host = "127.0.0.2"; Port = 4321 }
            Expect.equal (GitHubAccess.gitDoor SrtBackend (Some listener)) (Some (GitGateway.Door.Listener listener)) "by the insteadOf"

        testCase "a block behind the proxy is told its loan for github.com alone" <| fun () ->
            let key, _ = GitGateway.loanConfig GitGateway.Door.Proxy "s3cret"
            Expect.equal key "http.https://github.com/.extraheader" "the proxy hands it to the gateway, and withholds it from everything else"

        testCase "a request the proxy decrypted on github.com is the same request at the repository's path" <| fun () ->
            Expect.equal
                (GitGateway.proxiedRoute "POST" "/octo/hello.git/git-receive-pack" None |> Option.map (fun r -> r.Path, r.Service))
                (Some ("octo/hello.git/git-receive-pack", "git-receive-pack"))
                "the push"

        testCase "nothing but git's three requests is a git request on github.com" <| fun () ->
            for method, path, service in
                [ "GET", "/octo/hello.git/info/refs", None
                  "GET", "/octo/hello.git/info/lfs/objects/batch", None
                  "POST", "/octo/hello.git/info/lfs/objects/batch", None
                  "GET", "/octo/hello/archive/refs/heads/main.tar.gz", None
                  "GET", "/octo/hello", None
                  "GET", "/", None ] do
                Expect.isNone (GitGateway.proxiedRoute method path service) (sprintf "%s %s goes up with no credential" method path)

        testCase "a request names its repository as a sentence would" <| fun () ->
            let named =
                GitGateway.route "GET" "/git/cap/github.com/octo/hello.git/info/refs" (Some "git-upload-pack")
                |> Option.map (fun (_, r) -> r.Repo)
            Expect.equal named (Some (RepoRef.create "octo/hello" |> expect)) "owner/repo, the .git a URL carries taken off"

        // Where a sandbox reaches this process is the backend's fact, and srt's splits by
        // platform for a reason a test on either box can check: Linux loopback is 127/8 and
        // macOS configures `.1` alone, while srt's `NO_PROXY` covers `127.0.0.1` on both.
        testCase "each backend names the host by what its sandbox can reach" <| fun () ->
            Expect.equal (Sandboxes.hostAddressFrom "box.local" Node.Base.Platform.Darwin DockerBackend) (Some "host.docker.internal") "docker, by the daemon's alias"
            Expect.equal (Sandboxes.hostAddressFrom "box.local" Node.Base.Platform.Linux HostBackend) (Some "127.0.0.1") "host, loopback"
            Expect.equal (Sandboxes.hostAddressFrom "box.local" Node.Base.Platform.Darwin SrtBackend) (Some "box.local") "srt on macOS: the box's name"
            Expect.equal (Sandboxes.hostAddressFrom "runner" Node.Base.Platform.Linux SrtBackend) (Some "127.0.0.2") "srt on Linux: a loopback address NO_PROXY does not name"

        // Where the listeners bind at start: what each backend dials, and never every
        // interface, which would also answer the host's other networks and, on a native
        // daemon, every container of every session.
        testCase "on Linux the listeners bind loopback and srt's loopback address" <| fun () ->
            Expect.equal
                (Sandboxes.hostDoorsFrom Node.Base.Platform.Linux [ "127.0.0.1"; "10.0.0.5"; "172.17.0.1" ])
                [ [ "127.0.0.1" ]; [ "127.0.0.2" ] ]
                "the LAN and the docker bridges are not doors, and each door has its own port"

        testCase "on macOS the listeners bind loopback and the addresses srt's name resolves among" <| fun () ->
            Expect.equal
                (Sandboxes.hostDoorsFrom Node.Base.Platform.Darwin [ "127.0.0.1"; "::1"; "fe80::1"; "192.168.1.9"; "fd7a:115c::7" ])
                [ [ "127.0.0.1"; "192.168.1.9"; "fd7a:115c::7" ] ]
                "one group, on the one port srt's name is told: loopback once, no link-local"

        // A container on a native daemon reaches this host at its network's gateway, which
        // is one of this host's addresses; on a daemon in a VM the gateway is the VM's, and
        // `host-gateway` is the host loopback the daemon forwards.
        testCase "a container names the host by its network's gateway when this host has it" <| fun () ->
            Expect.equal
                (Sandboxes.DockerSandbox.hostAlias "172.20.0.1" true)
                ("host.docker.internal:172.20.0.1", "172.20.0.1", Some "172.20.0.1")
                "the gateway, an address for the environment, and a door to open there"

        testCase "a container names the host by host-gateway when the daemon is in a VM" <| fun () ->
            Expect.equal
                (Sandboxes.DockerSandbox.hostAlias "192.168.106.1" false)
                ("host.docker.internal:host-gateway", "host.docker.internal", None)
                "the daemon's own answer, and nothing to open"

        // srt's proxy re-judges an allowed NAME by what it resolves to, and refuses this
        // host's own addresses unless that address is on the allowlist at the port. The
        // macOS name is the box's own, so it travels with the box's addresses — at the
        // gateway's port and no other, which is the whole of what the carve-out grants.
        testCase "srt on macOS reaches the host by its name and its own addresses, at the one port" <| fun () ->
            Expect.equal
                (Sandboxes.hostRouteFrom [ "100.64.0.7"; "fd7a:115c::7" ] Node.Base.Platform.Darwin SrtBackend { Host = "box.local"; Port = 56077 })
                [ "box.local:56077"; "100.64.0.7:56077"; "[fd7a:115c::7]:56077" ]
                "the name and each address, all at the listener's port, IPv6 bracketed"

        testCase "a route that is already an address is given as it is" <| fun () ->
            Expect.equal
                (Sandboxes.hostRouteFrom [ "10.0.0.2" ] Node.Base.Platform.Linux SrtBackend { Host = "127.0.0.2"; Port = 56077 })
                [ "127.0.0.2" ]
                "srt on Linux: a literal the proxy never re-judges"

        // The pkt-line header counts BYTES. A message with an em dash in it, counted in
        // characters, arrived at git one byte short and printed with its last letter gone.
        testCase "a pkt-line's length counts bytes, not characters" <| fun () ->
            Expect.equal (GitGateway.pktLine "a\n") "0006a\n" "ascii"
            Expect.equal (GitGateway.pktLine "—\n") "0008—\n" "an em dash is three bytes"

        // Git's config env is one counter shared by everything with something to tell git,
        // and the docker baseline already spends slot 0 on `safe.directory`. A forwarded
        // credential that SET the trio replaced that slot, and every mounted checkout went
        // back to "dubious ownership" the moment somebody forwarded github.
        testCase "git config is appended after whatever the env already tells git" <| fun () ->
            let baseline =
                Map.ofList
                    [ "GIT_CONFIG_COUNT", "1"
                      "GIT_CONFIG_KEY_0", "safe.directory"
                      "GIT_CONFIG_VALUE_0", "*" ]
            let env = Sandboxes.withGitConfig [ "url.x.insteadOf", "https://github.com/" ] baseline
            Expect.equal (Map.tryFind "GIT_CONFIG_COUNT" env) (Some "2") "one more"
            Expect.equal (Map.tryFind "GIT_CONFIG_KEY_0" env) (Some "safe.directory") "slot 0 kept"
            Expect.equal (Map.tryFind "GIT_CONFIG_KEY_1" env) (Some "url.x.insteadOf") "the new one after it"
            Expect.equal (Map.tryFind "GIT_CONFIG_VALUE_1" env) (Some "https://github.com/") "with its value"
            let fresh = Sandboxes.withGitConfig [ "a", "b" ] Map.empty
            Expect.equal (Map.tryFind "GIT_CONFIG_COUNT" fresh) (Some "1") "and from nothing, one"
            Expect.equal (Map.tryFind "GIT_CONFIG_KEY_0" fresh) (Some "a") "at slot 0"
            Expect.equal (Sandboxes.withGitConfig [] baseline) baseline "nothing to add changes nothing"
    ]

// --- cheap: what the gateway carries, each way ----------------------------------------------
//
// The proxy itself needs a socket at both ends, but the three decisions it makes do not: which
// headers go up, which come back down, and which statuses are relayed as they stand. Those are
// the parts a wire test can only observe indirectly, so they are pinned here, where a red says
// which one moved.

let private headers (pairs: (string * string) list) : (string * HeaderValue)[] =
    pairs |> List.map (fun (name, value) -> name, HeaderValue.Single value) |> List.toArray

let private names (pairs: (string * HeaderValue)[]) = pairs |> Array.map fst |> List.ofArray

let private valueOf (name: string) (pairs: (string * HeaderValue)[]) =
    pairs
    |> Array.tryPick (fun (key, value) ->
        match value with
        | HeaderValue.Single text when key = name -> Some text
        | _ -> None)

let private carryTests =
    testList "what the gateway carries" [

        // Hop-by-hop headers describe a connection this process is not forwarding, and `host`
        // and `expect` describe the request as it arrived HERE — Node's server has already
        // answered the `100 Continue`, so repeating the ask upstream would wait for a second.
        testCase "nothing that described the hop the request arrived on goes up" <| fun () ->
            let sent =
                headers
                    [ "host", "127.0.0.1:4321"
                      "user-agent", "git/2.45.0"
                      "content-type", "application/x-git-upload-pack-request"
                      "content-encoding", "gzip"
                      "expect", "100-continue"
                      "connection", "keep-alive"
                      "keep-alive", "timeout=5"
                      "proxy-authorization", "Basic bm90aGluZw=="
                      "proxy-connection", "keep-alive"
                      "te", "trailers"
                      "trailer", "x-checksum"
                      "transfer-encoding", "chunked"
                      "upgrade", "h2c"
                      // The loan named a lender HERE; github.com has no use for it.
                      GitGateway.loanHeader, "s3cret" ]
            Expect.equal
                (names (GitGateway.upstreamHeaders sent (Some "Basic lent")))
                [ "user-agent"; "content-type"; "content-encoding"; "authorization" ]
                "what git said about its BODY goes up; what it said about its connection, and its loan, does not"

        // The sandbox holds no credential, so anything it managed to put in `authorization`
        // is its own invention — and would be what github.com judged if it were carried.
        testCase "the credential that goes up is the lender's, whatever arrived" <| fun () ->
            let carried = GitGateway.upstreamHeaders (headers [ "authorization", "Basic c2FuZGJveA==" ]) (Some "Basic lent")
            Expect.equal (names carried) [ "authorization" ] "one authorization, not two"
            Expect.equal (valueOf "authorization" carried) (Some "Basic lent") "and it is the lender's"

        // A request that no live loan answers for goes up with no credential. What its git
        // put in `authorization` is not a loan, so it does not go up in the place of one.
        testCase "a request that no loan answers for goes up with no authorization, whatever arrived" <| fun () ->
            let carried = GitGateway.upstreamHeaders (headers [ "authorization", "Basic c2FuZGJveA==" ]) None
            Expect.equal (names carried) [] "no authorization header"

        // Only the three that describe the upstream connection this process terminated. The
        // rest is github.com talking to git, including a `www-authenticate` that rides the
        // 403 it refuses a push with.
        testCase "the answer keeps every header but the three that described the upstream hop" <| fun () ->
            let received =
                headers
                    [ "content-type", "application/x-git-upload-pack-advertisement"
                      "cache-control", "no-cache, max-age=0, must-revalidate"
                      "www-authenticate", "Basic realm=\"GitHub\""
                      "upgrade", "h2"
                      "connection", "keep-alive"
                      "keep-alive", "timeout=5"
                      "transfer-encoding", "chunked" ]
            Expect.equal
                (names (GitGateway.downstreamHeaders received))
                [ "content-type"; "cache-control"; "www-authenticate"; "upgrade" ]
                "the connection's three are dropped and nothing else is"

        // Relaying it would make the sandbox's git prompt for a password nobody can type,
        // which under `GIT_TERMINAL_PROMPT=0` is "could not read Username" — the sentence the
        // whole `ERR` channel exists to replace.
        testCase "a 401 is not relayed" <| fun () ->
            Expect.isFalse (GitGateway.relayed 401) "it comes back unanswered, to be said in words"

        // Git already knows how to read these, and a gateway with an opinion about them would
        // be a gateway that has to be taught each new one.
        testCase "every other status is relayed as it stands" <| fun () ->
            for status in [ 200; 206; 304; 403; 404; 410; 500; 503 ] do
                Expect.isTrue (GitGateway.relayed status) (sprintf "a %d is git's to read" status)
    ]

// --- [Ports]: a real git, at a real gateway ------------------------------------------------


/// What one git run said. The sandbox-side git under test is judged by its stdout and by
/// the sentence on its stderr, which is the whole point of the `ERR` channel. Qualified
/// because `ExecResult` carries the same three names.
[<RequireQualifiedAccess>]
type private GitRun =
    { Status : int
      Stdout : string
      Stderr : string }

/// What keeps this box out of a fixture git: no configuration of the operator's, no identity
/// of theirs, and no prompt for a credential nobody is there to type. Data rather than an
/// object literal, so what the gateway told a sandbox goes on top of it by the same rule that
/// put it there.
let private fixtureGitEnv =
    [ "GIT_CONFIG_GLOBAL", "/dev/null"
      "GIT_CONFIG_SYSTEM", "/dev/null"
      "GIT_TERMINAL_PROMPT", "0"
      "GIT_AUTHOR_NAME", "fixture"
      "GIT_AUTHOR_EMAIL", "f@x"
      "GIT_COMMITTER_NAME", "fixture"
      "GIT_COMMITTER_EMAIL", "f@x" ]

/// The box's own trust for git, which git lets win over the `http.sslCAInfo` a sandbox behind
/// the proxy is told: a CI runner or a dev shell that names its own bundle would make every
/// case through the proxy a case about this box.
let private boxTrust = [ "GIT_SSL_CAINFO"; "GIT_SSL_CAPATH" ]

let private gitEnvironment (told: Map<string, string>) : Map<string, string> =
    let added env pairs = (env, pairs) ||> List.fold (fun env (name, value) -> Map.add name value env)
    let ambient = Sandboxes.ambientEnv () |> Map.filter (fun name _ -> not (List.contains name boxTrust))
    added (added ambient fixtureGitEnv) (Map.toList told)

/// Run git as a sandbox would: no config of this box's, no prompt, a fixed identity, and
/// whatever the gateway told it on top. Asynchronous of necessity: the gateway git is
/// talking to runs on THIS event loop, and a synchronous spawn would hold it while git
/// waited for an answer that could then never come.
///
/// And BOUNDED, because that is the shape every fault in a gateway takes: a gateway that
/// stops answering does not fail, it says nothing, and git waits on it for as long as it is
/// allowed to. Unbounded, the first such regression kills the whole run on its budget and
/// names no case; bounded, git is killed and the case that was waiting fails as itself, on
/// the assertion it was actually making.
let private git (args: string list) (cwd: string) (told: Map<string, string>) : Async<GitRun> =
    async {
        let! run =
            execFile
                "git"
                args
                { Cwd = Some cwd
                  // `Replacing`: the environment is built whole above, this box's own included.
                  Env = ChildEnv.Replacing (gitEnvironment told)
                  // Far past `execFile`'s 1MB default: what a fetch answers with is a packfile,
                  // and a run that outgrew the default would be killed and read as a gateway
                  // that stopped answering.
                  MaxBuffer = Some (64 * 1024 * 1024)
                  Timeout = Some 20000
                  // The deadline has to END the run rather than ask it to stop: what is
                  // bounded here is a git waiting on an answer, and one that took the signal
                  // as a chance to tidy up would spend the budget anyway.
                  KillSignal = Some "SIGKILL"
                  Input = None }

        // Under an `encoding` Node hands both streams over as text even for a child that never
        // started — so an absent one is not a run that said nothing, and is refused rather
        // than read as a sentence git printed.
        let said (stream: string) (text: string option) : string =
            match text with
            | Some text -> text
            | None -> failwithf "git's %s never arrived (status %A)" stream run.Status

        return
            { GitRun.Status = defaultArg run.Status -1
              GitRun.Stdout = said "stdout" run.Stdout
              GitRun.Stderr = said "stderr" run.Stderr }
    }

/// Fixture git: must succeed, or the case is not testing what it says.
let private gitOk (args: string list) (cwd: string) : Async<string> =
    async {
        let! run = git args cwd Map.empty
        if run.Status <> 0 then failwithf "fixture git %A failed: %s" args run.Stderr
        return run.Stdout
    }

/// A stand-in for github.com's git endpoint that records what it was asked and answers a
/// canned advertisement — enough for `ls-remote`, which is the shortest real conversation
/// git has, and the one every other begins with.
type private Upstream =
    { Origin : string
      /// The `authorization` header of every request, in order — `None` when a request
      /// arrived without one, which is its own finding.
      Authorizations : ResizeArray<string option>
      Paths : ResizeArray<string>
      /// The status to answer with; a 200 carries the advertisement. A cell, so a case
      /// flips what the handler reads.
      Answer : int ref
      Close : unit -> Async<unit> }

let private advertisement (sha: string) =
    GitGateway.pktLine "# service=git-upload-pack\n"
    + "0000"
    + GitGateway.pktLine (sprintf "%s refs/heads/main\000\n" sha)
    + "0000"

let private startUpstream () : Async<Upstream> =
    let authorizations = ResizeArray<string option> ()
    let paths = ResizeArray<string> ()
    let answer = ref 200
    let server =
        createServer (fun req res ->
            authorizations.Add (headerOf req "authorization")
            paths.Add req.url
            if answer.Value = 200 then
                res.writeHead (200, [ ResponseHeader.ContentType "application/x-git-upload-pack-advertisement" ])
                res.``end`` (advertisement "1111111111111111111111111111111111111111")
            else
                res.writeNamedHead (answer.Value, [ "content-type", "text/plain"; "www-authenticate", "Basic realm=\"GitHub\"" ])
                res.``end`` "no")
    async {
        do! Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont ()) |> ignore)
        return
            { Origin = sprintf "http://127.0.0.1:%d" (serverPort server)
              Authorizations = authorizations
              Paths = paths
              Answer = answer
              Close = fun () -> Async.FromContinuations (fun (cont, _, _) -> server.close (fun _ -> cont ())) }
    }

/// A lender whose answers a case controls: the token now (read at every request, so a case
/// that sets it changes the next answer), and how many times github.com was reported to
/// have refused it.
type private Lend =
    { mutable Token : string option
      mutable Refusals : int
      /// The repositories pushes went out to on this loan, in order.
      mutable Spent : RepoRef list }

let private lending (token: string option) : Lend = { Token = token; Refusals = 0; Spent = [] }

let private lenderOf (lend: Lend) : GitGateway.Lender =
    { Owner = CredentialFor.Person ada
      Resolve = fun () -> async { return lend.Token }
      Refused = fun () -> async { lend.Refusals <- lend.Refusals + 1 }
      Spent = fun repo -> async { lend.Spent <- lend.Spent @ [ repo ] } }

let private basic (token: string) =
    "Basic " + Convert.ToBase64String (Text.Encoding.UTF8.GetBytes ("x-access-token:" + token))

/// Where the host backend reaches `gateway`: loopback, at that door's port.
let private loopbackDoor (gateway: GitGateway.Gateway) : Sandboxes.HostDoor =
    match Sandboxes.hostDoorHere (Interop.hostname ()) gateway.PortAt HostBackend with
    | Some door -> door
    | None -> failwith "the gateway has no door at loopback"

/// A gateway whose faults-after-answering go to `report` — the seam a case reads when
/// what it asserts is that a fault git could not be told about was still said somewhere.
let private withGatewayAtReporting
    (addresses: string list list)
    (upstream: string)
    (report: string -> unit)
    (body: GitGateway.Gateway -> Async<unit>)
    : Async<unit> =
    async {
        let! gateway = GitGateway.start addresses upstream report
        try
            do! body gateway
        finally
            gateway.Close () |> Async.StartImmediate
    }

/// At the doors a session opens at start (`hostDoorsHere`), which is where every backend
/// but a native daemon's containers dials.
let private withGatewayReporting (upstream: string) (report: string -> unit) (body: GitGateway.Gateway -> Async<unit>) : Async<unit> =
    withGatewayAtReporting (Sandboxes.hostDoorsHere ()) upstream report body

let private withGateway (upstream: string) (body: GitGateway.Gateway -> Async<unit>) : Async<unit> =
    withGatewayReporting upstream ignore body

/// At loopback alone, for the cases about where it answers.
let private withGatewayAtLoopback (body: GitGateway.Gateway -> Async<unit>) : Async<unit> =
    withGatewayAtReporting [ [ "127.0.0.1" ] ] "http://127.0.0.1:1" ignore body

/// Whether the gateway answers HTTP at `address:port`: its 404 for a path it does not route,
/// which nothing but the gateway would say. A connection refused, or anything else, is no.
let private answersAt (address: string) (port: int) : Async<bool> =
    async {
        try
            let! body = Interop.getText (sprintf "http://%s:%d/" address port) |> Interop.awaitPromise
            return body = "not found"
        with _ -> return false
    }

/// The port the gateway's door at `address` listens on.
let private portAt (gateway: GitGateway.Gateway) (address: string) : int =
    match gateway.PortAt address with
    | Some port -> port
    | None -> failwithf "the gateway has no door at %s" address

/// A port held at `address` for the length of `body`: what another process holding that
/// number there looks like to a door.
let private holdingAt (address: string) (body: int -> Async<'a>) : Async<'a> =
    async {
        let held = createServer (fun _ res -> res.``end`` "")
        do! Async.FromContinuations (fun (cont, _, _) -> held.listen (0, address, fun () -> cont ()) |> ignore)
        try
            return! body (serverPort held)
        finally
            held.close (fun _ -> ()) |> ignore
    }

/// Doors that answer the gateway's way (`answersAt`), opened at `groups`, asking for `askFirst`
/// at each group's first address (`Interop.openDoorsAsking`).
let private withDoorsAsking
    (askFirst: int -> int)
    (groups: string list list)
    (body: Interop.Doors -> Async<unit>)
    : Async<unit> =
    async {
        let serve () =
            createServer (fun _ res ->
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "not found")
        let! doors = Interop.openDoorsAsking askFirst "the doors under test" serve groups
        try
            do! body doors
        finally
            doors.Close () |> Async.StartImmediate
    }

/// Linux only: macOS configures only `127.0.0.1` on `lo0`, so a bind to `127.0.0.2` is
/// EADDRNOTAVAIL and a connect to it sits in a timeout — which is also why `hostDoorsFrom`
/// never names it there. Skipped rather than asserted on macOS: the invariant is real and
/// this platform has no second loopback address to express it with, which is what a visible
/// skip says and a quiet pass does not.
let private onSecondLoopback (name: string) (case: Async<unit>) : Model.TestCase =
    if ``process``.platform = Node.Base.Platform.Darwin then
        ptestCase (name + " (Linux only: macOS has no second loopback address)") (fun () -> ())
    else
        testCaseAsync name case

let private doorTests =
    testList "where the gateway answers" [
        // Linux loopback is all of 127/8, so `127.0.0.2` is an address a listener on every
        // interface would answer and one on `127.0.0.1` does not.
        onSecondLoopback "the gateway does not answer at an address it was not opened at" (async {
            do!
                withGatewayAtLoopback (fun gateway ->
                    async {
                        let! answered = answersAt "127.0.0.2" (portAt gateway "127.0.0.1")
                        Expect.isFalse answered "not every interface"
                    })
        })

        // A native daemon's network gateway: its containers' URLs were written with the first
        // door's port before the network existed (`Interop.Doors`).
        onSecondLoopback "an address opened later answers on the first door's port" (async {
            do!
                withGatewayAtLoopback (fun gateway ->
                    async {
                        let! _ = gateway.Open "127.0.0.2"
                        let! answered = answersAt "127.0.0.2" (portAt gateway "127.0.0.1")
                        Expect.isTrue answered "the port a container was told"
                    })
        })

        // The race this replaced: every door took the port `:0` gave the first, which the OS
        // checks only at the first address, so a number already held at `127.0.0.2` failed
        // srt's door with EADDRINUSE. Made certain here by asking for that number at the
        // first door. Each door now has its own port, and srt is told its door's.
        onSecondLoopback "srt's door opens where the first door's number is already held, and srt is told its port" (async {
            do!
                holdingAt "127.0.0.2" (fun held ->
                    withDoorsAsking
                        (fun attempt -> if attempt = 0 then held else 0)
                        (Sandboxes.hostDoorsFrom Node.Base.Platform.Linux [])
                        (fun doors ->
                            async {
                                match Sandboxes.hostDoorFrom "runner" Node.Base.Platform.Linux doors.PortAt SrtBackend with
                                | None -> failwith "srt has no door"
                                | Some door ->
                                    let! answered = answersAt door.Host door.Port
                                    Expect.isTrue answered "srt reaches its door at the port it was told"
                            }))
        })

        // A group (srt's name on macOS) shares one port. When the port `:0` gave its first
        // address is held at another, allocation starts again, and ends on a port free at all.
        onSecondLoopback "a group whose first port is held at another of its addresses still opens, on one port at all" (async {
            do!
                holdingAt "127.0.0.2" (fun held ->
                    withDoorsAsking
                        (fun attempt -> if attempt = 0 then held else 0)
                        [ [ "127.0.0.1"; "127.0.0.2" ] ]
                        (fun doors ->
                            async {
                                let port = doors.PortAt "127.0.0.1" |> Option.defaultValue 0
                                let! first = answersAt "127.0.0.1" port
                                let! second = answersAt "127.0.0.2" port
                                Expect.equal (first, second) (true, true) "both addresses answer on the group's one port"
                            }))
        })

        // A host where no port is free at all of a group must fail start in words, not spin.
        onSecondLoopback "a group that never finds a port free at all of its addresses fails, naming them" (async {
            let! refused =
                holdingAt "127.0.0.2" (fun held ->
                    async {
                        try
                            do! withDoorsAsking (fun _ -> held) [ [ "127.0.0.1"; "127.0.0.2" ] ] (fun _ -> async { () })
                            return ""
                        with e -> return e.Message
                    })
            Expect.stringContains refused "127.0.0.1, 127.0.0.2" "the addresses no port was free at"
        })
    ]

/// What one door a case is driven through looks like, open: the gateway behind it, and how a
/// sandbox's git is told to reach it.
type private Reach =
    { Gateway : GitGateway.Gateway
      /// Open a sandbox's route at this door: what its git names it by (a cap in the
      /// listener's URL, or an admission in the proxy's).
      Open : SandboxRef -> string
      /// Take the route away, as a sandbox's end does.
      Close : SandboxRef -> unit
      /// The env a sandbox's git gets at this door, opened as `opened`, carrying `loan` — the
      /// route and NOTHING else: no token, no helper.
      Env : string -> string option -> Map<string, string> }

/// A door to the gateway's handler (`GitGateway.Door`). Every case about what the handler
/// does runs through each, because the two doors are one mechanism: a refusal, a loan or a
/// push that answered differently at one of them would be a second.
type private Door =
    { Name : string
      /// A gateway whose github.com is `upstream` and whose faults-after-answering go to
      /// `report`, with this door in front of it, for `body`.
      With : string -> (string -> unit) -> (Reach -> Async<unit>) -> Async<unit> }

/// The gateway's own listener, behind one `insteadOf`.
let private listener : Door =
    { Name = "through the gateway's listener"
      With =
        fun upstream report body ->
            withGatewayReporting upstream report (fun gateway ->
                let door = loopbackDoor gateway
                body
                    { Gateway = gateway
                      Open = fun named -> gateway.Grant (GitGateway.Routed.Sandbox named)
                      Close = gateway.Revoke
                      Env =
                        fun cap loan ->
                            Sandboxes.withGitConfig
                                (GitGateway.gitConfig door cap
                                 @ (loan |> Option.map (GitGateway.loanConfig (GitGateway.Door.Listener door)) |> Option.toList))
                                Map.empty }) }

/// The credential proxy in front of github.com, which hands git's requests to the gateway's
/// handler (`GitHubAccess.gitRoute`), as a container's git reaches it: its own address kept,
/// the proxy in git's config with the admission in the URL, and the proxy's bundle trusted.
let private throughProxy : Door =
    { Name = "through the credential proxy"
      With =
        fun upstream report body ->
            withGatewayReporting upstream report (fun gateway ->
                async {
                    let dir = TestFiles.tempDir "yession-gateway-proxy-"
                    let! proxy =
                        CredentialProxy.start
                            [ [ "127.0.0.1" ] ]
                            []
                            [ GitHubAccess.gitRoute gateway ]
                            CredentialProxy.Egress.internet
                            (fun _ -> upstream)
                            (dir + "/trust.pem")
                            report
                    let port = proxy.PortAt "127.0.0.1" |> Option.get
                    try
                        do!
                            body
                                { Gateway = gateway
                                  Open =
                                    fun named ->
                                        gateway.Route (GitGateway.Routed.Sandbox named)
                                        proxy.Admit DockerBackend named |> Result.defaultWith failwith
                                  Close =
                                    fun named ->
                                        gateway.Revoke named
                                        proxy.Dismiss named
                                  Env =
                                    fun admission loan ->
                                        Sandboxes.withGitConfig
                                            (GitGateway.proxiedGitConfig (sprintf "http://yession:%s@127.0.0.1:%d" admission port) proxy.TrustFile
                                             @ (loan |> Option.map (GitGateway.loanConfig GitGateway.Door.Proxy) |> Option.toList))
                                            Map.empty }
                    finally
                        Async.StartImmediate (
                            async {
                                do! proxy.Close ()
                                TestFiles.removeTree dir
                            }
                        )
                }) }

let private doors = [ listener; throughProxy ]

/// One case per door, each named for its door.
let private atEachDoor (name: string) (case: Door -> Async<unit>) : Model.TestCase list =
    doors |> List.map (fun door -> testCaseAsync (sprintf "%s, %s" name door.Name) (case door))

/// A route with one block lent on it — the shape every case that expects an answer starts from.
let private routeWith (reach: Reach) (name: string) (lend: Lend) : Map<string, string> =
    let opened = reach.Open (sandbox name)
    let secret = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox name)) (GitGateway.Borrower.Terminal terminal) (lenderOf lend)
    reach.Env opened (Some secret)

/// What became of one `ls-remote` that no live loan answered for: the run, and the
/// `authorization` of each request that arrived at github.com.
type private Unlent =
    { Run : GitRun
      Authorizations : string option list }

/// One `ls-remote` through a new gateway, with the environment that `arrange` gives it,
/// against a github.com that answers each request with `answer`.
let private lsRemoteAgainst (door: Door) (answer: int) (arrange: Reach -> Map<string, string>) : Async<Unlent> =
    async {
        let! upstream = startUpstream ()
        upstream.Answer.Value <- answer
        let ran = ref None
        do!
            door.With upstream.Origin ignore (fun reach ->
                async {
                    let! run = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (arrange reach)
                    ran.Value <- Some run
                })
        do! upstream.Close ()
        match ran.Value with
        | Some run -> return { Run = run; Authorizations = List.ofSeq upstream.Authorizations }
        | None -> return failwith "git did not run"
    }

/// A git on a route that no block lent on: it carries no loan.
let private withNoLoan (door: Door) (answer: int) : Async<Unlent> =
    lsRemoteAgainst door answer (fun reach -> reach.Env (reach.Open (sandbox "octo/hello:dev")) None)

/// A git that still carries the loan of a block after its terminal returned that loan: a
/// `git fetch &` that the block left running past the next block of its terminal.
let private withAReturnedLoan (door: Door) (answer: int) : Async<Unlent> =
    lsRemoteAgainst door answer (fun reach ->
        let env = routeWith reach "octo/hello:dev" (lending (Some "tok"))
        reach.Gateway.Retire (GitGateway.Borrower.Terminal terminal)
        env)

let private portsTests =
    testList "a real git at the gateway" [

        // The invariant everything else rests on: a git that was told nothing but the gateway
        // config, naming github.com by its real address, reaches it — and the credential it
        // never had is on the request that arrives.
        yield! atEachDoor "a sandbox's git names github.com and arrives with the credential it never held" <| fun door -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let env = routeWith reach "octo/hello:dev" (lending (Some "ghu_lent"))
                        Expect.isFalse (env |> Map.exists (fun _ v -> v.Contains "ghu_lent")) "the sandbox env carries no token"
                        let! run = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." env
                        Expect.equal run.Status 0 (sprintf "ls-remote succeeded: %s" run.Stderr)
                        Expect.isTrue (run.Stdout.Contains "refs/heads/main") "and read the upstream's refs"
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some (basic "ghu_lent") ] "github.com saw the lent credential, as basic auth"
                        Expect.isTrue (upstream.Paths.[0].StartsWith "/octo/hello.git/info/refs") "at the repository's own path"
                    })
            do! upstream.Close ()
        }

        // Resolved PER REQUEST, which is what lets a refreshed credential reach a sandbox that
        // was started before the refresh — the gap the env-injected token could not close.
        yield! atEachDoor "the credential is the lender's answer at the time of each request" <| fun door -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let lend = lending (Some "first")
                        let env = routeWith reach "octo/hello:dev" lend
                        let! first = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." env
                        Expect.equal first.Status 0 "first"
                        lend.Token <- Some "second"
                        let! second = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." env
                        Expect.equal second.Status 0 "second"
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some (basic "first"); Some (basic "second") ] "each request carried the credential of its moment"
                    })
            do! upstream.Close ()
        }

        // The channel git can show a person. Relaying the 401 would have made git prompt for
        // a password nobody can type, which under `GIT_TERMINAL_PROMPT=0` is "could not read
        // Username" — the sentence that cost the motivating session three rounds of guessing.
        yield! atEachDoor "a credential the lender no longer has is said in words git prints" <| fun door -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let env = routeWith reach "octo/hello:dev" (lending None)
                        let! run = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." env
                        Expect.isTrue (run.Status <> 0) "it fails"
                        Expect.isTrue (run.Stderr.Contains "remote error:") (sprintf "on the remote-error channel: %s" run.Stderr)
                        Expect.isTrue (run.Stderr.Contains "user:ada has not connected github") (sprintf "naming whose it would have been: %s" run.Stderr)
                        Expect.isTrue (run.Stderr.Contains "settings panel") "and says where to fix it"
                        Expect.isFalse (run.Stderr.Contains "Username") "never a credential prompt"
                        Expect.equal upstream.Authorizations.Count 0 "and github.com was not asked"
                    })
            do! upstream.Close ()
        }

        yield! atEachDoor "a credential github.com rejects is said in words, and reported" <| fun door -> async {
            let! upstream = startUpstream ()
            upstream.Answer.Value <- 401
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let lend = lending (Some "ghu_stale")
                        let env = routeWith reach "octo/hello:dev" lend
                        let! run = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." env
                        Expect.isTrue (run.Status <> 0) "it fails"
                        Expect.isTrue (run.Stderr.Contains "remote error:") (sprintf "on the remote-error channel: %s" run.Stderr)
                        Expect.isTrue (run.Stderr.Contains "rejected") "saying github refused it"
                        Expect.isFalse (run.Stderr.Contains "Username") "never a credential prompt"
                        Expect.equal lend.Refusals 1 "and whoever tracks the credential's health was told once"
                    })
            do! upstream.Close ()
        }

        // The same channel, for the other thing git cannot be shown: a github.com that did not
        // answer at all. Nothing has been written to git yet when the upstream fails, so the
        // reason is still sayable — and it has to BE the reason, not the word `undefined`,
        // which is what reading a message off something that is not an `Error` produces.
        yield! atEachDoor "an upstream this session cannot reach is said in words git prints" <| fun door -> async {
            // A port that WAS listening and is not any more: the connection is refused at
            // once, rather than hanging against an address nothing ever answers on.
            let! upstream = startUpstream ()
            do! upstream.Close ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let env = routeWith reach "octo/hello:dev" (lending (Some "ghu_lent"))
                        let! run = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." env
                        Expect.isTrue (run.Status <> 0) "it fails"
                        Expect.isTrue (run.Stderr.Contains "remote error:") (sprintf "on the remote-error channel: %s" run.Stderr)
                        Expect.isTrue (run.Stderr.Contains "could not be reached") "saying github.com was not reached"
                        Expect.isFalse (run.Stderr.Contains "undefined") "with the reason, not the word undefined"
                        Expect.isFalse (run.Stderr.Contains "Username") "never a credential prompt"
                    })
        }

        // A route is a thing the session OPENED. It dies with the sandbox, or it is a route
        // anybody who copied the cap keeps — and every loan under it goes with it.
        yield! atEachDoor "a revoked route admits nothing, and github.com is not asked" <| fun door -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let env = routeWith reach "octo/hello:dev" (lending (Some "tok"))
                        reach.Close (sandbox "octo/hello:dev")
                        let! run = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." env
                        Expect.isTrue (run.Status <> 0) "it fails"
                        Expect.equal upstream.Authorizations.Count 0 "and nothing reached github.com"
                    })
            do! upstream.Close ()
        }

        // A cap is the listener's alone: the proxy names a sandbox by its admission, which
        // lives as long as the sandbox does.
        yield testCaseAsync "a second grant for the same sandbox retires the first, at the gateway's listener" <| (fun (door: Door) -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let first = reach.Open (sandbox "octo/hello:dev")
                        let second = reach.Open (sandbox "octo/hello:dev")
                        let secret = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminal) (lenderOf (lending (Some "two")))
                        let! old = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (reach.Env first (Some secret))
                        Expect.isTrue (old.Status <> 0) "the old cap is dead, loan or no loan"
                        let! current = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (reach.Env second (Some secret))
                        Expect.equal current.Status 0 "the new one answers"
                        Expect.equal (List.ofSeq upstream.Authorizations) [ Some (basic "two") ] "with the loan's lender"
                    })
            do! upstream.Close ()
        }) listener

        // The route belongs to the sandbox, and the credential belongs to the block. A request
        // that the route admits and no block lent on goes up with no credential. It does not
        // go up with the credential of the person who started the sandbox. github.com answers
        // it as it answers anybody, so a route takes away nothing that git does without one.
        // The gateway once refused such a request outright. A `prepare:` command is not a
        // block and holds no loan, so it could not read a public repository.
        yield! atEachDoor "a request carrying no loan reads what github.com gives anybody" <| fun door -> async {
            let! asked = withNoLoan door 200
            Expect.equal asked.Run.Status 0 (sprintf "ls-remote succeeded: %s" asked.Run.Stderr)
        }

        yield! atEachDoor "a request carrying no loan takes no credential to github.com" <| fun door -> async {
            let! asked = withNoLoan door 200
            Expect.equal asked.Authorizations [ None ] "one request, with no authorization"
        }

        yield! atEachDoor "a request carrying no loan that github.com wants a credential for is refused in words" <| fun door -> async {
            let! asked = withNoLoan door 401
            Expect.isTrue (asked.Run.Status <> 0) "it fails"
            Expect.isTrue (asked.Run.Stderr.Contains "remote error:") (sprintf "on the remote-error channel: %s" asked.Run.Stderr)
            Expect.isTrue (asked.Run.Stderr.Contains "wants a credential") "saying that github.com asked for one"
            Expect.isTrue (asked.Run.Stderr.Contains "Run git as a command") "and what gives a request a credential here"
            Expect.isFalse (asked.Run.Stderr.Contains "Username") "never a credential prompt"
        }

        // A loan answers on its own sandbox's route and nowhere else. Every process in a
        // sandbox is one uid, so a loan CAN be read out of a neighbour's environment; what
        // the gateway bounds is how far it travels — carried down another sandbox's route
        // it is a secret that route never minted.
        yield! atEachDoor "a loan lent in one sandbox is not answered on another sandbox's route" <| fun door -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let adas = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminal) (lenderOf (lending (Some "adas")))
                        let otherRoute = reach.Open (sandbox "octo/hello:gate")
                        let! run = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (reach.Env otherRoute (Some adas))
                        Expect.isTrue (run.Status <> 0) "it fails"
                        Expect.equal upstream.Authorizations.Count 0 "and github.com was not asked"
                    })
            do! upstream.Close ()
        }

        // A loan belongs to a block. Returned, a request still carrying it — a `git push &`
        // the block left running past its terminal's next block — goes up with no credential,
        // rather than with the next block's.
        yield! atEachDoor "a request carrying a returned loan takes no credential to github.com" <| fun door -> async {
            let! asked = withAReturnedLoan door 200
            Expect.equal asked.Authorizations [ None ] "one request, with no authorization"
        }

        // When github.com then wants a credential, the sentence names whose credential the
        // request would have spent.
        yield! atEachDoor "a request carrying a returned loan that github.com wants a credential for is refused in words naming whose it was" <| fun door -> async {
            let! asked = withAReturnedLoan door 401
            Expect.isTrue (asked.Run.Status <> 0) "it fails"
            Expect.isTrue (asked.Run.Stderr.Contains "remote error:") (sprintf "on the remote-error channel: %s" asked.Run.Stderr)
            Expect.isTrue (asked.Run.Stderr.Contains "lent to user:ada") (sprintf "whose it was: %s" asked.Run.Stderr)
            Expect.isTrue (asked.Run.Stderr.Contains "has been returned") "and that it is returned"
        }

        yield! atEachDoor "lending a terminal's next block returns its last" <| fun door -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let cap = reach.Open (sandbox "octo/hello:dev")
                        let first = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminal) (lenderOf (lending (Some "one")))
                        let second = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminal) (lenderOf (lending (Some "two")))
                        let! _ = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (reach.Env cap (Some first))
                        let! _ = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (reach.Env cap (Some second))
                        Expect.equal
                            (List.ofSeq upstream.Authorizations)
                            [ None; Some (basic "two") ]
                            "the first block's loan is returned, so its request spent nothing, and the second block's spent its own lender's"
                    })
            do! upstream.Close ()
        }

        // The whole point: one sandbox, two terminals, two people. Each block's git spends
        // the credential of its own act, whoever started the sandbox.
        yield! atEachDoor "two blocks in one sandbox each spend their own act's credential" <| fun door -> async {
            let! upstream = startUpstream ()
            do!
                door.With upstream.Origin ignore (fun reach ->
                    async {
                        let cap = reach.Open (sandbox "octo/hello:dev")
                        let adas = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminal) (lenderOf (lending (Some "adas")))
                        let bobs = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminalB) (lenderOf (lending (Some "bobs")))
                        let! fromA = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (reach.Env cap (Some adas))
                        Expect.equal fromA.Status 0 (sprintf "ada's block: %s" fromA.Stderr)
                        let! fromB = git [ "ls-remote"; "https://github.com/octo/hello.git" ] "." (reach.Env cap (Some bobs))
                        Expect.equal fromB.Status 0 (sprintf "bob's block: %s" fromB.Stderr)
                        Expect.equal
                            (List.ofSeq upstream.Authorizations)
                            [ Some (basic "adas"); Some (basic "bobs") ]
                            "each request carried its own block's credential, on one route"
                    })
            do! upstream.Close ()
        }
    ]

// --- cheap: reading what a CGI backend wrote -------------------------------------------------
//
// Beside the fixture that reads it, because it is the half of that fixture a wire cannot ask
// about: git only ever says whether the answer was good.

[<Literal>]
let private cgiHeadEnd = "\r\n\r\n"

/// `parseInt`'s reading of a CGI `Status:` line, which carries a code and then a reason
/// (`403 Forbidden`): the digits it starts with, and nothing when it starts with none.
let private statusFrom (value: string) : int option =
    let digits = value |> Seq.takeWhile Char.IsDigit |> Seq.map string |> String.concat ""
    if digits = "" then None else Some (int digits)

/// Split what a CGI program wrote: a header block, `\r\n\r\n`, then the answer itself.
/// `None` until the terminator is in hand, because the block arrives in whatever pieces the
/// pipe hands over and a header can be cut in half by a chunk boundary.
///
/// Three things a reader of this has to get right, and every one of them is here rather than
/// inside a stream callback no test could reach:
///
///   * `Status:` is not a header. It is the status LINE, and relayed as a header it sends git
///     a `Status: 403` on a 200. Absent, CGI's own default is 200.
///   * A value may itself contain a colon (`WWW-Authenticate: Basic realm="x:y"`), so a line
///     splits at its FIRST one — and a line carrying none is not a header at all.
///   * What follows the terminator is already the body, and has to come back as the bytes it
///     is.
///
/// The text is latin1, where one byte is one character and decoding is neither lossy nor
/// stateful: `rest` re-encodes to exactly the bytes that followed, and two chunks decoded
/// apart concatenate to what the two of them said together.
let private splitCgiHead (written: string) : (int * (string * string) list * string) option =
    match written.IndexOf cgiHeadEnd with
    | -1 -> None
    | terminator ->
        let fields =
            written.Substring(0, terminator).Split ([| "\r\n" |], StringSplitOptions.None)
            |> Array.toList
            |> List.choose (fun line ->
                match line.IndexOf ':' with
                | -1 -> None
                | colon ->
                    Some (line.Substring(0, colon).Trim().ToLowerInvariant (), line.Substring(colon + 1).Trim ()))

        Some (
            fields
            |> List.tryPick (fun (name, value) -> if name = "status" then statusFrom value else None)
            |> Option.defaultValue 200,
            fields |> List.filter (fun (name, _) -> name <> "status"),
            written.Substring (terminator + cgiHeadEnd.Length))

let private cgiTests =
    testList "the answer a CGI backend writes" [

        testCase "nothing is read until the terminator has arrived" <| fun () ->
            Expect.isNone
                (splitCgiHead "Content-Type: application/x-git-upload-pack-advertisement\r\nExpires: Fri")
                "a block the pipe has only half handed over"

        testCase "a header cut in half by a chunk boundary is one header once both halves are in" <| fun () ->
            Expect.equal
                (splitCgiHead ("Content-Type: text/plain\r\nExpi" + "res: Fri\r\n\r\nbody"))
                (Some (200, [ "content-type", "text/plain"; "expires", "Fri" ], "body"))
                "what the two chunks said together"

        testCase "a Status line is the status, and is not relayed as a header" <| fun () ->
            Expect.equal
                (splitCgiHead "Status: 403 Forbidden\r\nContent-Type: text/plain\r\n\r\n")
                (Some (403, [ "content-type", "text/plain" ], ""))
                "the code off the line, and nothing named status left behind"

        testCase "a backend that named no status wrote a 200" <| fun () ->
            Expect.equal
                (splitCgiHead "Content-Type: text/plain\r\n\r\n" |> Option.map (fun (status, _, _) -> status))
                (Some 200)
                "CGI's own default"

        testCase "a header's value may contain a colon" <| fun () ->
            Expect.equal
                (splitCgiHead "WWW-Authenticate: Basic realm=\"GitHub:git\"\r\n\r\n"
                 |> Option.map (fun (_, headers, _) -> headers))
                (Some [ "www-authenticate", "Basic realm=\"GitHub:git\"" ])
                "split at the first colon, not at every one"

        testCase "what followed the terminator comes back as the bytes it is" <| fun () ->
            let body = "\u0000\u00ff\u0080PACK"
            Expect.equal
                (splitCgiHead ("Content-Type: application/x-git-receive-pack-result" + cgiHeadEnd + body)
                 |> Option.map (fun (_, _, rest) -> rest))
                (Some body)
                "including the ones no text encoding would survive"
    ]

// --- [Ports]: github.com, played by `git http-backend` ---------------------------------------

/// One byte, one character, both ways: how the header block above is read out of the bytes a
/// backend wrote and how what followed it is put back, without any encoding getting an
/// opinion about a packfile.
let private latin1 = BufferEncoding.Latin1

/// And utf8 for the one thing on these streams that is genuinely text.
let private utf8 = BufferEncoding.Utf8

/// One optional CGI variable: passed on where the request carried the header, and absent
/// where it did not — which is not the same as empty, since `CONTENT_LENGTH=` is a length.
let private carrying (name: string) (value: string option) (env: Map<string, string>) =
    match value with
    | Some value -> Map.add name value env
    | None -> env

/// What CGI calls `PATH_INFO` and `QUERY_STRING`: a request target split at its first `?`.
/// Git writes neither a fragment nor a relative segment into one, and the gateway in front of
/// this refuses a `..` before it could ever arrive here.
let private pathAndQuery (target: string) : string * string =
    match target.IndexOf '?' with
    | -1 -> target, ""
    | mark -> target.Substring (0, mark), target.Substring (mark + 1)

/// github.com, played by `git http-backend`: CGI over a directory of bare repositories,
/// which is exactly what github.com's git endpoint is to a client. Pushes are enabled the
/// way a server enables them (`http.receivepack`), and the authorization header is recorded
/// so the case can see the credential arrived.
///
/// The answer is relayed AS IT ARRIVES rather than collected: what git reads back from a push
/// or a fetch is a stream, and a stand-in that held the whole of one would be standing in for
/// a github.com nobody talks to.
let private gitHttpBackend (root: string) (seen: ResizeArray<string option>) : HttpServer =
    createServer (fun req res ->
        // The option is kept rather than flattened to "": a request that carried NO credential
        // and one that carried the wrong one are different failures, and a case that cannot
        // tell them apart reports the second when it means the first.
        seen.Add (headerOf req "authorization")
        let path, query = pathAndQuery req.url

        let env =
            Sandboxes.ambientEnv ()
            |> Map.add "GIT_PROJECT_ROOT" root
            |> Map.add "GIT_HTTP_EXPORT_ALL" "1"
            |> Map.add "PATH_INFO" path
            |> Map.add "QUERY_STRING" query
            |> Map.add "REQUEST_METHOD" req.``method``
            |> Map.add "REMOTE_USER" "fixture"
            |> Map.add "REMOTE_ADDR" "127.0.0.1"
            |> Map.add "GIT_CONFIG_GLOBAL" "/dev/null"
            |> Map.add "GIT_CONFIG_SYSTEM" "/dev/null"
            |> carrying "CONTENT_TYPE" (headerOf req "content-type")
            |> carrying "CONTENT_LENGTH" (headerOf req "content-length")
            |> carrying "HTTP_CONTENT_ENCODING" (headerOf req "content-encoding")
            |> carrying "HTTP_GIT_PROTOCOL" (headerOf req "git-protocol")
            |> Sandboxes.withGitConfig [ "http.receivepack", "true" ]

        let backend =
            spawn
                "git"
                [ "http-backend" ]
                // `Replacing`: `env` above is a CGI environment built name by name, and
                // http-backend answers for exactly what is in it.
                { Cwd = None
                  Env = ChildEnv.Replacing env
                  Streams = { Stdin = Pipe; Stdout = Pipe; Stderr = Pipe }
                  Detached = false }

        let answer = ChildProcessStreams.stdout backend
        req.pipe (ChildProcessStreams.stdin backend)

        // The backend's own account of itself arrives on a pipe rather than this process's
        // stderr — and an unread pipe is one a child eventually blocks on. Said out loud
        // instead, because what `http-backend` complains about is the only account a refused
        // request ever gives.
        (ChildProcessStreams.stderr backend)
            .onData (fun chunk -> eprintfn "git http-backend: %s" ((chunk.toString utf8).TrimEnd ()))

        let mutable written = ""
        let mutable headed = false

        answer.onData (fun chunk ->
            if headed then
                res.writeBytes chunk |> ignore
            else
                written <- written + chunk.toString latin1

                match splitCgiHead written with
                | None -> ()
                | Some (status, headers, rest) ->
                    res.writeNamedHead (status, headers)

                    headed <- true
                    written <- ""
                    if rest <> "" then res.writeBytes (buffer.Buffer.from (rest, latin1)) |> ignore)

        answer.onEnd (fun () ->
            // A backend that said nothing at all is this fixture failing, not an answer git
            // should be asked to read.
            if not headed then res.writeHead (500, [  ])
            res.``end`` ""))

// --- [Ports]: the push, end to end ---------------------------------------------------------
//
// `ls-remote` is one GET. A push is the advertisement, then a POST whose body git streams
// (chunked, gzipped for a fetch, behind an `Expect: 100-continue` past a size) and whose
// answer git streams back — every way a proxy that READS bodies rather than piping them
// breaks. So the upstream here is git's own smart-HTTP server over a real bare repository,
// and the assertion is that the commit landed.

/// Both sides of a push: github.com's — `octo/hello.git`, bare, on `main`, empty, behind
/// git's own smart-HTTP server recording each request's credential into `seen` — and the
/// sandbox's, a checkout with one commit whose remote is written the way a person writes
/// it. Handed to `body` as (bare, work, seen, upstream origin).
let private withPushSides (body: string -> string -> ResizeArray<string option> -> string -> Async<unit>) : Async<unit> =
    async {
        let root = TestFiles.tempDir "yession-gateway-"
        try
            let served = sprintf "%s/served" root
            TestFiles.ensureDir (sprintf "%s/octo" served)
            let bare = sprintf "%s/octo/hello.git" served
            do! gitOk [ "init"; "--bare"; "-b"; "main"; bare ] root |> Async.Ignore
            let seen = ResizeArray<string option> ()
            let upstream = gitHttpBackend served seen
            do! Async.FromContinuations (fun (cont, _, _) -> upstream.listen (0, "127.0.0.1", fun () -> cont ()) |> ignore)
            try
                let work = sprintf "%s/work" root
                TestFiles.ensureDir work
                do! gitOk [ "init"; "-b"; "main" ] work |> Async.Ignore
                TestFiles.write (sprintf "%s/README.md" work) "pushed through the gateway\n"
                do! gitOk [ "add"; "." ] work |> Async.Ignore
                do! gitOk [ "commit"; "-m"; "seed" ] work |> Async.Ignore
                do! gitOk [ "remote"; "add"; "origin"; "https://github.com/octo/hello.git" ] work |> Async.Ignore
                do! body bare work seen (sprintf "http://127.0.0.1:%d" (serverPort upstream))
            finally
                upstream.close ignore
        finally
            TestFiles.removeTree root
    }

/// The record is written after the answer has gone back to git, so a report of its loss can
/// land after `git push` has already exited. Bounded rather than slept.
let private untilReported (reported: ResizeArray<string>) : Async<bool> =
    settledWithin 5000 (fun () -> reported.Count > 0)

let private pushTests =
    testList "a push through the gateway" [

        yield! atEachDoor "lands in the repository on the other side, with the credential on every request" <| fun door ->
            withPushSides (fun bare work seen origin ->
                async {
                    do!
                        door.With origin ignore (fun reach ->
                            async {
                                let lend = lending (Some "ghu_lent")
                                let env = routeWith reach "octo/hello:dev" lend
                                let! pushed = git [ "push"; "origin"; "main" ] work env
                                Expect.equal pushed.Status 0 (sprintf "the push succeeded: %s" pushed.Stderr)
                                let! expected = gitOk [ "rev-parse"; "main" ] work
                                let expected = expected.Trim ()
                                let! landed = gitOk [ "rev-parse"; "main" ] bare
                                let landed = landed.Trim ()
                                Expect.equal landed expected "the commit is on the other side"
                                Expect.isTrue (seen.Count >= 2) "an advertisement and a receive-pack, at least"
                                Expect.isTrue (seen |> Seq.forall ((=) (Some (basic "ghu_lent")))) "every request carried the lent credential"
                                // And the way back: a fetch through the same route.
                                let! fetched = git [ "ls-remote"; "origin" ] work env
                                Expect.equal fetched.Status 0 (sprintf "ls-remote succeeded: %s" fetched.Stderr)
                                Expect.isTrue (fetched.Stdout.Contains expected) "reads what was pushed"
                                // The push, once — not its advertisement, and not the fetch.
                                Expect.equal lend.Spent [ RepoRef.create "octo/hello" |> expect ] "whoever lent it is told what it was spent on"
                            })
                })

        // The record is written after the push has gone out, on an answer whose headers are
        // already sent: there is no channel left to git. A record that cannot be written is
        // not a gateway fault — the push landed — and not nothing either: a push went out on
        // somebody's credential with no line saying so, which is the one thing the record
        // exists to prevent.
        yield! atEachDoor "a push whose record cannot be written still lands, and the loss is reported naming whose credential it was" <| fun door ->
            withPushSides (fun bare work _ origin ->
                async {
                    let reported = ResizeArray<string> ()
                    do!
                        door.With origin reported.Add (fun reach ->
                            async {
                                let lend = lending (Some "ghu_lent")
                                let lender = { lenderOf lend with Spent = fun _ -> async { failwith "the log is closed" } }
                                let opened = reach.Open (sandbox "octo/hello:dev")
                                let secret = reach.Gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminal) lender
                                let! pushed = git [ "push"; "origin"; "main" ] work (reach.Env opened (Some secret))
                                Expect.equal pushed.Status 0 (sprintf "the push succeeded: %s" pushed.Stderr)
                                let! expected = gitOk [ "rev-parse"; "main" ] work
                                let! landed = gitOk [ "rev-parse"; "main" ] bare
                                Expect.equal (landed.Trim ()) (expected.Trim ()) "the commit is on the other side"
                                let! said = untilReported reported
                                Expect.isTrue said "the loss was reported"
                                Expect.isTrue
                                    (reported |> Seq.exists (fun line -> line.Contains "octo/hello" && line.Contains "user:ada" && line.Contains "the log is closed"))
                                    (sprintf "naming the repository, whose credential, and why: %A" (List.ofSeq reported))
                            })
                })
    ]

// --- [Srt]: from inside a confined sandbox -------------------------------------------------
//
// An srt sandbox's only way out is srt's filtering proxy, and the proxy's `NO_PROXY` covers
// loopback and every private range — so the host address the backend hands out
// (`hostAddressFrom`: `127.0.0.2` on Linux, the box's name on macOS) is the one that goes
// THROUGH the proxy rather than being dialled directly into a namespace with no route. The
// gateway's every-interface listener answers it on the parent side. This is the seam the
// Ports suite cannot reach: it drives git directly; only a real confined sandbox proves the
// route survives srt's egress.

let private srtTools () =
    match Sandboxes.SrtSandbox.toolsFrom (Sandboxes.ambientEnv ()) with
    | Ok tools -> tools
    | Error reason -> failwithf "srt tools: %s" reason

let private srtTests =
    testList "from an srt sandbox" [

        testCaseAsync "a confined git reaches the gateway, through srt's proxy, by the backend's host" <| async {
            let! upstream = startUpstream ()
            do!
                withGateway upstream.Origin (fun gateway ->
                    async {
                        let door =
                            match Sandboxes.hostDoorHere (Interop.hostname ()) gateway.PortAt SrtBackend with
                            | Some door -> door
                            | None -> failwith "srt is a backend with a route to the host"
                        let cap = gateway.Grant (GitGateway.Routed.Sandbox (sandbox "dev"))
                        let secret = gateway.Lend (GitGateway.Routed.Sandbox (sandbox "dev")) (GitGateway.Borrower.Terminal terminal) (lenderOf (lending (Some "ghu_lent")))
                        // Canonical, because seatbelt matches the path as written and `/tmp`
                        // is a symlink here (the note in GitIntegration.fs).
                        let workspace =
                            match Fs.canonical (TestFiles.tempDir "yession-gateway-") with
                            | Some path -> path
                            | None -> failwith "the workspace does not resolve"
                        let policy : SandboxPolicy =
                            { ReadPaths = [ workspace ]
                              WritePaths = [ workspace ]
                              // The product's route, not one written here: on macOS the
                              // name alone is refused by srt's proxy, and a test that named
                              // its own allowlist went on passing on Linux while every
                              // confined push on a Mac answered 403.
                              AllowedDomains = Some (Sandboxes.hostRouteHere (Interop.ownAddresses ()) SrtBackend door)
                              Sockets = []
                              Binds = []
                              Volumes = []
                              SeatbeltRules = []
                              Devices = []
                              LinuxCapabilities = []
                              Realisation = []
                              // A home of its own, as a session gives every sandbox: git
                              // reads `$HOME`'s config, and the operator's is denied.
                              Env =
                                Sandboxes.hostBaseline (Sandboxes.ambientEnv ())
                                |> Map.add "HOME" workspace
                                |> Sandboxes.withGitConfig (GitGateway.gitConfig door cap @ [ GitGateway.loanConfig (GitGateway.Door.Listener door) secret ])
                              WorkingDirectory = Some workspace
                              Filesystem = Confined
                              Derived = Map.empty }
                        match! Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none policy with
                        | Error reason -> failwithf "srt sandbox failed: %s" reason
                        | Ok confined ->
                            let! run, out, err =
                                runInSandbox confined "git" [ "ls-remote"; "https://github.com/octo/hello.git" ] (Map.ofList [ "GIT_TERMINAL_PROMPT", "0" ]) None
                            Expect.equal run (SandboxExited 0) (sprintf "ls-remote succeeded from inside: %s" err)
                            Expect.isTrue (out.Contains "refs/heads/main") "and read the upstream's refs"
                            Expect.equal (List.ofSeq upstream.Authorizations) [ Some (basic "ghu_lent") ] "github.com saw the lent credential"
                            do! confined.Dispose ()
                        TestFiles.removeTree workspace
                    })
            do! upstream.Close ()
        }
    ]

// --- [Ports, Srt]: a seatbelt sandbox's git, through the credential proxy ------------------
//
// A seatbelt sandbox's egress is srt's filtering proxy, and its profile admits that proxy's
// port alone. Its git reaches github.com through the credential proxy instead, which it dials
// on loopback under one more rule. The proxy carries it to git on github.com and to nothing
// else (`Carriage.Handled`). The cases give it `GitHubAccess.provideGit`'s provision, as a
// session does.

/// A seatbelt sandbox's github route, provisioned through the proxy in front of `gateway`,
/// handed to `body` as the provision and the proxy.
let private withSeatbeltRoute
    (gateway: GitGateway.Gateway)
    (egress: CredentialProxy.Egress)
    (upstream: string)
    (body: WorkSandboxes.Provision -> CredentialProxy.Proxy -> Async<unit>)
    : Async<unit> =
    async {
        // Canonical, as the session's own is (`SessionLayout.prepareTrustBundle`): the profile
        // names the path the kernel checks.
        let dir = TestFiles.canonical (TestFiles.tempDir "yession-gateway-seatbelt-")
        let! proxy = CredentialProxy.start [ [ "127.0.0.1" ] ] [] [ GitHubAccess.gitRoute gateway ] egress (fun _ -> upstream) (dir + "/trust.pem") ignore
        try
            let provision =
                GitHubAccess.provideGit
                    gateway
                    proxy
                    SeatbeltBackend
                    (Sandboxes.hostDoorHere (Interop.hostname ()) proxy.PortAt SeatbeltBackend)
                    (Sandboxes.hostDoorHere (Interop.hostname ()) gateway.PortAt SeatbeltBackend)
                    (sandbox "octo/hello:dev")
                |> Result.defaultWith (failwithf "github was not provisioned: %s")
            do! body provision proxy
        finally
            Async.StartImmediate (
                async {
                    do! proxy.Close ()
                    TestFiles.removeTree dir
                }
            )
    }

/// The value a provision gives one git config key.
let private configured (provision: WorkSandboxes.Provision) (key: string) : string option =
    provision.GitConfig |> List.tryFind (fun (name, _) -> name = key) |> Option.map snd

let private proxyKey = "http.https://github.com/.proxy"

let private seatbeltProvisionTests =
    testList "what a seatbelt sandbox is given for github" [
        testCaseAsync "a seatbelt sandbox's git is told no url rewrite" <| async {
            do!
                withGatewayAtLoopback (fun gateway ->
                    withSeatbeltRoute gateway CredentialProxy.Egress.internet "http://127.0.0.1:1" (fun provision _ ->
                        async {
                            Expect.isEmpty
                                (provision.GitConfig |> List.filter (fun (key, _) -> key.StartsWith "url."))
                                "github.com stays github.com, so a client that refuses a rewrite sees none"
                        }))
        }

        // The profile admits a loopback PORT, never a name: the URL names loopback, at the port
        // the profile is told.
        testCaseAsync "a seatbelt sandbox's profile is given the rule to dial the proxy it is told" <| async {
            do!
                withGatewayAtLoopback (fun gateway ->
                    withSeatbeltRoute gateway CredentialProxy.Egress.internet "http://127.0.0.1:1" (fun provision proxy ->
                        async {
                            let port = proxy.PortAt "127.0.0.1" |> Option.get
                            Expect.equal
                                (configured provision proxyKey |> Option.map (fun url -> url.EndsWith (sprintf "@127.0.0.1:%d" port)), provision.SeatbeltRules)
                                (Some true, [ SeatbeltAllow.dialLoopback port ])
                                "the proxy at loopback, and the one rule that dials it"
                        }))
        }

        testCaseAsync "a seatbelt sandbox may read the trust its git is told" <| async {
            do!
                withGatewayAtLoopback (fun gateway ->
                    withSeatbeltRoute gateway CredentialProxy.Egress.internet "http://127.0.0.1:1" (fun provision _ ->
                        async {
                            match configured provision "http.https://github.com/.sslCAInfo" with
                            | None -> failwith "git was told no trust"
                            | Some trust -> Expect.isTrue (List.contains trust provision.Reads) "the bundle is a read the profile holds"
                        }))
        }
    ]

/// The git a seatbelt sandbox execs: this box's own, by its real path. A session names it
/// to the backend the same way (`YESSION_BIN_GIT`), which is what lets the profile read it.
/// `git` on PATH can be a link the profile does not follow, or macOS's xcode-select shim.
let private realGit () : Async<string> =
    async {
        let! execPath = gitOk [ "--exec-path" ] "."
        return TestFiles.canonical (path.join (execPath.Trim (), "..", "..", "bin", "git"))
    }

/// A seatbelt sandbox whose git reaches `upstream` through the credential proxy, as a session
/// makes one: `provideGit`'s provision, one block's loan from `lend`, and no helper. `egress`
/// is the proxy's policy for a sandbox it carries to the internet. The proxy must never apply
/// it to a seatbelt sandbox. `body` runs git in the sandbox, and gets the proxy's URL.
let private withSeatbeltGit
    (upstream: string)
    (egress: CredentialProxy.Egress)
    (lend: Lend)
    (body: (string list -> Async<SandboxRun * string * string>) -> string -> Async<unit>)
    : Async<unit> =
    withGateway upstream (fun gateway ->
        withSeatbeltRoute gateway egress upstream (fun provision _ ->
            async {
                let workspace = TestFiles.canonical (TestFiles.tempDir "yession-seatbelt-git-")
                let secret = gateway.Lend (GitGateway.Routed.Sandbox (sandbox "octo/hello:dev")) (GitGateway.Borrower.Terminal terminal) (lenderOf lend)
                let! gitPath = realGit ()
                let tools = Sandboxes.SrtSandbox.toolsFrom (Sandboxes.ambientEnv () |> Map.add "YESSION_BIN_GIT" gitPath) |> expect
                let policy : SandboxPolicy =
                    { emptyPolicy with
                        ReadPaths = workspace :: provision.Reads
                        WritePaths = [ workspace ]
                        AllowedDomains = Some provision.Domains
                        SeatbeltRules = provision.SeatbeltRules
                        // The session's env for a seatbelt sandbox forgets git's helpers
                        // (`preparePolicy`). A block's line adds its loan.
                        Env =
                            Sandboxes.hostBaseline (Sandboxes.ambientEnv ())
                            |> Map.add "HOME" workspace
                            |> Sandboxes.withGitConfig (
                                provision.GitConfig
                                @ [ "credential.helper", ""; GitGateway.loanConfig GitGateway.Door.Proxy secret ])
                        WorkingDirectory = Some workspace }
                try
                    match! Sandboxes.SeatbeltSandbox.create tools HostSpec.none (Some (TestFiles.canonical (os.tmpdir ()))) policy with
                    | Error reason -> failwithf "seatbelt sandbox failed: %s" reason
                    | Ok confined ->
                        try
                            do!
                                body
                                    (fun args -> runInSandbox confined gitPath args (Map.ofList [ "GIT_TERMINAL_PROMPT", "0" ]) None)
                                    (configured provision proxyKey |> Option.defaultWith (fun () -> failwith "git was told no proxy"))
                        finally
                            confined.Dispose () |> Async.StartImmediate
                finally
                    TestFiles.removeTree workspace
            }))

let private onMac () : bool = ``process``.platform = Node.Base.Platform.Darwin

let private seatbeltTests =
    testList "from a seatbelt sandbox" (
        if not (onMac ()) then
            [ ptestCase "a seatbelt git reaches github.com through the credential proxy (macOS only: no other platform has a Seatbelt)" (fun () -> ()) ]
        else
            [
                testCaseAsync "a confined git reaches github.com through the credential proxy, with the lent credential" <| async {
                    let! upstream = startUpstream ()
                    do!
                        withSeatbeltGit upstream.Origin CredentialProxy.Egress.internet (lending (Some "ghu_lent")) (fun run _ ->
                            async {
                                let! ran, _, err = run [ "ls-remote"; "https://github.com/octo/hello.git" ]
                                Expect.equal (ran, List.ofSeq upstream.Authorizations) (SandboxExited 0, [ Some (basic "ghu_lent") ]) (sprintf "read, on the lent credential: %s" err)
                            })
                    do! upstream.Close ()
                }

                testCaseAsync "a confined git that github.com refuses reads why, as a sentence" <| async {
                    let! upstream = startUpstream ()
                    upstream.Answer.Value <- 401
                    do!
                        withSeatbeltGit upstream.Origin CredentialProxy.Egress.internet (lending (Some "ghu_stale")) (fun run _ ->
                            async {
                                let! _, _, err = run [ "ls-remote"; "https://github.com/octo/hello.git" ]
                                Expect.stringContains err "github rejected user:ada's credential" "the gateway's sentence, through the proxy"
                            })
                    do! upstream.Close ()
                }

                // The door would carry a container there: it tunnels a host no route
                // handles. A seatbelt sandbox's egress is its own proxy's, so the door refuses
                // the CONNECT (a 403) before it resolves the name, where a tunnel would have
                // failed to resolve it (a 502).
                testCaseAsync "a confined git sent through the proxy to another host is refused by the proxy" <| async {
                    let! upstream = startUpstream ()
                    do!
                        withSeatbeltGit upstream.Origin CredentialProxy.Egress.internet (lending (Some "ghu_lent")) (fun run proxyUrl ->
                            async {
                                let! _, _, err =
                                    run [ "-c"; sprintf "http.https://other.example.test/.proxy=%s" proxyUrl; "ls-remote"; "https://other.example.test/octo/hello.git" ]
                                Expect.stringContains err "403" "the door refused the CONNECT"
                            })
                    do! upstream.Close ()
                }
            ])

// --- [Ports]: the session's own clone, through the gateway ------------------------------

/// The repo manager on the host backend, with its clone and fetch routed through `gateway`
/// at loopback, as a session composes it: github.com's real address, `http` the only protocol,
/// and `token` what the gateway is lent. `failures` hears what the gateway's 401 reports.
let private sessionRepos
    (gateway: GitGateway.Gateway)
    (token: string option)
    (failures: ResizeArray<CredentialFor * string>)
    : Repos.ReposService =
    let root = TestFiles.tempDir "yession-gateway-repos-"
    let reposDir = sprintf "%s/repos" root
    TestFiles.ensureDir reposDir
    Repos.create
        { Backend = HostBackend
          Own = None
          Network = DockerFixture.quietNetwork ()
          ReposDir = reposDir
          StartsAt = fun () -> None
          Root = None
          ExtraReadPaths = []
          Git = Repos.gitExecutable (Sandboxes.ambientEnv ())
          AllowedDomains = []
          AllowProtocol = "http"
          Route = Repos.GitRoute.through gateway (loopbackDoor gateway)
          CloneUrl = RepoRef.cloneUrl
          ResolveToken = fun _ -> async { return token }
          Canonical = fun _ _ -> async { return None }
          OnNetworkFailure = fun owner said -> async { failures.Add (owner, said) }
          Tracer = Telemetry.Tracer.Off
          Sleep = Resilience.Policy.sleep
          Log = Yession.Session.InMemoryEventLog.create (SessionId.create "gateway-suite" |> expect) (fun () -> DateTimeOffset.UtcNow) }
    |> expect

let private hello = RepoRef.create "octo/hello" |> expect
let private adder : Repos.RepoCaller = { Actor = ActorRef.Agent; Credential = CredentialFor.Person ada }

/// `add_repo` against the stand-in upstream, answering `status`: what github.com saw, and what
/// the gateway reported.
let private addedAgainst (status: int) (token: string option) : Async<Upstream * (CredentialFor * string) list> =
    async {
        let! upstream = startUpstream ()
        upstream.Answer.Value <- status
        let failures = ResizeArray<CredentialFor * string> ()
        do!
            withGatewayAtReporting [ [ "127.0.0.1" ] ] upstream.Origin ignore (fun gateway ->
                async {
                    let! _ = (sessionRepos gateway token failures).AddRepo adder hello
                    return ()
                })
        do! upstream.Close ()
        return upstream, List.ofSeq failures
    }

let private sessionGitTests =
    testList "the session's own clone, through the gateway" [
        testCaseAsync "a clone reaches github.com with the caller's credential, as basic auth" <| async {
            let! upstream, _ = addedAgainst 200 (Some "ghu_lent")
            Expect.isTrue (upstream.Authorizations.Contains (Some (basic "ghu_lent"))) "the lent credential"
        }

        testCaseAsync "a clone github.com refuses with 401 is reported against the caller's credential" <| async {
            let! _, failures = addedAgainst 401 (Some "ghu_expired")
            Expect.equal (failures |> List.map fst) [ adder.Credential ] "reported once, against the credential's actor"
        }

        testCaseAsync "a clone with no credential to lend reports nobody's sign-in" <| async {
            let! _, failures = addedAgainst 200 None
            Expect.isEmpty failures "no credential was spent, so none can have been refused"
        }
    ]

let tests =
    testList "The git gateway" [
        routeTests
        carryTests
        cgiTests
        Tag.needs "The git gateway, driven by git" [ Tag.Ports ] (fun () -> testList "with a real git" [ doorTests; portsTests; pushTests; seatbeltProvisionTests; sessionGitTests ])
        Tag.needs "The git gateway, from srt" [ Tag.Srt ] (fun () -> srtTests)
        Tag.needs "The git gateway, from seatbelt" [ Tag.Srt ] (fun () -> seatbeltTests)
    ]
