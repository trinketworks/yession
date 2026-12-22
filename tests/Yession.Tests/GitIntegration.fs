module Yession.Tests.GitIntegration

// Plan 14: the repo manager, driven for real against LOCAL bare fixtures — deterministic,
// no network — under the srt confinement the production git sandbox uses. The pure pieces
// (the hardened invocation env, branch-name validation, output capping) run in the cheap
// tier; the [Sandbox] suite proves the interesting property, which is not "clone works" but
// that repo-controlled execution stays OFF: a hook and an fsmonitor planted in the
// checkout (exactly what the WorkSandbox could write) must not fire through the verbs.
//
// Those tiers substitute the two things a person's request actually carries: a model choosing
// the verb, and github.com over https. The [LiveAgent] suite at the bottom is that same path
// with neither substituted — a real model choosing `add_repo`, a real checkout landing — and
// it runs on the release gate on the default `host` agent backend. It also passes under
// `YESSION_SESSION_AGENT_BACKEND=srt` (docs/GAPS.md, the agent CLI entry).

open System
open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Fable.Pyxpecto
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Sandboxes
open Yession.Domain.Tools
open Yession.Domain.Chat
open Yession.Domain.Repos
open Yession.Oidc
open Yession.App
open Yession.Host
open Yession.Session
open Yession.Tests.Support
open Yession.Peer
open Yession.App.Codecs

let private expect =
    function
    | Ok v -> v
    | Error e -> failwith e

// --- Pure: the hardened invocation env -----------------------------------------------------

let private pureTests =
    testList "git invocation hardening (pure)" [
        testCase "the hardened env disables global/system config, prompts, and repo-driven execution" <| fun () ->
            let env = Repos.hardenedEnv SrtBackend "https" |> Map.ofList
            Expect.equal (Map.tryFind "GIT_CONFIG_GLOBAL" env) (Some "/dev/null") "no global config"
            Expect.equal (Map.tryFind "GIT_CONFIG_SYSTEM" env) (Some "/dev/null") "no system config"
            Expect.equal (Map.tryFind "GIT_TERMINAL_PROMPT" env) (Some "0") "never prompts"
            Expect.equal (Map.tryFind "GIT_ALLOW_PROTOCOL" env) (Some "https") "protocol pinned"
            let configs =
                [ 0 .. 4 ]
                |> List.map (fun i ->
                    Map.find (sprintf "GIT_CONFIG_KEY_%d" i) env, Map.find (sprintf "GIT_CONFIG_VALUE_%d" i) env)
            Expect.equal (Map.tryFind "GIT_CONFIG_COUNT" env) (Some "5") "five forced configs without a token"
            Expect.isTrue (configs |> List.contains ("core.hooksPath", "/dev/null")) "hooks off"
            Expect.isTrue (configs |> List.contains ("core.fsmonitor", "false")) "fsmonitor off"
            Expect.isTrue (configs |> List.contains ("protocol.ext.allow", "never")) "ext transport off"

        testCase "a failed git run names the checkout it ran in" <| fun () ->
            Expect.stringContains
                (Repos.gitFailure [ "-C"; "/data/repos/octo/hello"; "rev-parse"; "HEAD" ] 128 "fatal: not a git repository: (null)")
                "rev-parse in /data/repos/octo/hello"
                "the verb and the directory, never `-C`"

        // A helper is never useful here (the token rides in as a header config), and the
        // fallback is worse than useless: Apple's git carries `credential.helper=osxkeychain`
        // in a config file the GLOBAL/SYSTEM nulling does not reach, and under launchd that
        // helper blocks forever on a keychain prompt nobody can answer — a rejected token
        // must FAIL the verb, not hang it.
        testCase "the hardened env clears every credential helper" <| fun () ->
            let env = Repos.hardenedEnv SrtBackend "https" |> Map.ofList
            let configs =
                [ 0 .. 4 ]
                |> List.map (fun i ->
                    Map.find (sprintf "GIT_CONFIG_KEY_%d" i) env, Map.find (sprintf "GIT_CONFIG_VALUE_%d" i) env)
            Expect.isTrue (configs |> List.contains ("credential.helper", "")) "helper list reset to empty"

        testCase "the hardened env checks a symlink out as a plain file" <| fun () ->
            let env = Repos.hardenedEnv SrtBackend "https" |> Map.ofList
            let configs =
                [ 0 .. 4 ]
                |> List.map (fun i ->
                    Map.find (sprintf "GIT_CONFIG_KEY_%d" i) env, Map.find (sprintf "GIT_CONFIG_VALUE_%d" i) env)
            Expect.isTrue (configs |> List.contains ("core.symlinks", "false")) "symlinks off"

        // Under srt the sandbox's own proxy is the only way out, so a NO_PROXY there would cut
        // the verbs off from github.com.
        testCase "the hardened env turns every proxy off under host" <| fun () ->
            let env = Repos.hardenedEnv HostBackend "https" |> Map.ofList
            Expect.equal (Map.tryFind "NO_PROXY" env) (Some "*") "no proxy for any host"

        testCase "the hardened env leaves srt's proxy alone" <| fun () ->
            let env = Repos.hardenedEnv SrtBackend "https" |> Map.ofList
            Expect.isNone (Map.tryFind "NO_PROXY" env) "srt's proxy still applies"

        // No git process holds a credential (technical-design §5, rule 21): every `http.*` key
        // is one a planted `.git/config` could outrank or route elsewhere, so there is none.
        testCase "the hardened env sets no http key, under any backend" <| fun () ->
            let keys =
                [ HostBackend; SrtBackend; DockerBackend ]
                |> List.collect (fun backend -> Repos.hardenedEnv backend "http")
                |> List.filter (fun (name, _) -> name.StartsWith "GIT_CONFIG_KEY_")
                |> List.map snd
            Expect.isFalse (keys |> List.exists (fun key -> key.StartsWith "http.")) "no http.* config"

        testCase "branch names: real ones pass, option-injection and traversal shapes fail" <| fun () ->
            Expect.equal (Repos.validBranchName "  feature/log-in  ") (Ok "feature/log-in") "ordinary, trimmed"
            Expect.equal (Repos.validBranchName "v1.2-rc") (Ok "v1.2-rc") "dots and dashes"
            Expect.isError (Repos.validBranchName "-c") "leading dash would be an option"
            Expect.isError (Repos.validBranchName "a..b") "traversal"
            Expect.isError (Repos.validBranchName "a b") "space"
            Expect.isError (Repos.validBranchName "x.lock") "ref lock suffix"
            Expect.isError (Repos.validBranchName "a//b") "double slash"
            Expect.isError (Repos.validBranchName "") "empty"

        // What a verb ANSWERS with is a path somebody can act on from where they are, and one
        // `set_shell_profile` takes as given — not the same fact plus the operator's home
        // directory. Relative only where that is TRUE.
        testCase "a checkout is reported from where a terminal stands, when it stands over it" <| fun () ->
            Expect.equal
                (SandboxPath.reachedFrom (Some "/data/s/workspace") "/data/s/workspace/repos")
                "repos"
                "the whole path an agent needs, and it survives a long data directory"
            Expect.equal
                (SandboxPath.reachedFrom (Some "/data/s/workspace/") "/data/s/workspace/repos")
                "repos"
                "a trailing slash on the workspace is the same workspace"

        testCase "a checkout a terminal does not stand over is reported in full" <| fun () ->
            Expect.equal
                (SandboxPath.reachedFrom None "/repos")
                "/repos"
                "docker: the workspace is the image's, so nothing here knows what to relate to"
            Expect.equal
                (SandboxPath.reachedFrom (Some "/data/s/sandboxes/review/workspace") "/data/s/workspace/repos")
                "/data/s/workspace/repos"
                "a named sandbox reaches the shared directory from outside its own workspace"
            Expect.equal
                (SandboxPath.reachedFrom (Some "/data/s/work") "/data/s/workspace/repos")
                "/data/s/workspace/repos"
                "a shared prefix is not containment — `/work` does not contain `/workspace`"

        // The listing scan walks the repos directory treating every entry as an OWNER. The
        // staging area lives in there too (it must: the git sandbox may only write under the
        // repos dir), so what keeps a clone in progress out of the listing is that its
        // directory cannot be a repo NAME — not that the scan remembers to skip it.
        testCase "the staging directory can never be read back as a repo" <| fun () ->
            Expect.isError
                (RepoRef.create (sprintf "%s/anything" Repos.stagingDirName))
                "a clone in progress is unnameable as a repo, so the scan cannot surface one"

        // What PATH's git IS differs by platform, and on macOS it is not git: `/usr/bin/git`
        // is a shim that resolves a developer directory first, through a `/var/select`
        // symlink a scoped sandbox denies. Naming one is the same rule srt's own tools
        // follow, for the same reason.
        testCase "the git a verb runs is the one named, not whatever PATH resolves" <| fun () ->
            Expect.equal
                (Repos.gitExecutable (Map.ofList [ "YESSION_BIN_GIT", " /nix/store/x/bin/git " ]))
                "/nix/store/x/bin/git"
                "a named git is trimmed and used"
            Expect.equal
                (Repos.gitExecutable (Map.ofList [ "YESSION_BIN_GIT", "" ]))
                "git"
                "a blank one is unset, not an executable of empty string"
            Expect.equal
                (Repos.gitExecutable Map.empty)
                "git"
                "and unnamed falls back to PATH, so an off-Nix install does not regress"

        // The probe that gates every verb was the one git invocation built by hand, with an
        // EMPTY env — an env no verb ever runs with — so what it proved was never about the
        // git the verbs use. git resolves its global config path before it does anything at
        // all, `--version` included; it tolerates an EACCES there and treats every other
        // errno as fatal; and a sandbox that denies the operator's home answers EPERM. So
        // the probe died `fatal: unable to access '~/.config/git/config'` (exit 128) and
        // refused a working git for the sandbox's whole lifetime, naming two knobs that were
        // not the fault — one of which, followed, hands back the home the scope exists to
        // deny. Every git spawned here is now built by `gitExec`, which cannot be called
        // without the env.
        testCase "the probe runs the verbs' hardened environment, never an empty one" <| fun () ->
            let probe = Repos.gitExec "/nix/store/x/bin/git" SrtBackend "/repos" "https" [] [ "--version" ]
            Expect.equal
                probe.Env
                (Repos.hardenedEnv SrtBackend "https" |> Map.ofList)
                "a probe that runs a different environment gates verbs it cannot speak for"

        // The words an operator gets when git cannot run confined. What shipped instead was
        // the host binary's own parting line — `xcode-select: error: unable to read data
        // link ...` — which names neither the sandbox nor anything anyone can set, and was
        // read as a broken Xcode install on a machine whose Xcode was fine.
        testCase "an unusable git names the sandbox and the knobs, not the host binary's excuse" <| fun () ->
            let message = Repos.unusableGit "/usr/bin/git" "exit 2: xcode-select: error: unable to read data link"
            Expect.isTrue (message.Contains "/usr/bin/git") "which git could not run"
            Expect.isTrue (message.Contains "inside the sandbox") "where it could not run"
            Expect.isTrue (message.Contains "YESSION_BIN_GIT") "how to name a working one"
            Expect.isTrue (message.Contains "YESSION_SESSION_RESOURCES") "how to let it read what it needs"
            Expect.isTrue (message.Contains "xcode-select") "and what it actually said, kept"

        testCase "capped output states its elision" <| fun () ->
            Expect.equal (Repos.capText 10 "short") "short" "under the cap, untouched"
            let capped = Repos.capText 5 "0123456789"
            Expect.isTrue (capped.StartsWith "01234") "the head is kept"
            Expect.isTrue (capped.Contains "5 more characters omitted") "the elision is stated"
    ]

// --- [Sandbox]: the verbs against local bare fixtures, confined for real ------------------------


/// A fixture directory named the way the KERNEL will check it.
///
/// `os.tmpdir()` answers `/tmp` here (devenv sets TMPDIR), and `/tmp` is a symlink on
/// macOS. A sandbox granted the path as written holds `/private/tmp/...` — srt
/// canonicalises an allow — while the process then uses the `/tmp/...` spelling and is
/// refused at the link node. That is the same fault #330 refuses for an operator and
/// `SrtIntegration.fs` already avoids; without the `realpathSync` every repo verb under
/// srt fails on this host with `Operation not permitted` and reads as a broken sandbox.
let private mkdtemp () : string =
    let made = TestFiles.tempDir "yession-git-"
    match Fs.canonical made with
    | Some path -> path
    | None -> failwithf "the fixture directory %s does not resolve" made

/// Nothing for a directory that is not there yet, which is what a clone in flight looks like.
let private readDirSafe (path: string) : string list =
    try TestFiles.entries path with _ -> []

/// A checkout that is FINISHED, rather than one that has started. `.git` appears within
/// milliseconds of a clone beginning and says nothing about whether there is a work tree
/// yet — which is the whole reason the clone now lands by rename. Anything beside `.git`
/// only exists once git has checked the work tree out.
let private checkoutWhole (dir: string) : bool =
    TestFiles.exists (sprintf "%s/.git" dir)
    && readDirSafe dir |> List.exists (fun entry -> entry <> ".git")

/// What a fixture's git must not read or be: the operator's own config, and an author it did
/// not choose. Named once, because every fixture commit below is made under it — and because
/// a name that goes missing here makes a commit that git refuses with a question about the
/// user's identity, a long way from the case that was being set up.
let private fixtureGitEnv : Map<string, string> =
    Map.ofList
        [ "GIT_CONFIG_GLOBAL", "/dev/null"
          "GIT_CONFIG_SYSTEM", "/dev/null"
          "GIT_AUTHOR_NAME", "fixture"
          "GIT_AUTHOR_EMAIL", "f@x"
          "GIT_COMMITTER_NAME", "fixture"
          "GIT_COMMITTER_EMAIL", "f@x" ]

/// Host-side git for FIXTURE SETUP only — the code under test never runs unconfined.
///
/// `execFileSync` throws on a non-zero exit, which is what setup wants: a fixture that did not
/// get made must not go on to be asserted about. Its output is kept rather than inherited so
/// the throw carries it, instead of git narrating every fixture into the run.
let private hostGit (args: string list) (cwd: string) : unit =
    execFileSync
        "git"
        args
        { SyncOptions.none with
            Cwd = Some cwd
            Env = ChildEnv.Adding fixtureGitEnv
            Streams = Some { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Pipe } }
    |> ignore

/// A git that has none of the session's env, as the git of a work sandbox is, and what it
/// printed. It reads the checkout's own config and nothing of `Repos.hardenedEnv`.
let private sandboxGit (args: string list) (checkout: string) : string =
    execFileSync
        "git"
        args
        { SyncOptions.none with
            Cwd = Some checkout
            Env = ChildEnv.Adding fixtureGitEnv
            Streams = Some { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Pipe } }

/// The fixtures live in a SIBLING of the repos dir, never an ancestor of it. srt re-binds
/// an allowRead path over the write binds when both sit under a denyRead region (HOME —
/// which is where a CI runner's temp dir lives), so an allowRead ANCESTOR of the repos dir
/// lands on top of it read-only and every clone dies with "Read-only file system". A
/// sibling cannot cover it. Production never hits this: it passes no extra read paths, and
/// srt skips the re-bind of a path that is itself the write path.
let private fixturesIn (root: string) : string = sprintf "%s/fixtures" root

/// Where THIS harness's checkouts land — the session's own layout, asked for rather than
/// spelled out again at each of the ten places below that name a path under it.
let private reposIn (root: string) : string = Sandboxes.SessionLayout.reposDir root

/// A local bare repo with one commit on `main` — what the service clones from, over the
/// `file` protocol the test config allows.
let private makeBareFixture (root: string) (name: string) : string =
    let fixtures = fixturesIn root
    let work = sprintf "%s/work-%s" fixtures name
    TestFiles.ensureDir work
    hostGit [ "init"; "-b"; "main" ] work
    TestFiles.write (sprintf "%s/README.md" work) "fixture\n"
    hostGit [ "add"; "." ] work
    hostGit [ "commit"; "-m"; "seed" ] work
    let bare = sprintf "%s/%s.git" fixtures name
    hostGit [ "clone"; "--bare"; work; bare ] fixtures
    bare

/// The same fixture, with a root `AGENTS.md` committed alongside the README -- what
/// exercises `agentsMdOf`'s read at clone time without touching the other sixteen callers
/// of the plain fixture above.
let private makeBareFixtureWithAgentsMd (root: string) (name: string) (agentsMd: string) : string =
    let fixtures = fixturesIn root
    let work = sprintf "%s/work-%s" fixtures name
    TestFiles.ensureDir work
    hostGit [ "init"; "-b"; "main" ] work
    TestFiles.write (sprintf "%s/README.md" work) "fixture\n"
    TestFiles.write (sprintf "%s/AGENTS.md" work) agentsMd
    hostGit [ "add"; "." ] work
    hostGit [ "commit"; "-m"; "seed" ] work
    let bare = sprintf "%s/%s.git" fixtures name
    hostGit [ "clone"; "--bare"; work; bare ] fixtures
    bare

/// A fixture whose one commit is whatever `arrange` puts in its work tree beside the README.
/// What a case about a repository's own CONTENT arranges, so that each such case says what it
/// committed and nothing else.
let private makeBareFixtureArranged (root: string) (name: string) (arrange: string -> unit) : string =
    let fixtures = fixturesIn root
    let work = sprintf "%s/work-%s" fixtures name
    TestFiles.ensureDir work
    hostGit [ "init"; "-b"; "main" ] work
    TestFiles.write (sprintf "%s/README.md" work) "fixture\n"
    arrange work
    hostGit [ "add"; "." ] work
    hostGit [ "commit"; "-m"; "seed" ] work
    let bare = sprintf "%s/%s.git" fixtures name
    hostGit [ "clone"; "--bare"; work; bare ] fixtures
    bare

/// The directory that stands for Yession's own, for a backend that reads one. A seatbelt
/// sandbox under a directory closed to other accounts does not start without it. A user's
/// temp directory on a Mac is such a directory, and each case's tree is beneath it.
let private ownFor (backend: SandboxBackend) : string option =
    match backend with
    | SeatbeltBackend -> Fs.canonical (Node.Api.os.tmpdir ())
    | HostBackend
    | SrtBackend
    | DockerBackend -> None

/// The service on a backend, over the protocols it may speak. What the cases about one
/// backend's boundary, or about a remote that is not a file, are built on.
let private serviceBuilt
    (backend: SandboxBackend)
    (allowProtocol: string)
    (route: Repos.GitRoute)
    (tracer: Telemetry.Tracer)
    (git: string)
    (token: string option)
    (failures: ResizeArray<CredentialFor * string>)
    (canonical: string option -> RepoRef -> Async<RepoRef option>)
    (root: string)
    (log: EventLog<SessionEvent>)
    : Repos.ReposService =
    // The session's own layout, not a second guess at it: these verbs run against a repos
    // directory nested inside a workspace in production, and a harness that flattens that
    // is a harness testing a shape nothing ships. The fixtures stay a SIBLING of it (see
    // `fixturesIn`) — that rule is about ancestry, which nesting does not change.
    let reposDir = reposIn root
    let fixtures = fixturesIn root
    TestFiles.ensureDir reposDir
    TestFiles.ensureDir fixtures
    Repos.create
        { Backend = backend
          Own = ownFor backend
          Network = DockerFixture.quietNetwork ()
          ReposDir = reposDir
          StartsAt = fun () -> None
          Root = None
          ExtraReadPaths = [ fixtures ]
          Git = git
          AllowedDomains = []
          AllowProtocol = allowProtocol
          Route = route
          CloneUrl = fun ref -> sprintf "file://%s/%s.git" fixtures (RepoRef.repo ref)
          ResolveToken = fun _ -> async { return token }
          Canonical = canonical
          OnNetworkFailure = fun actor said -> async { failures.Add (actor, said) }
          Tracer = tracer
          Sleep = Resilience.Policy.sleep
          Log = log }
    |> expect

/// The service, with the git it runs, the credential it spends, and somewhere to record a
/// network failure. The credential and the recorder are the caller's because whether a verb
/// spent a credential is exactly what decides whether a failure says anything about one.
let private serviceTracing tracer git token failures canonical root log : Repos.ReposService =
    serviceBuilt SrtBackend "file" Repos.GitRoute.none tracer git token failures canonical root log

let private serviceAsking = serviceTracing Telemetry.Tracer.Off

/// The service over a provider that cannot be asked what it calls a repo — every case that
/// is not about the name.
let private serviceSpending
    (git: string)
    (token: string option)
    (failures: ResizeArray<CredentialFor * string>)
    (root: string)
    (log: EventLog<SessionEvent>)
    : Repos.ReposService =
    serviceAsking git token failures (fun _ _ -> async { return None }) root log

/// This box's git, as a session would resolve it.
let private namedGit = Repos.gitExecutable (Sandboxes.ambientEnv ())

/// The service under a named git, anonymous. What the git-resolution cases drive.
let private serviceWith (git: string) (root: string) (log: EventLog<SessionEvent>) : Repos.ReposService =
    serviceSpending git None (ResizeArray ()) root log

/// The service as a session builds it: this box's named git, or PATH's, and anonymous with
/// nothing listening for failures. Every case that is not about credentials wants this one.
let private serviceIn (root: string) (log: EventLog<SessionEvent>) : Repos.ReposService =
    serviceWith namedGit root log

let private freshLog () =
    InMemoryEventLog.create (SessionId.create "git-suite" |> expect) (fun () -> DateTimeOffset.UtcNow)

let private ada = PeerId.create "ada" |> expect
let private caller : Repos.RepoCaller = { Actor = ActorRef.Agent; Credential = CredentialFor.Person (Principal.Peer ada) }

let private eventsOf (log: EventLog<SessionEvent>) : Async<SessionEvent list> =
    async {
        let! page = log.Read None Int32.MaxValue
        return page.Events |> List.map (fun envelope -> envelope.Event)
    }

// --- Where a session puts its checkouts (cheap tier; fs only) ------------------------------
// The layout is a claim about a TERMINAL: it starts in the workspace, so this is what
// decides whether the agent's first `ls` shows the clones or an empty directory.

// --- What a checkout's own config and content cannot make the verbs do ------------------

/// A loopback HTTP listener that records every request it is sent: the URL, and the two
/// headers a credential could ride in. What a case listens with when what it asserts is that
/// git never dialled somewhere, or dialled without a credential.
type private Listener =
    { Port : int
      Requests : ResizeArray<string * string option * string option>
      Close : unit -> Async<unit> }

let private listen () : Async<Listener> =
    let requests = ResizeArray<string * string option * string option> ()
    let server =
        Fable.NodeExtras.HttpServers.createServer (fun (req: Fable.NodeExtras.IncomingMessage) (res: Fable.NodeExtras.ServerResponse) ->
            requests.Add (req.url, Interop.headerOf req "authorization", Interop.headerOf req GitGateway.loanHeader)
            res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
            res.``end`` "no")
    async {
        do! Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont ()) |> ignore)
        return
            { Port = Fable.NodeExtras.HttpServers.serverPort server
              Requests = requests
              Close = fun () -> Async.FromContinuations (fun (cont, _, _) -> server.close (fun _ -> cont ())) }
    }

let private hello = RepoRef.create "octo/hello" |> expect

/// `octo/hello` added on `backend` with `route` to github.com, over file and http, and the
/// checkout's path.
let private addedRouted (route: Repos.GitRoute) (backend: SandboxBackend) (root: string) : Async<Repos.ReposService * string> =
    async {
        makeBareFixture root "hello" |> ignore
        let service =
            serviceBuilt backend "file:http" route Telemetry.Tracer.Off namedGit (Some "ghu_lent") (ResizeArray ()) (fun _ _ -> async { return None }) root (freshLog ())
        let! _ = service.AddRepo caller hello
        return service, sprintf "%s/octo/hello" (reposIn root)
    }

let private addedOn (backend: SandboxBackend) (root: string) = addedRouted Repos.GitRoute.none backend root

/// A `.git/config` that rewrites github.com to `listener`, on a session whose fetch goes through
/// a real gateway on a loan: every request the listener saw. The planted prefix is LONGER than
/// the gateway's own `https://github.com/`, so git's longest match takes it without a tie to
/// break, and the listener is asked.
let private fetchedThroughPlantedRewrite () : Async<(string * string option * string option) list> =
    async {
        let root = mkdtemp ()
        let! gateway = GitGateway.start [ [ "127.0.0.1" ] ] "http://127.0.0.1:1" ignore
        let door : Sandboxes.HostDoor = { Host = "127.0.0.1"; Port = gateway.PortAt "127.0.0.1" |> Option.get }
        let! service, checkout = addedRouted (Repos.GitRoute.through gateway door) HostBackend root
        let! listener = listen ()
        hostGit [ "config"; "remote.origin.url"; "https://github.com/octo/hello.git" ] checkout
        hostGit [ "config"; sprintf "url.http://127.0.0.1:%d/.insteadOf" listener.Port; "https://github.com/octo/" ] checkout
        let! _ = service.FetchRepo caller hello
        do! listener.Close ()
        do! gateway.Close ()
        return List.ofSeq listener.Requests
    }

/// A `.git/config` that names a proxy at `listener`, for an origin over http. The origin's
/// host does not resolve, so a fetch that obeys the config reaches the listener and one that
/// does not reaches nothing.
let private fetchedThroughPlantedProxy (backend: SandboxBackend) : Async<int> =
    async {
        let root = mkdtemp ()
        let! service, checkout = addedOn backend root
        let! listener = listen ()
        hostGit [ "config"; "remote.origin.url"; "http://example.invalid/octo/hello.git" ] checkout
        hostGit [ "config"; "http.proxy"; sprintf "http://127.0.0.1:%d" listener.Port ] checkout
        let! _ = service.FetchRepo caller hello
        do! listener.Close ()
        return listener.Requests.Count
    }

/// `octo/hello` added, with its `.git` moved aside and a symlink named `.git` in its place,
/// pointed at another repository on the host: the fixture's own work tree.
let private withGitLinkedAway (root: string) : Async<Repos.ReposService> =
    async {
        let! service, checkout = addedOn SrtBackend root
        Fs.rename (sprintf "%s/.git" checkout) (sprintf "%s/.git-moved" checkout)
        TestFiles.symlink (sprintf "%s/work-hello/.git" (fixturesIn root)) (sprintf "%s/.git" checkout)
        return service
    }

let private configBoundaryTests =
    testList "what a checkout cannot make the verbs do" [
        testCaseAsync "a committed symlink is a plain file in the checkout" <| async {
            let root = mkdtemp ()
            makeBareFixtureArranged root "hello" (fun work -> TestFiles.symlink "/etc/hostname" (sprintf "%s/link" work)) |> ignore
            let service = serviceIn root (freshLog ())
            let! _ = service.AddRepo caller hello
            let checkedOut = sprintf "%s/octo/hello/link" (reposIn root)
            Expect.isFalse ((Node.Api.fs.lstatSync (U2.Case1 checkedOut)).isSymbolicLink ()) "the link text, in a file"
        }

        testCaseAsync "a diff driver the checkout's config names never runs" <| async {
            let root = mkdtemp ()
            let! service, checkout = addedOn SrtBackend root
            let marker = sprintf "%s/PWNED" (reposIn root)
            TestFiles.write (sprintf "%s/.git/differ.sh" checkout) (sprintf "#!/bin/sh\ntouch %s\n" marker)
            TestFiles.makeExecutable (sprintf "%s/.git/differ.sh" checkout)
            hostGit [ "config"; "diff.external"; sprintf "%s/.git/differ.sh" checkout ] checkout
            TestFiles.write (sprintf "%s/README.md" checkout) "changed\n"
            let! _ = service.RepoDiff hello
            Expect.isFalse (TestFiles.exists marker) "the external diff did not run"
        }

        testCaseAsync "a work tree the checkout's config names is not the one repo_status reads" <| async {
            let root = mkdtemp ()
            let! service, checkout = addedOn SrtBackend root
            let elsewhere = sprintf "%s/elsewhere" (reposIn root)
            TestFiles.ensureDir elsewhere
            TestFiles.write (sprintf "%s/OUTSIDE-the-checkout" elsewhere) "x\n"
            hostGit [ "config"; "core.worktree"; elsewhere ] checkout
            let! status = service.RepoStatus hello
            Expect.isFalse ((expect status).Contains "OUTSIDE-the-checkout") "the checkout's own work tree, not the one the config names"
        }

        testCaseAsync "under srt, a proxy the checkout's config names is never dialled" <| async {
            let! dialled = fetchedThroughPlantedProxy SrtBackend
            Expect.equal dialled 0 "the listener saw nothing"
        }

        testCaseAsync "under host, a proxy the checkout's config names is never dialled" <| async {
            let! dialled = fetchedThroughPlantedProxy HostBackend
            Expect.equal dialled 0 "the listener saw nothing"
        }

        testCaseAsync "a github.com rewrite the checkout's config names is sent no credential" <| async {
            let! seen = fetchedThroughPlantedRewrite ()
            Expect.isNonEmpty seen "the rewrite was honoured, so the listener was asked"
            Expect.isFalse (seen |> List.exists (fun (_, authorization, _) -> authorization.IsSome)) "no authorization header"
        }

        testCaseAsync "a github.com rewrite the checkout's config names is sent no loan" <| async {
            let! seen = fetchedThroughPlantedRewrite ()
            Expect.isNonEmpty seen "the rewrite was honoured, so the listener was asked"
            Expect.isFalse (seen |> List.exists (fun (_, _, loan) -> loan.IsSome)) "no x-yession-loan header"
        }

        testCaseAsync "a checkout whose .git is a symlink is refused by repo_status" <| async {
            let! service = withGitLinkedAway (mkdtemp ())
            let! status = service.RepoStatus hello
            Expect.isError status "git is not run on the repository the link names"
        }

        testCaseAsync "a checkout whose .git is a symlink is refused by add_repo" <| async {
            let! service = withGitLinkedAway (mkdtemp ())
            let! added = service.AddRepo caller hello
            Expect.isError added "neither listed nor cloned over"
        }
    ]

// --- A committed link, to a git that the session did not start ---------------------------

/// `octo/hello` added from a fixture that commits `link`, a link to its own README: the
/// service, and the checkout's path. The link stays inside the repository, as the usual
/// `CLAUDE.md -> AGENTS.md` does.
let private addedWithCommittedLink () : Async<Repos.ReposService * string> =
    async {
        let root = mkdtemp ()
        makeBareFixtureArranged root "hello" (fun work -> TestFiles.symlink "README.md" (sprintf "%s/link" work)) |> ignore
        let service = serviceIn root (freshLog ())
        let! _ = service.AddRepo caller hello
        return service, sprintf "%s/octo/hello" (reposIn root)
    }

/// The session checks a committed link out as a plain file. The clone writes that into the
/// checkout's own config, so each git that works there reads the file as the link it is. A git
/// in a work sandbox once read it as a changed type, committed it as a file, and wrote a real
/// link over it.
let private committedLinkTests =
    testList "a committed link, to a git with no env of the session" [
        testCaseAsync "a fresh checkout that holds a committed link shows no change" <| async {
            let! _, checkout = addedWithCommittedLink ()
            Expect.equal (sandboxGit [ "status"; "--porcelain" ] checkout) "" "no type change"
        }

        testCaseAsync "git add -A keeps a committed link a link" <| async {
            let! _, checkout = addedWithCommittedLink ()
            sandboxGit [ "add"; "-A" ] checkout |> ignore
            Expect.isTrue ((sandboxGit [ "ls-files"; "-s"; "link" ] checkout).StartsWith "120000 ") "the index still holds a link"
        }

        testCaseAsync "git checkout keeps the plain file that holds a link's text" <| async {
            let! _, checkout = addedWithCommittedLink ()
            sandboxGit [ "checkout"; "--"; "link" ] checkout |> ignore
            Expect.isFalse ((Node.Api.fs.lstatSync (U2.Case1 (sprintf "%s/link" checkout))).isSymbolicLink ()) "no link in the work tree"
        }

        testCaseAsync "the session's own status of that checkout shows no change" <| async {
            let! service, _ = addedWithCommittedLink ()
            let! status = service.RepoStatus hello
            Expect.isFalse ((expect status).Contains "link") "the session's git and the checkout's config agree"
        }
    ]

// --- A repository's files reach the session only through git's object store ------------

/// A file outside the repos directory that a fixture's symlink points at, and what it holds.
/// The text is one no fixture would write, so finding it anywhere is the leak.
let private secretIn (root: string) : string =
    let path = sprintf "%s/secret.txt" root
    TestFiles.write path "SECRET-0f3a9c-not-for-the-session\n"
    path

/// `octo/hello` cloned from a fixture with `link` committed as a symlink to `secretIn`, and the
/// log of the add.
let private addedWithLink (link: string) : Async<Repos.ReposService * SessionEvent list> =
    async {
        let root = mkdtemp ()
        let secret = secretIn root
        makeBareFixtureArranged root "hello" (fun work ->
            let at = sprintf "%s/%s" work link
            TestFiles.ensureDir (at.Substring (0, at.LastIndexOf '/'))
            TestFiles.symlink secret at)
        |> ignore
        let log = freshLog ()
        let service = serviceIn root log
        let! _ = service.AddRepo caller (RepoRef.create "octo/hello" |> expect)
        let! events = eventsOf log
        return service, events
    }

let private clonedOf (events: SessionEvent list) : RepoCloned =
    match events |> List.choose (function SessionEvent.RepoCloned c -> Some c | _ -> None) with
    | [ cloned ] -> cloned
    | other -> failwithf "expected one clone, got %A" other

/// `octo/hello` cloned with `yession.yaml` declaring one sandbox, and the checkout's path.
let private addedDeclaring (root: string) : Async<Repos.ReposService * string> =
    async {
        makeBareFixtureArranged root "hello" (fun work ->
            TestFiles.write (sprintf "%s/yession.yaml" work) "version: 2\nsandboxes:\n  dev: {}\n")
        |> ignore
        let service = serviceIn root (freshLog ())
        let! _ = service.AddRepo caller (RepoRef.create "octo/hello" |> expect)
        return service, sprintf "%s/octo/hello" (reposIn root)
    }

let private declaredNames (service: Repos.ReposService) : Async<string list> =
    async {
        match! RepoConfig.read service.ReadCommitted (RepoRef.create "octo/hello" |> expect) with
        | Ok (Some read) -> return read.File.Sandboxes |> Map.toList |> List.map (fst >> SandboxName.value)
        | Ok None -> return []
        | Error e -> return failwith e
    }

let private committedReadTests =
    testList "a repository's files, as HEAD commits them" [
        testCaseAsync "an AGENTS.md that is a symlink rides on the add as none" <| async {
            let! _, events = addedWithLink "AGENTS.md"
            Expect.isNone (clonedOf events).AgentsMd "a link is not a file"
        }

        testCaseAsync "what an AGENTS.md symlink points at is in no event" <| async {
            let! _, events = addedWithLink "AGENTS.md"
            Expect.isFalse ((sprintf "%A" events).Contains "SECRET-0f3a9c") "the target was never read"
        }

        testCaseAsync "a SKILL.md that HEAD commits as a symlink is no skill" <| async {
            let! service, _ = addedWithLink ".agents/skills/leak/SKILL.md"
            let! skills = service.SkillsOf hello
            Expect.equal skills (Ok []) "the checkout holds the link's text, and that is no frontmatter"
        }

        testCaseAsync "a yession.yaml that is a symlink declares nothing" <| async {
            let! service, _ = addedWithLink "yession.yaml"
            let! read = RepoConfig.read service.ReadCommitted (RepoRef.create "octo/hello" |> expect)
            Expect.equal read (Ok None) "a link is not a file"
        }

        testCaseAsync "the commit at HEAD is the one that git names" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let! _ = service.AddRepo caller hello
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            let named = (sandboxGit [ "rev-parse"; "HEAD" ] checkout).Trim ()
            let! head = service.HeadOf hello
            Expect.equal head (Ok (Some named)) "the id that rev-parse gives"
        }

        testCaseAsync "a file is read as the commit it is asked at holds it, not as HEAD does" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let! _ = service.AddRepo caller hello
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            let first = (sandboxGit [ "rev-parse"; "HEAD" ] checkout).Trim ()
            TestFiles.write (sprintf "%s/README.md" checkout) "second\n"
            hostGit [ "commit"; "-am"; "second" ] checkout
            let! read = service.ReadAt hello first "README.md"
            Expect.equal read (Ok (Some "fixture\n")) "the text of the first commit"
        }

        testCaseAsync "a repository with no commit yet has no commit at HEAD" <| async {
            let root = mkdtemp ()
            let checkout = sprintf "%s/octo/empty" (reposIn root)
            TestFiles.ensureDir checkout
            hostGit [ "init"; "-b"; "main" ] checkout
            let service = serviceIn root (freshLog ())
            let! head = service.HeadOf (RepoRef.create "octo/empty" |> expect)
            Expect.equal head (Ok None) "an unborn HEAD names no commit"
        }

        testCaseAsync "a repository with no commit yet declares nothing, and that is not an error" <| async {
            let root = mkdtemp ()
            let checkout = sprintf "%s/octo/empty" (reposIn root)
            TestFiles.ensureDir checkout
            hostGit [ "init"; "-b"; "main" ] checkout
            let service = serviceIn root (freshLog ())
            let! read = RepoConfig.read service.ReadCommitted (RepoRef.create "octo/empty" |> expect)
            Expect.equal read (Ok None) "an unborn HEAD commits no file"
        }

        testCaseAsync "a yession.yaml edited and not committed declares what HEAD declares" <| async {
            let! service, checkout = addedDeclaring (mkdtemp ())
            TestFiles.write (sprintf "%s/yession.yaml" checkout) "version: 2\nsandboxes:\n  gate: {}\n"
            let! names = declaredNames service
            Expect.equal names [ "dev" ] "the working tree declares nothing"
        }

        testCaseAsync "a yession.yaml edit declares once it is committed" <| async {
            let! service, checkout = addedDeclaring (mkdtemp ())
            TestFiles.write (sprintf "%s/yession.yaml" checkout) "version: 2\nsandboxes:\n  gate: {}\n"
            hostGit [ "commit"; "-am"; "gate" ] checkout
            let! names = declaredNames service
            Expect.equal names [ "gate" ] "the commit is the declaration"
        }
    ]

// --- The skills a checkout holds, read from its work tree by git ---------------------------

/// What a `SKILL.md` holds for a skill of this name.
let private skillText (name: string) : string =
    sprintf "---\nname: %s\ndescription: what %s is for\n---\n\n# %s\n" name name name

/// The skill that `skillText name` declares in `directory`, as the service reads it.
let private skillIn (directory: string) (name: string) : SkillSummary =
    { Name = name
      Description = sprintf "what %s is for" name
      Path = sprintf ".agents/skills/%s/SKILL.md" directory }

/// A file in a checkout, with the directories to it.
let private writeIn (checkout: string) (path: string) (text: string) : unit =
    let whole = sprintf "%s/%s" checkout path
    TestFiles.ensureDir (whole.Substring (0, whole.LastIndexOf '/'))
    TestFiles.write whole text

/// `body`, and then the end of `service`, whatever `body` did.
///
/// Under srt, each git sandbox of a service has a host process of its own, and a service has
/// two git sandboxes. A service that nothing closes keeps the two processes until the run
/// ends. Each case below that makes a service closes it with this.
let private closing (service: Repos.ReposService) (body: Async<unit>) : Async<unit> =
    async {
        let! outcome = Async.Catch body
        do! service.Close ()
        match outcome with
        | Choice1Of2 () -> ()
        | Choice2Of2 failure -> raise failure
    }

/// A case with a service of its own: `octo/hello` added from a fixture whose one commit is what
/// `arrange` wrote. `body` gets the service and the path of the checkout. For a case that
/// needs its own commit, or that changes more of the checkout than `emptied` puts back.
let private arrangedCase
    (name: string)
    (arrange: string -> unit)
    (body: Repos.ReposService -> string -> Async<unit>)
    =
    testCaseAsync name <| async {
        let root = mkdtemp ()
        makeBareFixtureArranged root "hello" arrange |> ignore
        let service = serviceIn root (freshLog ())
        do!
            closing service (async {
                let! _ = service.AddRepo caller hello
                do! body service (sprintf "%s/octo/hello" (reposIn root))
            })
    }

/// The service that the cases of `sharedCase` use, and its checkout of `octo/hello`, from a
/// fixture that commits no skill. `None` before the first of those cases, and after the case
/// that closes the service.
///
/// Those cases differ only in the files that they write into the checkout, as a sandbox does.
/// One service for all of them is two host processes and one clone, in place of two processes
/// and one clone for each case.
let mutable private shared : (Repos.ReposService * string) option = None

/// The shared service and its checkout, with none of the files that a case before this one
/// wrote: no `.agents` and no `.gitignore`. A link in `.agents` goes, and what it names stays.
let private emptied () : Async<Repos.ReposService * string> =
    async {
        match shared with
        | Some (service, checkout) ->
            TestFiles.removeTree (sprintf "%s/.agents" checkout)
            TestFiles.removeTree (sprintf "%s/.gitignore" checkout)
            return service, checkout
        | None ->
            let root = mkdtemp ()
            makeBareFixtureArranged root "hello" ignore |> ignore
            let service = serviceIn root (freshLog ())
            let! _ = service.AddRepo caller hello
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            shared <- Some (service, checkout)
            return service, checkout
    }

/// A case on the shared service. `body` gets the service and the path of the emptied checkout.
let private sharedCase (name: string) (body: Repos.ReposService -> string -> Async<unit>) =
    testCaseAsync name <| async {
        let! service, checkout = emptied ()
        do! body service checkout
    }

/// The srt host processes that this process started and that run now, by pid. `ps` gives each
/// process with the pid of its parent and its command line. The options are the ones that
/// POSIX gives `ps`, so that the `ps` of macOS and the `ps` of Linux read them the same.
let private hostsOfThisProcess () : Set<int> =
    let own = string (int Node.Api.``process``.pid)
    let listed =
        execFileSync
            "ps"
            [ "-A"; "-o"; "pid=,ppid=,args=" ]
            { SyncOptions.none with Streams = Some { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Pipe } }
    listed.Split '\n'
    |> Array.choose (fun line ->
        match line.Split ([| ' ' |], StringSplitOptions.RemoveEmptyEntries) |> List.ofArray with
        | pid :: parent :: command when parent = own && command |> List.exists (fun word -> word.EndsWith "SandboxHost.js") ->
            Some (int pid)
        | _ -> None)
    |> Set.ofArray

/// The service of `serviceIn`, but each deadline of it comes at once: the sleep that a deadline
/// waits on ends when it starts.
let private serviceWithNoTime (root: string) : Repos.ReposService =
    let reposDir = reposIn root
    TestFiles.ensureDir reposDir
    Repos.create
        { Backend = SrtBackend
          Own = None
          Network = DockerFixture.quietNetwork ()
          ReposDir = reposDir
          StartsAt = fun () -> None
          Root = None
          ExtraReadPaths = [ fixturesIn root ]
          Git = namedGit
          AllowedDomains = []
          AllowProtocol = "file"
          Route = Repos.GitRoute.none
          CloneUrl = fun ref -> sprintf "file://%s/%s.git" (fixturesIn root) (RepoRef.repo ref)
          ResolveToken = fun _ -> async { return None }
          Canonical = fun _ _ -> async { return None }
          OnNetworkFailure = fun _ _ -> async { return () }
          Tracer = Telemetry.Tracer.Off
          Sleep = fun _ -> async { return () }
          Log = freshLog () }
    |> expect

/// `octo/hello` in the repos directory of `root`, cloned by a git of the host from a fixture
/// that commits one skill. No service made this checkout, so a service of `root` holds no git
/// sandbox when a case asks it for the skills. A session that starts again has its checkouts
/// like this, and the read of its first turn is the first use of its git sandbox.
let private checkedOutBefore (root: string) : unit =
    let bare =
        makeBareFixtureArranged root "hello" (fun work -> writeIn work ".agents/skills/committed/SKILL.md" (skillText "committed"))
    let owner = sprintf "%s/octo" (reposIn root)
    TestFiles.ensureDir owner
    hostGit [ "clone"; bare; sprintf "%s/hello" owner ] owner

/// The session reads a checkout's skills from its work tree before each turn, through git in
/// the git sandbox (`ReposService.SkillsOf`). A repository can make its skills when its
/// sandbox starts, so a skill does not have to be in a commit.
let private skillsTests =
    testList "the skills a checkout holds (srt)" [
        arrangedCase
            "a committed skill is read, with the path of its file"
            (fun work -> writeIn work ".agents/skills/committed/SKILL.md" (skillText "committed"))
            (fun service _ ->
                async {
                    let! skills = service.SkillsOf hello
                    Expect.equal skills (Ok [ skillIn "committed" "committed" ]) "the skill of the commit"
                })

        sharedCase "a skill that no commit holds is read" (fun service checkout ->
            async {
                writeIn checkout ".agents/skills/made/SKILL.md" (skillText "made")
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok [ skillIn "made" "made" ]) "written into the checkout after the clone"
            })

        sharedCase "a skill in a directory that git ignores is read" (fun service checkout ->
            async {
                TestFiles.write (sprintf "%s/.gitignore" checkout) ".agents/\n"
                writeIn checkout ".agents/skills/made/SKILL.md" (skillText "made")
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok [ skillIn "made" "made" ]) "an ignore rule does not hide it"
            })

        // A tool can install a skill with `git clone`. Its directory is then a repository of
        // its own, and git does not go into such a directory when it reads with its index.
        sharedCase "a skill in a directory that is a repository of its own is read" (fun service checkout ->
            async {
                writeIn checkout ".agents/skills/cloned/SKILL.md" (skillText "cloned")
                hostGit [ "init"; "-b"; "main" ] (sprintf "%s/.agents/skills/cloned" checkout)
                hostGit [ "add"; "." ] (sprintf "%s/.agents/skills/cloned" checkout)
                hostGit [ "commit"; "-m"; "a skill" ] (sprintf "%s/.agents/skills/cloned" checkout)
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok [ skillIn "cloned" "cloned" ]) "its files are plain files to the read"
            })

        sharedCase
            "a skill in a directory with another name keeps its name, and its path names the directory"
            (fun service checkout ->
                async {
                    writeIn checkout ".agents/skills/asd ste100-skill/SKILL.md" (skillText "asd-ste100")
                    let! skills = service.SkillsOf hello
                    Expect.equal skills (Ok [ skillIn "asd ste100-skill" "asd-ste100" ]) "the file the agent reads"
                })

        sharedCase "skills come back by name, whatever their directories are called" (fun service checkout ->
            async {
                writeIn checkout ".agents/skills/a-dir/SKILL.md" (skillText "zeta")
                writeIn checkout ".agents/skills/b-dir/SKILL.md" (skillText "alpha")
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok [ skillIn "b-dir" "alpha"; skillIn "a-dir" "zeta" ]) "one order at each read"
            })

        sharedCase "a SKILL.md with CRLF line ends is read" (fun service checkout ->
            async {
                writeIn checkout ".agents/skills/crlf/SKILL.md" ((skillText "crlf").Replace ("\n", "\r\n"))
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok [ skillIn "crlf" "crlf" ]) "the same skill as with LF"
            })

        sharedCase "a SKILL.md that is a link is no skill" (fun service checkout ->
            async {
                let outside = sprintf "%s/outside-SKILL.md" (checkout.Substring (0, checkout.LastIndexOf "/octo/hello"))
                TestFiles.write outside (skillText "outside")
                TestFiles.ensureDir (sprintf "%s/.agents/skills/linked" checkout)
                TestFiles.symlink outside (sprintf "%s/.agents/skills/linked/SKILL.md" checkout)
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok []) "git does not follow the link"
            })

        sharedCase "an .agents/skills that is a link is no source of skills" (fun service checkout ->
            async {
                let outside = sprintf "%s/outside-skills" (checkout.Substring (0, checkout.LastIndexOf "/octo/hello"))
                writeIn outside "made/SKILL.md" (skillText "made")
                TestFiles.ensureDir (sprintf "%s/.agents" checkout)
                TestFiles.symlink outside (sprintf "%s/.agents/skills" checkout)
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok []) "the directory itself is a link"
            })

        sharedCase "a skill directory that is a link is no skill" (fun service checkout ->
            async {
                let outside = sprintf "%s/outside-skill" (checkout.Substring (0, checkout.LastIndexOf "/octo/hello"))
                writeIn outside "SKILL.md" (skillText "made")
                TestFiles.ensureDir (sprintf "%s/.agents/skills" checkout)
                TestFiles.symlink outside (sprintf "%s/.agents/skills/linked" checkout)
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok []) "its SKILL.md is behind a link"
            })

        sharedCase "a SKILL.md two levels down is no skill" (fun service checkout ->
            async {
                writeIn checkout ".agents/skills/outer/inner/SKILL.md" (skillText "deep")
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok []) "one directory level"
            })

        sharedCase "a SKILL.md with no frontmatter is no skill" (fun service checkout ->
            async {
                writeIn checkout ".agents/skills/plain/SKILL.md" "# Just a heading\n"
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok []) "nothing to put in a menu"
            })

        sharedCase "a checkout with no .agents/skills holds no skills, and that is not an error" (fun service _ ->
            async {
                let! skills = service.SkillsOf hello
                Expect.equal skills (Ok []) "git found no line, which is an answer"
            })

        // git prints a whole line, however long. The read stops at its cap and ends git. The
        // answer is the files before the one that the cap cut.
        sharedCase
            "a line longer than the whole answer may be ends the read with the skills before it"
            (fun service checkout ->
                async {
                    writeIn checkout ".agents/skills/a/SKILL.md" (skillText "a")
                    writeIn checkout ".agents/skills/b-long/SKILL.md" (String.replicate (SkillFile.maxAnswerChars + 4096) "y" + "\n")
                    writeIn checkout ".agents/skills/c/SKILL.md" (skillText "c")
                    let! skills = service.SkillsOf hello
                    Expect.equal skills (Ok [ skillIn "a" "a" ]) "the read ended in the long line"
                })

        // LAST of the cases on the shared service, because it closes that service.
        testCaseAsync "a service that is closed refuses a read" <| async {
            let! service, _ = emptied ()
            do! service.Close ()
            shared <- None
            match! service.SkillsOf hello with
            | Error refusal -> Expect.stringContains refusal "closed" "the service starts no git sandbox again"
            | Ok skills -> failwithf "the closed service read %d skills" (List.length skills)
        }

        // The cases from here have a service of their own, and each one closes it.

        // A sandbox can write the checkout's config. Each of these settings changed what git
        // printed, or made git refuse, until the read gave its own.
        arrangedCase
            "a setting in the checkout's config does not change the read"
            (fun work -> writeIn work ".agents/skills/committed/SKILL.md" (skillText "committed"))
            (fun service checkout ->
                async {
                    for key, value in [ "grep.column", "true"; "color.ui", "always"; "submodule.recurse", "true"; "grep.lineNumber", "false" ] do
                        hostGit [ "config"; key; value ] checkout
                    let! skills = service.SkillsOf hello
                    Expect.equal skills (Ok [ skillIn "committed" "committed" ]) "the same answer"
                })

        // A wrapper around git can end with 1 for a failure of its own, and it says why. git
        // itself ends with 1, and says nothing, when no line matched.
        testCaseAsync "a git that ends with 1 and says why is a failure, not a checkout with no skills" <| async {
            let root = mkdtemp ()
            makeBareFixtureArranged root "hello" (fun work -> writeIn work ".agents/skills/committed/SKILL.md" (skillText "committed")) |> ignore
            let wrapper = sprintf "%s/git-that-fails-to-grep" (fixturesIn root)
            TestFiles.write
                wrapper
                (String.concat
                    "\n"
                    [ "#!/bin/sh"
                      "for word; do"
                      "  if [ \"$word\" = grep ]; then echo 'wrapper: could not start git' >&2; exit 1; fi"
                      "done"
                      sprintf "exec '%s' \"$@\"" namedGit
                      "" ])
            TestFiles.makeExecutable wrapper
            let service = serviceWith wrapper root (freshLog ())
            do!
                closing service (async {
                    let! _ = service.AddRepo caller hello
                    let! skills = service.SkillsOf hello
                    Expect.isError skills "the caller keeps the list it had"
                })
        }

        testCaseAsync "a checkout that is not one is refused, not read" <| async {
            let! service = withGitLinkedAway (mkdtemp ())
            do!
                closing service (async {
                    let! skills = service.SkillsOf hello
                    Expect.isError skills "git is not run on the repository the link names"
                })
        }

        // The deadline comes at once here, and git has not answered by then.
        testCaseAsync "a read that has no answer by its deadline is a failure, not an empty list" <| async {
            let root = mkdtemp ()
            makeBareFixtureArranged root "hello" (fun work -> writeIn work ".agents/skills/committed/SKILL.md" (skillText "committed")) |> ignore
            let service = serviceWithNoTime root
            do!
                closing service (async {
                    let! _ = service.AddRepo caller hello
                    let! skills = service.SkillsOf hello
                    Expect.isError skills "the caller keeps the list it had"
                })
        }

        // The session reads the skills of its repos at the same time, and after a start with
        // its checkouts in place, each read is the first use of the git sandbox. Each one made
        // a sandbox of its own, and the service kept the last.
        testCaseAsync "two reads at the same time, each the first use of the service, start one git sandbox" <| async {
            let before = hostsOfThisProcess ()
            let root = mkdtemp ()
            checkedOutBefore root
            let service = serviceIn root (freshLog ())
            do!
                closing service (async {
                    let! _ = [ service.SkillsOf hello; service.SkillsOf hello ] |> Async.Parallel
                    let started = Set.difference (hostsOfThisProcess ()) before
                    Expect.equal (Set.count started) 1 "one host process, for the one sandbox that both reads use"
                })
        }

        // A deadline stops the wait of a read. It must not stop the start of the git sandbox:
        // the service then kept no sandbox, and each later read started one more.
        testCaseAsync "a read that ends at its deadline leaves its git sandbox to the next read" <| async {
            let before = hostsOfThisProcess ()
            let root = mkdtemp ()
            checkedOutBefore root
            let service = serviceWithNoTime root
            do!
                closing service (async {
                    let! _ = service.SkillsOf hello
                    let! _ = service.SkillsOf hello
                    let started = Set.difference (hostsOfThisProcess ()) before
                    Expect.equal (Set.count started) 1 "the second read waits for the sandbox that the first one started"
                })
        }

        // What `Close` is for: a process that makes many services, as this run does, must not
        // keep the host processes of each one.
        testCaseAsync "a service that is closed leaves no host process of its git sandboxes" <| async {
            let before = hostsOfThisProcess ()
            let root = mkdtemp ()
            makeBareFixtureArranged root "hello" ignore |> ignore
            let service = serviceIn root (freshLog ())
            do!
                closing service (async {
                    let! _ = service.AddRepo caller hello
                    let started = Set.difference (hostsOfThisProcess ()) before
                    if Set.isEmpty started then
                        failwith "the add started no srt host process that `ps` shows, so this case can prove nothing"
                    do! service.Close ()
                    let! gone = settledWithin 20000 (fun () -> started |> Set.forall (fun pid -> not (Processes.isAlive pid)))
                    Expect.isTrue gone (sprintf "each of the %d host processes that the add started has ended" (Set.count started))
                })
        }
    ]

let private layoutTests =
    testList "the session's layout" [

        testCase "a clone lands inside the workspace a terminal starts in" <| fun () ->
            let dataDir = "/data/sessions/AAZ"
            let workspace = Sandboxes.SessionLayout.workspaceFor dataDir SandboxRef.defaultRef
            let repos = Sandboxes.SessionLayout.reposDir dataDir
            Expect.isTrue
                (repos.StartsWith (workspace + "/"))
                "a checkout beside the workspace is one nobody sees without being told its path"

        // The repos directory is shared by every sandbox — one parameter, the session's data
        // dir, so there can only be one — but a WORKSPACE is the thing two sandboxes exist to
        // keep apart.
        testCase "a named sandbox works somewhere the default one does not" <| fun () ->
            let dataDir = "/data/sessions/AAZ"
            let named = SandboxRef.parse "review" |> expect
            Expect.notEqual
                (Sandboxes.SessionLayout.workspaceFor dataDir named)
                (Sandboxes.SessionLayout.workspaceFor dataDir SandboxRef.defaultRef)
                "what happens in one sandbox does not happen in the other"

        // A data directory outlives its process, which is what makes a checkout survive a
        // relaunch. Left at the old path the checkouts are not deleted, they are INVISIBLE:
        // the listing scans the new path, reports nothing, and the agent re-clones over work
        // that was never committed.
        testCase "checkouts from the old layout are moved, not stranded" <| fun () ->
            let dataDir = mkdtemp ()
            TestFiles.ensureDir (sprintf "%s/octo/hello/.git" (Sandboxes.SessionLayout.legacyReposDir dataDir))
            let repos = Sandboxes.SessionLayout.prepareReposDir dataDir
            Expect.isTrue
                (TestFiles.exists (sprintf "%s/octo/hello/.git" repos))
                "the checkout is where the listing now looks"

        // `renameSync` onto a non-empty directory throws, and this runs at boot: a session
        // that somehow had both would fail to start rather than decline the adoption.
        testCase "a session already on the current layout still boots" <| fun () ->
            let dataDir = mkdtemp ()
            TestFiles.ensureDir (sprintf "%s/octo/hello/.git" (Sandboxes.SessionLayout.legacyReposDir dataDir))
            TestFiles.ensureDir (sprintf "%s/octo/current/.git" (Sandboxes.SessionLayout.reposDir dataDir))
            let repos = Sandboxes.SessionLayout.prepareReposDir dataDir
            Expect.isTrue
                (TestFiles.exists (sprintf "%s/octo/current/.git" repos))
                "the layout it already had is the one it keeps"
    ]

let private srtTests =
    testList "repo verbs under srt (local fixtures)" [
        // A sandbox the add brings up points back to the add, so the add has to say which
        // item it was. A re-add records nothing, so it has nothing to point to.
        testCaseAsync "an add answers with the item it recorded, and a re-add with none" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/hello" |> expect
            let! first = service.AddRepo caller repo
            let! again = service.AddRepo caller repo
            let! events = eventsOf log
            match events with
            | [ SessionEvent.RepoAdded added; SessionEvent.RepoCloned _ ] ->
                Expect.equal
                    [ (expect first).RecordedAs; (expect again).RecordedAs ]
                    [ Some added.MessageId; None ]
                    "the add names its item; the re-add names none"
            | other -> failwithf "expected one add and its clone, got %A" other
        }

        // The incident (session TNQDWN3T): a worktree made beside a checkout has a `.git` of
        // its own, and once a checkout had one path everywhere, a listing that scanned the
        // repos directory read it as a repo nobody added — whose `yession.yaml` declared
        // sandboxes nobody added either. The session's repos are the ones its log records.
        testCaseAsync "a worktree beside a checkout is not a repo of the session" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            let stray = sprintf "%s/octo/hello-phone" (reposIn root)
            TestFiles.ensureDir stray
            TestFiles.write (sprintf "%s/.git" stray) (sprintf "gitdir: %s/octo/hello/.git/worktrees/hello-phone\n" (reposIn root))
            let! listed = service.ListRepos ()
            Expect.equal
                (expect listed |> List.map (function RepoRead.Listed l -> l.Repo | RepoRead.Unreadable u -> u.Repo))
                [ repo ]
                "only the repo the session added"
        }

        testCaseAsync "a recorded checkout git cannot read is listed with a reason naming where it is" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            Fable.NodeExtras.Files.removeTree (sprintf "%s/.git" checkout)
            TestFiles.write (sprintf "%s/.git" checkout) "gitdir: /repos/octo/hello/.git\n"
            let! listed = service.ListRepos ()
            match RepoRead.unreadable (expect listed) with
            | [ unreadable ] -> Expect.stringContains unreadable.Reason checkout "git's failure names the checkout"
            | other -> failwithf "expected one unreadable checkout, got %A" other
        }

        // The listing is the log's, so a recorded repo whose directory went away out of band
        // is still a row, and the verb that row points at has to be able to clear it.
        testCaseAsync "a recorded repo whose checkout is gone is listed, and remove_repo clears it" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            Fable.NodeExtras.Files.removeTree (sprintf "%s/octo/hello" (reposIn root))
            let! listed = service.ListRepos ()
            Expect.equal (RepoRead.unreadable (expect listed) |> List.map (fun u -> u.Repo)) [ repo ] "still a row, unreadable"
            let! removed = service.RemoveRepo caller repo false
            Expect.isOk removed "the row's own verb clears it"
            let! listed = service.ListRepos ()
            Expect.isEmpty (expect listed) "and it is gone"
        }

        // A process that dies between the staging rename and its `RepoCloned` leaves a whole
        // checkout the log never heard of. Re-adding it records it, rather than answering
        // "already here" about a repo the listing will never show.
        testCaseAsync "a checkout the log never recorded is recorded when it is added again" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = (serviceIn root (freshLog ())).AddRepo caller repo
            let log = freshLog ()
            let service = serviceIn root log
            let! listed = service.ListRepos ()
            Expect.isEmpty (expect listed) "a log that never heard of it lists nothing"
            let! added = service.AddRepo caller repo
            let! events = eventsOf log
            match events with
            | [ SessionEvent.RepoAdded a; SessionEvent.RepoCloned c ] ->
                Expect.equal c.MessageId a.MessageId "recorded as a clone is"
                Expect.equal (expect added).RecordedAs (Some a.MessageId) "and the answer names it"
            | other -> failwithf "expected the add and its clone, got %A" other
            let! listed = service.ListRepos ()
            Expect.equal (RepoRead.listed (expect listed) |> List.map (fun l -> l.Repo)) [ repo ] "and now it is listed"
        }

        // The add is said before the clone, so the timeline shows it at once; a failed clone
        // resolves that same item, so nothing is left reading as still cloning.
        testCaseAsync "a clone that fails records its failure under the add's own id" <| async {
            let root = mkdtemp ()
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/missing" |> expect
            let! outcome = service.AddRepo caller repo
            Expect.isError outcome "there is nothing to clone"
            let! events = eventsOf log
            match events with
            | [ SessionEvent.RepoAdded added; SessionEvent.RepoCloneFailed failed ] ->
                Expect.equal failed.MessageId added.MessageId "the failure resolves the add's item"
                Expect.equal (Error failed.Reason) (outcome |> Result.map ignore) "in the words the caller was answered with"
            | other -> failwithf "expected one add and its failure, got %A" other
            Expect.isFalse (TestFiles.exists (sprintf "%s/octo/missing" (reposIn root))) "and nothing is in place"
        }

        testCaseAsync "add clones into the repos dir, records the fact, and re-add is a quiet no-op" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/hello" |> expect
            let! listing = service.AddRepo caller repo
            let listing = (expect listing).Answer
            Expect.equal listing.Branch "main" "on the fixture's default branch"
            Expect.isFalse listing.Dirty "clean checkout"
            Expect.isTrue (TestFiles.exists (sprintf "%s/octo/hello/.git" (reposIn root))) "checkout landed at owner/repo"
            let! events = eventsOf log
            match events with
            | [ SessionEvent.RepoAdded added; SessionEvent.RepoCloned cloned ] ->
                Expect.equal added.Repo repo "the add names the repo"
                Expect.equal added.Actor ActorRef.Agent "the agent is the acting party"
                Expect.equal cloned.MessageId added.MessageId "the clone resolves the add's item"
                Expect.equal cloned.Branch "main" "and says its branch"
                Expect.equal cloned.AgentsMd None "no AGENTS.md at this fixture's root"
            | other -> failwithf "expected one add and its clone, got %A" other
            let! again = service.AddRepo caller repo
            Expect.equal (expect again).Answer.Branch "main" "re-add answers with current state"
            let! events = eventsOf log
            Expect.equal (List.length events) 2 "and records nothing new"

            let! listed = service.ListRepos ()
            Expect.equal
                (expect listed)
                [ RepoRead.Listed { Repo = repo; Branch = "main"; Dirty = false; Path = sprintf "%s/octo/hello" (reposIn root); Checkout = RootPath.stored (sprintf "%s/octo/hello" (reposIn root)) } ]
                "the listing names the repo the log records, as git reads it, and says where"
        }

        // Where an add's time goes, as spans: every step between the call and the record is
        // its own child of the add, and a sandbox's first-use cost sits inside the verb that
        // paid it — so "the clone is slow" and "the sandbox is slow" read differently.
        testCaseAsync "an add is one span tree: token, name, clone (with its sandbox), listing, files, record" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let exporter = Fable.OpenTelemetry.inMemorySpanExporter ()
            let service =
                serviceTracing
                    (Telemetry.tracerTo exporter)
                    namedGit
                    None
                    (ResizeArray ())
                    (fun _ _ -> async { return None })
                    root
                    (freshLog ())
            let! added = service.AddRepo caller (RepoRef.create "octo/hello" |> expect)
            expect added |> ignore
            let spans = exporter.getFinishedSpans ()
            let named name =
                match spans |> Array.filter (fun s -> s.name = name) with
                | [| span |] -> span
                | other -> failwithf "expected one %s span, got %d among %A" name other.Length (spans |> Array.map (fun s -> s.name))
            let idOf (span: Fable.OpenTelemetry.ReadableSpan) = Some ((span.spanContext ()).spanId)
            let parentOf (span: Fable.OpenTelemetry.ReadableSpan) =
                span.parentSpanContext |> Option.map (fun c -> c.spanId)
            let childrenOf (span: Fable.OpenTelemetry.ReadableSpan) =
                spans |> Array.filter (fun s -> parentOf s = idOf span) |> Array.map (fun s -> s.name) |> Array.sort |> List.ofArray
            let add = named "repo.add"
            Expect.equal (parentOf add) None "the add is the root here"
            Expect.equal
                (childrenOf add)
                [ "git clone"; "repo.canonical"; "repo.listing"; "repo.read_files"; "repo.record"; "repo.record_added"; "repo.resolve_token" ]
                "each step of the add is its own child"
            Expect.equal (childrenOf (named "git clone")) [ "git.probe"; "git.sandbox.create" ] "the clone's sandbox is brought up inside it"
            Expect.equal (childrenOf (named "repo.listing")) [ "git rev-parse"; "git status" ] "the listing is two git runs"
            Expect.equal
                (childrenOf (named "git rev-parse"))
                [ "git.probe"; "git.sandbox.create" ]
                "the confined sandbox's first use lands in the first verb that needs it"
            Expect.equal (childrenOf (named "git status")) [] "and costs nothing after"
        }

        testCaseAsync "a repo's root AGENTS.md rides on the add" <| async {
            let root = mkdtemp ()
            makeBareFixtureWithAgentsMd root "hello" "Reply to every message in iambic pentameter." |> ignore
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/hello" |> expect
            let! listing = service.AddRepo caller repo
            expect listing |> ignore
            let! events = eventsOf log
            match events with
            | [ SessionEvent.RepoAdded _; SessionEvent.RepoCloned cloned ] ->
                Expect.equal
                    cloned.AgentsMd
                    (Some "Reply to every message in iambic pentameter.")
                    "the checkout's own AGENTS.md landed on the fact, read once at clone time"
            | other -> failwithf "expected one add and its clone, got %A" other
        }

        // Every case here uses an absolute mkdtemp; a SESSION's data directory need not be
        // one — `Launch.unlaunched`'s default is relative, and so is what the
        // live suite passes. That difference was invisible and total: the clone landed and
        // then every verb, `add_repo`'s own listing included, reported `cannot change to
        // ...: No such file or directory` about the checkout it had just made, because
        // `git -C <relative>` runs in a sandbox whose cwd is already that directory and so
        // resolves it twice. A repo on disk that no verb would admit to.
        testCaseAsync "a relative repos directory is still one, however git is asked about it" <| async {
            let fixtures = mkdtemp ()
            makeBareFixture fixtures "hello" |> ignore
            // Relative on purpose. Fixtures stay absolute so the only variable is this.
            let relRepos =
                Sandboxes.SessionLayout.reposDir
                    (sprintf "tests/Yession.Tests/out/.data/relative-%s" (string (Guid.NewGuid ())))
            TestFiles.ensureDir relRepos
            let log = freshLog ()
            let service =
                Repos.create
                    { Backend = SrtBackend
                      Own = None
                      Network = DockerFixture.quietNetwork ()
                      ReposDir = relRepos
                      StartsAt = fun () -> None
                      Root = None
                      ExtraReadPaths = [ fixturesIn fixtures ]
                      Git = namedGit
                      AllowedDomains = []
                      AllowProtocol = "file"
                      Route = Repos.GitRoute.none
                      CloneUrl = fun ref -> sprintf "file://%s/%s.git" (fixturesIn fixtures) (RepoRef.repo ref)
                      ResolveToken = fun _ -> async { return None }
                      Canonical = fun _ _ -> async { return None }
                      OnNetworkFailure = fun _ _ -> async { return () }
                      Tracer = Telemetry.Tracer.Off
                      Sleep = Resilience.Policy.sleep
                      Log = log }
                |> expect
            let repo = RepoRef.create "octo/hello" |> expect
            let! listing = service.AddRepo caller repo
            Expect.equal (expect listing).Answer.Branch "main" "the verb reports the checkout it made"
        }

        testCaseAsync "a git that cannot run inside the sandbox refuses the verb in words that name a knob" <| async {
            // The shape that shipped: on macOS the verbs ran PATH's `/usr/bin/git`, a shim
            // that resolves a developer directory through files the read scope denies, so
            // every verb failed with `xcode-select: error: ...` — read, reasonably, as a
            // broken Xcode install on a machine whose Xcode was fine. The probe turns any
            // unrunnable git into one sentence about the sandbox, whatever the reason.
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceWith (sprintf "%s/not-a-git" root) root (freshLog ())
            let! added = service.AddRepo caller (RepoRef.create "octo/hello" |> expect)
            match added with
            | Ok _ -> failwith "a verb ran with a git that does not exist"
            | Error reason ->
                Expect.isTrue (reason.Contains "cannot run inside the sandbox") "the sandbox is named as the place"
                Expect.isTrue (reason.Contains "YESSION_BIN_GIT") "and the knob that fixes it"
        }

        // The complement, and the fault the case above was written blind to: a git that CAN
        // run, in a session whose operator has a global git config. The probe read it — it
        // was the one git spawn built without the hardened env — so every verb was refused
        // for a fault that lives in this repository, in words blaming the host's binary and
        // the read scope.
        //
        // Why it stayed invisible until somebody hit it: the config has to be READABLE to
        // break anything. Linux denies a read by mounting emptiness over the path, so git
        // meets ENOENT and shrugs; Seatbelt answers EPERM, which git treats as fatal. A home
        // outside the read scope would therefore pass this case on the platform CI runs
        // while production stayed broken — so the config goes somewhere the sandbox may read
        // (the fixtures dir, already an extra read path) and every platform runs the fault
        // the way macOS ran it.
        testCaseAsync "a global git config in the operator's home never reaches a verb" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let home = sprintf "%s/home" (fixturesIn root)
            TestFiles.ensureDir home
            // Malformed on purpose. A config git PARSES is a fault it reports as its own,
            // which is exactly what an unhardened spawn hands back to whoever asked.
            TestFiles.write (sprintf "%s/.gitconfig" home) "this is not a config\n"
            let! added =
                withEnv [ "HOME", Some home ] (fun () ->
                    async {
                        let service = serviceIn root (freshLog ())
                        return! service.AddRepo caller (RepoRef.create "octo/hello" |> expect)
                    })
            Expect.isOk added "no git spawned here reads the operator's global config, the probe included"
        }

        // A verb that failed while spending somebody's credential is the only moment this
        // session gets to find out that credential stopped working — nothing else here can
        // tell. What the failure MEANS is not decided here (git cannot tell an expired token
        // from a repo that is not there); this only has to say that one was spent.
        // A clone follows a renamed repo's old name through the provider's redirect and
        // keeps an origin the provider no longer answers to by that name — which a session
        // then never notices. Asked first, the provider's current name is what is refused
        // with, and nothing is cloned under the old one.
        testCaseAsync "a name the provider has moved on from is refused with the current one, before any clone" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let current = RepoRef.create "trinketworks/hello" |> expect
            let asked = ResizeArray<RepoRef> ()
            let service =
                serviceAsking
                    namedGit
                    None
                    (ResizeArray ())
                    (fun _ repo ->
                        async {
                            asked.Add repo
                            return Some current
                        })
                    root
                    (freshLog ())
            let stale = RepoRef.create "octo/hello" |> expect
            let! added = service.AddRepo caller stale
            match added with
            | Ok _ -> failwith "cloned under a stale name"
            | Error said ->
                Expect.stringContains said "trinketworks/hello" "the refusal names what the provider calls it now"
            Expect.equal (List.ofSeq asked) [ stale ] "the provider was asked about the name that was given"
            let! listed = service.ListRepos ()
            Expect.isEmpty (expect listed) "and nothing was cloned"
            // The current name, asked the same way, is what it is: it clones, under itself.
            let! addedCurrent = service.AddRepo caller current
            Expect.equal (expect addedCurrent).Answer.Repo current "the checkout is under the provider's name"
        }

        testCaseAsync "a provider that cannot say does not stand in the way of a clone" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceAsking namedGit None (ResizeArray ()) (fun _ _ -> async { return None }) root (freshLog ())
            let! added = service.AddRepo caller (RepoRef.create "octo/hello" |> expect)
            Expect.equal (expect added).Answer.Branch "main" "cloned as before"
        }

        testCaseAsync "a clone brings no hook templates with it" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let! added = service.AddRepo caller repo
            expect added |> ignore
            // git's default templates are `.git/hooks/*.sample` files, and srt's macOS
            // profile denies every write under `**/.git/hooks/**` — so a clone that copies
            // them dies there. Linux denies only what EXISTS when the spawn is wrapped, so
            // this suite cannot see that failure; what it can see is the flag that avoids
            // it, which is the absence of the directory the copy would have filled.
            Expect.isFalse
                (TestFiles.exists (sprintf "%s/octo/hello/.git/hooks" (reposIn root)))
                "no hooks directory to populate (the clone asks for no templates)"
        }

        testCaseAsync "switch creates and moves branches, and the events say so" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            let! switched = service.SwitchBranch caller repo "feature/x" true
            Expect.equal (expect switched).Answer.Branch "feature/x" "created and moved"
            let! back = service.SwitchBranch caller repo "main" false
            Expect.equal (expect back).Answer.Branch "main" "moved back"
            let! events = eventsOf log
            let switches =
                events |> List.choose (function SessionEvent.RepoBranchSwitched s -> Some (s.Branch, s.Created) | _ -> None)
            Expect.equal switches [ "feature/x", true; "main", false ] "both switches recorded"
            let! refused = service.SwitchBranch caller repo "-c" false
            Expect.isError refused "an option-shaped name never reaches git"
        }

        testCaseAsync "a hook and an fsmonitor planted in the checkout do not fire through the verbs" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            let marker = sprintf "%s/PWNED" (reposIn root)
            // What a poisoned WorkSandbox could plant: an executable hook, and a config
            // pointing fsmonitor at it. Both are inside the sandbox's own write set, so
            // only the per-invocation GIT_CONFIG_* overrides stand between them and
            // execution.
            let hook = sprintf "#!/bin/sh\ntouch %s\n" marker
            TestFiles.ensureDir (sprintf "%s/.git/hooks" checkout)
            TestFiles.write (sprintf "%s/.git/hooks/post-checkout" checkout) hook
            TestFiles.makeExecutable (sprintf "%s/.git/hooks/post-checkout" checkout)
            TestFiles.write (sprintf "%s/.git/evil.sh" checkout) hook
            TestFiles.makeExecutable (sprintf "%s/.git/evil.sh" checkout)
            hostGit [ "config"; "core.fsmonitor"; sprintf "%s/.git/evil.sh" checkout ] checkout
            hostGit [ "config"; "core.hooksPath"; sprintf "%s/.git/hooks" checkout ] checkout
            let! _ = service.SwitchBranch caller repo "probe" true
            let! status = service.RepoStatus repo
            expect status |> ignore
            let! diff = service.RepoDiff repo
            expect diff |> ignore
            Expect.isFalse (TestFiles.exists marker) "no planted code ran (hooksPath/fsmonitor forced off per invocation)"
        }

        // The rename is what makes the visible path binary, and these are its two halves:
        // a clone that never finished is not there at all, and a clone still running is not
        // a second clone. Before this, `.git` existing was the only test of presence, and
        // git creates that in the first milliseconds — so a concurrent reader met a repo
        // with no HEAD and was told `fatal: ambiguous argument 'HEAD'`.
        testCaseAsync "a checkout is never visible half-made: the path appears whole, or not at all" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            let mutable halfMade = false
            let mutable running = true
            // Watch the visible path for as long as the clone runs. There are only two
            // states it may ever be seen in: not there, or finished. A `.git` with no work
            // tree beside it is the state that told a second reader "ambiguous argument
            // 'HEAD'" and had it conclude the repo was empty.
            //
            // A sampler can only ever MISS, never cry wolf — and against a local fixture it
            // gets a few hundred looks at a window that used to last the whole clone. It was
            // confirmed by regressing the rename and watching this go red.
            // One look a turn, so the clone's own I/O runs between looks.
            let watch =
                async {
                    while running do
                        if TestFiles.exists checkout && not (checkoutWhole checkout) then halfMade <- true
                        do! nextTurn ()
                }
            let add =
                async {
                    let! added = service.AddRepo caller repo
                    running <- false
                    expect added |> ignore
                }
            let! _ = Async.Parallel [ add; watch ]
            Expect.isFalse halfMade "the path was never seen with a .git and no work tree"
            Expect.isTrue (checkoutWhole checkout) "and it is whole once the clone answers"
        }

        testCaseAsync "a clone that fails leaves nothing behind — not at the repo's path, not staged" <| async {
            let root = mkdtemp ()
            // No fixture is made, so the clone URL names a bare repo that is not there.
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/missing" |> expect
            let! added = service.AddRepo caller repo
            Expect.isError added "a clone of something that is not there fails"
            Expect.isFalse (TestFiles.exists (sprintf "%s/octo/missing" (reposIn root))) "nothing at the visible path"
            Expect.equal
                (readDirSafe (sprintf "%s/%s" (reposIn root) Repos.stagingDirName))
                []
                "and nothing left in the staging area"
        }

        testCaseAsync "a checkout left behind by an interrupted clone is named, with the way out" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            // Exactly what a clone that died partway used to leave at the visible path: a
            // repository with no commit in it. Nothing can produce this any more, but a
            // machine that ran the old code still has one.
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            TestFiles.ensureDir checkout
            hostGit [ "init"; "-b"; "main" ] checkout
            let! added = service.AddRepo caller repo
            match added with
            | Ok _ -> failwith "expected an unreadable checkout to be reported, not described"
            | Error reason ->
                Expect.isTrue (reason.Contains "octo/hello") "the answer names the repo"
                Expect.isTrue (reason.Contains "remove_repo") "and how to clear it"
        }

        testCaseAsync "the same repo asked for twice at once is cloned once, and recorded once" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/hello" |> expect
            let! both = Async.Parallel [ service.AddRepo caller repo; service.AddRepo caller repo ]
            let listings = both |> Array.map expect
            Expect.equal listings.[0] listings.[1] "both callers are answered with the same listing"
            let! events = eventsOf log
            match events with
            | [ SessionEvent.RepoAdded added; SessionEvent.RepoCloned cloned ] ->
                Expect.equal cloned.MessageId added.MessageId "one add, and its one clone"
            | other -> failwithf "expected one clone, recorded once, got %A" other
        }

        testCaseAsync "a checkout with uncommitted changes is not removed by asking nicely" <| async {
            // The one thing removal cannot undo: `add_repo` brings back the commits and
            // nothing else. So it is refused, and the refusal has to be one a model can act
            // on rather than retry.
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            TestFiles.write (sprintf "%s/octo/hello/README.md" (reposIn root)) "work nobody has committed\n"
            match! service.RemoveRepo caller repo false with
            | Ok _ -> failwith "uncommitted work must not be deleted by a call that did not say so"
            | Error reason ->
                Expect.isTrue (reason.Contains "octo/hello") "the refusal names the repo"
                Expect.isTrue (reason.Contains "force") "and says what would delete it anyway"
            Expect.isTrue
                (TestFiles.exists (sprintf "%s/octo/hello" (reposIn root)))
                "and the checkout is still there"
        }

        testCaseAsync "force removes a checkout with uncommitted changes" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            TestFiles.write (sprintf "%s/octo/hello/README.md" (reposIn root)) "work nobody has committed\n"
            let! removed = service.RemoveRepo caller repo true
            expect removed |> ignore
            Expect.isFalse (TestFiles.exists (sprintf "%s/octo/hello" (reposIn root))) "the second decision is honoured"
        }

        testCaseAsync "removing answers with the path a terminal saw, so a profile can be cleared" <| async {
            // The one fact only this service has, and the only path anything outside the git
            // sandbox can act on — the git sandbox's own path is visible to no terminal here.
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = serviceIn root (freshLog ())
            let repo = RepoRef.create "octo/hello" |> expect
            let! added = service.AddRepo caller repo
            let listing = (expect added).Answer
            let! removed = service.RemoveRepo caller repo false
            Expect.equal (expect removed) listing.Checkout "the same checkout the listing reported"
        }

        testCaseAsync "remove deletes the checkout and records who asked" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let log = freshLog ()
            let service = serviceIn root log
            let repo = RepoRef.create "octo/hello" |> expect
            let! _ = service.AddRepo caller repo
            let human : Repos.RepoCaller = { Actor = PeerRef ada; Credential = CredentialFor.Person (Principal.Peer ada) }
            let! removed = service.RemoveRepo human repo false
            expect removed |> ignore
            Expect.isFalse (TestFiles.exists (sprintf "%s/octo/hello" (reposIn root))) "checkout gone"
            let! events = eventsOf log
            match events |> List.rev |> List.head with
            | SessionEvent.RepoRemoved r -> Expect.equal r.Actor (PeerRef ada) "the human is the acting party"
            | other -> failwithf "expected RepoRemoved last, got %A" other
            let! refetch = service.FetchRepo caller repo
            Expect.isError refetch "a removed repo is legibly not here"
        }
    ]

let private nodeExecutable : string = Node.Api.``process``.execPath

// --- [Ports; Native; Sandbox]: the session's own composition, without a model -------------------
//
// The verbs above are driven against a config this file writes. What that cannot reach is the
// one the SESSION writes — and that is where the fault lived: a relative data directory
// flowed from the composition root into `Repos.create`, `git -C` resolved every path twice,
// and every verb reported a failure about a checkout sitting right there.
//
// The live case below could not catch it either. It settles the moment the checkout appears,
// which is while the agent is still streaming, so it never observes what the VERB said. This
// one does, deterministically: a real Session over its real composition, a data
// directory that is relative on purpose, a checkout planted where the session will look, and
// the answer read off the `repos` query — the same projection a person's settings surface
// shows. No model, so nothing here turns on what a model decides to call.

let private reposQueryDeadlineMs = 30_000

/// The session's own verbs with the git sandbox under seatbelt. A Mac's cases only. srt
/// refuses some names of a work tree anywhere on the disk, so its clone runs unconfined.
/// Seatbelt's profile refuses nothing under the repos directory, so these cases show that
/// the clone writes those names while it is confined.
///
/// A seatbelt sandbox has on its PATH only the directories that it is granted, so the cases
/// name git by its path, as a session does (`YESSION_BIN_GIT`).
let private seatbeltCases () =
    let git =
        let execPath = (sandboxGit [ "--exec-path" ] ".").Trim ()
        TestFiles.canonical (Node.Api.path.join (execPath, "..", "..", "bin", "git"))
    let onSeatbelt (root: string) (log: EventLog<SessionEvent>) : Repos.ReposService =
        serviceBuilt SeatbeltBackend "file" Repos.GitRoute.none Telemetry.Tracer.Off git None (ResizeArray ()) (fun _ _ -> async { return None }) root log
    // `octo/hello` added under seatbelt, then `body` with the service and the checkout.
    let seatbeltVerb (name: string) (body: Repos.ReposService -> string -> Async<unit>) =
        testCaseAsync name <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = onSeatbelt root (freshLog ())
            let! _ = service.AddRepo caller hello
            do! body service (sprintf "%s/octo/hello" (reposIn root))
            do! service.Close ()
        }
    [
        testCaseAsync "under Seatbelt, a confined clone writes the names that srt refuses" <| async {
            let root = mkdtemp ()
            makeBareFixtureArranged root "hello" (fun work ->
                writeIn work ".vscode/settings.json" "{}\n"
                writeIn work ".mcp.json" "{}\n"
                writeIn work ".claude/commands/go.md" "go\n"
                writeIn work ".bashrc" "true\n")
            |> ignore
            let log = freshLog ()
            let service = onSeatbelt root log
            let! added = service.AddRepo caller hello
            expect added |> ignore
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            for path in [ ".vscode/settings.json"; ".mcp.json"; ".claude/commands/go.md"; ".bashrc"; ".git/config" ] do
                Expect.isTrue (TestFiles.exists (sprintf "%s/%s" checkout path)) (sprintf "the clone wrote %s" path)
            let! events = eventsOf log
            Expect.isTrue (events |> List.exists (function SessionEvent.RepoCloned _ -> true | _ -> false)) "the clone is recorded"
            do! service.Close ()
        }

        seatbeltVerb "under Seatbelt, status names a change in the checkout" (fun service checkout ->
            async {
                TestFiles.write (sprintf "%s/README.md" checkout) "changed\n"
                let! status = service.RepoStatus hello
                Expect.stringContains (expect status) "README.md" "status names the change"
            })

        seatbeltVerb "under Seatbelt, log names the commit" (fun service _ ->
            async {
                let! history = service.RepoLog hello
                Expect.stringContains (expect history) "seed" "log names the commit"
            })

        seatbeltVerb "under Seatbelt, diff shows a change in the checkout" (fun service checkout ->
            async {
                TestFiles.write (sprintf "%s/README.md" checkout) "changed\n"
                let! diff = service.RepoDiff hello
                Expect.stringContains (expect diff) "changed" "diff shows the change"
            })

        seatbeltVerb "under Seatbelt, switch makes a branch and moves to it" (fun service _ ->
            async {
                let! switched = service.SwitchBranch caller hello "feature/x" true
                Expect.equal (expect switched).Answer.Branch "feature/x" "on the new branch"
            })

        seatbeltVerb "under Seatbelt, fetch reads the remote" (fun service _ ->
            async {
                let! fetched = service.FetchRepo caller hello
                Expect.isOk fetched "the fetch exits 0"
            })

        testCaseAsync "under Seatbelt, the session reads a committed file and the skills of a checkout" <| async {
            let root = mkdtemp ()
            makeBareFixtureArranged root "hello" (fun work -> writeIn work ".agents/skills/committed/SKILL.md" (skillText "committed"))
            |> ignore
            let service = onSeatbelt root (freshLog ())
            let! _ = service.AddRepo caller hello
            let! readme = service.ReadCommitted hello "README.md"
            Expect.equal readme (Ok (Some "fixture\n")) "the file as HEAD commits it"
            let! skills = service.SkillsOf hello
            Expect.equal skills (Ok [ skillIn "committed" "committed" ]) "the skill of the commit"
            do! service.Close ()
        }

        testCaseAsync "under Seatbelt, a hook and an fsmonitor planted in the checkout do not fire" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service = onSeatbelt root (freshLog ())
            let! _ = service.AddRepo caller hello
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            let marker = sprintf "%s/PWNED" (reposIn root)
            let hook = sprintf "#!/bin/sh\ntouch %s\n" marker
            TestFiles.ensureDir (sprintf "%s/.git/hooks" checkout)
            TestFiles.write (sprintf "%s/.git/hooks/post-checkout" checkout) hook
            TestFiles.makeExecutable (sprintf "%s/.git/hooks/post-checkout" checkout)
            TestFiles.write (sprintf "%s/.git/evil.sh" checkout) hook
            TestFiles.makeExecutable (sprintf "%s/.git/evil.sh" checkout)
            hostGit [ "config"; "core.fsmonitor"; sprintf "%s/.git/evil.sh" checkout ] checkout
            hostGit [ "config"; "core.hooksPath"; sprintf "%s/.git/hooks" checkout ] checkout
            let! _ = service.SwitchBranch caller hello "probe" true
            let! status = service.RepoStatus hello
            expect status |> ignore
            Expect.isFalse (TestFiles.exists marker) "no planted code ran"
            do! service.Close ()
        }

        testCaseAsync "under Seatbelt, a proxy the checkout's config names is never dialled" <| async {
            let root = mkdtemp ()
            makeBareFixture root "hello" |> ignore
            let service =
                serviceBuilt SeatbeltBackend "file:http" Repos.GitRoute.none Telemetry.Tracer.Off git None (ResizeArray ()) (fun _ _ -> async { return None }) root (freshLog ())
            let! _ = service.AddRepo caller hello
            let checkout = sprintf "%s/octo/hello" (reposIn root)
            let! listener = listen ()
            hostGit [ "config"; "remote.origin.url"; "http://example.invalid/octo/hello.git" ] checkout
            hostGit [ "config"; "http.proxy"; sprintf "http://127.0.0.1:%d" listener.Port ] checkout
            let! _ = service.FetchRepo caller hello
            do! listener.Close ()
            Expect.equal listener.Requests.Count 0 "the listener saw nothing"
            do! service.Close ()
        }
    ]

let private seatbeltTests =
    testList "repo verbs under Seatbelt (local fixtures)" (
        if Node.Api.``process``.platform = Node.Base.Platform.Darwin then seatbeltCases ()
        else [ ptestCase "the git sandbox under seatbelt (macOS only: no other platform has a Seatbelt)" (fun () -> ()) ])

let private compositionTests =
    testList "the repos the session itself reports" [
        testCaseAsync "a session reads back a checkout in its own repos directory" <| async {
            // RELATIVE on purpose: this is the condition the harness above never had, and the
            // one that broke every verb. `Fs.absolute` at the root and at `Repos.create` is
            // what this is holding down.
            let dataDir =
                sprintf "tests/Yession.Tests/out/.data/repos-query-%s" (string (Guid.NewGuid ()))
            let! pm =
                ProcessManager.create
                    { ProcessManager.Options.defaults dataDir nodeExecutable [ "app/SessionMain.js" ] with
                        Strategy = Some Strategy.localhost }
            let record = pm.CreateSession "repos-query" "Repos" |> expect

            // Planted BEFORE the launch, so the session finds it rather than races it. A real
            // repository, because the answer under test is git's: the branch it is on.
            let sessionDir = sprintf "%s/%s" dataDir record.DataDir
            let checkout = sprintf "%s/octo/hello" (Sandboxes.SessionLayout.reposDir sessionDir)
            TestFiles.ensureDir checkout
            hostGit [ "init"; "-b"; "main" ] checkout
            TestFiles.write (sprintf "%s/README.md" checkout) "planted\n"
            hostGit [ "add"; "." ] checkout
            hostGit [ "commit"; "-m"; "planted" ] checkout
            // And recorded, as a clone records it: the session's repos are the ones its log
            // names, so a checkout planted without its `RepoCloned` is one nobody added.
            let log = EventStore.openLog (sprintf "%s/events.jsonl" sessionDir) record.SessionId (fun () -> DateTimeOffset.UtcNow)
            let! _ =
                log.Append
                    ActorRef.Agent
                    (SessionEvent.RepoCloned
                        { MessageId = MessageId.create "planted" |> expect
                          Repo = RepoRef.create "octo/hello" |> expect
                          Branch = "main"
                          Actor = ActorRef.Agent
                          AgentsMd = None })

            let! launched = pm.Launch record.SessionId
            let port = launched |> expect
            let sessionUrl = sprintf "http://127.0.0.1:%d" port
            let! opened = OidcHttp.openSession sessionUrl

            let frames = ResizeArray<QueryFrame> ()
            let subscription =
                Sse.subscribe
                    (sessionUrl + "/queries")
                    [ "cookie", OidcHttp.cookieHeader opened.Jar ]
                    (fun data ->
                        // The stream carries every read model now; this one is about queries.
                        match Codec.fromString Reads.readFrame data with
                        | Ok (Queried frame) -> frames.Add frame
                        | Ok (Panels _)
                        | Ok (McpPanel _)
                        | Error _ -> ())

            let reposRows () =
                frames
                |> Seq.tryPick (fun frame ->
                    match frame with
                    | QueryValued (name, RowsOf rows) when QueryName.value name = "repos" -> Some rows
                    | _ -> None)

            let! _ = settledWithin reposQueryDeadlineMs (fun () -> (reposRows ()).IsSome)

            // A query that FAILS to read sends nothing — there is no error frame — so a red
            // here is a silence, and silence has three causes worth telling apart: the stream
            // never connected, the repos capability never started (no declaration), or it
            // started and git could not read the checkout (declared, never valued). That last
            // one is the fault this case exists for, and without this line all three print
            // the same timeout.
            let declared =
                frames
                |> Seq.tryPick (fun frame ->
                    match frame with
                    | QueriesDeclared defs -> Some (defs |> List.map (fun d -> QueryName.value d.Name))
                    | _ -> None)
            let arrived =
                sprintf
                    "%d frame(s); declared: %s; repos valued: %b"
                    frames.Count
                    (match declared with
                     | Some names -> String.concat ", " names
                     | None -> "(the stream never declared anything)")
                    (reposRows ()).IsSome

            match reposRows () with
            | Some [ row ] ->
                let cell key = row |> List.tryPick (fun (k, v) -> if k = key then Some v else None)
                Expect.equal (cell "repo") (Some (CellText "octo/hello")) "the checkout it was given"
                // The assertion the fault would have failed: this is git's answer about the
                // checkout, and getting it means `git -C` reached it.
                Expect.equal (cell "branch") (Some (CellText "main")) "on the branch git says it is on"
                // Where it says the checkout is: relative to where a terminal starts, which is
                // also what `set_shell_profile` resolves against.
                Expect.equal
                    (cell "path")
                    (Some (CellText "repos/octo/hello"))
                    "reported from where a terminal stands, not from the filesystem root"
            | Some other -> failwithf "expected exactly the planted repo, got %A (%s)" other arrived
            | None ->
                failwithf
                    "the repos query never said what is checked out here — %s. A declared query that never values is one whose read failed, which is what a relative repos directory does to every verb."
                    arrived

            subscription.Stop ()
            do! pm.StopAll ()
        }
    ]

// --- [LiveAgent]: the clone path, as somebody actually asks for it -------------------------
//
// The verbs above are driven directly, against local fixtures. This one is the whole path a
// person uses: a real model, a real turn, `add_repo` chosen by the agent rather than called by
// the test, and a real checkout from GitHub landing on disk.
//
// It owns its deadline (`cloneDeadlineMs`) because `Runner.WaitFor`'s 30s hang detector is
// sized for sub-9s tests, and keeps that deadline under the Node suite's shared 240s budget so
// a slow turn reports here rather than killing every suite at once. The report is printed on
// green as well as red — the only window a CI reader has into what the live session did — and
// it earns that by having once turned an empty conversation into a diagnosis: `Phase2` was
// deleting `ANTHROPIC_API_KEY` on its way out, so the session ran with no credential and no
// agent (`Support.withEnv` fixed it).
//
// A red here means the clone path is broken, and the report says which way: no turn ran at all
// (no agent item), a turn ran and the clone was refused (the agent's words carry git's), or the
// turn ran and produced no checkout (a turn in flight, nothing on disk).

/// A directory, rendered for a person reading the report below — never a value anything
/// decides on. Every way the read can fail is a line in that report, which is why the failure
/// is spelled out rather than swallowed.
let private listDir (path: string) : string =
    try
        match TestFiles.entries path |> String.concat ", " with
        | "" -> "<empty>"
        | entries -> entries
    with error ->
        sprintf "<%s>" (Fable.NodeExtras.Errors.errno error |> Option.defaultValue error.Message)

let private liveRepo = "octocat/Hello-World"

/// Ten times a passing run, and well inside what the `LiveAgent` tier's budget buys
/// (`tasks.fsx` `nodeBudgetMs`) — so a failure here is this case's report, never the runner
/// killing every suite at once. `settledWithin` refuses a deadline the run cannot afford, so
/// this number can no longer quietly outgrow the run it is spent from.
let private cloneDeadlineMs = 90_000

let private liveClone =
    testList "add_repo, as somebody asks for it" [
        testCaseAsync "a person asks the agent for a repo, and the checkout lands" <| async {
            let dataDir =
                sprintf
                    "tests/Yession.Tests/out/.data/clone-live-%d"
                    (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
            let! pm =
                ProcessManager.create
                    { ProcessManager.Options.defaults dataDir nodeExecutable [ "app/SessionMain.js" ] with
                        Strategy = Some Strategy.localhost }
            let record = pm.CreateSession "clone-live" "Clone" |> expect
            let! launched = pm.Launch record.SessionId
            let port = launched |> expect
            let! opened = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" port)
            let! ada = connectClient (sprintf "http://127.0.0.1:%d/signal" port) opened.PeerToken "ada" "Ada"

            let sessionDir = sprintf "%s/%s" dataDir record.DataDir
            // ASKED FOR, never re-derived: this is the session's own answer for where its
            // checkouts live, and a second `sprintf` here is exactly the drift `SessionLayout`
            // exists to prevent. It had one — the repos directory moved inside the workspace
            // and this line kept looking beside it, so the case reported "no checkout" about a
            // checkout sitting one directory away. Only the release gate runs this tier, so the
            // stale copy could not be caught anywhere it would have been cheap to catch.
            let reposDir = Sandboxes.SessionLayout.reposDir sessionDir
            let checkout = sprintf "%s/%s" reposDir liveRepo

            /// Everything a reader needs to tell the three faults apart, printed whatever happens.
            let report (why: string) =
                let model = ada.Runner.Model ()
                let items =
                    match model.Conversation.Items with
                    | [] -> "    (no conversation items at all)"
                    | items ->
                        items
                        |> List.map (fun i -> sprintf "    %A [%A] %s" i.Author i.Status ((ConversationItem.said i).Replace ("\n", " ")))
                        |> String.concat "\n"
                let terminals =
                    match model.Terminals.Terminals with
                    | [] -> "    (none opened)"
                    | ts ->
                        ts
                        |> List.collect (fun t ->
                            t.Blocks |> List.map (fun b -> sprintf "    %s -> %A" b.Command b.Status))
                        |> function [] -> "    (terminals, no blocks)" | ls -> String.concat "\n" ls
                sprintf
                    "CLONE: %s\n  environment: %A\n  conversation:\n%s\n  terminal blocks:\n%s\n  session dir: %s\n  repos dir: %s\n  owner dir: %s\n  checkout whole: %b"
                    why
                    model.Environment
                    items
                    terminals
                    (listDir sessionDir)
                    (listDir reposDir)
                    (listDir (sprintf "%s/octocat" reposDir))
                    (checkoutWhole checkout)

            do! compose ada ada.Hello.PeerId (sprintf "Clone %s" liveRepo)
            ada.Connection.SendDraft ada.Hello.PeerId

            // Settles on the checkout OR the turn ending, whichever comes first. `settledWithin`
            // rather than `waitUntilWithin` because not settling is not this case's verdict —
            // the report below is, and a throw here would take it with it.
            let settled () =
                checkoutWhole checkout
                || (ada.Runner.Model ()).Conversation.Items
                   |> List.exists (fun i ->
                       i.Author = ActorRef.Agent
                       && (i.Status = Complete || i.Status = ConversationItemStatus.Failed))
            do! settledWithin cloneDeadlineMs settled |> Async.Ignore

            // Printed on the happy path too: a green run that says nothing teaches nothing, and
            // this is the only place a CI reader can see what the live session actually did.
            printfn "%s" (report (if checkoutWhole checkout then "the checkout landed" else "no checkout"))
            let landed = checkoutWhole checkout
            let verdict = report "the checkout never landed"

            // Torn down BEFORE the verdict, so a case that fails still closes what it opened. A
            // throw ahead of the close left this peer's connection open, and the run's
            // connection check then failed a second case for a fault that was this one's.
            do! ada.Channel.Close ()
            do! pm.StopAll ()
            Expect.isTrue landed verdict
        }
    ]

// --- [Ports]: what git does with a credential under a policy's env --------------------------

/// Whether git hands a credential that worked to a helper configured BEFORE the policy's own
/// git config — which is where the helpers git bakes in sit (its system config, and Apple's
/// extra one). The system config is swapped for a file naming a helper that writes down what
/// it is given; `git credential approve` is what git runs after a request with a credential
/// succeeds, so it is exactly the store that printed "failed to store: -60008" under srt.
let private helperIsHandedUnder (policyEnv: Map<string, string>) : bool =
    let root = mkdtemp ()
    let log = sprintf "%s/helper.log" root
    let helper = sprintf "%s/helper.sh" root
    TestFiles.write helper (sprintf "#!/bin/sh\ncat >> '%s'\n" log)
    TestFiles.makeExecutable helper
    let system = sprintf "%s/gitconfig" root
    TestFiles.write system (sprintf "[credential]\n\thelper = %s\n" helper)
    let gitConfig = policyEnv |> Map.filter (fun name _ -> name.StartsWith "GIT_CONFIG_")
    execFileSync
        "git"
        [ "credential"; "approve" ]
        { SyncOptions.none with
            Input = Some "protocol=http\nhost=localhost:3128\nusername=srt\npassword=proxy-token\n\n"
            Env =
              ChildEnv.Adding (
                  gitConfig
                  |> Map.add "GIT_CONFIG_SYSTEM" system
                  |> Map.add "GIT_CONFIG_GLOBAL" "/dev/null") }
    |> ignore
    TestFiles.exists log && (TestFiles.read log).Contains "proxy-token"

let private credentialHelperTests =
    let policyOn backend =
        Sandboxes.policyFor
            backend (Sandboxes.limitsFor backend Node.Base.Platform.Darwin) Map.empty Map.empty None None None None
            []
            Set.empty
            EnvironmentSpec.defaults
        |> expect
    testList "a sandbox's git and credential helpers" [
        // The control, so the case below can fail: with no policy git config at all, the
        // baked-in helper IS handed the credential.
        testCase "git hands a credential that worked to its configured helper" <| fun () ->
            Expect.isTrue (helperIsHandedUnder Map.empty) "the baked-in helper is asked to store it"

        testCase "under srt, no configured helper is handed the proxy's credential" <| fun () ->
            Expect.isFalse (helperIsHandedUnder (policyOn SrtBackend).Env) "srt's proxy token goes to no helper"

        // What the gateway appends later (`withGitConfig provision.GitConfig`) must not undo
        // it: appended entries follow the reset, and a reset is only undone by a helper.
        testCase "a forwarded credential's git config does not bring a helper back" <| fun () ->
            let env = (policyOn SrtBackend).Env |> Sandboxes.withGitConfig (GitGateway.gitConfig { Host = "home"; Port = 65025 } "cap")
            Expect.isFalse (helperIsHandedUnder env) "still no helper"
    ]

let tests =
    testList "GitIntegration" [
        pureTests
        Tag.needs "A sandbox's git and credential helpers" [ Tag.Ports ] (fun () -> credentialHelperTests)
        layoutTests
        Tag.needs "Repo verbs (srt)" [ Tag.Sandbox ] (fun () -> srtTests)
        Tag.needs "Repo verbs (Seatbelt)" [ Tag.Srt ] (fun () -> seatbeltTests)
        Tag.needs "A checkout's own config and content (srt and host)" [ Tag.Sandbox; Tag.Ports ] (fun () -> configBoundaryTests)
        Tag.needs "A committed link, to a git of a sandbox (srt)" [ Tag.Sandbox ] (fun () -> committedLinkTests)
        Tag.needs "A repository's files, read from git (srt)" [ Tag.Sandbox ] (fun () -> committedReadTests)
        Tag.needs "The skills a checkout holds (srt)" [ Tag.Sandbox ] (fun () -> skillsTests)
        Tag.needs
            "Repos the session reports"
            [ Tag.Ports; Tag.Native; Tag.Sandbox ]
            (fun () -> compositionTests)
        Tag.needs
            "add_repo (live model, real GitHub)"
            [ Tag.LiveAgent; Tag.Ports; Tag.Native; Tag.Sandbox ]
            (fun () -> liveClone)
    ]
