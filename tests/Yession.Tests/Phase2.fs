module Yession.Tests.Phase2

// Phase 2 verification, step by step:
//
// - Step 10: the Manager owns launch — launching registers a Session
//   and returns a reachable bootstrap URI; Phase 1 behaviour is preserved under a
//   Manager-launched Process.
//
// Later steps extend this module (scoped capabilities, lazy environments, commands).

open System
open Fable.Core
open Fable.NodeExtras
open Fable.Pyxpecto
open Ylmish
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Link
open Yession.Domain.Terminals
open Yession.App
open Yession.Session
open Yession.Peer

/// A directory nothing else in this run writes to.
let private tempDir () : string = TestFiles.tempDir "yession-tmp-"

/// A sandbox whose only behaviour is how its one spawn ends. Enough to drive
/// `SessionEnvironment.verify`, which asks a sandbox exactly one question.
let private sandboxAnswering (answer: (OutputStream * string -> unit) -> Async<Result<SandboxProcessHandle, string>>) : Sandbox =
    { Ref = "fake"
      Spawn = fun _ onChunk -> answer onChunk
      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
      SpawnPty = None
      Shell = None
      WriteScope = None
      Dispose = fun () -> async { return () } }

/// A sandbox whose verification program reports the check at `index` as the first failure —
/// which is what the real program prints, so the index this writes and the index `explain`
/// reads have to agree or these tests go red.
/// Where the check of HOME is in a session's plan: after the checks of the programs that
/// yession's jobs run, which come first.
let private homeCheckAt (programs: string list) (policy: SandboxPolicy) : int =
    SandboxVerification.plan programs policy
    |> List.findIndex (fun check -> match check.Asks with SandboxAsk.Writable path -> path.Contains "home" | _ -> false)

let private failingAt (index: int) : Sandbox =
    sandboxAnswering (fun onChunk ->
        async {
            onChunk (Stdout, string index)
            return Ok { WriteStdin = ignore
                        CloseStdin = ignore
                        Kill = ignore
                        Exited = async { return SandboxExited 1 } }
        })

/// A sandbox that cannot start a process.
let private cannotSpawn : Sandbox =
    sandboxAnswering (fun _ -> async { return Error "no shell here" })

/// A sandbox whose first `unnamed` runs fail while NAMING no check — the shape of a docker
/// exec that raced the container's own start command — and which passes after that.
let private settlingAfter (unnamed: int ref) : Sandbox =
    sandboxAnswering (fun onChunk ->
        async {
            let failing = unnamed.Value > 0
            if failing then
                unnamed.Value <- unnamed.Value - 1
                onChunk (Stdout, "daemon says no")
            return Ok { WriteStdin = ignore
                        CloseStdin = ignore
                        Kill = ignore
                        Exited = async { return SandboxExited (if failing then 1 else 0) } }
        })

/// A sandbox whose verification program finds nothing wrong — the ordinary case, and the
/// only one from which an environment ever ends up running.
let private passesEveryCheck : Sandbox =
    sandboxAnswering (fun _ ->
        async {
            return Ok { WriteStdin = ignore
                        CloseStdin = ignore
                        Kill = ignore
                        Exited = async { return SandboxExited 0 } }
        })

/// The command that a host body declares to make itself ready, as a start gets it.
let private setupScript : SandboxExec option =
    SandboxRuntime.preparation
        (OnHost { HostSpec.Prepare = Some [ "./setup.sh" ]; HostSpec.Entrypoint = Some [ "devenv"; "shell"; "--" ] })

/// A sandbox that passes its checks, and whose `prepare` command (`./setup.sh`) prints
/// `said` and ends as `ending` says. `started` gets each executable that the sandbox
/// starts, in order.
let private preparing (started: ResizeArray<string>) (said: string) (ending: Async<SandboxRun>) : Sandbox =
    { passesEveryCheck with
        Spawn =
            fun exec onChunk ->
                async {
                    started.Add exec.Executable
                    let isSetup = exec.Executable = "./setup.sh"
                    if isSetup && said <> "" then onChunk (Stderr, said)
                    return
                        Ok { WriteStdin = ignore
                             CloseStdin = ignore
                             Kill = ignore
                             Exited = if isSetup then ending else async { return SandboxExited 0 } }
                } }
open Yession.Host
open Yession.Tests.Support

// -----------------------------------------------------------------------------
// Step 10 — Manager & launch.
// -----------------------------------------------------------------------------

let mutable private manager : InProcessManager option = None

let private launchTests =
    testList "Manager launch" [
        testCaseAsync "launching a session registers a Session and returns its bootstrap URI" <|
            async {
                let m = InProcessManager.create None None
                manager <- Some m
                let request : SessionLaunchRequest =
                    { SessionLaunchRequest.SessionId = SessionId.create "managed-1" |> expect }
                let! result = m.StartSession request
                Expect.equal result.SessionId request.SessionId "the launched session"
                Expect.isTrue (result.ProcessId.Length > 0) "a process id is assigned"
                match m.TryFind request.SessionId with
                | Some managed ->
                    Expect.equal managed.ProcessId result.ProcessId "the registration matches the launch result"
                    // The address the session really bound, which the OS chose: the launch
                    // result names where it IS, not where somebody meant it to be.
                    Expect.equal result.LocalBootstrapUri (sprintf "http://127.0.0.1:%d/" managed.Host.Port) "local bootstrap URI"
                | None -> failwith "the launched Process must be registered with the Manager"
            }

        testCaseAsync "the bootstrap URI is reachable and serves the client shell" <|
            async {
                let m = manager.Value
                let managed = (m.Registered ()) |> List.head
                let! html = Interop.getText managed.BootstrapUri |> Interop.awaitPromise
                Expect.isTrue (html.Contains (Dom.attr "id" Dom.appId)) "the served page is the client shell"
            }

        testCaseAsync "launching the same session twice is rejected" <|
            async {
                let m = manager.Value
                let request : SessionLaunchRequest =
                    { SessionLaunchRequest.SessionId = SessionId.create "managed-1" |> expect }
                let mutable rejected = false
                try
                    let! _ = m.StartSession request
                    ()
                with _ -> rejected <- true
                Expect.isTrue rejected "a session launches at most once"
            }

        testCaseAsync "Phase 1 behaviour is preserved under a Manager-launched Process" <|
            async {
                let m = manager.Value
                let managed = (m.Registered ()) |> List.head
                let signalUrl = managed.BootstrapUri + "signal"
                let! a = connectClient signalUrl (managed.Host.MintPeerToken ()) "ada" "Ada"
                let! b = connectClient signalUrl (managed.Host.MintPeerToken ()) "grace" "Grace"

                do! compose a a.Hello.PeerId "managed hello"
                do! b.Runner.WaitFor (fun _ -> draftBody b a.Hello.PeerId = Some "managed hello")

                a.Connection.SendDraft a.Hello.PeerId
                do! b.Runner.WaitFor (fun model ->
                        model.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "managed hello"))

                do! a.Channel.Close ()
                do! b.Channel.Close ()
            }

        testCaseAsync "stop the Manager (and its launched Processes)" <|
            async {
                match manager with
                | Some m -> do! m.Stop ()
                | None -> ()
            }
    ]

// -----------------------------------------------------------------------------
// The sandbox seam — backend parsing and policy assembly are pure and fail
// closed; the host backend's env allowlist is the credential-leak regression
// guard. (The old Step 11 handle-validation suite pinned the deleted
// Manager-side transport and went with it: sandboxes are session-owned, so
// there is no cross-session handle to forge.)
// -----------------------------------------------------------------------------

// A promise that is already rejected when the workflow gets to it — the shape every
// backend produces routinely (a docker 404 for a container that is not there).
let private rejectedPromise (message: string) : JS.Promise<unit> =
    JS.Constructors.Promise.reject (box (errorWith message))

// The same, rejecting with nothing at all — legal JavaScript, and what a rejection whose
// reason never reaches `raise` as a value looks like. F#'s unit is JavaScript's
// `undefined`, which is the reason `Promise.reject()` carries.
let private rejectedWithNothing () : JS.Promise<unit> =
    JS.Constructors.Promise.reject (box ())

let private promiseAwaitTests =
    testList "Awaiting a promise (Node interop)" [
        testCaseAsync "a rejection is handled at the call, so reaching it late is caught, not fatal" <|
            async {
                let unhandledSoFar, stopWatching = watchUnhandledRejections ()
                // Build the await now and run it later. Fable's async trampoline hijacks a
                // workflow onto a `setTimeout` every 2000 steps, so a real await lands here:
                // after Node has already decided whether the rejection was handled. Nothing
                // the workflow does later can undo that verdict, so the handler has to be
                // attached by now. Node reaches its verdict at the end of the turn the
                // rejection happened in, so a turn — not a duration — is what puts the await
                // after it, and a turn after the await is what any report would have come in.
                let awaiting = Interop.awaitPromise (rejectedPromise "boom")
                do! nextTurn ()
                let! caught =
                    async {
                        try
                            do! awaiting
                            return "no error"
                        with ex -> return ex.Message
                    }
                do! nextTurn ()
                let unhandled = unhandledSoFar ()
                stopWatching ()
                Expect.equal caught "boom" "the rejection arrives as a catchable exception"
                Expect.equal unhandled 0 "and Node never reports it unhandled — which would kill the process"
            }

        // A rejection carries whatever was thrown, and JavaScript lets that be nothing:
        // `Promise.reject()` is legal and a `node:` API that rejects with `null` is not
        // exotic. The settling has to NAME that, because the workflow's half of this raises
        // what it is given and `raise null` is not an exception a `try/with` can describe.
        // This is the one thing `Promise.result` does not say on its own.
        testCaseAsync "a rejection with no reason still arrives as something raisable" <|
            async {
                let unhandledSoFar, stopWatching = watchUnhandledRejections ()
                let awaiting = Interop.awaitPromise (rejectedWithNothing ())
                do! nextTurn ()
                let! caught =
                    async {
                        try
                            do! awaiting
                            return "no error"
                        with ex -> return ex.Message
                    }
                do! nextTurn ()
                let unhandled = unhandledSoFar ()
                stopWatching ()
                Expect.equal caught "promise rejected" "the reason it could not carry is named instead"
                Expect.equal unhandled 0 "and it is still handled at the call"
            }
    ]

/// The confinement tools, with the read scope's allow-back as the field a case varies. The
/// tool paths are what a darwin host has (none): nothing below turns on them.
/// The policy of a sandbox to which a session gave a home, on a host whose operator has
/// another.
/// The policy of a sandbox on the host, of `backend`, with no spec, no workspace and
/// the grants `leaves`.
let private hostFamilyPolicy (backend: SandboxBackend) (ambient: Map<string, string>) (leaves: ResourceLeaf list) : SandboxPolicy =
    Sandboxes.policyFor
        backend (Sandboxes.limitsFor backend Node.Base.Platform.Darwin) ambient Map.empty None None None None
        leaves
        Set.empty
        EnvironmentSpec.defaults
    |> function
        | Ok policy -> policy
        | Error refusal -> failwithf "%A" refusal

let private policyOfASandboxWithAHome () : SandboxPolicy =
    Sandboxes.policyFor
        SrtBackend
        (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin)
        (Map.ofList [ "HOME", "/Users/operator" ])
        Map.empty
        (Some "/data/s/workspace")
        (Some "/data/s/workspace/repos")
        (Some "/data/s/workspace/artifacts")
        (Some "/data/s/home")
        []
        Set.empty
        EnvironmentSpec.defaults
    |> function
        | Ok policy -> policy
        | Error refusal -> failwithf "%A" refusal

let private toolsWithRuntime (runtime: string list) : Sandboxes.SrtTools =
    { Bwrap = None
      Socat = None
      Ripgrep = None
      Setsid = None
      Nesting = Sandboxes.StrictNesting
      Runtime = runtime }

/// A config with every Linux tool named — the shape a `startFailure` verdict is read off.
let private namedToolsConfig : Sandboxes.SrtConfig =
    Sandboxes.SrtSandbox.configFor
        { toolsWithRuntime [] with
            Bwrap = Some "/usr/bin/bwrap"
            Socat = Some "/usr/bin/socat"
            Ripgrep = Some "/usr/bin/rg" }
        Support.emptyPolicy

let private sandboxPolicyTests =
    testList "Sandbox policy (pure)" [
        testCase "backend parsing accepts exactly host, srt, and docker — and fails closed" <| fun () ->
            Expect.equal (SandboxBackend.parse "host") (Ok HostBackend) "host"
            Expect.equal (SandboxBackend.parse "srt") (Ok SrtBackend) "srt"
            Expect.equal (SandboxBackend.parse " Docker ") (Ok DockerBackend) "case/space tolerant"
            Expect.isError (SandboxBackend.parse "podman") "an unknown backend is a loud error, never a fallback"
            Expect.isError (SandboxBackend.parse "") "blank is not a choice"
            Expect.equal (SandboxBackend.parseAgent "srt") (Ok SrtBackend) "the agent sandbox accepts srt"
            Expect.isError (SandboxBackend.parseAgent "docker") "docker is a work-sandbox backend only, by design"

        testCase "the git sandbox is srt when nobody set its backend" <| fun () ->
            Expect.equal (SandboxBackend.parseGit None) (Ok SrtBackend) "unset is srt"

        testCase "the git sandbox refuses docker" <| fun () ->
            Expect.isError (SandboxBackend.parseGit (Some "docker")) "host, srt or seatbelt, nothing else"

        testCase "the git sandbox refuses a backend it does not know" <| fun () ->
            Expect.isError (SandboxBackend.parseGit (Some "hots")) "a typo is a loud error, never a fallback"

        testCase "the host baseline is an allowlist: credentials never pass it" <| fun () ->
            let ambient =
                Map.ofList
                    [ "PATH", "/usr/bin"
                      "HOME", "/home/u"
                      "ANTHROPIC_API_KEY", "super-secret"
                      "CLAUDE_CODE_OAUTH_TOKEN", "also-secret"
                      "YESSION_LAUNCH", "{\"session\":\"s\",\"dataDir\":\"/d\",\"port\":0,\"parentGuard\":true,\"control\":{\"url\":\"http://m\",\"secret\":\"launch-secret\"}}" ]
            let baseline = Sandboxes.hostBaseline ambient
            Expect.equal (Map.tryFind "PATH" baseline) (Some "/usr/bin") "PATH survives"
            Expect.equal (Map.tryFind "HOME" baseline) (Some "/home/u") "HOME survives"
            Expect.equal (Map.tryFind "ANTHROPIC_API_KEY" baseline) None "credentials do not"
            Expect.equal (Map.tryFind "CLAUDE_CODE_OAUTH_TOKEN" baseline) None "no credential survives"
            Expect.equal (Map.tryFind "YESSION_LAUNCH" baseline) None "the launch envelope, which carries the control secret, does not"

        // The baseline guards a sandboxed command. A child spawned with this process's own
        // environment, like the srt host helper, has no allowlist: what keeps the launch
        // secret from it is that the session TAKES the envelope out as it decodes it.
        testCaseAsync "a variable taken from the environment reaches no child spawned after" <|
            async {
                let! seen =
                    Support.withEnv [ "YESSION_TAKE_PROBE", Some "launch-secret" ] (fun () -> async {
                        let taken = Interop.takeEnv "YESSION_TAKE_PROBE" ""
                        let child =
                            SyncChildProcesses.spawnSync
                                Node.Api.``process``.execPath
                                [ "-e"; "process.stdout.write(process.env.YESSION_TAKE_PROBE ?? '(unset)')" ]
                                SyncOptions.none
                        return taken, child.stdout })
                Expect.equal seen ("launch-secret", Some "(unset)") "read once, then absent for the child"
            }

        testCase "the agent CLI's env: one credential, scratch HOME, never the raw process env" <| fun () ->
            let ambient =
                Map.ofList
                    [ "PATH", "/usr/bin"
                      "HOME", "/home/u"
                      "HTTPS_PROXY", "http://proxy:3128"
                      "ANTHROPIC_API_KEY", "ambient-key"
                      "CLAUDE_CODE_OAUTH_TOKEN", "ambient-token"
                      "YESSION_LAUNCH", "{\"session\":\"s\",\"dataDir\":\"/d\",\"port\":0,\"parentGuard\":true,\"control\":{\"url\":\"http://m\",\"secret\":\"launch-secret\"}}" ]
            // A resolved per-turn credential displaces BOTH ambient credential vars.
            let resolved = Sandboxes.AgentSandbox.envFor ambient "/data/agent-home" (Some ("CLAUDE_CODE_OAUTH_TOKEN", "turn-token"))
            Expect.equal (Map.tryFind "CLAUDE_CODE_OAUTH_TOKEN" resolved) (Some "turn-token") "the turn's credential is set"
            Expect.equal (Map.tryFind "ANTHROPIC_API_KEY" resolved) None "the ambient key never rides along"
            Expect.equal (Map.tryFind "HOME" resolved) (Some "/data/agent-home") "the CLI gets the scratch HOME"
            Expect.equal (Map.tryFind "HTTPS_PROXY" resolved) (Some "http://proxy:3128") "proxy config passes through"
            Expect.equal (Map.tryFind "YESSION_LAUNCH" resolved) None "the launch envelope never reaches the CLI"
            // The documented ambient last resort passes exactly the two credential vars.
            let ambientRun = Sandboxes.AgentSandbox.envFor ambient "/data/agent-home" None
            Expect.equal (Map.tryFind "ANTHROPIC_API_KEY" ambientRun) (Some "ambient-key") "the ambient key passes when nothing displaces it"
            Expect.equal (Map.tryFind "CLAUDE_CODE_OAUTH_TOKEN" ambientRun) (Some "ambient-token") "so does the ambient token"

        testCase "a sandbox's own process needs a backend that has one" <| fun () ->
            // `cmd` is compose's `command`, and only a container has a `Cmd` to replace. A
            // host or srt sandbox is a confinement around spawns, so the ask is refused
            // rather than ignored — a sandbox that silently did not run what it was asked
            // to run is worse than one that says so.
            // `Confinement` cannot CARRY a command — that is the union's job, and no test can
            // exercise a state the type has no representation for. What is left to check is
            // the question the union cannot settle: whether this backend hosts a container.
            let asContainer =
                { EnvironmentSpec.defaults with
                    Runtime = Container { ContainerSpec.defaults with Command = Some "postgres -c fsync=off" } }
            Expect.isError (Sandboxes.forBackend None HostBackend (DockerFixture.quietNetwork ()) "s" asContainer) "the host backend runs no container"
            Expect.isError (Sandboxes.forBackend None SrtBackend (DockerFixture.quietNetwork ()) "s" asContainer) "nor does srt"
            Expect.isOk (Sandboxes.forBackend None DockerBackend (DockerFixture.quietNetwork ()) "s" asContainer) "docker does"

        testCase "the refusal says what was asked for and what would host it" <| fun () ->
            // A refusal nobody can act on gets worked around instead of fixed.
            let asContainer =
                { EnvironmentSpec.defaults with
                    Runtime = Container { ContainerSpec.defaults with Command = Some "npm start" } }
            match Sandboxes.forBackend None HostBackend (DockerFixture.quietNetwork ()) "s" asContainer with
            | Ok _ -> failwith "expected a refusal"
            | Error e ->
                Expect.isTrue (e.Contains "npm start") "it quotes the command"
                Expect.isTrue (e.Contains "docker") "and names the backend that could run it"

        testCase "a sandbox with no command is unaffected on every backend" <| fun () ->
            // The guard above must not have cost the ordinary sandbox anything.
            Expect.isOk (Sandboxes.forBackend None HostBackend (DockerFixture.quietNetwork ()) "s" EnvironmentSpec.defaults) "host still works"
            // Docker always IS a container: a spec that asked for nothing gets the defaults
            // rather than a second, container-less docker path.
            Expect.isOk (Sandboxes.forBackend None DockerBackend (DockerFixture.quietNetwork ()) "s" EnvironmentSpec.defaults) "so does docker"

        testCase "the srt config denies every read, and the policy's paths are the holes in it" <| fun () ->
            // Denying only the operator's home left everything nobody thought to name —
            // another session's data directory, a checkout this session was never given —
            // readable by every command the agent issues.
            let policy =
                { Support.emptyPolicy with
                    ReadPaths = [ "/opt/tools" ]
                    WritePaths = [ "/data/workspace" ] }
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime [ "/usr" ]) policy
            Expect.equal config.DenyRead [ "/" ] "the denied region is the whole filesystem"
            Expect.equal
                config.AllowRead
                [ "/opt/tools"
                  "/data/workspace"
                  (Sandboxes.SessionLayout.tmpDir ())
                  "/dev/stdout"
                  "/dev/stderr"
                  "/dev/null"
                  "/usr" ]
                "read paths, everything writable (a workspace that cannot be read is no workspace), and the host runtime"

        // Connecting to a unix socket is its own permission, and the file halves do not add
        // up to it. Measured: a sandbox holding the nix daemon socket readable and writable,
        // with `test -S` passing, was refused by nix with "could not connect to any lix
        // socket" — because srt's `network.allowUnixSockets` named nothing.
        testCase "a granted socket reaches srt as a socket, not as two file grants" <| fun () ->
            let leaves = [ Socket "/nix/var/nix/daemon-socket/socket" ]
            match Sandboxes.grantsFrom leaves with
            | Error e -> failwithf "expected a grant, got %s" e
            | Ok granted ->
                Expect.equal granted.Sockets [ "/nix/var/nix/daemon-socket/socket" ] "it is a socket grant"
                // And still the file halves, because talking to one does both and the node
                // has to be reachable before it can be connected to.
                Expect.isTrue (List.contains "/nix/var/nix/daemon-socket/socket" granted.Reads) "readable too"
                Expect.isTrue (List.contains "/nix/var/nix/daemon-socket/socket" granted.Writes) "and writable"

        // The end of that wire: what srt is actually told. A grant the config never carries
        // is a grant that does not exist, which is the whole fault this fixes.
        testCase "the srt config carries the sockets a sandbox may connect to" <| fun () ->
            let policy = { Support.emptyPolicy with Sockets = [ "/var/run/docker.sock" ] }
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) policy
            Expect.equal config.AllowUnixSockets [ "/var/run/docker.sock" ] "it rides through"

        // Nobody named one, so nothing is reachable — srt's own default, stated rather than
        // left to be inferred.
        testCase "a sandbox that names no socket may connect to none" <| fun () ->
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) Support.emptyPolicy
            Expect.equal config.AllowUnixSockets [] "no sockets, none allowed"

        // --- what this host can actually express -------------------------------------------

        // The measured split, and the reason the whole layer exists: one declaration is a
        // scoped grant on a Mac and, on Linux, either every unix socket or none.
        testCase "srt scopes a socket by path on macOS and cannot on Linux" <| fun () ->
            Expect.isTrue
                (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin |> HostLimits.can HostDistinction.SocketsByPath)
                "Seatbelt takes a network-outbound rule on the path"
            Expect.isFalse
                (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Linux |> HostLimits.can HostDistinction.SocketsByPath)
                "seccomp-bpf cannot read a socket path out of user-space memory"
            for platform in [ Node.Base.Platform.Darwin; Node.Base.Platform.Linux ] do
                Expect.isTrue
                    (Sandboxes.limitsFor SrtBackend platform |> HostLimits.can HostDistinction.EgressByHost)
                    (sprintf "egress it scopes on both, through its own proxy (%A)" platform)

        // docker's egress is unfiltered, which until now was `AllowedDomains = None` and
        // unsaid anywhere a person could read it.
        testCase "docker binds a socket by path and filters no egress" <| fun () ->
            let docker = Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux
            Expect.isTrue (HostLimits.can HostDistinction.SocketsByPath docker) "a bind mount is per path"
            Expect.isFalse (HostLimits.can HostDistinction.EgressByHost docker) "and it filters nothing"

        // A device node is a provision, as a named volume is: only docker has a `--device`
        // to put one in, and every other backend withholds the grant with a reason.
        testCase "only docker passes a device of the host through" <| fun () ->
            let passes =
                [ DockerBackend; SrtBackend; HostBackend; SeatbeltBackend ]
                |> List.filter (fun backend ->
                    Sandboxes.limitsFor backend Node.Base.Platform.Linux |> HostLimits.can HostDistinction.Devices)
            Expect.equal passes [ DockerBackend ] "docker, and no other backend"

        // A capability is a provision too: only docker makes a container whose set of
        // capabilities it can add to.
        testCase "only docker adds a capability to a sandbox" <| fun () ->
            let adds =
                [ DockerBackend; SrtBackend; HostBackend; SeatbeltBackend ]
                |> List.filter (fun backend ->
                    Sandboxes.limitsFor backend Node.Base.Platform.Linux |> HostLimits.can HostDistinction.KernelCapabilities)
            Expect.equal adds [ DockerBackend ] "docker, and no other backend"

        testCase "a granted capability reaches the policy of a docker sandbox by its name" <| fun () ->
            let granted =
                Sandboxes.grantsFrom
                    [ Capability (LinuxCapability.parse "SETUID" |> expect)
                      Capability (LinuxCapability.parse "SYS_CHROOT" |> expect) ]
                |> expect
            Expect.equal
                (granted.LinuxCapabilities |> List.map LinuxCapability.text)
                [ "SETUID"; "SYS_CHROOT" ]
                "each name, in the order of the leaves"

        // The backend's own consequences ride its baseline, not every repo's file. The
        // session bind-mounts checkouts owned by the operator's uid into a container
        // running as the image's user, and git refuses a repository its caller does not
        // own — so the backend says safe.directory, in git's env spelling.
        testCase "a docker policy trusts the bind-mounted checkouts by default" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    DockerBackend (Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux) Map.empty Map.empty None None None None
                    []
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal (policy.Env |> Map.tryFind "GIT_CONFIG_KEY_0") (Some "safe.directory") "the key"
            Expect.equal (policy.Env |> Map.tryFind "GIT_CONFIG_VALUE_0") (Some "*") "every path the session mounted"

        // On macOS the inherited PATH's `git` is Apple's xcode-select shim, which dies under
        // seatbelt before git runs. The session names a working one (`YESSION_BIN_GIT`) for
        // its own verbs; a terminal in the sandbox has to be able to find the same one.
        testCase "the git this session names is the first git on a confined terminal's PATH" <| fun () ->
            let ambient = Map.ofList [ "PATH", "/usr/bin:/bin"; "YESSION_BIN_GIT", "/nix/store/x-git/bin/git" ]
            for backend in [ SrtBackend; SeatbeltBackend ] do
                let policy = hostFamilyPolicy backend ambient []
                Expect.equal (policy.Env |> Map.tryFind "PATH") (Some "/nix/store/x-git/bin") (sprintf "%s: the named git, and not the Manager's PATH" (SandboxBackend.describe backend))

        // The `host` backend confines nothing, so it keeps the PATH of the Manager behind
        // the git that the session names.
        testCase "a host terminal keeps the Manager's PATH behind the named git" <| fun () ->
            let ambient = Map.ofList [ "PATH", "/usr/bin:/bin"; "YESSION_BIN_GIT", "/nix/store/x-git/bin/git" ]
            let policy = hostFamilyPolicy HostBackend ambient []
            Expect.equal (policy.Env |> Map.tryFind "PATH") (Some "/nix/store/x-git/bin:/usr/bin:/bin") "named git first, the rest kept"

        // A confined sandbox has on PATH only what it was granted. On a Mac the Manager's
        // PATH held Apple's shims of the developer tools, which no operator granted. With no
        // grant, PATH names a directory that holds no program: an empty PATH is the
        // current directory to a shell.
        testCase "a confined sandbox with no grant has no program on PATH" <| fun () ->
            let ambient = Map.ofList [ "PATH", "/usr/bin:/bin" ]
            for backend in [ SrtBackend; SeatbeltBackend ] do
                let policy = hostFamilyPolicy backend ambient []
                Expect.equal (policy.Env |> Map.tryFind "PATH") (Some "/var/empty") (sprintf "%s: no directory of the Manager's PATH" (SandboxBackend.describe backend))

        // The container brings its own git on its own PATH, so the host's YESSION_BIN_GIT is
        // not added under docker — and MUST not be, because doing so made `fromGrants` set
        // PATH to that dir plus the manager's host PATH, DROPPING the image's own bins. The
        // keepalive then could not find `cat`/`tail`, the container exited 127 at start, and
        // every new docker sandbox failed with a 409 on the exec that found it already gone.
        testCase "the host's named git is not forced onto a docker sandbox's PATH" <| fun () ->
            let ambient = Map.ofList [ "PATH", "/usr/bin:/bin"; "YESSION_BIN_GIT", "/nix/store/x-git/bin/git" ]
            let policy =
                Sandboxes.policyFor
                    DockerBackend (Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux) ambient Map.empty None None None None
                    []
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            // No PATH from policy means the image's own PATH stands — the whole reason the
            // keepalive's cat/rm/mv/tail resolve. A PATH here at all is the regression.
            Expect.equal (policy.Env |> Map.tryFind "PATH") None "docker keeps the image's PATH; the host git is not imposed"

        testCase "a spec that names the git trio still wins over the docker baseline" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    DockerBackend (Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux) Map.empty
                    (Map.ofList [ "GIT_CONFIG_COUNT", "0" ])
                    None None None None
                    []
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal (policy.Env |> Map.tryFind "GIT_CONFIG_COUNT") (Some "0") "a baseline, not a mandate"

        // The prompt promises every sandbox sets `$TMPDIR`. The srt backends redirect it to
        // the session's `tmp/`; the container's own `/tmp` is already private, so the
        // promise there is a name, not a redirect — and an unset one would be a broken
        // promise in the one backend where `/tmp` was fine.
        testCase "a docker sandbox names its private /tmp as TMPDIR" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    DockerBackend (Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux) Map.empty Map.empty None None None None
                    []
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal (policy.Env |> Map.tryFind "TMPDIR") (Some "/tmp") "named, so the prompt's promise holds"

        // The host/srt pty runs `/bin/sh -i` (readline-backed on macOS), and readline in a
        // non-UTF-8 locale reads a typed em-dash's high bytes as Meta keybindings that displace
        // the line — `text — split` submitted as `splittext`. Docker floors this from its own
        // baseline (its image ships no locale); the host inherits the operator's, which on a Mac
        // with LANG/LC_* unset is nothing at all, so the baseline seeds one. A repo agent typing
        // an em-dash lost turns to this across four sessions before the floor was added.
        testCase "a confined terminal gets a UTF-8 locale so typed multibyte input survives readline" <| fun () ->
            for backend in [ SrtBackend; HostBackend ] do
                let seeded =
                    Sandboxes.policyFor
                        backend (Sandboxes.limitsFor backend Node.Base.Platform.Darwin) (Map.ofList [ "PATH", "/usr/bin" ]) Map.empty None None None None
                        []
                        Set.empty
                        EnvironmentSpec.defaults
                    |> expect
                Expect.equal (seeded.Env |> Map.tryFind "LANG") (Some "C.UTF-8") (sprintf "%s: an absent locale is floored" (SandboxBackend.describe backend))
                let inherited =
                    Sandboxes.policyFor
                        backend (Sandboxes.limitsFor backend Node.Base.Platform.Darwin) (Map.ofList [ "PATH", "/usr/bin"; "LANG", "en_US.UTF-8" ]) Map.empty None None None None
                        []
                        Set.empty
                        EnvironmentSpec.defaults
                    |> expect
                Expect.equal (inherited.Env |> Map.tryFind "LANG") (Some "en_US.UTF-8") (sprintf "%s: a UTF-8 locale the operator has is kept, not overwritten" (SandboxBackend.describe backend))

        // The downstream half: a non-UTF-8 locale is DROPPED, not floored under, because in
        // glibc LC_ALL and LC_CTYPE outrank LANG — a C.UTF-8 seeded beneath an inherited
        // `LC_ALL=C` would never reach readline. Removing every non-UTF-8 locale var is what
        // leaves a surviving UTF-8 one, or the floor, actually in charge.
        testCase "a broken inherited locale is dropped so it cannot outrank the floor" <| fun () ->
            let mixed = Sandboxes.localeForReadline (Map.ofList [ "PATH", "/usr/bin"; "LC_ALL", "C"; "LANG", "en_US.UTF-8" ])
            Expect.equal (Map.tryFind "LC_ALL" mixed) None "the C LC_ALL that would have overridden is gone"
            Expect.equal (Map.tryFind "LANG" mixed) (Some "en_US.UTF-8") "the UTF-8 LANG it was masking now stands"
            Expect.equal (Map.tryFind "PATH" mixed) (Some "/usr/bin") "a non-locale variable is untouched"
            let allBroken = Sandboxes.localeForReadline (Map.ofList [ "LANG", "C"; "LC_CTYPE", "POSIX" ])
            Expect.equal (Map.tryFind "LANG" allBroken) (Some "C.UTF-8") "nothing UTF-8 survived, so LANG is floored"
            Expect.equal (Map.tryFind "LC_CTYPE" allBroken) None "and the POSIX LC_CTYPE that would re-break it is gone"

        // What the container backend actually DOES with a grant. Until this, the policy
        // carried granted paths and sockets, `limitsFor` claimed docker scopes a socket
        // by path, and `DockerSandbox` dropped every one — a grant that read as held and
        // reached nothing.
        testCase "a docker policy speaks the container's spelling of its grants" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    DockerBackend (Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux) Map.empty Map.empty None None None None
                    [ Mount { From = "/host/cache"; At = "/cache"; Mode = ResourceMountMode.Write }
                      Socket "/run/thing.sock"
                      Volume ("warm", "/nix", ResourceMountMode.Write) ]
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            // The start-up checks probe these from INSIDE the container, so the host
            // spelling (/host/cache) would report a healthy sandbox broken.
            Expect.isTrue (List.contains "/cache" policy.WritePaths) "a mount is checked where it was mounted"
            Expect.isFalse (List.contains "/host/cache" policy.WritePaths) "never where the host keeps it"
            Expect.isTrue (List.contains "/nix" policy.WritePaths) "a volume's target is a write place"
            Expect.equal policy.Volumes [ "warm", "/nix", ResourceMountMode.Write ] "and the volume itself is held, name and target"
            Expect.equal (policy.Binds |> List.map (fun b -> b.At)) [ "/cache" ] "the bind rides verbatim"

        testCase "the container's mounts carry its grants beside what it declared" <| fun () ->
            let policy =
                { Support.emptyPolicy with
                    Binds = [ { From = "/host/cache"; At = "/cache"; Mode = ResourceMountMode.Read } ]
                    Sockets = [ "/run/thing.sock" ]
                    Volumes = [ "warm", "/nix", ResourceMountMode.Write ] }
            let mounts = Sandboxes.DockerSandbox.mountPlan "/ws" [] policy
            Expect.equal
                mounts
                [ { Source = SessionWorkspace; Target = "/ws"; Mode = ReadWrite }
                  { Source = HostPath "/host/cache"; Target = "/cache"; Mode = ReadOnly }
                  { Source = HostPath "/run/thing.sock"; Target = "/run/thing.sock"; Mode = ReadWrite }
                  { Source = NamedVolume "warm"; Target = "/nix"; Mode = ReadWrite } ]
                "workspace, then declared, then binds, sockets and volumes"

        testCase "a read volume mounts read-only" <| fun () ->
            let policy = { Support.emptyPolicy with Volumes = [ "warm", "/nix", ResourceMountMode.Read ] }
            Expect.isTrue
                (Sandboxes.DockerSandbox.mountPlan "/ws" [] policy
                 |> List.contains { Source = NamedVolume "warm"; Target = "/nix"; Mode = ReadOnly })
                "the sandbox cannot write what each other session builds from"

        // The daemon answers 200 and then writes a failed pull's error as the last line of
        // the stream, which ends normally.
        testCaseAsync "a progress stream whose last event is an error drains to that error" <| async {
            let client = Fable.Dockerode.create ()
            let stream = Fable.Dockerode.createPassThrough ()
            stream.write "{\"status\":\"Pulling fs layer\",\"id\":\"a1\"}\n" |> ignore
            stream.write "{\"errorDetail\":{\"message\":\"unexpected EOF\"},\"error\":\"unexpected EOF\"}\n" |> ignore
            stream.``end`` ()
            let! drained = Sandboxes.DockerSandbox.drainProgress client stream
            Expect.equal drained (Error "unexpected EOF") "the daemon's message, not Ok"
        }

        testCaseAsync "a progress stream with no error event drains to Ok" <| async {
            let client = Fable.Dockerode.create ()
            let stream = Fable.Dockerode.createPassThrough ()
            stream.write "{\"status\":\"Status: Downloaded newer image for alpine:3\"}\n" |> ignore
            stream.``end`` ()
            let! drained = Sandboxes.DockerSandbox.drainProgress client stream
            Expect.equal drained (Ok ()) "a pull that finished"
        }

        testCase "a workspace already provided by any mount gets no volume over it" <| fun () ->
            // The checkout case: the workdir sits under the /repos bind, and a workspace
            // volume at the deeper path would shadow it with an empty directory.
            let declared = [ { Source = HostPath "/host/repos"; Target = "/repos"; Mode = ReadWrite } ]
            let mounts = Sandboxes.DockerSandbox.mountPlan "/repos/octo/hello" declared Support.emptyPolicy
            Expect.equal mounts declared "the bind IS the workspace's backing"

        // The other side of the same coin: a backend with no volumes to provide withholds
        // the grant loudly instead of holding it and never mounting it.
        testCase "a volume granted to a host-family sandbox is withheld, not dropped" <| fun () ->
            match
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Volume ("warm", "/nix", ResourceMountMode.Write) ]
                    Set.empty
                    EnvironmentSpec.defaults
            with
            | Ok _ -> failwith "expected the sandbox to be refused"
            | Error reason -> Expect.isTrue (reason.Contains "container") (sprintf "names the fix, said: %s" reason)

        // The same leaf held through `wants:` alone keeps the posture's promise instead:
        // silently absent, exactly as it would be on a host whose operator never offered
        // it. Before this, a want the operator DID declare but the host could not realise
        // refused the whole sandbox — the one word `wants:` exists to avoid.
        testCase "a want this host cannot realise degrades to absent instead of refusing" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Volume ("warm", "/nix", ResourceMountMode.Write) ]
                    (Set.ofList [ Volume ("warm", "/nix", ResourceMountMode.Write) ])
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal policy.Volumes [] "the want is absent, not half-held"

        // The daemon workaround wraps the container's own process: a declared command
        // runs behind it, and nothing declared idles behind it. Symlinked /etc files
        // are materialised so Docker 29's os.Root exec-user resolution can read them.
        testCase "a container's start command carries the /etc materialisation" <| fun () ->
            match Sandboxes.DockerSandbox.startCommand None (Some "./serve --port 80") with
            | [| "sh"; "-c"; script |] ->
                Expect.isTrue (script.Contains "-L /etc/$f") "fixes the symlinks first"
                // libgit2's copy of the checkout trust: nix's flake fetcher ignores the
                // policy env's GIT_CONFIG spelling, so the file half exists for it.
                Expect.isTrue (script.Contains "/etc/gitconfig") "then trusts the mounted checkouts for libgit2"
                // The handshake the backend's first exec waits on: an exec before the
                // fixes trips the very daemon bug they repair.
                Expect.isTrue (script.Contains ("echo " + Sandboxes.DockerSandbox.startedMark)) "then says the fixes are in, on its own stdout"
                Expect.isTrue (script.EndsWith "./serve --port 80") "then runs what was declared"
            | other -> failwithf "expected a sh -c wrap, got %A" other
            match Sandboxes.DockerSandbox.startCommand None None with
            | [| "sh"; "-c"; script |] ->
                Expect.isTrue (script.EndsWith "exec tail -f /dev/null") "nothing declared still idles for exec"
            | other -> failwithf "expected a sh -c wrap, got %A" other

        // compose composes the two: the container's own process is the entrypoint's
        // command. The declared string keeps its meaning — a shell sequence — so it goes
        // behind the entrypoint as `sh -c` of itself, each word quoted for the `sh -c` the
        // daemon workaround already wraps everything in.
        testCase "a declared command runs behind the entrypoint, as its command" <| fun () ->
            match Sandboxes.DockerSandbox.startCommand (Some [ "nix"; "develop"; "--command" ]) (Some "./serve --port 80") with
            | [| "sh"; "-c"; script |] ->
                Expect.isTrue
                    (script.EndsWith "exec 'nix' 'develop' '--command' 'sh' '-c' './serve --port 80'")
                    (sprintf "the entrypoint, then sh -c of the sequence, got: %s" script)
            | other -> failwithf "expected a sh -c wrap, got %A" other
            match Sandboxes.DockerSandbox.startCommand (Some [ "nix"; "develop"; "--command" ]) None with
            | [| "sh"; "-c"; script |] ->
                Expect.isTrue (script.EndsWith "exec tail -f /dev/null") "and nothing declared still idles bare — the entrypoint is for work, and idling is not work"
            | other -> failwithf "expected a sh -c wrap, got %A" other

        // A granted socket on Linux is COARSENED, not lost: the policy still holds it, says so,
        // and the backend is told to do the wider thing. All three, because any two without
        // the third is a lie — a report about something that did not happen, or a widening
        // nobody was told about.
        testCase "a socket this host cannot scope is still granted, said, and widened" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    // Linux: the host that cannot make this distinction, which is the whole
                    // case. On darwin there is nothing to coarsen and nothing to report.
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Linux) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Socket "/run/docker.sock" ]
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal policy.Sockets [ "/run/docker.sock" ] "still granted"
            match policy.Realisation with
            | [ Socket "/run/docker.sock", LeafRealisation.Coarsened got ] ->
                Expect.equal got "sock:*" "and said, as any socket on this host"
            | other -> failwithf "expected one coarsened socket, got %A" other
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) policy
            Expect.isTrue config.AllowAllUnixSockets "and the backend does the wider thing it said it would"

        // The common case says nothing. A host that can express the whole selection must not
        // produce a "no degradations" report for somebody to read past.
        testCase "a host that can express the grant reports nothing" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Mount { From = "/opt/tools"; At = "/opt/tools"; Mode = ResourceMountMode.Read }
                      Variable ("LANG", VariableValue.Text "C.UTF-8") ]
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal policy.Realisation [] "nothing to say"
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) policy
            Expect.isFalse config.AllowAllUnixSockets "and nothing widened"

        // --- what a sandbox is asked to prove before it is declared started -----------------

        // The order is the whole design. A HOME that cannot be written makes half the list
        // fail, so it goes first and only the first failure is reported — a report naming all
        // twenty buries the one that explains the other nineteen.
        testCase "after the programs, the checks lead with the two places every toolchain writes" <| fun () ->
            let policy =
                { Support.emptyPolicy with
                    WritePaths = [ "/data/workspace" ]
                    ReadPaths = [ "/opt/tools" ]
                    Env = Map.ofList [ "HOME", "/data/home"; "TMPDIR", "/data/tmp" ] }
            let places =
                SandboxVerification.plan [] policy
                |> List.filter (fun c -> match c.Asks with SandboxAsk.Program _ -> false | _ -> true)
            match places |> List.map (fun c -> c.What) with
            | first :: second :: rest ->
                Expect.isTrue (first.Contains "/data/home") (sprintf "HOME first, said: %s" first)
                Expect.isTrue (second.Contains "/data/tmp") (sprintf "then TMPDIR, said: %s" second)
                Expect.isTrue (rest |> List.exists (fun w -> w.Contains "/data/workspace"))
                    (sprintf "then what was granted, said: %A" rest)
                Expect.isTrue (rest |> List.exists (fun w -> w.Contains "/opt/tools"))
                    (sprintf "including what was granted read-only, said: %A" rest)
            | other -> failwithf "expected a list leading with HOME and TMPDIR, got %A" other

        // A path that is writable is readable — #320 made that a rule — so checking the read
        // of it says the less useful half of something already asserted, and costs a probe on
        // the path to every sandbox start.
        testCase "a path granted writable is not checked twice" <| fun () ->
            let policy =
                { Support.emptyPolicy with
                    WritePaths = [ "/data/workspace" ]
                    ReadPaths = [ "/data/workspace"; "/opt/tools" ] }
            let mentions = SandboxVerification.plan [] policy |> List.filter (fun c -> c.What.Contains "/data/workspace")
            Expect.equal (List.length mentions) 1 "once, as a write"

        // A sandbox on the host has on PATH only its grants. A program that yession's own jobs
        // run and that the operator did not grant fails the sandbox's start, with its name,
        // before any other check runs it.
        testCase "the checks ask first for each program that yession's jobs run" <| fun () ->
            let policy = { Support.emptyPolicy with WritePaths = [ "/data/workspace" ] }
            let asked =
                SandboxVerification.plan FileJobs.programs policy
                |> List.takeWhile (fun c -> match c.Asks with SandboxAsk.Program _ -> true | _ -> false)
                |> List.choose (fun c -> match c.Asks with SandboxAsk.Program name -> Some name | _ -> None)
            Expect.isEmpty
                (List.except asked FileJobs.programs)
                (sprintf "each program of the file tools, before the places, asked: %A" asked)

        // The programs of a job are read off the jobs, so a job that runs a new program is
        // asked for at the start without a list to keep beside it.
        testCase "the programs of the file tools are the programs their jobs run" <| fun () ->
            let job = FileJobs.search "x" (PathOperand.ofPath "/w") None
            Expect.isTrue (List.contains "grep" FileJobs.programs && List.contains "grep" job.Programs) "grep, from search"

        // The job asks for its programs before its script runs. The answer for a missing one
        // is a sentence that names it, for the agent to tell a person.
        testCase "a job names a program that its sandbox does not have, and exits 127" <| fun () ->
            let exec = SandboxJob.exec TerminalShell.posix None (FileJobs.read (PathOperand.ofPath "/w/f"))
            let script = exec.Arguments |> List.find (fun a -> a.Contains "command -v")
            Expect.isTrue
                (script.Contains "command -v 'cat'" && script.Contains "exit 127" && script.Contains "this sandbox has no cat on its PATH")
                (sprintf "asks for cat first, said: %s" script)

        // Nothing is enforced, so nothing can fail — and a check that always passes reads as
        // coverage while being none.
        testCase "an unconfined sandbox is asked to prove nothing" <| fun () ->
            let policy =
                { Support.emptyPolicy with
                    Filesystem = Unconfined
                    WritePaths = [ "/data/workspace" ]
                    Env = Map.ofList [ "HOME", "/data/home" ] }
            Expect.equal (SandboxVerification.plan [] policy) [] "no confinement, no claim to check"

        // What a person actually reads. The probe exits with a number and says nothing; the
        // sentence has to come from the plan, and it has to say that the rest went unchecked
        // or a reader assumes everything else passed.
        testCase "a failure is explained in the words of whoever has to fix it" <| fun () ->
            let policy =
                { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] }
            let checks = SandboxVerification.plan [] policy
            let said = SandboxVerification.explain checks (string (homeCheckAt [] policy))
            Expect.isTrue (said.Contains "/data/home" && said.Contains "$HOME") (sprintf "names the path and why it matters, said: %s" said)

        // A person who fixes one fault sees every other fault in the same report, and not one
        // more after each fix.
        testCase "every failure is explained, not only the first" <| fun () ->
            let policy =
                { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home"; "TMPDIR", "/data/tmp" ] }
            let checks = SandboxVerification.plan [] policy
            let at path = checks |> List.findIndex (fun c -> match c.Asks with SandboxAsk.Writable p -> p = path | _ -> false)
            let said = SandboxVerification.explain checks (sprintf "%d\n%d\n" (at "/data/home") (at "/data/tmp"))
            Expect.isTrue (said.Contains "/data/home" && said.Contains "/data/tmp") (sprintf "both, said: %s" said)

        // The checks of the places run mkdir, touch and rm. Without one of those, each place
        // fails for the same reason, and a list of them hides that reason.
        testCase "a missing program stops the checks of the places" <| fun () ->
            let policy = { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] }
            let checks = SandboxVerification.plan [] policy
            let script = (SandboxVerification.job checks).Script
            let stop = script.IndexOf "|| exit 1"
            let home = script.IndexOf "'/data/home'"
            Expect.isTrue (stop > 0 && stop < home) (sprintf "the stop is before the check of HOME, script: %s" script)

        testCase "a missing program says that the places were not checked" <| fun () ->
            let policy = { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] }
            let checks = SandboxVerification.plan [] policy
            let said = SandboxVerification.explain checks "0"
            Expect.isTrue (said.Contains "were not checked") (sprintf "said: %s" said)

        // Each missing program has the same cause and the same remedy. A sentence for each
        // repeated the remedy once for each program (eleven times, in session
        // F3BTA7BN056TKEDQ0K7B9EZT0R).
        testCase "the programs that are missing share one remedy" <| fun () ->
            let checks = SandboxVerification.plan [ "cat"; "grep" ] Support.emptyPolicy
            let said = SandboxVerification.explain checks "0\n1\n2\n3\n4\n"
            let times = said.Split "exec resource" |> Array.length |> fun parts -> parts - 1
            Expect.equal times 1 (sprintf "said: %s" said)

        testCase "the programs that are missing are each named" <| fun () ->
            let checks = SandboxVerification.plan [ "cat"; "grep" ] Support.emptyPolicy
            let said = SandboxVerification.explain checks "0\n1\n2\n3\n4\n"
            Expect.isTrue ([ "mkdir"; "touch"; "rm"; "cat"; "grep" ] |> List.forall said.Contains) (sprintf "said: %s" said)

        // The PATH shows what the sandbox holds. With it, a sandbox that selected no grant
        // of the tools is plain from the refusal alone.
        testCase "a missing program names the PATH that was searched" <| fun () ->
            let policy = { Support.emptyPolicy with Env = Map.ofList [ "PATH", "/nix/store/x-nix/bin" ] }
            let said = SandboxVerification.explain (SandboxVerification.plan [] policy) "0"
            Expect.isTrue (said.Contains "/nix/store/x-nix/bin") (sprintf "said: %s" said)

        testCase "two validations keep the errors of both, in order" <| fun () ->
            let combined : Validation<int * int> =
                validation {
                    let! a = Validation.error "first"
                    and! b = Validation.error "second"
                    return (a, b)
                }
            Expect.equal combined (Error [ "first"; "second" ]) "both errors"

        testCase "a traverse keeps the error of each item that failed" <| fun () ->
            let results = [ 1; 2; 3; 4 ] |> Validation.traverse (fun n -> if n % 2 = 0 then Validation.error (string n) else Validation.ok n)
            Expect.equal results (Error [ "2"; "4" ]) "the even ones, in order"

        // A probe that failed in a way this code cannot place still has to produce a
        // sentence. Silence here would be a sandbox refusing to start for no stated reason,
        // which is the exact fault the whole check exists to remove.
        testCase "a failure it cannot place still says something" <| fun () ->
            let checks = SandboxVerification.plan [] { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/h" ] }
            let said = SandboxVerification.explain checks ""
            Expect.isTrue (said.Contains "without saying which") (sprintf "said: %s" said)

        // --- and what happens when one of them says no --------------------------------------

        // The contract between the two halves, and the one thing neither half can be tested
        // for alone: the number a probe prints when it fails is the number that names that
        // probe. They are written in different functions, so nothing but this stops them
        // drifting one apart — and a sentence naming the wrong check is worse than none,
        // because somebody will go and fix the path it names.
        testCase "the index a probe prints is the index the sentence reads" <| fun () ->
            let policy =
                { Support.emptyPolicy with
                    WritePaths = [ "/data/one"; "/data/two" ]
                    ReadPaths = [ "/opt/three" ]
                    Env = Map.ofList [ "HOME", "/data/home"; "TMPDIR", "/data/tmp" ] }
            let checks = SandboxVerification.plan [] policy
            let lines = (SandboxVerification.job checks).Script.Split '\n'
            let lines = lines |> Array.filter (fun l -> l.Contains "then echo")
            Expect.equal (Array.length lines) (List.length checks) "one line per check"
            checks
            |> List.iter (fun check ->
                let path =
                    match check.Asks with
                    | SandboxAsk.Writable path
                    | SandboxAsk.Readable path
                    | SandboxAsk.Program path -> path
                let line = lines |> Array.find (fun l -> l.Contains (sprintf "'%s'" path))
                let echoed = line.Substring(line.IndexOf "echo " + 5).Split ';' |> Array.head
                let said = SandboxVerification.explain checks echoed
                Expect.isTrue (said.Contains check.What)
                    (sprintf "index %s should name %s, said: %s" echoed check.What said))

        // The wiring, driven end to end without a sandbox: the checks are turned into a
        // program, the program's answer is turned into a sentence, and the sentence names the
        // check that failed. Pins what the pure tests above cannot — that the index a probe
        // prints and the index `explain` reads are the same index.
        testCaseAsync "a sandbox that fails a check does not start, and says which one" <|
            async {
                let policy =
                    { Support.emptyPolicy with
                        WritePaths = [ "/data/workspace" ]
                        Env = Map.ofList [ "HOME", "/data/home" ] }
                // A shell that fails the FIRST check and no other, which is what a real
                // unwritable HOME does.
                match! Yession.Session.SessionEnvironment.verify policy (failingAt (homeCheckAt FileJobs.programs policy)) with
                | Ok () -> failwith "expected the sandbox to be refused"
                | Error reason ->
                    Expect.isTrue (reason.Contains "/data/home")
                        (sprintf "names the check that failed, said: %s" reason)
                    Expect.isFalse (reason.Contains "/data/workspace")
                        (sprintf "and not the ones that never ran, said: %s" reason)
            }

        // A container's "started" is not its "ready", so a failure that names no check is
        // waited out. Driven under a policy whose clock returns at once, so the whole
        // sequence is asserted without spending the two and a half seconds it ships with.
        testCaseAsync "a verification that names nothing is asked again until it settles" <|
            async {
                let policy = { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] }
                let unnamed = ref 3
                let retrying =
                    Yession.Session.SessionEnvironment.verificationPolicy (fun _ -> async { return () })
                match! Yession.Session.SessionEnvironment.verifyUnder retrying policy (settlingAfter unnamed) with
                | Ok () -> Expect.equal unnamed.Value 0 "every unsettled answer was asked again, and the fourth stood"
                | Error reason -> failwithf "expected the sandbox to settle, said: %s" reason
            }

        testCaseAsync "a verification that names a check is believed the first time" <|
            async {
                // The other half: a named failure is the sandbox up and the grant not held,
                // so asking again spends two and a half seconds to be told the same thing.
                let policy = { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] }
                let asked = ref 0
                let counting =
                    sandboxAnswering (fun onChunk ->
                        async {
                            asked.Value <- asked.Value + 1
                            onChunk (Stdout, "0")
                            return Ok { WriteStdin = ignore
                                        CloseStdin = ignore
                                        Kill = ignore
                                        Exited = async { return SandboxExited 1 } }
                        })
                let retrying =
                    Yession.Session.SessionEnvironment.verificationPolicy (fun _ -> async { return () })
                match! Yession.Session.SessionEnvironment.verifyUnder retrying policy counting with
                | Ok () -> failwith "expected the sandbox to be refused"
                | Error _ -> Expect.equal asked.Value 1 "asked once, and believed"
            }

        // A sandbox that cannot run a shell cannot run a command, which is the only thing
        // anybody wants one for. Not a false alarm, and it must not read as a policy fault.
        testCaseAsync "a sandbox that cannot run a command at all is refused in those words" <|
            async {
                let policy = { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] }
                match! Yession.Session.SessionEnvironment.verify policy cannotSpawn with
                | Ok () -> failwith "expected the sandbox to be refused"
                | Error reason ->
                    Expect.isTrue (reason.Contains "cannot run a command at all")
                        (sprintf "said: %s" reason)
            }

        // The invariant the verb exists for, and the only one: srt reads `CLAUDE_CODE_TMPDIR`
        // off this process at wrap time and bakes it into the child's `TMPDIR`, while the
        // policy decides what the child may write. Those are two readers of one decision, and
        // a sandbox whose `TMPDIR` is not in its write list cannot write a temporary file —
        // which is what was measured before this: `W DENY /tmp/claude` inside a sandbox whose
        // own config named `/tmp/claude`.
        testCase "the temp dir srt is told about is the one the sandbox may write" <| fun () ->
            let dir = tempDir ()
            let prepared = Sandboxes.SessionLayout.prepareTmpDir dir
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) Support.emptyPolicy
            Expect.isTrue (List.contains prepared config.AllowWrite)
                (sprintf "the prepared path is writable, allowed: %A" config.AllowWrite)
            Expect.isTrue (List.contains prepared config.AllowRead)
                (sprintf "and readable, since a temp dir that cannot be statted is no temp dir, allowed: %A" config.AllowRead)

        // A sandbox finds what it declared it needs, before anything runs in it. The case
        // this exists for is a toolchain whose FIRST use does something a sandbox cannot —
        // .NET taking a named mutex under /tmp, which NuGet only does when its migration
        // marker is missing.
        testCase "a sandbox's home is made holding what it asked to find there" <| fun () ->
            let home = tempDir () + "/home"
            let path = HomePath.create ".local/share/NuGet/Migrations/1" |> expect
            Sandboxes.SessionLayout.prepareHome Node.Base.Platform.Linux home (Map.ofList [ path, "" ])
            Expect.isTrue
                (Fs.exists (home + "/.local/share/NuGet/Migrations/1"))
                "the file is there, parents and all"

        // A home outlives a restart, so a seed is a starting point rather than a policy:
        // overwriting on every start would silently undo whatever the sandbox has since
        // done with the file.
        testCase "a seed does not overwrite what the sandbox has since written" <| fun () ->
            let home = tempDir () + "/home"
            let path = HomePath.create "tool/state" |> expect
            Sandboxes.SessionLayout.prepareHome Node.Base.Platform.Linux home (Map.ofList [ path, "seeded" ])
            Fs.writeTextAtomic (home + "/tool/state") "the sandbox wrote this"
            Sandboxes.SessionLayout.prepareHome Node.Base.Platform.Linux home (Map.ofList [ path, "seeded" ])
            Expect.equal (Fs.readText (home + "/tool/state")) "the sandbox wrote this" "the later start left it alone"

        // A program makes most of what it keeps in a home, and not what the system makes for
        // each account. .NET answers with an empty path for a data directory that does not
        // exist, and on a Mac that directory is the home's `Library/Application Support`.
        testCase "a new home on a Mac has the data directory that each account has" <| fun () ->
            let home = tempDir () + "/home"
            Sandboxes.SessionLayout.prepareHome Node.Base.Platform.Darwin home Map.empty
            Expect.isTrue
                (Fs.exists (home + "/Library/Application Support"))
                "the directory is there before a program asks for it"

        testCase "a new home off a Mac has no directory of a Mac's" <| fun () ->
            let home = tempDir () + "/home"
            Sandboxes.SessionLayout.prepareHome Node.Base.Platform.Linux home Map.empty
            Expect.isFalse (Fs.exists (home + "/Library")) "nobody measured a tool there, so the home starts empty"

        // Canonical, for the reason `OperatorResources` refuses a path that is not: srt
        // canonicalises an allow-list entry and the OS denies the symlink nodes an access
        // traverses, so a temp dir reached through one is granted under a name nothing uses.
        // A macOS data directory under `/var/folders` is exactly that case, unprompted.
        testCase "the temp dir it prepares is the path the kernel will check" <| fun () ->
            let dir = tempDir ()
            let prepared = Sandboxes.SessionLayout.prepareTmpDir dir
            Expect.equal (Fs.canonical prepared) (Some prepared) "it settled on a path that is its own canonical form"

        // Where a repo-declared sandbox stands. `toRequest` resolves `workdir` against the
        // checkout as everything outside a sandbox says it, and that is deliberately
        // relative — `SessionMain` hands out `repos/octo/hello` so a person, the repo verbs
        // and `set_shell_profile` all say one short thing. The policy is the last place
        // holding the root it is relative to, so it is the place that has to resolve it.
        //
        // Left unresolved, every repo-declared sandbox failed to start: the backend
        // `mkdir`s this path, and against the session process's own cwd it is nowhere.
        testCase "a workdir in the outside vocabulary becomes an absolute directory" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty
                    (Some "/data/workspace") None None (Some "/data/home") []
                    Set.empty
                    { EnvironmentSpec.defaults with WorkingDirectory = Some "repos/octo/hello" }
                |> expect
            Expect.equal
                policy.WorkingDirectory
                (Some "/data/workspace/repos/octo/hello")
                "resolved against the workspace it was made relative to"

        // The other two arms of the same vocabulary, so the case above cannot pass by
        // prefixing everything: an absolute path is already an answer, and asking for
        // nothing is the workspace.
        testCase "a workdir already absolute is left alone, and none at all is the workspace" <| fun () ->
            let workdir spec =
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty
                    (Some "/data/workspace") None None (Some "/data/home") [] Set.empty spec
                |> expect
                |> fun policy -> policy.WorkingDirectory
            Expect.equal
                (workdir { EnvironmentSpec.defaults with WorkingDirectory = Some "/elsewhere" })
                (Some "/elsewhere")
                "an absolute path names itself"
            Expect.equal
                (workdir EnvironmentSpec.defaults)
                (Some "/data/workspace")
                "and a sandbox with no opinion stands in its workspace"

        testCase "the srt config carries the tools, the egress and the temp dir through" <| fun () ->
            let policy = { Support.emptyPolicy with WritePaths = [ "/data/workspace" ]; AllowedDomains = Some [ "api.example.com" ] }
            let config =
                Sandboxes.SrtSandbox.configFor
                    { toolsWithRuntime [] with
                        Bwrap = Some "/usr/bin/bwrap"
                        Socat = Some "/usr/bin/socat"
                        Ripgrep = Some "/usr/bin/rg" }
                    policy
            Expect.isTrue (List.contains "/data/workspace" config.AllowWrite) "the policy's write paths"
            Expect.isTrue (List.contains (Sandboxes.SessionLayout.tmpDir ()) config.AllowWrite) "and the temp dir srt redirects TMPDIR to"
            Expect.equal config.AllowedDomains [ "api.example.com" ] "the egress allowlist rides through"
            Expect.equal config.Bwrap (Some "/usr/bin/bwrap") "the named confinement tool rides through"
            Expect.equal config.Ripgrep (Some "/usr/bin/rg") "and so does the scanner srt will not start without"
            Expect.isFalse config.WeakNesting "the strict profile is what a configured host gets"

        // The rule the case above states in passing — "a workspace that cannot be read is no
        // workspace" — held for the policy's own paths and not for the ones srt adds. The
        // temp dir it redirects TMPDIR to was writable and unreadable at once, so a process
        // could create a file in a directory it could not stat. Derive `AllowRead` from the
        // writable set and this cannot come back; regress the derivation and this goes red.
        testCase "everything a sandbox may write, it may also read" <| fun () ->
            let policy =
                { Support.emptyPolicy with
                    ReadPaths = [ "/opt/tools" ]
                    WritePaths = [ "/data/workspace" ] }
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime [ "/usr" ]) policy
            let unreadable = config.AllowWrite |> List.filter (fun path -> not (List.contains path config.AllowRead))
            Expect.equal unreadable [] "a path that can be written and not read is not a path"

        testCase "a refusal naming a tool this process can execute settled nothing about the host" <| fun () ->
            // srt reports a fork it could not take — no `which` on PATH, a box too busy to
            // hand one out inside a second — as `ripgrep (<path>) not found`. The file is
            // right there, so the host was never the question that got answered.
            Expect.equal
                (Sandboxes.SrtSandbox.startFailure (fun _ -> true) namedToolsConfig)
                Sandboxes.NothingSettled
                "the next sandbox asks again rather than inheriting an answer nobody gave"

        testCase "a refusal naming a tool this process cannot execute is a host that cannot confine" <| fun () ->
            Expect.equal
                (Sandboxes.SrtSandbox.startFailure (fun path -> path <> "/usr/bin/rg") namedToolsConfig)
                Sandboxes.HostCannotConfine
                "that answer does not change while the process lives, so it is not asked again"

        // A sandbox's srt manager runs in a process of its own and is told its config over a
        // pipe. What it is told is the whole of its network policy, so a field the wire drops
        // is a grant the sandbox silently lost — or, for a field whose absence means "allow",
        // one it silently gained.
        testCase "a config reaches its srt host as it was sent" <| fun () ->
            let config =
                { namedToolsConfig with
                    AllowedDomains = [ "api.github.com" ]
                    AllowUnixSockets = [ "/run/nix.sock" ] }
            let sent = Sandboxes.SrtSandbox.HostWire.Start config
            Expect.equal
                (Sandboxes.SrtSandbox.HostWire.parseRequest (Sandboxes.SrtSandbox.HostWire.request sent))
                (Some sent)
                "every field survives the pipe"

        testCase "a confined command line reaches the session as the host sent it" <| fun () ->
            let sent = Sandboxes.SrtSandbox.HostWire.Confined (7, [ "/usr/bin/bwrap"; "--"; "sh"; "-c"; "echo 'two words'" ])
            Expect.equal
                (Sandboxes.SrtSandbox.HostWire.parseReply (Sandboxes.SrtSandbox.HostWire.reply sent))
                (Some sent)
                "the argv, and which wrap it answers"

        testCase "a line the host printed for a person is not a reply" <| fun () ->
            Expect.equal
                (Sandboxes.SrtSandbox.HostWire.parseReply "[SandboxDebug] starting proxy")
                None
                "it is passed on as a log line rather than read as an answer"

        testCase "the srt start policy waits out what settled nothing and believes what did not" <| fun () ->
            // The pace and the decision as VALUES: three attempts a quarter-second apart for
            // a fork this box could not take, and no second ask for a host that has not got
            // the tools — which will not have got them by the third.
            let policy = Sandboxes.SrtSandbox.startPolicy Resilience.Policy.sleep
            let noSuchTool = System.Exception "ripgrep (/usr/bin/rg) not found"
            Expect.equal
                (policy.Classify (Sandboxes.NothingSettled, noSuchTool))
                Resilience.Retry
                "a fork it could not take is a condition that passes"
            Expect.equal
                (policy.Classify (Sandboxes.HostCannotConfine, noSuchTool))
                Resilience.Fatal
                "a host without the tools does not acquire them by waiting"
            Expect.equal
                [ for n in 1 .. 3 -> policy.Schedule n |> Option.map (fun d -> d.TotalMilliseconds) ]
                [ Some 250.0; Some 250.0; None ]
                "two further attempts, a quarter of a second apart, then it is believed"

        testCase "the sentence for a probe that did not run contradicts srt instead of repeating it" <| fun () ->
            let said =
                Sandboxes.SrtSandbox.probeDidNotRun
                    namedToolsConfig
                    3
                    "Sandbox dependencies not available: ripgrep (/usr/bin/rg) not found"
            Expect.isTrue (said.Contains "/usr/bin/rg") "the path srt called missing is named"
            Expect.isTrue
                (said.Contains "executable in this process")
                "beside the thing that contradicts it, so nobody goes looking for a tool that is there"

        testCase "a policy naming no domains gets no egress, never all of it" <| fun () ->
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) Support.emptyPolicy
            Expect.equal config.AllowedDomains [] "srt has no unrestricted mode, so nothing configured means nothing reachable"

        testCase "an install prefix is the tree a runtime was installed AS, never a region above it" <| fun () ->
            // What has to stay readable when reads are scoped: the interpreter, srt's own
            // vendored helper. Nix gives every dependency its own store path, so the store
            // is the unit; an npm install shares one node_modules, so the tree that owns it
            // is; a one-segment answer is a region far larger than what was installed in it.
            Expect.equal
                (Sandboxes.SrtSandbox.installPrefix "/nix/store/abc-nodejs-24/bin/node")
                (Some "/nix/store")
                "under Nix the dependencies are siblings in the store, not children of the prefix"
            Expect.equal
                (Sandboxes.SrtSandbox.installPrefix "/srv/app/node_modules/@anthropic-ai/sandbox-runtime/package.json")
                (Some "/srv/app")
                "an npm install is the tree that owns the node_modules"
            Expect.equal
                (Sandboxes.SrtSandbox.installPrefix "/opt/node22/bin/node")
                (Some "/opt/node22")
                "anywhere else it is the prefix above bin"
            Expect.equal
                (Sandboxes.SrtSandbox.installPrefix "/usr/bin/node")
                None
                "and a one-segment prefix is dropped: /usr is the platform's to name, not an install's"

        // What an operator hands out is a RESOURCE somebody selects, and it arrives through
        // the policy. This list is only the platform's own and the runtimes this process
        // names — it used to fold the operator's `YESSION_SESSION_READ` in as well, which
        // made one variable a ceiling and an unconditional grant at once.
        testCase "the read scope is the platform's and what is running, and nothing an operator hands out" <| fun () ->
            let paths = Sandboxes.SrtSandbox.runtimeReadPaths Node.Base.Platform.Linux [ "/opt/node22/bin/node" ] Map.empty
            Expect.isTrue (List.contains "/usr" paths) "the platform's runtime is there"
            Expect.isTrue (List.contains "/opt/node22" paths) "so is what is already running"

        testCase "the read scope allows /etc by the file, never the directory that holds the secrets" <| fun () ->
            // /etc is the one region in the runtime list that also holds an operator's
            // credentials, so it is named a file at a time. `/etc` itself would re-allow
            // shadow, and every private key a distribution keeps under it.
            Expect.isTrue (List.contains "/etc/ssl" Sandboxes.SrtSandbox.linuxRuntimePaths) "the trust store is named"
            Expect.isFalse (List.contains "/etc" Sandboxes.SrtSandbox.linuxRuntimePaths) "the directory itself is not"

        testCase "an install prefix that is the operator's home is not an allow-back" <| fun () ->
            // `npm i yession` run in a home directory puts the tree at ~/node_modules, whose
            // owning prefix is the home itself — so allowing it back would hand over the
            // whole region this scope exists to deny, and silently.
            let ambient = Map.ofList [ "HOME", "/home/operator" ]
            Expect.isFalse
                (List.contains
                    "/home/operator"
                    (Sandboxes.SrtSandbox.runtimeReadPaths Node.Base.Platform.Linux [ "/home/operator/node_modules/x/package.json" ] ambient))
                "a discovered prefix that is the home is dropped"

        testCase "the read scope's platform list is the platform's, not this box's" <| fun () ->
            Expect.isTrue
                (List.contains "/System" (Sandboxes.SrtSandbox.runtimeReadPaths Node.Base.Platform.Darwin [] Map.empty))
                "a darwin host gets darwin's runtime locations"
            Expect.isFalse
                (List.contains "/System" (Sandboxes.SrtSandbox.runtimeReadPaths Node.Base.Platform.Linux [] Map.empty))
                "and a Linux host does not"

        testCase "the srt config opens .git/config, which a clone cannot avoid writing" <| fun () ->
            let config = Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) Support.emptyPolicy
            Expect.isTrue config.AllowGitConfig "srt's default denies the write every `git clone` makes"

        testCase "an unconfined policy turns srt's filesystem rules off, and only that policy does" <| fun () ->
            let configFor filesystem =
                Sandboxes.SrtSandbox.configFor (toolsWithRuntime []) { Support.emptyPolicy with Filesystem = filesystem }
            Expect.isFalse (configFor Confined).FilesystemDisabled "every ordinary sandbox is confined"
            Expect.isTrue
                (configFor Unconfined).FilesystemDisabled
                "the clone's sandbox is not — a checkout carries names srt refuses to write"

        testCase "the confinement tools: named, blank is absent, and weakening is never a guess" <| fun () ->
            let tools =
                Sandboxes.SrtSandbox.toolsFrom
                    (Map.ofList
                        [ "YESSION_BIN_BWRAP", " /nix/store/x/bin/bwrap "
                          "YESSION_BIN_SOCAT", ""
                          "YESSION_BIN_RIPGREP", "/nix/store/x/bin/rg" ])
                |> expect
            Expect.equal tools.Bwrap (Some "/nix/store/x/bin/bwrap") "a named tool is trimmed and used"
            Expect.equal tools.Ripgrep (Some "/nix/store/x/bin/rg") "every dependency is named, not left to PATH"
            Expect.equal tools.Socat None "a blank one is absent (darwin sets neither), not a path of empty string"
            Expect.equal tools.Nesting Sandboxes.StrictNesting "unconfigured means the strict profile"
            Expect.isTrue
                (List.contains "/usr" tools.Runtime)
                "and the host's own runtime is discovered, not left to a caller to remember"
            Expect.equal
                (Sandboxes.SrtSandbox.toolsFrom (Map.ofList [ "YESSION_NESTED_SANDBOX", "weak" ])
                 |> expect
                 |> fun t -> t.Nesting)
                Sandboxes.WeakNesting
                "a host that refuses strict's fresh /proc asks for the weaker profile explicitly"
            Expect.isError
                (Sandboxes.SrtSandbox.toolsFrom (Map.ofList [ "YESSION_NESTED_SANDBOX", "off" ]))
                "and anything else is a loud error, not a guess at which way to err"

        testCase "an argv survives the shell srt wraps it in" <| fun () ->
            // srt's Linux/macOS wrapper takes a command STRING, so anything an argv can hold
            // has to come back out the other side of a shell intact.
            Expect.equal
                (Sandboxes.SrtSandbox.commandLine "/bin/echo" [ "two words"; "it's"; "$HOME"; "a;b" ])
                "'/bin/echo' 'two words' 'it'\\''s' '$HOME' 'a;b'"
                "spaces, quotes, expansions and separators are all inert"

        // The profile's list is the agent's whole egress: srt is handed it as written, and
        // nothing is added to it on the way.
        testCase "the agent's egress is the profile's network list, and only it" <| fun () ->
            let docs = AgentHost.create "docs.rs" |> Result.defaultWith failwith
            let policy = Sandboxes.AgentSandbox.policyFor [ docs ] "/data/agent-home" Map.empty
            Expect.equal policy.AllowedDomains (Some [ "docs.rs" ]) "the one host the operator named"

        testCase "policy assembly: spec variables win over the baseline; docker takes no baseline" <| fun () ->
            let ambient = Map.ofList [ "PATH", "/usr/bin"; "HOME", "/home/u" ]
            let resolved = Map.ofList [ "HOME", "/workspace-home"; "TOKEN", "t" ]
            let host =
                Sandboxes.policyFor HostBackend (Sandboxes.limitsFor HostBackend Node.Base.Platform.Linux) ambient resolved (Some "/ws") (Some "/repos") None (Some "/ws/home") [] Set.empty EnvironmentSpec.defaults
                |> expect
            Expect.equal (Map.tryFind "HOME" host.Env) (Some "/workspace-home") "the spec's variable wins"
            Expect.equal (Map.tryFind "PATH" host.Env) (Some "/usr/bin") "the baseline fills the rest"
            Expect.equal host.WorkingDirectory (Some "/ws") "the workspace is the default cwd"
            Expect.isTrue
                (List.contains "/repos" host.WritePaths)
                "the repos dir is a write path of its own (Plan 14)"
            let docker = Sandboxes.policyFor DockerBackend (Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux) ambient resolved None None None None [] Set.empty EnvironmentSpec.defaults |> expect
            Expect.equal (Map.tryFind "PATH" docker.Env) None "a docker image supplies its own base env"
            Expect.equal (Map.tryFind "TOKEN" docker.Env) (Some "t") "only the spec's variables inject"

        // A sandbox that inherits a HOME it cannot write is worse off than one with no HOME
        // at all: a tool with none falls back, a tool with one it cannot touch fails. dotnet
        // says so as "The user's home directory could not be determined", which names
        // neither the sandbox nor anything an operator can set.
        testCase "a sandbox has a home of its own, and may write it" <| fun () ->
            let policy = policyOfASandboxWithAHome ()
            Expect.equal (Map.tryFind "HOME" policy.Env) (Some "/data/s/home") "not the operator's, which it is denied"
            Expect.isTrue (List.contains "/data/s/home" policy.WritePaths) "and it may write it, or naming it changed nothing"

        // A program built on CoreFoundation does not read `HOME`. It takes the home from the
        // account, so with `HOME` alone it gets the operator's home, and the profile refuses
        // that home. .NET asks Foundation for the directory where a build keeps its files.
        // A build that got no directory wrote its key into the checkout.
        testCase "a sandbox's home is its home for a program that asks CoreFoundation" <| fun () ->
            let policy = policyOfASandboxWithAHome ()
            Expect.equal
                (Map.tryFind "CFFIXED_USER_HOME" policy.Env)
                (Some "/data/s/home")
                "the name that CoreFoundation reads gives the home that HOME gives"

        // xcrun keeps its cache in the temporary directory of the account, and the profile
        // refuses it. So each command of a shim in `/usr/bin` wrote two errors.
        testCase "a sandbox keeps the cache of xcrun in its own temporary directory" <| fun () ->
            let policy = policyOfASandboxWithAHome ()
            let tmp = Sandboxes.SessionLayout.tmpDir ()
            Expect.equal (Map.tryFind "xcrun_db" policy.Env) (Some (tmp + "/xcrun_db")) "the name that xcrun reads gives a file in TMPDIR"
            Expect.equal (Map.tryFind "TMPDIR" policy.Env) (Some tmp) "the same directory that TMPDIR gives"

        // The layout rule, beside the workspace one it copies: `default` keeps the session's
        // own directory, a named sandbox gets its own — two sandboxes exist precisely so
        // that what happens in one does not happen in the other.
        testCase "each sandbox's home is its own, and the default keeps the session's" <| fun () ->
            let named = SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect)
            Expect.equal
                (Sandboxes.SessionLayout.homeFor "/data/s" SandboxRef.defaultRef)
                "/data/s/home"
                "the session's own"
            Expect.notEqual
                (Sandboxes.SessionLayout.homeFor "/data/s" named)
                (Sandboxes.SessionLayout.homeFor "/data/s" SandboxRef.defaultRef)
                "and a named sandbox does not share it"

        // The three facts a sandbox's composition used to decide one at a time, in a place
        // no cheap test could reach. Asserted against the sibling functions rather than
        // restated, so a contribution that stopped deriving from them goes red here — the
        // one path a literal on its own would let drift.
        testCase "the host family works in the directories this session made" <| fun () ->
            let named = SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect)
            let layout = Sandboxes.SessionLayout.forSandbox "/data/s" SrtBackend named
            Expect.equal
                layout.Workspace
                (Some (Sandboxes.SessionLayout.workspaceFor "/data/s" named))
                "the workspace the layout gives it"
            Expect.equal
                layout.Home
                (Some (Sandboxes.SessionLayout.homeFor "/data/s" named))
                "and the home beside it"
            Expect.equal
                layout.SharedRepos
                (Some "/data/s/workspace/repos")
                "and the ONE repos directory, which is the whole point of it being shared"
            Expect.equal
                layout.SharedArtifacts
                (Some "/data/s/workspace/artifacts")
                "and the ONE artifacts store, for the same reason"

        // Nothing here is a policy about containers; it is what a container already is.
        // Hand-copied into the container e2e as `None None None`, which is a test proving
        // its own copy of the answer rather than the product's.
        testCase "a container is given none of them, because its image brings its own" <| fun () ->
            let layout = Sandboxes.SessionLayout.forSandbox "/data/s" DockerBackend SandboxRef.defaultRef
            Expect.equal layout.Workspace None "the spec's workdir says where a terminal starts"
            Expect.equal layout.Home None "the image has a home this process did not make"
            Expect.equal layout.SharedRepos None "and the checkouts arrive as a bind mount instead"
            Expect.equal layout.SharedArtifacts None "as does the artifacts store"

        // The store is under the DEFAULT sandbox's workspace, so a share from there wrote
        // into a directory the policy already allowed. A named sandbox's workspace is a
        // sibling, and a share from one under seatbelt stopped at `mkdir` with "Operation
        // not permitted": the host family is allow-only, and nothing named the store.
        // Asserted through `preparePolicy`, because the policy is what the profile reads.
        testCaseAsync "a named sandbox on the host may write the artifacts store" <|
            async {
                let named = SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect)
                let noSecrets = fun (n: SecretName) -> async { return Error (SecretName.value n) }
                let layout = Sandboxes.SessionLayout.forSandbox "/data/s" SeatbeltBackend named
                match! Sandboxes.preparePolicy SeatbeltBackend noSecrets layout (fun _ _ -> Ok ([], Set.empty)) EnvironmentSpec.defaults () with
                | Error reason -> return failwithf "policy refused: %s" reason
                | Ok policy ->
                    Expect.isTrue
                        (List.contains (Sandboxes.SessionLayout.artifactsDir "/data/s") policy.WritePaths)
                        "the store a share from this sandbox copies into is a write path"
            }

        // A file that has to work on a laptop, in CI, in a Claude Code container and in one
        // of these can branch on this instead of sniffing for clues — which is what it did
        // before, badly. Asserted through `preparePolicy`, because that is where a
        // contribution becomes an environment.
        testCaseAsync "a sandbox's environment names the sandbox" <|
            async {
                let named = SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "gate" |> expect)
                let noSecrets = fun (n: SecretName) -> async { return Error (SecretName.value n) }
                let layout = Sandboxes.SessionLayout.forSandbox "/data/s" SrtBackend named
                match! Sandboxes.preparePolicy SrtBackend noSecrets layout (fun _ _ -> Ok ([], Set.empty)) EnvironmentSpec.defaults () with
                | Error reason -> return failwithf "policy refused: %s" reason
                | Ok policy ->
                    Expect.equal
                        (Map.tryFind "YESSION_SANDBOX" policy.Env)
                        (Some "gate")
                        "the name the repo wrote, which is the name it can branch on"
            }

        // The `YESSION_LAUNCH` rule, for the same reason: a name that can be spoofed is a
        // name nothing can be decided on. A repo says what its sandbox HOLDS; it does not
        // get to say which sandbox it is.
        testCaseAsync "a repo cannot tell its sandbox it is a different one" <|
            async {
                let noSecrets = fun (n: SecretName) -> async { return Error (SecretName.value n) }
                let layout = Sandboxes.SessionLayout.forSandbox "/data/s" SrtBackend SandboxRef.defaultRef
                let spec =
                    { EnvironmentSpec.defaults with
                        EnvironmentVariables = Map.ofList [ "YESSION_SANDBOX", PlainValue "somewhere-else" ] }
                match! Sandboxes.preparePolicy SrtBackend noSecrets layout (fun _ _ -> Ok ([], Set.empty)) spec () with
                | Error reason -> return failwithf "policy refused: %s" reason
                | Ok policy ->
                    Expect.equal
                        (Map.tryFind "YESSION_SANDBOX" policy.Env)
                        (Some "default")
                        "the session's answer, not the file's"
            }

        testCase "the two host-family backends are one family here" <| fun () ->
            // srt confines the host's own paths rather than replacing them, so a
            // contribution that differed between the two would be a difference in what the
            // session made, which is not something confinement changes.
            Expect.equal
                (Sandboxes.SessionLayout.forSandbox "/data/s" HostBackend SandboxRef.defaultRef)
                (Sandboxes.SessionLayout.forSandbox "/data/s" SrtBackend SandboxRef.defaultRef)
                "confinement changes what a sandbox may reach, not what it was given"

        // The operator's half of the ceiling/grant split. `YESSION_SESSION_READ` was a bound
        // AND an unconditional grant at once, so an operator could not offer a path without
        // forcing it on everything, and a repo asking for one could never obtain it. A
        // resource in the profile's `default` is the grant half, said by name.
        testCase "what the operator granted reaches the sandbox without it asking" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Mount { From = "/nix"; At = "/nix"; Mode = ResourceMountMode.Read }
                      Socket "/nix/var/nix/daemon-socket"
                      Endpoint "cache.nixos.org"
                      Variable ("SSL_CERT_FILE", VariableValue.Text "/nix/ca.crt") ]
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.isTrue (List.contains "/nix" policy.ReadPaths) "a read mount is readable"
            Expect.isTrue (List.contains "/nix/var/nix/daemon-socket" policy.WritePaths)
                "a socket is written by anything that talks to it, so granting one half grants nothing"
            Expect.equal (Map.tryFind "SSL_CERT_FILE" policy.Env) (Some "/nix/ca.crt") "and a variable arrives"
            Expect.isTrue
                (policy.AllowedDomains |> Option.defaultValue [] |> List.contains "cache.nixos.org")
                "the granted endpoint is reachable though the sandbox asked for nothing"

        // The distinction the whole model turns on: a grant is not bounded by the ceiling,
        // because the ceiling is what a REPO may ask for and this is what the operator
        // already gave. With an empty ceiling and a grant, the grant still holds.
        testCase "a grant is not bounded by the ceiling a repo is held to" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Endpoint "cache.nixos.org" ]
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal
                (policy.AllowedDomains)
                (Some [ "cache.nixos.org" ])
                "no operator net ceiling is set, and the grant is reachable anyway"

        // Neither backend here has a union mount, so an overlay would be a resource that
        // READS as "the host's copy stays untouched" and BEHAVES as "write into it".
        testCase "an overlay is refused rather than quietly becoming a write" <| fun () ->
            match
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Mount { From = "/h/.npm"; At = "/h/.npm"; Mode = ResourceMountMode.Overlay } ]
                    Set.empty
                    EnvironmentSpec.defaults
            with
            | Ok _ -> failwith "expected a refusal"
            | Error e ->
                Expect.isTrue (e.Contains "/h/.npm") (sprintf "the refusal names the path, said: %s" e)
                Expect.isTrue (e.Contains "read or write") (sprintf "and what to do instead, said: %s" e)

        // The same rule on the backend that briefly forgot it: the host backend CLAIMED
        // `OverlayMounts` while its own comment said no backend does, so an overlay grant
        // realised as-asked and died downstream with an internal-bug sentence — "reached a
        // policy, but it was not realised" — where the operator's mistake deserved the
        // withheld one. A union mount is a provision, like a named volume: not something
        // an unconfined backend can permit into existence.
        testCase "the host backend withholds an overlay with the operator-facing refusal" <| fun () ->
            match
                Sandboxes.policyFor
                    HostBackend (Sandboxes.limitsFor HostBackend Node.Base.Platform.Darwin) Map.empty Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Mount { From = "/h/.npm"; At = "/h/.npm"; Mode = ResourceMountMode.Overlay } ]
                    Set.empty
                    EnvironmentSpec.defaults
            with
            | Ok _ -> failwith "expected a refusal"
            | Error e ->
                Expect.isTrue (e.Contains "read or write") (sprintf "what to write instead, said: %s" e)
                Expect.isFalse (e.Contains "was not realised") (sprintf "never the internal-bug sentence, said: %s" e)

        // A toolchain the operator named is the one that answers, and the only one: a
        // confined sandbox does not get the Manager's PATH behind it.
        // What a session asks at boot of each sandbox of the operator's profile: a program is
        // held when a directory of the sandbox's PATH has it.
        testCase "a program that no directory of PATH holds is unheld" <| fun () ->
            let files = set [ "/nix/coreutils/bin/cat"; "/nix/grep/bin/grep" ]
            Expect.equal
                (Sandboxes.unheld files.Contains [ "/nix/coreutils/bin"; "/nix/grep/bin/" ] [ "cat"; "grep"; "find" ])
                [ "find" ]
                "find, which neither directory has"

        testCase "a sandbox with no directory on PATH holds no program" <| fun () ->
            Expect.equal (Sandboxes.unheld (fun _ -> true) [] [ "cat" ]) [ "cat" ] "nothing to look in"

        testCase "a confined sandbox's PATH is the directories of its grants" <| fun () ->
            let policy =
                Sandboxes.policyFor
                    SrtBackend (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin) (Map.ofList [ "PATH", "/usr/bin" ]) Map.empty (Some "/ws") None None (Some "/ws/home")
                    [ Exec "/nix/store/abc/bin/git" ]
                    Set.empty
                    EnvironmentSpec.defaults
                |> expect
            Expect.equal
                (Map.tryFind "PATH" policy.Env)
                (Some "/nix/store/abc/bin")
                "the granted directory, and nothing that was inherited"

        testCase "a granted executable is readable in its sandbox" <| fun () ->
            let policy = hostFamilyPolicy SrtBackend (Map.ofList [ "PATH", "/usr/bin" ]) [ Exec "/nix/store/abc/bin/git" ]
            Expect.isTrue (List.contains "/nix/store/abc/bin/git" policy.ReadPaths) "the binary that PATH finds can be read"

        // Its directory goes on PATH, so each program beside it is found there. A program
        // that PATH finds and the sandbox cannot read is a program that is not there.
        testCase "the directory of a granted executable is readable in its sandbox" <| fun () ->
            let policy = hostFamilyPolicy SrtBackend Map.empty [ Exec "/nix/store/abc/bin/coreutils" ]
            Expect.isTrue (List.contains "/nix/store/abc/bin" policy.ReadPaths) "the links beside the binary can be read"

        // A repo's `workdir` is validated in two places before it gets here — the decoder
        // refuses an absolute path, `toRequest` clamps it at the checkout — and for a while
        // the policy then dropped it, so all that validation guarded a key with no effect.
        // Regress `WorkingDirectory` back to `workspace` and this is the case that goes red.
        testCase "a sandbox that declared where it starts, starts there" <| fun () ->
            let declared =
                { EnvironmentSpec.defaults with
                    WorkingDirectory = Some "/data/s/workspace/repos/octo/hello" }
            let policy =
                Sandboxes.policyFor
                    SrtBackend
                    (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin)
                    Map.empty
                    Map.empty
                    (Some "/data/s/workspace")
                    (Some "/data/s/workspace/repos")
                    (Some "/data/s/workspace/artifacts")
                    (Some "/data/s/home")
                    []
                    Set.empty
                    declared
                |> expect
            Expect.equal
                policy.WorkingDirectory
                (Some "/data/s/workspace/repos/octo/hello")
                "the checkout it asked for, not the workspace around it"

        // The other half of the same change, and the half that could have broken quietly:
        // the workspace is still where it may WRITE. A sandbox that starts in its checkout
        // writing only inside that checkout would be a build that cannot reach its own
        // sibling repos.
        testCase "declaring where a sandbox starts does not narrow where it may write" <| fun () ->
            let declared =
                { EnvironmentSpec.defaults with
                    WorkingDirectory = Some "/data/s/workspace/repos/octo/hello" }
            let policy =
                Sandboxes.policyFor
                    SrtBackend
                    (Sandboxes.limitsFor SrtBackend Node.Base.Platform.Darwin)
                    Map.empty
                    Map.empty
                    (Some "/data/s/workspace")
                    (Some "/data/s/workspace/repos")
                    (Some "/data/s/workspace/artifacts")
                    (Some "/data/s/home")
                    []
                    Set.empty
                    declared
                |> expect
            // Containment rather than equality: what this pins is that declaring a workdir
            // does not take a write path AWAY. The list has since gained the sandbox's own
            // home, and will gain more — an exact match would go red for every addition and
            // say "your redesign is wrong" when it means "something moved".
            Expect.isTrue
                (List.contains "/data/s/workspace" policy.WritePaths)
                "the workspace is still writable"
            Expect.isTrue
                (List.contains "/data/s/workspace/repos" policy.WritePaths)
                "and so is the repos dir"

        // What the change above COSTS, stated so it cannot move without a red test: a
        // relative spawn is resolved against the policy's root, so in a sandbox that
        // declared one, `.` is the checkout. That is the intended reading — a terminal and
        // a one-shot in the same sandbox must agree about where they are — and it is the
        // only thing about existing spawns this change moves.
        testCase "a relative spawn in a declared sandbox resolves against what it declared" <| fun () ->
            Expect.equal
                (SandboxPath.resolvedFrom (Some "/data/s/workspace/repos/octo/hello") (Some "app"))
                (Some "/data/s/workspace/repos/octo/hello/app")
                "relative to the checkout the sandbox declared, not to the workspace"

        // The one place a path in this session's vocabulary becomes an absolute one. Every
        // backend's spawn asks this and nothing else does the arithmetic itself — which is
        // what keeps `repos/octo/hello` meaning the same directory in the timeline, in a
        // repo verb's answer, and in the shell a terminal opens.
        testCase "a spawn's directory is resolved against the sandbox's own root" <| fun () ->
            Expect.equal
                (SandboxPath.resolvedFrom (Some "/data/s/workspace") (Some "repos/octo/hello"))
                (Some "/data/s/workspace/repos/octo/hello")
                "a relative path means what a terminal in this sandbox means by it"
            Expect.equal
                (SandboxPath.resolvedFrom (Some "/data/s/workspace/") (Some "repos/octo/hello"))
                (Some "/data/s/workspace/repos/octo/hello")
                "a trailing slash on the root is the same root"

        testCase "an absolute directory is already an answer, and none at all is the root" <| fun () ->
            Expect.equal
                (SandboxPath.resolvedFrom (Some "/ws") (Some "/repos/octo/hello"))
                (Some "/repos/octo/hello")
                "docker's bind, a named sandbox's shared repos dir — resolved against nothing"
            Expect.equal
                (SandboxPath.resolvedFrom (Some "/ws") None)
                (Some "/ws")
                "a spawn with no opinion runs where the policy puts it"

        // The round trip is the point: what a session HANDS OUT it has to be able to take
        // back, or the two halves drift and a path stops naming a directory.
        testCase "a directory handed out relative resolves back to the one it came from" <| fun () ->
            let root = Some "/data/s/workspace"
            let absolute = "/data/s/workspace/repos/octo/hello"
            Expect.equal
                (SandboxPath.resolvedFrom root (Some (SandboxPath.reachedFrom root absolute)))
                (Some absolute)
                "reachedFrom and resolvedFrom are one fact seen twice"

        testCase "the sandbox's own root round-trips too, as the one path that is always true" <| fun () ->
            // Otherwise the workspace itself is the one directory that can only be said with
            // the operator's home directory in front of it.
            let root = Some "/data/s/workspace"
            Expect.equal (SandboxPath.reachedFrom root "/data/s/workspace") "." "where a terminal already stands"
            Expect.equal (SandboxPath.resolvedFrom root (Some ".")) root "and back"
    ]

// -----------------------------------------------------------------------------
// Step 12 — lazy environment lifecycle: one-shots start nothing; a signalled
// need starts (or restarts) the session's one environment, all as events.
// -----------------------------------------------------------------------------

let private environmentEventsOf (log: Yession.Session.EventLog<SessionEvent>) =
    async {
        let! page = log.Read None Int32.MaxValue
        return
            page.Events
            |> List.choose (fun e ->
                match e.Event with
                | EnvironmentNeedIdentified _ -> Some "need"
                | EnvironmentStartRequested _ -> Some "start-requested"
                | EnvironmentStarted _ -> Some "started"
                | EnvironmentStartFailed _ -> Some "start-failed"
                | EnvironmentStopRequested _ -> Some "stop-requested"
                | EnvironmentStopped _ -> Some "stopped"
                | _ -> None)
    }

// Pure fold — cheap tier, runs everywhere.
let private environmentProjectionTests =
    testList "Environment projection" [
        testCase "environment events project deterministically into UI state" <| fun () ->
            let step status event = EnvironmentStatus.applyEvent status event
            let s0 = EnvironmentNotStarted
            let s1 = step s0 (EnvironmentNeedIdentified { Reason = "task"; AgentTurnId = None })
            Expect.equal s1 EnvironmentNotStarted "a need alone changes nothing"
            let s2 = step s1 (EnvironmentStartRequested { EnvironmentId = "env-1"; SpecSummary = "local-process" })
            Expect.equal s2 EnvironmentStarting "start requested"
            let s3 = step s2 (EnvironmentStarted { EnvironmentId = "env-1"; ContainerRef = "ctr-1" })
            Expect.equal s3 (EnvironmentRunning "ctr-1") "running"
            let s4 = step s3 (EnvironmentStopped { EnvironmentId = "env-1" })
            Expect.equal s4 EnvironmentDown "stopped"
            let s5 = step s2 (EnvironmentStartFailed { EnvironmentId = "env-1"; Reason = "no image" })
            Expect.equal s5 (EnvironmentFailed "no image") "failure surfaces"
    ]

// What the environment RECORDS, as opposed to what it does. Pure: an in-memory log and a
// `CreateSandbox` that answers without touching the machine, so this runs in the cheap tier
// rather than beside the lifecycle suites that genuinely need a host.
/// A policy with one thing to prove, so `verify` actually spawns instead of returning `Ok`
/// on an empty check list. A HOME is the first check the plan makes.
let private policyWithAHome : unit -> Async<Result<SandboxPolicy, string>> =
    fun () -> async { return Ok { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] } }

/// The same policy, built on a host that could not scope the socket it was asked for — one
/// coarsening, which is the shape every degradation a STARTED sandbox can have takes (a
/// withheld leaf refuses the policy before a sandbox is ever built).
let private policyOnACoarserHost : unit -> Async<Result<SandboxPolicy, string>> =
    fun () ->
        async {
            return
                Ok
                    { Support.emptyPolicy with
                        Env = Map.ofList [ "HOME", "/data/home" ]
                        Realisation =
                            [ Socket "/run/docker.sock",
                              LeafRealisation.Coarsened "any unix socket on this host" ] }
        }

let private environmentRecordingTests =
    testList "What a start attempt records" [

        // --- a sandbox that fails its own checks -------------------------------------------

        // The wiring #333 added, seen from the outside: a sandbox that cannot prove it holds
        // what it was granted must reach a caller as a REFUSAL, in the same shape as a
        // backend that could not create one at all. Tested here and not only at `verify`,
        // because what a caller sees is decided by `ensure` — and `RepoSandboxes` turns
        // exactly this into the sentence a person reads.
        testCaseAsync "a sandbox that fails a start-up check is refused, in the words of the check" <|
            async {
                let sessionId = SessionId.create "unverified-1" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let creating : CreateSandbox = fun _ -> async { return Ok (failingAt (homeCheckAt FileJobs.programs { Support.emptyPolicy with Env = Map.ofList [ "HOME", "/data/home" ] })) }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome None "scripted" "env-unverified-1"

                match! environment.Ensure None "the fold asked" with
                | EnvironmentAvailable -> failwith "a sandbox that failed its checks must not be available"
                | EnvironmentUnavailable reason ->
                    Expect.isTrue (reason.Contains "/data/home")
                        (sprintf "and says which check, said: %s" reason)

                let! events = environmentEventsOf log
                Expect.equal events [ "need"; "start-requested"; "start-failed" ]
                    "recorded as a start that failed, which is what it is"
            }

        // --- what a sandbox says it holds --------------------------------------------------

        // The report comes off the policy the sandbox was BUILT from, and comes out of the
        // environment rather than being recomputed by whoever reports it. Same reason
        // `verify` takes that policy: a backend asked to describe its own confinement is a
        // backend grading its own work.
        testCaseAsync "a running environment says where this host could not give what was asked" <|
            async {
                let sessionId = SessionId.create "realised-1" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let creating : CreateSandbox = fun _ -> async { return Ok passesEveryCheck }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyOnACoarserHost None "scripted" "env-realised-1"

                let! outcome = environment.Ensure None "the fold asked"
                Expect.equal outcome EnvironmentAvailable "a coarsening is a sandbox that works differently, not one that fails"
                match environment.Realisation () with
                | [ said ] ->
                    Expect.isTrue (said.Contains "/run/docker.sock") (sprintf "the grant is named, said: %s" said)
                    Expect.isTrue (said.Contains "any unix socket") (sprintf "and what it became, said: %s" said)
                | other -> failwithf "expected one line, got %A" other
            }

        // Before anything runs there is nothing to report, and this is the half that keeps
        // the panel honest: a column read off an environment that had not started would
        // otherwise describe a sandbox that does not exist.
        testCaseAsync "an environment that has not started holds nothing" <|
            async {
                let sessionId = SessionId.create "realised-2" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let creating : CreateSandbox = fun _ -> async { return Ok passesEveryCheck }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyOnACoarserHost None "scripted" "env-realised-2"
                Expect.equal (environment.Realisation ()) [] "nothing runs, nothing is claimed"
            }

        // And it stops claiming it when the sandbox goes. The sandbox and what it holds live
        // in one cell for exactly this: two would be two things a stop has to clear, and the
        // one that got forgotten would be a closed sandbox still answering for a widening.
        testCaseAsync "a stopped environment stops saying what it held" <|
            async {
                let sessionId = SessionId.create "realised-3" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let creating : CreateSandbox = fun _ -> async { return Ok passesEveryCheck }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyOnACoarserHost None "scripted" "env-realised-3"
                let! _ = environment.Ensure None "the fold asked"
                do! environment.Stop ()
                Expect.equal (environment.Realisation ()) [] "the sandbox is gone, and so is what it held"
            }

        // `running` is never set for it, so nothing can reach a sandbox that failed its own
        // checks. The observable form of that: the next ask ATTEMPTS again rather than
        // handing back the one that failed — a sandbox kept in `running` would be reused
        // forever and never re-created when the fault cleared.
        testCaseAsync "a sandbox that failed its checks is never handed to anybody" <|
            async {
                let sessionId = SessionId.create "unverified-2" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let mutable created = 0
                let creating : CreateSandbox =
                    fun _ ->
                        async {
                            created <- created + 1
                            return Ok (failingAt 0)
                        }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome None "scripted" "env-unverified-2"

                let! _ = environment.Ensure None "the fold asked"
                let! _ = environment.Ensure None "the fold asked again"
                Expect.equal created 2 "it was built again rather than the failed one reused"

                // And the refusal is not re-announced, because #307's rule applies to this
                // refusal like any other — the fold re-runs after every repo verb.
                let! events = environmentEventsOf log
                Expect.equal events [ "need"; "start-requested"; "start-failed" ]
                    "said once, however many times it is asked"
            }

        // Disposed, not leaked. A sandbox is a real process tree under srt and a container
        // under docker; one abandoned per failed start, on a fold that re-runs after every
        // repo verb, is an unbounded leak of the most expensive thing here.
        testCaseAsync "a sandbox that failed its checks is disposed" <|
            async {
                let sessionId = SessionId.create "unverified-3" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let mutable disposed = 0
                let creating : CreateSandbox =
                    fun _ ->
                        async {
                            return Ok { failingAt 0 with Dispose = fun () -> async { disposed <- disposed + 1 } }
                        }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome None "scripted" "env-unverified-3"

                let! _ = environment.Ensure None "the fold asked"
                Expect.equal disposed 1 "the sandbox it could not vouch for was torn down"
            }

        // --- a sandbox whose body declares a command that makes it ready (`prepare:`) -----

        testCaseAsync "the `prepare` command of a sandbox runs when the sandbox starts" <|
            async {
                let sessionId = SessionId.create "prepared-1" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let started = ResizeArray<string> ()
                let creating : CreateSandbox =
                    fun _ -> async { return Ok (preparing started "" (async { return SandboxExited 0 })) }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome setupScript "scripted" "env-prepared-1"

                let! _ = environment.Ensure None "the fold asked"
                Expect.isTrue (started.Contains "./setup.sh") "the start ran the command that the body declared"
            }

        // A sandbox that does not hold what its policy grants says so in the words of a check.
        // A repository's command that ran in it would fail later, with an error about
        // something else.
        testCaseAsync "a `prepare` command does not run in a sandbox that failed its checks" <|
            async {
                let sessionId = SessionId.create "prepared-2" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let started = ResizeArray<string> ()
                let creating : CreateSandbox =
                    fun _ ->
                        async {
                            let failing = failingAt 0
                            return
                                Ok
                                    { failing with
                                        Spawn =
                                            fun exec onChunk ->
                                                started.Add exec.Executable
                                                failing.Spawn exec onChunk }
                        }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome setupScript "scripted" "env-prepared-2"

                let! _ = environment.Ensure None "the fold asked"
                Expect.isFalse (started.Contains "./setup.sh") "the checks stopped the start before the command"
            }

        testCaseAsync "a sandbox whose `prepare` command fails does not start, and the refusal names the command" <|
            async {
                let sessionId = SessionId.create "prepared-3" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let creating : CreateSandbox =
                    fun _ -> async { return Ok (preparing (ResizeArray ()) "" (async { return SandboxExited 3 })) }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome setupScript "scripted" "env-prepared-3"

                match! environment.Ensure None "the fold asked" with
                | EnvironmentAvailable -> failwith "a sandbox that its own command did not make ready must not be available"
                | EnvironmentUnavailable reason ->
                    Expect.stringContains reason "`prepare` command (./setup.sh) failed with exit code 3" "the refusal says which command failed, and how"
            }

        // Nothing else records what the command printed, and a command that fails says why
        // last.
        testCaseAsync "the refusal of a failed `prepare` command quotes the end of what the command printed" <|
            async {
                let sessionId = SessionId.create "prepared-4" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let creating : CreateSandbox =
                    fun _ ->
                        async {
                            return
                                Ok (
                                    preparing
                                        (ResizeArray ())
                                        "fetching the tools\nerror: unable to download the tools\n"
                                        (async { return SandboxExited 1 })
                                )
                        }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome setupScript "scripted" "env-prepared-4"

                match! environment.Ensure None "the fold asked" with
                | EnvironmentAvailable -> failwith "a sandbox that its own command did not make ready must not be available"
                | EnvironmentUnavailable reason ->
                    Expect.stringContains reason "error: unable to download the tools" "the last line of the command is in the refusal"
            }

        testCaseAsync "a sandbox whose `prepare` command fails is disposed" <|
            async {
                let sessionId = SessionId.create "prepared-5" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let mutable disposed = 0
                let creating : CreateSandbox =
                    fun _ ->
                        async {
                            return
                                Ok
                                    { preparing (ResizeArray ()) "" (async { return SandboxExited 1 }) with
                                        Dispose = fun () -> async { disposed <- disposed + 1 } }
                        }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome setupScript "scripted" "env-prepared-5"

                let! _ = environment.Ensure None "the fold asked"
                Expect.equal disposed 1 "the session closed the sandbox that the command did not make ready"
            }

        // The entrypoint of the sandbox can be a tool that the command installs. Work that
        // started before the command ended would start behind an entrypoint that is not there.
        testCaseAsync "nothing runs in a sandbox before its `prepare` command ends" <|
            async {
                let sessionId = SessionId.create "prepared-6" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let finish, finished = latch ()
                let reach, reached = latch ()
                let creating : CreateSandbox =
                    fun _ ->
                        async {
                            let sandbox =
                                preparing
                                    (ResizeArray ())
                                    ""
                                    (async {
                                        do! finished
                                        return SandboxExited 0
                                    })
                            return
                                Ok
                                    { sandbox with
                                        Spawn =
                                            fun exec onChunk ->
                                                if exec.Executable = "./setup.sh" then reach ()
                                                sandbox.Spawn exec onChunk }
                        }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log creating policyWithAHome setupScript "scripted" "env-prepared-6"

                let! ensuring = Async.StartChild (environment.Ensure None "the fold asked")
                do! reached
                let! early =
                    environment.Spawn
                        { Executable = "make"; Arguments = []; Env = Map.empty; WorkingDirectory = None; Via = Entrypoint }
                        ignore
                finish ()
                let! _ = ensuring
                Expect.isError early "a spawn while the command runs finds no sandbox to run in"
            }

        // The fold that asks for a repo's sandboxes re-runs after every repo verb, so a
        // declaration the operator's ceiling refuses used to record three events every time
        // anyone touched a repo — identical reasons, unbounded, about a session in which
        // nothing had changed. Regress the suppression and this is the case that goes red.
        testCaseAsync "a refusal the log already ends with is not recorded a second time" <|
            async {
                let sessionId = SessionId.create "refused-1" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let refusing : CreateSandbox = fun _ -> async { return Error "the ceiling is closed" }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log refusing preparedEmptyPolicy None "scripted" "env-refused-1"

                let! first = environment.Ensure None "the fold asked"
                Expect.equal first (EnvironmentUnavailable "the ceiling is closed") "it cannot start"
                let! afterFirst = environmentEventsOf log
                Expect.equal
                    afterFirst
                    [ "need"; "start-requested"; "start-failed" ]
                    "the first refusal is news, and says the whole story"

                let! second = environment.Ensure None "the fold asked again"
                Expect.equal second (EnvironmentUnavailable "the ceiling is closed") "still cannot start"
                let! afterSecond = environmentEventsOf log
                Expect.equal afterSecond afterFirst "and the second changed nothing, so it said nothing"
            }

        // The other half, and the half that keeps the suppression from becoming a cache of
        // refusals: what is compared is the REASON, so an outcome that moved is recorded the
        // first time it differs. This is what a credential signed in mid-session, or a daemon
        // that came back, looks like from here.
        testCaseAsync "a refusal that differs from the last one is recorded" <|
            async {
                let sessionId = SessionId.create "refused-2" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let mutable said = "the ceiling is closed"
                let refusing : CreateSandbox = fun _ -> async { return Error said }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log refusing preparedEmptyPolicy None "scripted" "env-refused-2"

                let! _ = environment.Ensure None "the fold asked"
                said <- "no credential to forward"
                let! _ = environment.Ensure None "the fold asked again"

                let! events = environmentEventsOf log
                Expect.equal
                    events
                    [ "need"; "start-requested"; "start-failed"
                      "need"; "start-requested"; "start-failed" ]
                    "a different reason is a different thing to say"
            }

        // A refusal is only stale while it is the last word. Once the environment comes up,
        // the log no longer ends with that failure — so a later one is news again, and that
        // is why the comparison is against the last OUTCOME rather than against every
        // failure the log has ever held.
        testCaseAsync "a failure after the environment has started is recorded again" <|
            async {
                let recorder = SandboxRecorder ()
                let sessionId = SessionId.create "refused-3" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let mutable up = false
                let flaky : CreateSandbox =
                    fun policy ->
                        if up then scriptedSandbox recorder echoSandboxScript policy
                        else async { return Error "not yet" }
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log flaky preparedEmptyPolicy None "scripted" "env-refused-3"

                let! _ = environment.Ensure None "too early"
                up <- true
                let! _ = environment.Ensure None "now"
                do! environment.Stop ()
                up <- false
                let! _ = environment.Ensure None "and down again"

                let! events = environmentEventsOf log
                Expect.equal
                    events
                    [ "need"; "start-requested"; "start-failed"
                      "need"; "start-requested"; "started"
                      "stop-requested"; "stopped"
                      "need"; "start-requested"; "start-failed" ]
                    "the start in between makes the second failure news"
            }
    ]

let private lazyLifecycleTests =
    testList "Lazy environment lifecycle" [
        testCaseAsync "a conversational one-shot does not start an environment (E2E-1)" <|
            async {
                let recorder = SandboxRecorder ()
                // A conversational agent: answers from context, never signals need.
                let conversational : RunAgent =
                    fun _ _ _signal onChunk ->
                        async {
                            onChunk (AgentResponseChunk.Text "just an answer")
                            return AgentCompleted ("just an answer", None)
                        }
                let m = InProcessManager.create (Some conversational) (Some (fun _ -> scriptedSandbox recorder echoSandboxScript))
                let! _ =
                    m.StartSession
                        { SessionLaunchRequest.SessionId = SessionId.create "lazy-1" |> expect }
                let managed = (m.Registered ()) |> List.head

                let! a = connectClient (managed.BootstrapUri + "signal") (managed.Host.MintPeerToken ()) "ada" "Ada"
                do! compose a a.Hello.PeerId "what is a monad?"
                a.Connection.SendDraft a.Hello.PeerId
                do! a.Runner.WaitFor (fun model ->
                        model.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "just an answer"))

                Expect.equal recorder.Created 0 "no sandbox created for a one-shot"
                let! envEvents = environmentEventsOf managed.Host.Log
                Expect.isEmpty envEvents "no environment events for a one-shot"

                do! a.Channel.Close ()
                do! m.Stop ()
            }

        testCaseAsync "a development task identifies need and starts the environment (E2E-2)" <|
            async {
                let recorder = SandboxRecorder ()
                // A task agent that runs a command. `ensure_environment` retired with stage
                // 3b — opening a terminal IS the need, and running a command opens the
                // agent's — so the need now arrives through the one door that is left. It
                // runs twice to pin the other half: the agent terminal is opened once and
                // reused, so a second command is not a second need.
                let taskAgent : RunAgent =
                    fun _ capabilities _signal onChunk ->
                        async {
                            let! first = capabilities.Terminals.Execute (CommandRequest.ofCommand "true")
                            let! second = capabilities.Terminals.Execute (CommandRequest.ofCommand "true")
                            match first, second with
                            | Ok _, Ok _ ->
                                onChunk (AgentResponseChunk.Text "environment is up")
                                return AgentCompleted ("environment is up", None)
                            | other -> return AgentFailed (sprintf "%A" other, None)
                        }
                let m = InProcessManager.create (Some taskAgent) (Some (fun _ -> scriptedSandbox recorder echoSandboxScript))
                let! _ =
                    m.StartSession
                        { SessionLaunchRequest.SessionId = SessionId.create "lazy-2" |> expect }
                let managed = (m.Registered ()) |> List.head

                let! a = connectClient (managed.BootstrapUri + "signal") (managed.Host.MintPeerToken ()) "ada" "Ada"
                do! compose a a.Hello.PeerId "please run the tests"
                a.Connection.SendDraft a.Hello.PeerId
                do! a.Runner.WaitFor (fun model ->
                        model.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "environment is up")
                        && (match model.Environment with EnvironmentRunning _ -> true | _ -> false))

                // A SECOND need, from a different actor and against a different terminal:
                // Ada opens her own. This is the half E2E-2 is really about — a need arriving
                // while an environment is already running must reuse it rather than start a
                // second one — and it is a stronger case than the agent's own second command,
                // which reuses a terminal it already has and is therefore no need at all.
                a.Connection.Ask (OpenTerminal ("ada's", SandboxRef.defaultRef)) |> ignore
                do! a.Runner.WaitFor (fun model ->
                        (Projection.openTerminals model.Terminals |> List.length) = 2)

                Expect.equal recorder.Created 1 "exactly one sandbox created across two needs"
                let! envEvents = environmentEventsOf managed.Host.Log
                Expect.equal
                    envEvents
                    [ "need"; "start-requested"; "started"; "need" ]
                    "need -> start -> started, then the second need reuses the environment"

                // The client's UI reflects the running environment from events alone.
                let html = Support.render (a.Runner.Model ())
                Expect.isTrue (html.Contains (Dom.attr Dom.Hooks.environment Dom.Text.envRunning)) "the environment status renders"

                do! a.Channel.Close ()
                do! m.Stop ()
            }

        testCaseAsync "a stopped environment is restarted by the next need, under the same id (E2E-7)" <|
            async {
                let recorder = SandboxRecorder ()
                let sessionId = SessionId.create "lazy-3" |> expect
                let log =
                    Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let environment =
                    Yession.Session.SessionEnvironment.create
                        log (scriptedSandbox recorder echoSandboxScript) preparedEmptyPolicy None "scripted" "env-lazy-3"

                let! first = environment.Ensure None "initial task"
                Expect.equal first EnvironmentAvailable "first ensure starts"
                do! environment.Stop ()
                Expect.equal (environment.CurrentRef ()) None "stopped"
                Expect.equal recorder.Disposed 1 "the stop disposed the sandbox"
                let! second = environment.Ensure None "back for more"
                Expect.equal second EnvironmentAvailable "the next need restarts"
                Expect.equal recorder.Created 2 "two sandbox creations across the stop"

                let! envEvents = environmentEventsOf log
                Expect.equal
                    envEvents
                    [ "need"; "start-requested"; "started"; "stop-requested"; "stopped"; "need"; "start-requested"; "started" ]
                    "the full lifecycle is events, environment id preserved"
                let! page = log.Read None Int32.MaxValue
                let ids =
                    page.Events
                    |> List.choose (fun e ->
                        match e.Event with
                        | EnvironmentStartRequested p -> Some p.EnvironmentId
                        | EnvironmentStarted p -> Some p.EnvironmentId
                        | EnvironmentStopRequested p -> Some p.EnvironmentId
                        | EnvironmentStopped p -> Some p.EnvironmentId
                        | _ -> None)
                    |> List.distinct
                Expect.equal ids [ "env-lazy-3" ] "one environment identity across restart"
            }
    ]

// -----------------------------------------------------------------------------
// Step 13 — command execution: streamed into events, rendered read-only.
// -----------------------------------------------------------------------------

/// A real host-backend WorkSandbox composition over the given log — exactly what
/// SessionMain wires, minus the control channel (no secret refs here).
let private hostEnvironment (log: Yession.Session.EventLog<SessionEvent>) (name: string) =
    let createSandbox = Sandboxes.forBackend None HostBackend (DockerFixture.quietNetwork ()) name EnvironmentSpec.defaults |> expect
    let noSecrets = fun (n: SecretName) -> async { return Error (sprintf "no secrets: %s" (SecretName.value n)) }
    Yession.Session.SessionEnvironment.create
        log
        createSandbox
        (Sandboxes.preparePolicy HostBackend noSecrets (Sandboxes.SessionLayout.nothing SandboxRef.defaultRef) (fun _ _ -> Ok ([], Set.empty)) EnvironmentSpec.defaults)
        (SandboxRuntime.preparation EnvironmentSpec.defaults.Runtime)
        (Sandboxes.summaryFor HostBackend EnvironmentSpec.defaults)
        (sprintf "env-%s" name)

/// The per-session host sandbox for the in-process Manager compositions below.
let private hostSandboxFor (sessionId: SessionId) : CreateSandbox =
    Sandboxes.forBackend None HostBackend (DockerFixture.quietNetwork ()) (SessionId.value sessionId) EnvironmentSpec.defaults |> expect

// The properties of the retired `Execute` path that OUTLIVE it (Plan 13, stage 3b).
//
// Step 13's command log — `CommandRequested/Started/OutputReceived/Completed` folded into a
// read-only sidebar — retired with the merged tool: nothing feeds it, because the agent's
// commands are terminal blocks now and a block's bytes belong in its transcript rather than
// in the event log a second time. Its fold and its streaming test went with it, covered where
// the behaviour moved (`Terminals`, `PtyIntegration`).
//
// The COMMAND TIMEOUT went too, and deliberately rather than by omission: a block is owned by
// the session, not by the turn that asked for it, so a deadline is now a YIELD — the tool
// returns `Running` with a handle and the command runs on — where the old one killed the
// process. `TerminalCommandWait` is where that is pinned.
//
// What must not be lost is the SECURITY property, which is about the sandbox seam rather than
// about any tool on top of it.

// The case below plants a credential in the process env, and the suite is ONE process — so
// how it hands the environment back is load-bearing for everything compiled after it. It
// once handed it back by DELETING the name, which silently disarmed the whole LiveAgent
// tier: those sessions started with no credential, `SessionMain` answers that by starting no
// agent at all, and a turn just never got a reply. `Support.withEnv` is the fix; these three
// are what make its red mean something.
let private envRaw (name: string) : string option = Fable.NodeExtras.ProcessEnv.get name

let private testEnvTests =
    testList "The test environment (take and give back)" [
        testCaseAsync "a variable that was there is put back with the value it had" <|
            async {
                do! Support.withEnv [ "YESSION_ENV_PROBE", Some "before" ] (fun () -> async { () })
                do!
                    Support.withEnv [ "YESSION_ENV_PROBE", Some "before" ] (fun () -> async {
                        do! Support.withEnv [ "YESSION_ENV_PROBE", Some "during" ] (fun () -> async { () })
                        Expect.equal (envRaw "YESSION_ENV_PROBE") (Some "before") "the outer value survives the inner take"
                    })
            }

        testCaseAsync "a variable that was absent is absent again — never left blank or planted" <|
            async {
                do!
                    Support.withEnv [ "YESSION_ENV_ABSENT", None ] (fun () -> async {
                        do! Support.withEnv [ "YESSION_ENV_ABSENT", Some "planted" ] (fun () -> async { () })
                        Expect.equal (envRaw "YESSION_ENV_ABSENT") None "absence is a value, and it is restored"
                    })
            }

        testCaseAsync "a body that throws still gives the environment back" <|
            async {
                do!
                    Support.withEnv [ "YESSION_ENV_PROBE", Some "before" ] (fun () -> async {
                        let! outcome =
                            Support.withEnv [ "YESSION_ENV_PROBE", Some "during" ] (fun () -> async {
                                return failwith "the body blew up"
                            })
                            |> Async.Catch
                        match outcome with
                        | Choice1Of2 _ -> failwith "expected the body's exception to propagate"
                        | Choice2Of2 _ -> ()
                        Expect.equal (envRaw "YESSION_ENV_PROBE") (Some "before") "restored on the exceptional path too"
                    })
            }
    ]

// The other half of the same story. A case's deadline is spent out of the whole Node run's
// budget, and a case that asks for more than the run can afford does not fail as itself — it
// reaches its deadline, the runner kills the process, and every other suite dies unnamed with
// it. That cost two red release runs to work out. `settledWithin` refuses at the CALL instead,
// which is the only moment the two numbers are both in view.
let private testWaitTests =
    testList "The test harness's waits (a deadline the run can afford)" [
        testCaseAsync "a deadline at or beyond the run's whole budget is refused, naming both numbers" <|
            async {
                do!
                    Support.withEnv [ "YESSION_TEST_BUDGET_MS", Some "1000" ] (fun () -> async {
                        let! outcome = Support.settledWithin 2_000 (fun () -> false) |> Async.Catch
                        match outcome with
                        | Choice1Of2 _ -> failwith "expected an unaffordable deadline to be refused"
                        | Choice2Of2 e ->
                            Expect.isTrue (e.Message.Contains "2000" && e.Message.Contains "1000")
                                "the refusal names what was asked for and what the run has"
                    })
            }

        testCaseAsync "a deadline inside the budget is simply waited out" <|
            async {
                do!
                    Support.withEnv [ "YESSION_TEST_BUDGET_MS", Some "10000" ] (fun () -> async {
                        let! held = Support.settledWithin 1_000 (fun () -> true)
                        Expect.isTrue held "the condition already held, so the wait answered true"
                    })
            }

        testCaseAsync "with no budget declared, a deadline is not second-guessed" <|
            async {
                // A bundle run by hand (`node tests/…/out/Main.js`) spends nothing, so there is
                // nothing to refuse against — and refusing there would break the one way to run
                // the suite without `check`.
                do!
                    Support.withEnv [ "YESSION_TEST_BUDGET_MS", None ] (fun () -> async {
                        let! held = Support.settledWithin 999_999 (fun () -> true)
                        Expect.isTrue held "no budget, no refusal"
                    })
            }
    ]

// The OTHER other half: a run that stops early. A case that stops being scheduled is not
// work, so Node's loop empties and the process leaves with code 0 having printed no verdict —
// the run reads as a pass. Pyxpecto exits on every verdict it reaches, so an ending it did not
// choose is already the fault; `RunEnd` is what says so, and what names the case.
let private runEndTests =
    testList "The test harness's ending (a run that stopped early)" [
        testCaseAsync "an ordinary ending is not complained about" <|
            async { Expect.isNone (RunEnd.ending false []) "nothing in flight, nothing to say" }

        testCaseAsync "a case still running when the process leaves fails the run, and is named" <|
            async {
                match RunEnd.ending false [ "Yession - Domain - waits for ever" ] with
                | Some complaint ->
                    Expect.isTrue (complaint.Contains "Yession - Domain - waits for ever")
                        "the case nobody would otherwise know to look at"
                | None -> failwith "expected a case that never settled to fail the run"
            }

        testCaseAsync "a loop that emptied with nothing in flight is still a run that did not happen" <|
            async {
                Expect.isSome (RunEnd.ending true [])
                    "a finished run exits on its own verdict, so a drained loop reached none"
            }

        testCaseAsync "a case is named while it runs, and let go when it finishes" <|
            async {
                let mutable seen = []
                let probe =
                    Fable.Pyxpecto.Model.AsyncTest (
                        "waits",
                        async { seen <- RunEnd.stillRunning () },
                        Fable.Pyxpecto.Model.FocusState.Normal)
                let wrapped =
                    RunEnd.guarded (
                        Fable.Pyxpecto.Model.TestList ("probe", [ probe ], Fable.Pyxpecto.Model.FocusState.Normal))
                match wrapped with
                | Fable.Pyxpecto.Model.TestList (_, [ Fable.Pyxpecto.Model.AsyncTest (_, body, _) ], _) ->
                    do! body
                    Expect.isTrue (seen |> List.contains "probe - waits") "in flight while it ran"
                    Expect.isFalse (RunEnd.stillRunning () |> List.contains "probe - waits")
                        "and gone once it finished"
                | other -> failwithf "expected the tree back in the same shape, got %A" other
            }
    ]

// What a skip line tells its reader to do. Each case asks one pass of one run about one suite.
// The line is read as a verdict on what CAN run, so the cases pin the action it names, not its
// wording around that action.
let private skipLineTests =
    testList "The test harness's skip lines (what to run instead)" [
        testCaseAsync "a browser suite skipped on a run without Browser names `check Browser`" <|
            async {
                let line = Tag.skipReason false Set.empty [ Tag.Browser ]
                Expect.stringContains line "`check Browser`" "the command that runs it"
            }

        testCaseAsync "a suite with several needs names all of them in one command" <|
            async {
                let line = Tag.skipReason false (Set.ofList [ Tag.Ports ]) [ Tag.Browser; Tag.Native ]
                Expect.stringContains line "`check Browser Native`" "every need, so the command runs it"
            }

        testCaseAsync "a browser suite on the Node pass of a Browser run is not called missing" <|
            async {
                let line = Tag.skipReason false (Set.ofList [ Tag.Browser ]) [ Tag.Browser ]
                Expect.isFalse (line.Contains "needs") "the .NET CLR pass of the same run runs it"
            }

        testCaseAsync "a Node suite on the .NET CLR pass is not called missing" <|
            async {
                let line = Tag.skipReason true (Set.ofList [ Tag.Browser ]) []
                Expect.isFalse (line.Contains "needs") "the Node pass runs it"
            }
    ]

let private commandFoldTests =
    testList "Command execution (local)" [
        testCaseAsync "a host-sandbox command never inherits the session's credentials (leak regression)" <|
            async {
                // The old Manager-side spawn merged `process.env` into every command; this
                // plants a credential there and proves the seam keeps it out. Driven through
                // `Spawn`, which is what the terminal drain uses and therefore what every
                // agent command now goes through.
                // `withEnv`, not set-then-delete: this ran with the REAL credential in CI, and
                // deleting it on the way out left every later suite without one.
                return!
                    Support.withEnv [ "ANTHROPIC_API_KEY", Some "planted-credential" ] (fun () -> async {
                        let sessionId = SessionId.create "cmd-leak" |> expect
                        let log =
                            Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                        let environment = hostEnvironment log "cmd-leak"
                        let! _ = environment.Ensure None "leak probe"
                        let mutable output = ""
                        let! spawned =
                            environment.Spawn
                                { Executable = "node"
                                  Arguments =
                                    StandIn.command (StandIn.PrintVariable "ANTHROPIC_API_KEY")
                                  Env = Map.empty
                                  WorkingDirectory = None
                                  Via = Entrypoint }
                                (fun (_, text) -> output <- output + text)
                        match spawned with
                        | Error e -> failwith e
                        | Ok handle ->
                            let! ended = handle.Exited
                            Expect.equal ended (SandboxExited 0) "the probe ran"
                            Expect.isTrue
                                (output.Contains "ANTHROPIC_API_KEY=absent")
                                "the planted credential does not reach the command"
                    })
            }
    ]

let private commandTests =
    testList "Command execution" [
        testCaseAsync "an agent-run command reaches browser clients as a terminal block (E2E-3/E2E-4)" <|
            async {
                // The agent runs a real command through its ONE door, and the answer comes
                // back INSIDE the turn — which is what stage 3b bought: the old
                // `queue_terminal_command` returned before anything had happened, so an agent
                // that needed an answer took the ungated path instead.
                let devAgent : RunAgent =
                    fun _ capabilities _signal onChunk ->
                        async {
                            match! capabilities.Terminals.Execute (CommandRequest.ofCommand "echo hello from the env") with
                            | Ok outcome when outcome.Status = TerminalCommandRan (CommandSucceeded 0) ->
                                onChunk (AgentResponseChunk.Text "ran it")
                                return AgentCompleted ("ran it", None)
                            | other -> return AgentFailed (sprintf "%A" other, None)
                        }
                // `0`: an OS-assigned port per session, which is the Manager's own default
                // and all this suite needs — it reaches the session through `BootstrapUri`.
                let m = InProcessManager.create (Some devAgent) (Some hostSandboxFor)
                let! _ =
                    m.StartSession
                        { SessionLaunchRequest.SessionId = SessionId.create "cmd-e2e-session" |> expect }
                let managed = (m.Registered ()) |> List.head

                // Two clients: the sender, and a second browser that must see the same
                // block purely through event pages.
                let! a = connectClient (managed.BootstrapUri + "signal") (managed.Host.MintPeerToken ()) "ada" "Ada"
                let! b = connectClient (managed.BootstrapUri + "signal") (managed.Host.MintPeerToken ()) "grace" "Grace"
                do! compose a a.Hello.PeerId "run the thing"
                a.Connection.SendDraft a.Hello.PeerId

                let sawCommand (model: ClientModel) =
                    model.Terminals.Terminals
                    |> List.exists (fun t ->
                        t.Blocks
                        |> List.exists (fun b ->
                            b.Command.Contains "hello from the env"
                            && b.Status = BlockFinished (CommandSucceeded 0)))
                do! a.Runner.WaitFor sawCommand
                do! b.Runner.WaitFor sawCommand

                // E2E-3: the lifecycle events are in the log, in order.
                let! page = managed.Host.Log.Read None Int32.MaxValue
                let kinds =
                    page.Events
                    |> List.choose (fun e ->
                        match e.Event with
                        | SessionEvent.TerminalOpened _ -> Some "terminal"
                        | SessionEvent.TerminalBlockStarted _ -> Some "started"
                        | SessionEvent.TerminalBlockCompleted _ -> Some "completed"
                        | _ -> None)
                Expect.equal kinds [ "terminal"; "started"; "completed" ] "the block lifecycle is appended, in order"

                // E2E-4: the UI renders the block from events. The read-only command log it
                // used to render retired with the merged tool (Plan 13, stage 3b) — a terminal
                // block IS the read-only record now, and it is the one people can also act on.
                // Opened by the AGENT, so it is in nobody's strip until somebody goes to it — the
                // list's row is that door, and `ShowInPaneMsg` is what the row sends.
                let watching =
                    let model = b.Runner.Model ()
                    match model.Terminals.Terminals with
                    | [ agents ] -> Support.step (ShowInPaneMsg (Reading agents.TerminalId)) model
                    | other -> failwithf "expected the agent's one terminal, B knows %d" (List.length other)
                let html = Support.render watching
                Expect.isTrue (html.Contains Dom.Hooks.terminalBlock) "the block renders"
                Expect.isTrue
                    (html.Contains (Dom.attr Dom.Hooks.terminalBlockStatus Dom.Text.blockOk))
                    "with its exit status"
                Expect.isTrue (html.Contains "hello from the env") "and the command that ran"

                do! a.Channel.Close ()
                do! b.Channel.Close ()
                do! m.Stop ()
            }
    ]

// -----------------------------------------------------------------------------
// Step 14 — acceptance-gate additions: mixed-event offsets, mixed-event catch-up
// (E2E-8), and the Docker adapter smoke (gated on daemon availability).
// -----------------------------------------------------------------------------

let private acceptanceTests =
    testList "Phase 2 acceptance" [
        testCaseAsync "event offsets remain monotonic across message, agent, environment, and terminal events" <|
            async {
                let sessionId = SessionId.create "mixed-offsets" |> expect
                let log = Yession.Session.InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let ada = PeerId.create "ada" |> expect
                let mixed : SessionEvent list =
                    [ MessageSent
                        { MessageId = MessageId.create "m1" |> expect
                          QueueId = None
                          Author = Principal.Peer ada
                          Body = "hi" }
                      AgentTurnStarted
                        { AgentTurnId = AgentTurnId.create "t1" |> expect
                          Cause = TurnCause.TriggeredBy (MessageId.create "m1" |> expect) }
                      EnvironmentNeedIdentified { Reason = "task"; AgentTurnId = None }
                      EnvironmentStarted { EnvironmentId = "env"; ContainerRef = "ctr" }
                      SessionEvent.TerminalOpened
                        { TerminalId = TerminalId.create "t1" |> expect; OpenedBy = ActorRef.Agent; Title = (TerminalTitle.fromProse "agent"); Sandbox = Some SandboxRef.defaultRef; Renewable = false }
                      SessionEvent.TerminalBlockStarted
                        { TerminalId = TerminalId.create "t1" |> expect
                          BlockId = BlockId.create "b1" |> expect
                          QueueId = None
                          Authority = Authority.agentFor (Principal.Peer ada)
                          Command = "true"
                          FromSeq = 0
                          Description = None
                          Background = false
                          ToolUseId = None }
                      SessionEvent.TerminalBlockCompleted
                        { TerminalId = TerminalId.create "t1" |> expect
                          BlockId = BlockId.create "b1" |> expect
                          Result = CommandSucceeded 0
                          ToSeq = 1 } ]
                for event in mixed do
                    let! _ = log.Append ActorRef.Session event
                    ()
                let! page = log.Read None Int32.MaxValue
                let offsets = page.Events |> List.map (fun e -> EventOffset.value e.Offset)
                Expect.equal offsets [ 0L .. int64 (List.length mixed - 1) ] "offsets are dense and monotonic across event kinds"
            }
    ]

let private acceptanceE2eTests =
    testList "Phase 2 acceptance E2E" [
        testCaseAsync "a disconnected client catches up on environment and terminal events (E2E-8)" <|
            async {
                let devAgent : RunAgent =
                    fun _ capabilities _signal onChunk ->
                        async {
                            let! _ = capabilities.Terminals.Execute (CommandRequest.ofCommand "echo made progress")
                            onChunk (AgentResponseChunk.Text "done")
                            return AgentCompleted ("done", None)
                        }
                let m = InProcessManager.create (Some devAgent) (Some hostSandboxFor)
                let! _ =
                    m.StartSession
                        { SessionLaunchRequest.SessionId = SessionId.create "catchup-session" |> expect }
                let managed = (m.Registered ()) |> List.head
                let signalUrl = managed.BootstrapUri + "signal"

                let! a = connectClient signalUrl (managed.Host.MintPeerToken ()) "ada" "Ada"
                let! b = connectClient signalUrl (managed.Host.MintPeerToken ()) "grace" "Grace"
                do! b.Runner.WaitFor (fun model -> not (fetching model))

                // Grace leaves; the agent works while she is away.
                do! b.Channel.Close ()
                do! b.Runner.WaitFor (fun model -> match model.Link with SessionLink.Reconnecting _ -> true | _ -> false)

                do! compose a a.Hello.PeerId "do the work"
                a.Connection.SendDraft a.Hello.PeerId
                let caughtUp (model: ClientModel) =
                    (model.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "done"))
                    && (match model.Environment with EnvironmentRunning _ -> true | _ -> false)
                    // The agent's command is a terminal BLOCK now, not a command-log entry:
                    // that retirement is the point of stage 3b, and the catch-up property is
                    // unchanged — a client that was away folds the block from the log by
                    // offset exactly as it folded the command entry.
                    && (model.Terminals.Terminals
                        |> List.exists (fun t ->
                            t.Blocks
                            |> List.exists (fun b ->
                                b.Command.Contains "made progress"
                                && b.Status = BlockFinished (CommandSucceeded 0))))
                do! a.Runner.WaitFor caughtUp

                // Grace reconnects and catches up on the mixed message + environment +
                // terminal events by offset.
                let! b = reconnectClient signalUrl b
                do! b.Runner.WaitFor caughtUp

                do! a.Channel.Close ()
                do! b.Channel.Close ()
                do! m.Stop ()
            }

        // The one case in this suite that needs a real daemon, so it carries the `Docker` tag
        // itself rather than the suite (everything above is cheap-tier). Absent a daemon the
        // run drops that capability and this reports one skip. Richer coverage lives in the
        // DockerIntegration suite.
        Tag.needs "Docker adapter smoke" [ Tag.Docker ] (fun () ->
            testCaseAsync "real container create/spawn/dispose" (async {
                let name = DockerFixture.name ()
                let spec = { EnvironmentSpec.defaults with Runtime = Container { ContainerSpec.defaults with Image = Some { Name = "alpine"; Tag = Some "3" } } }
                let createSandbox = Sandboxes.forBackend None DockerBackend (DockerFixture.quietNetwork ()) name spec |> expect
                match! createSandbox ((Sandboxes.policyFor DockerBackend (Sandboxes.limitsFor DockerBackend Node.Base.Platform.Linux) Map.empty Map.empty None None None None [] Set.empty EnvironmentSpec.defaults |> expect)) with
                | Error reason -> failwithf "docker sandbox failed: %s" reason
                | Ok sandbox ->
                    let! run, out, _ = runInSandbox sandbox "echo" [ "hello-from-docker" ] Map.empty None
                    Expect.equal run (SandboxExited 0) "docker exec succeeded"
                    Expect.isTrue (out.Contains "hello-from-docker") "docker exec streamed"
                    do! sandbox.Dispose ()
                    let! remaining = Sandboxes.DockerSandbox.countByLabel (sprintf "yession-session=%s" name)
                    Expect.equal remaining 0 "dispose removed the container"
            })
            |> DockerFixture.owned)
    ]

// -----------------------------------------------------------------------------
// What a log tells whoever listens: both stores, one rule.
// -----------------------------------------------------------------------------

let private appendListenerTests =
    let sessionId = SessionId.create "listened-session" |> expect
    let note (id: string) : SessionEvent =
        SessionEvent.McpServerAvailable
            { Tools.McpServerNoted.MessageId = MessageId.create id |> expect; Name = McpServerName.create "serial" |> expect }
    let stores : (string * (unit -> EventLog<SessionEvent>)) list =
        [ "in memory", fun () -> InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
          "on file",
          fun () ->
              EventStore.openLog (sprintf "%s/events.jsonl" (tempDir ())) sessionId (fun () -> DateTimeOffset.UtcNow) ]
    testList "What a log tells whoever listens" [
        for name, openStore in stores do
            testCaseAsync (sprintf "%s: every append is heard once it can be read, and not after the listener stops" name) <|
                async {
                    let log = openStore ()
                    let heard = ResizeArray<Appended<SessionEvent> * bool> ()
                    let stop =
                        log.OnAppended (fun appended ->
                            // Readable by the time it is heard: a peer told of an offset
                            // reads it next, and must find it there. Both stores answer
                            // `Head` without awaiting, so this read is done when it returns.
                            let readable = ref false
                            Async.StartImmediate (
                                async {
                                    let! head = log.Head ()
                                    readable.Value <- (head = Some appended.Offset)
                                })
                            heard.Add (appended, readable.Value))
                    let! first = log.Append ActorRef.System (note "m1")
                    let! second = log.Append ActorRef.Agent (note "m2")
                    stop ()
                    let! _ = log.Append ActorRef.System (note "m3")
                    Expect.equal
                        (heard |> Seq.map (fun (a, readable) -> a.Offset, a.Event, readable) |> List.ofSeq)
                        [ first.Offset, note "m1", true; second.Offset, note "m2", true ]
                        "both appends, in order, each readable when heard; nothing after the stop"
                }
    ]

// -----------------------------------------------------------------------------
// Durable event log: history survives a Session restart.
// -----------------------------------------------------------------------------

let private persistenceTests =
    testList "Durable event log" [
        testCaseAsync "a start that the last process died in the middle of is ended at boot" <|
            async {
                let dir = "tests/Yession.Tests/out/.data"
                let path = sprintf "%s/abandoned-%d.events.jsonl" dir (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 100000)
                let sessionId = SessionId.create "abandoned-session" |> expect
                let makeLog (id: SessionId) = EventStore.openLog path id (fun () -> DateTimeOffset.UtcNow)
                let start = MessageId.create "start" |> expect
                let! _ =
                    (makeLog sessionId).Append
                        ActorRef.Session
                        (SessionEvent.WorkSandboxStarting
                            { MessageId = start
                              Sandbox = SandboxRef.parse "dev" |> expect
                              Backend = "docker"
                              Description = None
                              Commit = None
                              Actor = ActorRef.Session
                              OnBehalfOf = None
                              CausedBy = None })

                let m = InProcessManager.createWith None None (Some makeLog)
                let! _ = m.StartSession { SessionLaunchRequest.SessionId = sessionId }
                let managed = (m.Registered ()) |> List.head
                let! page = managed.Host.Log.Read None Int32.MaxValue
                let ended =
                    page.Events
                    |> List.choose (fun e ->
                        match e.Event with
                        | SessionEvent.WorkSandboxStartFailed failed -> Some failed.MessageId
                        | _ -> None)
                Expect.equal ended [ start ] "nothing else will end it"
                do! m.Stop ()
            }

        testCaseAsync "a restarted session keeps its history and continues its offsets" <|
            async {
                let dir = "tests/Yession.Tests/out/.data"
                let path = sprintf "%s/persist-%d.events.jsonl" dir (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 100000)
                let sessionId = SessionId.create "persist-session" |> expect
                let makeLog (id: SessionId) = EventStore.openLog path id (fun () -> DateTimeOffset.UtcNow)

                // First life: a client drafts and sends a message.
                let m1 = InProcessManager.createWith None None (Some makeLog)
                let! _ = m1.StartSession { SessionLaunchRequest.SessionId = sessionId }
                let managed1 = (m1.Registered ()) |> List.head
                let! a = connectClient (managed1.BootstrapUri + "signal") (managed1.Host.MintPeerToken ()) "ada" "Ada"
                do! compose a a.Hello.PeerId "remember me"
                a.Connection.SendDraft a.Hello.PeerId
                do! a.Runner.WaitFor (fun model ->
                        model.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "remember me"))
                // Snapshot AFTER the host has fully observed the disconnect: with the
                // deterministic teardown the peer's departure reliably lands as a
                // PeerLeft event, and the session-end signal fires only after the peer
                // pump (which appends it) completes — so `before` is the settled
                // first-life history, PeerLeft included.
                let ended = managed1.Host.WaitForNextSessionEnd ()
                do! a.Channel.Close ()
                do! ended
                let! before = managed1.Host.Log.Read None Int32.MaxValue
                do! m1.Stop ()

                // Second life: a fresh Manager + Process over the same file.
                // Its own OS-assigned port, as the first life had: the second life is a
                // fresh Manager over the same FILE, and nothing here is about where it listens.
                let m2 = InProcessManager.createWith None None (Some makeLog)
                let! _ = m2.StartSession { SessionLaunchRequest.SessionId = sessionId }
                let managed2 = (m2.Registered ()) |> List.head
                let! after = managed2.Host.Log.Read None Int32.MaxValue
                Expect.equal
                    (after.Events |> List.truncate (List.length before.Events) |> List.map (fun e -> e.Offset, e.Event))
                    (before.Events |> List.map (fun e -> e.Offset, e.Event))
                    "the reopened log replays the identical history"
                // ...and the second life's first word is that it resumed: it adds to the
                // history, and never rewrites it.
                match after.Events |> List.skip (List.length before.Events) |> List.map (fun e -> e.Event) with
                | SessionResumed _ :: _ -> ()
                | other -> failwithf "expected the second life to open by saying it resumed, got %A" other

                // A reconnecting client catches up on the persisted conversation, and
                // new appends continue the offset sequence.
                let! b = connectClient (managed2.BootstrapUri + "signal") (managed2.Host.MintPeerToken ()) "grace" "Grace"
                do! b.Runner.WaitFor (fun model ->
                        (model.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "remember me"))
                        && not (fetching model))
                let! page = managed2.Host.Log.Read None Int32.MaxValue
                let offsets = page.Events |> List.map (fun e -> EventOffset.value e.Offset)
                Expect.equal offsets [ 0L .. int64 (List.length page.Events - 1) ] "offsets continue densely across the restart"

                do! b.Channel.Close ()
                do! m2.Stop ()
            }

        // The composition root hands the log it opened to the repo service, the PR watcher,
        // the MCP notes and the pane's acts, none of which go through the Host. An append by
        // any of them has to reach a connected peer as it happens. When the Host announced
        // only through a wrapper of its own, an added repo stayed off screen until the
        // clone's own event, seconds later, was announced through it.
        testCaseAsync "an append to the log the Host was given reaches a connected peer at once" <|
            async {
                let sessionId = SessionId.create "heard-session" |> expect
                let log = InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let! host = Host.startWithEnvironment None None (Some log) sessionId 0
                let! a = connectClient (sprintf "http://127.0.0.1:%d/signal" host.Port) (host.MintPeerToken ()) "ada" "Ada"
                do! a.Runner.WaitFor (fun model -> not (fetching model))
                let note : Tools.McpServerNoted =
                    { MessageId = MessageId.create "heard-1" |> expect; Name = McpServerName.create "serial" |> expect }
                let! appended = log.Append ActorRef.System (SessionEvent.McpServerAvailable note)
                do! a.Runner.WaitFor (fun model -> model.EventConsumer.LastProcessedOffset = Some appended.Offset)
                do! a.Channel.Close ()
                do! host.Stop ()
            }
    ]

// -----------------------------------------------------------------------------
// The agent CLI's spawner seam: the two decisions the SDK's request leaves to us,
// and the bookkeeping a stand-in does while srt is still wrapping. Pure, so they
// are asked here rather than in the tier that can really spawn something.
// -----------------------------------------------------------------------------

/// A spawn request naming a directory, as the SDK builds one. The directory is the field
/// under test; the rest say nothing a spawner would act on.
let private spawnRequest (cwd: string option) : Fable.ClaudeAgentSdk.SpawnOptions =
    { new Fable.ClaudeAgentSdk.SpawnOptions with
        member _.command = "true"
        member _.args = [||]
        member _.cwd = cwd
        member _.env = Fable.ClaudeAgentSdk.Environment.ofMap Map.empty
        member _.signal = None }

let private agentSpawnerTests =
    testList "The agent CLI's spawner seam (pure)" [

        testCase "a request that named no directory starts the child where this process is" <| fun () ->
            // The SDK spells "no directory" as the empty string as readily as by leaving the
            // field out, and `spawn` given `cwd: ''` fails with ENOENT rather than
            // inheriting — so the CLI would not start at all.
            Expect.equal
                (Sandboxes.AgentSandbox.startDirectory (spawnRequest (Some "")))
                None
                "an empty directory is no directory"

        testCase "the directory a request named is where the child starts" <| fun () ->
            Expect.equal
                (Sandboxes.AgentSandbox.startDirectory (spawnRequest (Some "/work/checkout")))
                (Some "/work/checkout")
                "the directory the SDK asked for"

        testCase "a stand-in reports killed from the moment the kill is asked for" <| fun () ->
            // Node's own meaning of `child.killed`, and the SDK reads it to decide whether it
            // has already asked. A stand-in that said `false` until a child existed would be
            // asked to kill twice.
            let standin = Sandboxes.AgentSandbox.Standin ()
            Expect.isFalse standin.Killed "nothing has been asked yet"
            standin.Kill "SIGTERM" |> ignore
            Expect.isTrue standin.Killed "the kill was asked for, whether or not anything died"

        testCase "a stand-in has no exit code until the child reports one" <| fun () ->
            let standin = Sandboxes.AgentSandbox.Standin ()
            Expect.isNone standin.ExitCode "nothing has exited"
            standin.Exited (Some 0)
            Expect.equal standin.ExitCode (Some 0) "the code the child ended with"

        testCase "a process standing in for a child answers a code it does not have as null" <| fun () ->
            // `null`, not `undefined`: the SDK tests the field with `=== null`, so the answer
            // for "still running" has to be the one Node gives — and `None` alone is
            // `undefined`, which the SDK reads as a process that has exited and whose stdin it
            // then refuses to write. `typeof` is what tells the two apart.
            let proxy =
                Fable.ClaudeAgentSdk.SpawnedProcess.standingIn
                    (Node.Api.stream.PassThrough.Create<string> ())
                    (Node.Api.stream.PassThrough.Create<string> ())
                    (Node.Api.stream.PassThrough.Create<string> ())
                    (fun () -> false)
                    (fun () -> None)
                    (fun _ -> true)
                    (createRelay ())

            Expect.equal (Fable.Core.JsInterop.jsTypeof (box proxy.exitCode)) "object" "Node's null, not undefined"

        testCase "a kill asked for before the child arrives reaches it when it does" <| fun () ->
            // srt's wrap is asynchronous and the SDK's seam is not, so there is a window in
            // which a kill has nothing to signal. Dropping it would leave the CLI running
            // while the SDK believes it has been stopped.
            let signalled = ResizeArray<string> ()
            let standin = Sandboxes.AgentSandbox.Standin ()
            standin.Kill "SIGKILL" |> ignore
            Expect.equal (List.ofSeq signalled) [] "there was nothing to signal yet"
            standin.Joined signalled.Add
            Expect.equal (List.ofSeq signalled) [ "SIGKILL" ] "the child is signalled the moment it arrives"

        testCase "a kill asked for after the child arrives reaches it at once" <| fun () ->
            let signalled = ResizeArray<string> ()
            let standin = Sandboxes.AgentSandbox.Standin ()
            standin.Joined signalled.Add
            standin.Kill "SIGKILL" |> ignore
            Expect.equal (List.ofSeq signalled) [ "SIGKILL" ] "straight through to the child"

        testCase "a kill with no signal named is SIGTERM" <| fun () ->
            // Node's default, and the one the SDK relies on: its graceful stop calls `kill()`
            // with nothing, and a stand-in that chose SIGKILL there would turn every ordinary
            // end of a turn into a hard kill.
            let signalled = ResizeArray<string> ()
            let standin = Sandboxes.AgentSandbox.Standin ()
            standin.Joined signalled.Add
            standin.Kill null |> ignore
            Expect.equal (List.ofSeq signalled) [ "SIGTERM" ] "the default Node would have used"
    ]


// --- The same seam, driven --------------------------------------------------------------------

let private nodePath () : string = Node.Api.``process``.execPath

/// The FIRING end of an abort, which the product never holds: the signals it sees come from
/// the agent SDK. Here because a spawner that listens to one needs something to listen to.
/// Call a spawner the way the SDK does: one request in, one process out. No directory, so
/// the child starts where this process is.
let private askSpawner
    (spawner: Fable.ClaudeAgentSdk.Spawner)
    (command: string)
    (arguments: string array)
    (env: Map<string, string>)
    (signal: AbortSignal option)
    : Fable.ClaudeAgentSdk.SpawnedProcess =
    spawner.Invoke
        { new Fable.ClaudeAgentSdk.SpawnOptions with
            member _.command = command
            member _.args = arguments
            member _.cwd = None
            member _.env = Fable.ClaudeAgentSdk.Environment.ofMap env
            member _.signal = signal }

/// A wrap that confines nothing: the argv it was handed, back. The srt spawner takes its wrap
/// as a PARAMETER, so a case about the SEAM needs a wrap rather than a sandbox — which is why
/// these cases ask for `Ports` alone and never for `Sandbox`.
let private passthroughWrap
    (command: string)
    (arguments: string list)
    (_directory: string option)
    : Async<string list> =
    async { return command :: arguments }

/// The signal a spawned process ended by, as its `exit` event reports it: `None` until it
/// has exited, then `Some` of whatever signal took it (`None` inside for a process that
/// ended with a code). Listening from the moment it is called, so call it straight after
/// the spawn — an exit is announced once.
let private endingSignal (spawned: Fable.ClaudeAgentSdk.SpawnedProcess) : unit -> string option option =
    let ended = ref None
    Fable.ClaudeAgentSdk.SpawnedProcess.onExit spawned (fun _ signal -> ended.Value <- Some signal)
    fun () -> ended.Value

/// What a spawner answers for `killed` once the SDK's forwarded abort has fired — waited out
/// to the child's exit, so the answer is read after the teardown it is about and no sleeper
/// outlives the case.
let private killedAfterAbort (spawner: Fable.ClaudeAgentSdk.Spawner) : Async<bool> =
    async {
        let controller = abortController ()

        let spawned =
            askSpawner spawner (nodePath ()) (Array.ofList (StandIn.command StandIn.Linger)) Map.empty (Some controller.signal)

        let exited = ref false
        Fable.ClaudeAgentSdk.SpawnedProcess.onExit spawned (fun _ _ -> exited.Value <- true)

        controller.abort ()
        do! Support.waitUntilWithin 5000 "the child exits" (fun () -> exited.Value)
        return spawned.killed
    }

let private agentSpawnerPortsTests =
    testList "The agent CLI's spawners, driven" [

        testCaseAsync "the command, arguments and environment a request names are the child's" <| async {
            let spawned =
                askSpawner
                    (Sandboxes.AgentSandbox.hostClaudeSpawner ())
                    (nodePath ())
                    (Array.ofList (StandIn.command (StandIn.ExitIf ([ StandIn.Equal ("YESSION_MARK", "set") ], 4, 5))))
                    (Map.ofList [ "YESSION_MARK", "set" ])
                    None

            let exitCode () = Fable.ClaudeAgentSdk.ExitCode.toOption spawned.exitCode
            do! Support.waitUntilWithin 5000 "the child exits" (fun () -> (exitCode ()).IsSome)
            Expect.equal (exitCode ()) (Some 4) "the CLI ran with exactly the env the request carried"
        }

        // The SDK's forwarded abort is how a turn is stopped, and what it has to stop is the
        // CLI's whole process GROUP — the CLI spawns children of its own. A sleeper is the
        // cheapest thing that will not end on its own while the signal is being tested.
        testCaseAsync "an abort on the request's signal kills the child" <| async {
            let controller = abortController ()

            let spawned =
                askSpawner
                    (Sandboxes.AgentSandbox.hostClaudeSpawner ())
                    (nodePath ())
                    (Array.ofList (StandIn.command StandIn.Linger))
                    Map.empty
                    (Some controller.signal)

            let ending = endingSignal spawned
            controller.abort ()

            do! Support.waitUntilWithin 5000 "the child exits" (fun () -> (ending ()).IsSome)

            Expect.equal (ending ()) (Some (Some "SIGKILL")) "the forwarded abort took it down"
        }

        // The other branch, and the one listening cannot reach: a signal that fired before
        // the spawner was ever asked never calls a listener, so the spawner has to ASK too.
        testCaseAsync "a signal that had already fired kills the child anyway" <| async {
            let controller = abortController ()
            controller.abort ()

            let spawned =
                askSpawner
                    (Sandboxes.AgentSandbox.hostClaudeSpawner ())
                    (nodePath ())
                    (Array.ofList (StandIn.command StandIn.Linger))
                    Map.empty
                    (Some controller.signal)

            let ending = endingSignal spawned

            do! Support.waitUntilWithin 5000 "the child exits" (fun () -> (ending ()).IsSome)

            Expect.equal (ending ()) (Some (Some "SIGKILL")) "an already-fired signal is still a kill"
        }

        // `killed` is the one fact the SDK reads to know whether it has already asked a
        // process to die, and it is asked of whichever process the backend handed back — so
        // two spawners answering differently means a session's answer depends on where it
        // runs. The stand-in's own answer is pinned in the cheap tier; what this pins is that
        // one question has one answer.
        testCaseAsync "both spawners answer killed the same after a forwarded abort" <| async {
            let! host = killedAfterAbort (Sandboxes.AgentSandbox.hostClaudeSpawner ())
            let! srt = killedAfterAbort (Sandboxes.AgentSandbox.srtClaudeSpawner passthroughWrap)

            Expect.equal
                host
                srt
                "the host spawner and the srt stand-in say the same thing about a killed agent"
        }
    ]


// --- A kill of a child that did not start -----------------------------------------------------

/// How the kill rehearsal (`KillRehearsalMain.fs`) ended after it made `kill`: its code, and
/// the signal that ended it. The rehearsal leads a process group of its own (`Rehearsal.run`).
/// A kill that goes to the process group of its caller thus ends the rehearsal and nothing of
/// the suite.
let private rehearsed (kill: KillRehearsal.Kill) : Async<int option * string option> =
    async {
        let! ending = Rehearsal.run "KillRehearsalMain.js" [ KillRehearsal.Kill.argument kill ]
        return ending.Code, ending.Signal
    }

/// A child that did not start has no pid. A kill of its process group once went to pid 0,
/// which names the process group of the caller. Node's own kill of the child reaches that
/// group too, until Node reports the failed spawn. Each case names one moment of such a kill.
///
/// The rehearsal leaves with a code of its own after the kill (`KillRehearsal.Survived`).
/// Code 0 is not that code: Node gives it to a program that made no kill and had nothing left
/// to do.
let private killOfNoStartTests =
    testList "A kill of a child that did not start" [

        testCaseAsync "a kill of a command at the moment its start failed ends no process" <| async {
            let! ending = rehearsed KillRehearsal.CommandAtOnce
            Expect.equal ending (Some KillRehearsal.Survived, None) "the rehearsal made the kill, and is still there to leave with its own code"
        }

        testCaseAsync "a kill of a command after it reported that it did not start ends no process" <| async {
            let! ending = rehearsed KillRehearsal.CommandAfterItsEnd
            Expect.equal ending (Some KillRehearsal.Survived, None) "the rehearsal made the kill, and is still there to leave with its own code"
        }

        testCaseAsync "an abort that fired before an agent did not start ends no process" <| async {
            let! ending = rehearsed KillRehearsal.Agent
            Expect.equal ending (Some KillRehearsal.Survived, None) "the rehearsal made the kill, and is still there to leave with its own code"
        }
    ]

let tests =
    testList "Phase2" [
        // Cheap tier: pure policy/parse, folds, host-sandbox child-process integration.
        promiseAwaitTests
        sandboxPolicyTests
        environmentProjectionTests
        environmentRecordingTests
        testEnvTests
        testWaitTests
        runEndTests
        skipLineTests
        commandFoldTests
        acceptanceTests
        agentSpawnerTests
        appendListenerTests
        // Needs ports: everything that binds ports / spawns hosts over real WebRTC.
        Tag.needs "Manager launch" [ Tag.Ports; Tag.Native ] (fun () -> launchTests)
        Tag.needs "Lazy environment lifecycle" [ Tag.Ports; Tag.Native ] (fun () -> lazyLifecycleTests)
        Tag.needs "Command execution" [ Tag.Ports; Tag.Native ] (fun () -> commandTests)
        Tag.needs "Phase 2 acceptance E2E" [ Tag.Ports; Tag.Native ] (fun () -> acceptanceE2eTests)
        Tag.needs "Durable event log" [ Tag.Ports; Tag.Native ] (fun () -> persistenceTests)
        // Only ports: the agent CLI's spawners really spawning, with no WebRTC in it.
        Tag.needs "The agent CLI's spawners, driven" [ Tag.Ports ] (fun () -> agentSpawnerPortsTests)
        // Only ports: each case starts one process. That process makes the kill, and a wrong
        // kill ends only it.
        Tag.needs "A kill of a child that did not start" [ Tag.Ports ] (fun () -> killOfNoStartTests)
    ]
