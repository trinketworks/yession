module Yession.Tests.SrtIntegration

// The srt backend, driven for real (PR 3 of the sandboxing plan). Everything
// here asserts DENIAL: a sandbox that runs commands is easy to build and proves nothing —
// what has to hold is that a command cannot read outside its policy, cannot write outside
// it, and cannot reach a domain the policy never named. The suite sits under
// `Tag.needs [Srt]`, and `check` asks srt to run its strict profile (installed is not the
// same as permitted) before it grants the capability, so a box that cannot host it is
// refused up front, quoting srt, instead of failing every case here.
//
// The one non-denial test is latency: srt was chosen over a container per command because
// it starts in milliseconds, and a regression there is a regression in the reason.

open Fable.Core
open Fable.Pyxpecto
open Fable.NodeExtras
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Files
open Yession.Domain.Terminals
open Yession.Host
open Yession.Session
open Yession.Tests.Support

// --- Node helpers: host-side fixtures the sandbox is then pointed at ----------------------


/// The account's home, which the probe below plants a secret in. A box with no `HOME` cannot
/// host that probe, and says so rather than planting the secret at `/` — which is where the
/// `|| ''` this replaced would have put it.
let private hostHome () : string =
    match Fable.NodeExtras.ProcessEnv.get "HOME" with
    | Some home when home <> "" -> home
    | _ -> failwith "HOME is not set in this environment, and the home-directory probe needs one"

let private nodePath () : string = Node.Api.``process``.execPath

let private platform () : Node.Base.Platform = Node.Api.``process``.platform

let private nowMs () : float = JS.Constructors.Date.now ()

/// A unix socket with something listening on it, and a thunk that closes it.
///
/// A LISTENER, rather than probing an empty path: a refused connect and a denied connect are
/// both failures, and only a successful one says the grant reached the kernel.
let private listenOn (path: string) : (unit -> unit) =
    let server = createNetServerAnswering (fun connection -> connection.close "ok")
    server.listen path
    // Closing twice, or closing one that never bound, throws — and this runs at the end of a
    // case whose verdict was already reached, so a throw here would replace it with a fault
    // about the fixture.
    fun () -> try server.close () with _ -> ()

// --- The sandbox under test ---------------------------------------------------------------

/// A policy whose only writable place is `workspace`, whose only re-allowed read outside
/// the host's runtime is `workspace`, and which names no domain at all — the fail-closed
/// shape a session gets when nobody configured egress.
let private policyIn (workspace: string) (domains: string list) : SandboxPolicy =
    { ReadPaths = [ workspace ]
      WritePaths = [ workspace ]
      AllowedDomains = Some domains
      Sockets = []
      Binds = []
      Volumes = []
      SeatbeltRules = []
      Devices = []
      LinuxCapabilities = []
      Realisation = []
      Env = Sandboxes.hostBaseline (Sandboxes.ambientEnv ())
      WorkingDirectory = Some workspace
      Filesystem = Confined
      Derived = Map.empty }

/// The same policy, able to read the suite's compiled output as well, so a stand-in
/// (`StandIn`) can run inside it. Only for a case whose question is not what may be read:
/// the read is the one this widens.
let private withStandIns (policy: SandboxPolicy) : SandboxPolicy =
    { policy with ReadPaths = policy.ReadPaths @ [ StandIn.directory () ] @ Option.toList (StandIn.manifest ()) }

/// How this box confines, as the run's environment configures it — the same parse the
/// Session does at boot, so the suite exercises the deployed shape.
let private srtTools () =
    match Sandboxes.SrtSandbox.toolsFrom (Sandboxes.ambientEnv ()) with
    | Ok tools -> tools
    | Error reason -> failwithf "srt tools: %s" reason

let private startSandbox (policy: SandboxPolicy) : Async<Sandbox> =
    async {
        let create = Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none
        match! create policy with
        | Error reason -> return failwithf "srt sandbox failed: %s" reason
        | Ok sandbox -> return sandbox
    }

/// `sh -c` inside the sandbox: the denial cases are all shell one-liners, and the shell's
/// exit code is the answer.
let private shell (sandbox: Sandbox) (script: string) : Async<SandboxRun * string * string> =
    runInSandbox sandbox "/bin/sh" [ "-c"; script ] Map.empty None

let private exitCode (run: SandboxRun) =
    match run with
    | SandboxExited code -> code
    | SandboxSignalled signal -> failwithf "the sandboxed process was ended by %s" signal
    | SandboxRunFailed reason -> failwithf "the sandboxed process did not run: %s" reason
    | SandboxKilledForMemory kill -> failwithf "the sandboxed process was %s" (MemoryKill.described kill)

// --- The agent CLI's spawner, driven directly ----------------------------------------------

module Sdk = Fable.ClaudeAgentSdk

/// Write to the proxy's stdin, close it, and answer with (stdout, exit code) — the exact
/// shape the SDK drives `spawnClaudeCodeProcess`'s result through.
///
/// `exit` and `error` are alternatives, and on a spawn that never happened only `error`
/// arrives — so the answer settles once, and a child that never ran says its message where
/// its output would have been, with -1 where an exit code would have been.
let private driveSpawner
    (spawner: Sdk.Spawner)
    (command: string)
    (args: string array)
    (cwd: string)
    (env: Map<string, string>)
    (stdin: string)
    : Async<string * int> =
    Async.FromContinuations (fun (cont, _, _) ->
        // The seam's own option shape, as the SDK hands it over — but with no signal: a
        // spawner reads that as "nothing will abort this".
        let options =
            { new Sdk.SpawnOptions with
                member _.command = command
                member _.args = args
                member _.cwd = Some cwd
                member _.env = Sdk.Environment.ofMap env
                member _.signal = None }

        let spawned = spawner.Invoke options

        let out = System.Text.StringBuilder ()
        let mutable settled = false

        let settle (answer: string * int) =
            if not settled then
                settled <- true
                cont answer

        // `setEncoding` rather than converting each chunk: it puts a decoder in front of the
        // stream, so a multi-byte character split across two reads still arrives whole.
        spawned.stdout.setEncoding Node.Buffer.BufferEncoding.Utf8
        spawned.stdout.on ("data", fun (chunk: string) -> out.Append chunk |> ignore) |> ignore

        Sdk.SpawnedProcess.onExit spawned (fun code _ -> settle (out.ToString (), defaultArg code -1))
        Sdk.SpawnedProcess.onError spawned (fun error -> settle (Fable.NodeExtras.StreamError.describe error, -1))

        spawned.stdin.write stdin |> ignore
        spawned.stdin.``end`` ())

// --- The suite ------------------------------------------------------------------------------

let tests =
    Tag.needs "Srt integration" [ Tag.Srt ] (fun () ->
        testList "Srt integration" [

            // #335 made a socket its own axis on the policy. This is that fix one level up,
            // and the same fault wearing a different hat: srt reads the socket allowance from
            // the config the MANAGER was initialized with, not the one a spawn carries, so a
            // sandbox that names a socket the FIRST sandbox of the session did not would hold
            // a grant that exists only in its own config object — which is what it was while
            // one manager served every sandbox, and why each now starts its own.
            //
            // Deliberately the second sandbox, and deliberately a socket outside the
            // workspace: inside it, the workspace's own read/write grant would satisfy the
            // connect and this would pass whoever's config the grant was read from.
            // Only where the grant is PATH-SCOPED, which is macOS. On Linux srt filters unix
            // sockets with seccomp-bpf, which cannot read a socket path out of user-space
            // memory, so the wrapper takes `allowAllUnixSockets` and ignores the path list
            // entirely — see docs/GAPS.md. Skipped rather than asserted either way: the
            // invariant is real and this platform cannot express it, which is what a visible
            // skip says and a quiet pass does not.
            (if platform () <> Node.Base.Platform.Darwin then
                ptestCase "a socket named by a later sandbox is one it can still connect to (macOS only: Linux cannot scope a socket grant to a path)" (fun () -> ())
             else
             testCaseAsync "a socket named by a later sandbox is one it can still connect to" (async {
                let workspace = TestFiles.tempDir "yession-srt-"
                // Canonical, because `mkdtemp` hands back `/var/folders/...` on macOS and
                // `/var` is a symlink — the exact fault #330 refuses for an operator, and it
                // bites a test that writes a path the same way.
                let elsewhere = TestFiles.tempDir "yession-srt-" |> Fs.canonical |> Option.get
                let socketPath = elsewhere + "/probe.sock"
                let close = listenOn socketPath

                // First, naming no socket at all — this is what initializes srt's manager.
                let! _ = startSandbox (policyIn workspace [])

                // Then one that does. The read and write halves are what `grantsFrom`
                // produces for a `Socket` leaf beside the socket itself, so this is the
                // policy a resource really becomes, with the stand-in's read beside it.
                let! second =
                    startSandbox (
                        withStandIns
                            { policyIn workspace [] with
                                ReadPaths = [ workspace; socketPath ]
                                WritePaths = [ workspace; socketPath ]
                                Sockets = [ socketPath ] }
                    )

                let! run, _, err =
                    runInSandbox second (nodePath ()) (StandIn.command (StandIn.Connect socketPath)) Map.empty None
                close ()
                Expect.equal (exitCode run) 0
                    (sprintf "the second sandbox reached the socket it named, said: %s" err)
            }))

            testCaseAsync "a command runs confined, writes its workspace, and streams its output" (async {
                let workspace = TestFiles.tempDir "yession-srt-"
                let! sandbox = startSandbox (policyIn workspace [])
                let! run, out, _ = shell sandbox "echo confined > marker; cat marker"
                Expect.equal (exitCode run) 0 "the command ran"
                Expect.isTrue (out.Contains "confined") "its stdout reached the caller"
                Expect.isTrue (TestFiles.exists (workspace + "/marker")) "the workspace write landed on the host"
                do! sandbox.Dispose ()
            })

            // The terminal story's whole precondition, asked of what SHIPS: the Session
            // as production composes it — its shell, its nonce, its drain — opening a
            // terminal in a sandbox this box's srt confines, and the shell carrying `cd` into
            // the next block, which only an instrumented one does. Every terminal on a
            // deployed macOS host fell back to a process per block, silently, for weeks, and
            // every pty case in the suite was green: none ran the shell confined, and the one
            // that did (briefly) minted its own nonce — shorter than production's, which is
            // exactly the width the prompt broke at. Nothing is minted here.
            testCaseAsync "a terminal the Host opens under srt carries cd into the next block" (async {
                // Canonical, because the Host's start-up checks probe what the policy grants
                // BY PATH: under a root read-deny the sandbox cannot resolve the `/tmp`
                // symlink, so a grant spelled through it is one the probe finds unheld
                // (relative writes from a cwd inside it are fine, which is what every other
                // case here does). Production's paths are under the session directory and
                // never symlinked.
                let workspace = TestFiles.canonical (TestFiles.tempDir "yession-srt-")
                // A home the sandbox cannot write is refused before any shell opens —
                // production hands a sandbox its own home under the session, so this one
                // lives in the workspace it may write.
                let policy = policyIn workspace []
                let policy =
                    { policy with
                        Env =
                            policy.Env
                            |> Map.add "HOME" (workspace + "/home")
                            |> Map.add "TMPDIR" (workspace + "/tmp") }
                let! host = hostOver (Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none) policy "srt-shell"
                let agent = Authority.agentFor (Principal.Peer (PeerId.create "ada" |> expect))
                // Somewhere the terminal does NOT start: a shell that is given up on runs
                // each block as its own process in the sandbox's working directory, and a
                // `cd` to that same directory would pass without a shell at all.
                let inner = workspace + "/inner"
                TestFiles.makeDir inner
                match! host.TerminalCommands.Execute (CommandRequest.ofCommand ("cd " + inner)) agent with
                | Error e -> failwithf "cd did not run: %s" e
                | Ok first ->
                    Expect.equal first.Status (TerminalCommandRan (CommandSucceeded 0)) "cd ran as a block"
                    match!
                        host.TerminalCommands.Execute
                            { CommandRequest.ofCommand "echo \"IN:$PWD\"" with Target = Some (InTerminal first.Terminal) }
                            agent
                        with
                    | Error e -> failwithf "the second block did not run: %s" e
                    | Ok second ->
                        Expect.isTrue
                            (second.Output.Contains ("IN:" + inner))
                            (sprintf "the second block ran where the first left the shell (%s); it printed: %s" inner second.Output)
                do! host.Stop ()
            })

            // The file verbs, against the sandbox that SHIPS as the default: one bare spawn
            // each way, the path an argv element, the shell profile's directory as the root a
            // relative path is meant against. Every other case of these verbs substitutes the
            // sandbox; this is the one that does not, and it is what says `cat -- "$1"` and
            // `mkdir -p … && cat > "$1"` are what this box's `sh` makes of them.
            testCaseAsync "the file verbs read, write, edit and search a confined workspace" (async {
                let workspace = TestFiles.canonical (TestFiles.tempDir "yession-srt-")
                let policy = policyIn workspace []
                let policy =
                    { policy with
                        Env =
                            policy.Env
                            |> Map.add "HOME" (workspace + "/home")
                            |> Map.add "TMPDIR" (workspace + "/tmp") }
                let! host = hostOver (Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none) policy "srt-files"
                let sandbox = SandboxRef.defaultRef
                let files = host.Files
                // A new file in a new directory: the directories are made on the way.
                match! files.Write ActorRef.Agent sandbox "src/a/One.fs" "let one = 1\nlet two = 2\n" with
                | Error e -> failwithf "write refused: %s" e
                | Ok () -> ()
                Expect.isTrue (TestFiles.exists (workspace + "/src/a/One.fs")) "the write landed in the workspace"
                match! files.Read sandbox "src/a/One.fs" with
                | Error e -> failwithf "read refused: %s" e
                | Ok text -> Expect.equal text (FileContent.Text "let one = 1\nlet two = 2\n") "what was written is what is read"
                match!
                    files.Edit
                        ActorRef.Agent
                        { FileEditRequest.Sandbox = sandbox
                          FileEditRequest.Path = "src/a/One.fs"
                          FileEditRequest.OldText = "two = 2"
                          FileEditRequest.NewText = "two = 22"
                          FileEditRequest.ReplaceAll = false }
                    with
                | Error e -> failwithf "edit refused: %s" e
                | Ok edited -> Expect.equal edited.Replaced 1 "one place"
                match! files.Search sandbox "two = 2+" (Some "src") (Some "*.fs") with
                | Error e -> failwithf "search refused: %s" e
                | Ok hits -> Expect.stringContains hits "src/a/One.fs:2:let two = 22" "grep's own line, after the edit"
                match! files.Search sandbox "nowhere" None None with
                | Error e -> failwithf "a search with no match is not a fault: %s" e
                | Ok hits -> Expect.equal hits "" "no match is an empty answer, not grep's exit 1 as an error"
                match! files.Find sandbox "*.fs" None with
                | Error e -> failwithf "find refused: %s" e
                | Ok paths -> Expect.equal paths "./src/a/One.fs" "one path per line"
                match! files.Read sandbox "src/a/Missing.fs" with
                | Ok _ -> failwith "a missing file read as something"
                | Error reason -> Expect.stringContains reason "No such file" "cat's own words, without its name"
                // The two changes are on the record as acts, after they landed: a write
                // without a diff, an edit with the lines that moved.
                let! page = host.Log.Read None 1000
                let changes =
                    page.Events
                    |> List.choose (fun e ->
                        match e.Event with
                        | SessionEvent.FileChanged f -> Some (f.Path, f.Change, f.Diff)
                        | _ -> None)
                Expect.equal
                    changes
                    [ "src/a/One.fs", FileChange.Written 2, None
                      "src/a/One.fs", FileChange.Edited (1, 1, 1), Some "-two = 2\n+two = 22" ]
                    "one act per change, in order, saying what moved"
                do! host.Stop ()
            })

            testCaseAsync "a write outside the policy's paths is refused" (async {
                let workspace = TestFiles.tempDir "yession-srt-"
                let outside = TestFiles.tempDir "yession-srt-"
                let! sandbox = startSandbox (policyIn workspace [])
                let! run, _, _ = shell sandbox (sprintf "echo escaped > %s/escaped" outside)
                Expect.notEqual (exitCode run) 0 "writing outside the allowed paths fails"
                Expect.isFalse (TestFiles.exists (outside + "/escaped")) "and nothing was written"
                do! sandbox.Dispose ()
            })

            testCaseAsync "a read outside the policy's paths is refused" (async {
                // The half the write case above does not cover, and the one that was missing:
                // reads used to be denied only inside the operator's home, so anything else
                // nobody had thought to name — another session's data directory, a checkout
                // this session was never given — was readable by every command.
                let outside = TestFiles.tempDir "yession-srt-"
                TestFiles.write (outside + "/secret") "not-yours"
                let workspace = TestFiles.tempDir "yession-srt-"
                let! sandbox = startSandbox (policyIn workspace [])
                let! run, out, _ = shell sandbox (sprintf "cat %s/secret" outside)
                Expect.notEqual (exitCode run) 0 "reading a path the policy never named fails"
                Expect.isFalse (out.Contains "not-yours") "and its contents never reach stdout"
                do! sandbox.Dispose ()
            })

            testCaseAsync "the host runtime stays readable, or no command could run at all" (async {
                // The other half of denying every read: an interpreter the sandbox cannot read
                // is a sandbox that runs nothing. This is the case that goes red when the
                // allow-back list stops matching where this box keeps its runtime.
                let workspace = TestFiles.tempDir "yession-srt-"
                let! sandbox = startSandbox (policyIn workspace [])
                // `--version` runs no program, so the interpreter is the only thing it reads.
                let! run, out, _ = runInSandbox sandbox (nodePath ()) [ "--version" ] Map.empty None
                Expect.equal (exitCode run) 0 "the interpreter this very process runs on is reachable inside"
                Expect.isTrue (out.StartsWith "v") "and it produced its output"
                do! sandbox.Dispose ()
            })

            testCaseAsync "the agent's own sandbox keeps the runtime that starts the CLI" (async {
                // The AgentSandbox names ONE path — its per-session scratch HOME — so it is
                // the narrowest read scope in the product, and the place a missing allow-back
                // would surface as a session that cannot start a turn at all.
                let home = TestFiles.tempDir "yession-srt-"
                let ambient = Sandboxes.ambientEnv ()
                let policy =
                    Sandboxes.AgentSandbox.policyFor AgentProfile.defaultNetwork home (Sandboxes.AgentSandbox.envFor ambient home None)
                let! sandbox = startSandbox policy
                let! run, out, _ = runInSandbox sandbox (nodePath ()) [ "--version" ] Map.empty (Some home)
                Expect.equal (exitCode run) 0 "the interpreter the CLI runs on is readable under the agent's policy"
                Expect.isTrue (out.StartsWith "v") "and it produced its output"
                do! sandbox.Dispose ()
            })

            testCaseAsync "a read of the operator's home is refused, while the workspace inside it is not" (async {
                // The home is denied like everything else now; a workspace under it is
                // re-allowed by name. Both halves matter: deny too little and secrets leak,
                // deny too much and a session cannot use its own workspace.
                let home = hostHome ()
                let secret = home + "/.yession-srt-probe"
                TestFiles.write secret "top-secret"
                let workspace = TestFiles.tempDir "yession-srt-"
                let! sandbox = startSandbox (policyIn workspace [])
                let! denied, out, _ = shell sandbox (sprintf "cat %s" secret)
                Expect.notEqual (exitCode denied) 0 "the home-directory read fails"
                Expect.isFalse (out.Contains "top-secret") "and the secret never reaches stdout"
                let! allowed, _, _ = shell sandbox "echo ok > in-workspace; cat in-workspace"
                Expect.equal (exitCode allowed) 0 "the workspace stays readable and writable"
                do! sandbox.Dispose ()
            })

            testCaseAsync "egress to a domain the policy never named is refused" (async {
                // Deterministic without reaching the internet: the sandbox's network namespace
                // is unshared, so an unlisted host cannot be connected to whether or not this
                // box has a route to it.
                let workspace = TestFiles.tempDir "yession-srt-"
                let! sandbox = startSandbox (withStandIns (policyIn workspace [ "api.anthropic.com" ]))
                let! run, _, _ =
                    runInSandbox
                        sandbox
                        (nodePath ())
                        (StandIn.command (StandIn.Fetch "https://example.com"))
                        Map.empty
                        None
                // 9 is the stand-in's own word for a refused fetch: a stand-in that could not
                // start at all exits otherwise, and must not read as a refusal.
                Expect.equal (exitCode run) 9 "an unlisted domain is unreachable"
                do! sandbox.Dispose ()
            })

            testCaseAsync "a confined spawn stays in the millisecond range" (async {
                // The reason srt was chosen over a container per command. The bound is loose
                // (a loaded CI runner is not a benchmark rig) but a regression to container
                // start-up — seconds, not milliseconds — cannot hide under it.
                let workspace = TestFiles.tempDir "yession-srt-"
                let! sandbox = startSandbox (policyIn workspace [])
                let! _ = shell sandbox "true"          // the manager is up; measure a spawn, not a start
                let started = nowMs ()
                let! run, _, _ = shell sandbox "true"
                let elapsed = nowMs () - started
                Expect.equal (exitCode run) 0 "the probe ran"
                Expect.isTrue (elapsed < 3000.0) (sprintf "a confined spawn took %.0fms, which is container territory" elapsed)
                do! sandbox.Dispose ()
            })

            testCaseAsync "the agent spawner hands the SDK a live process before srt has wrapped it" (async {
                // The SDK's seam is synchronous and srt's wrap is not, so what the SDK gets
                // back is a stand-in that joins the real child later. This drives it exactly
                // as the SDK does — write stdin, read stdout, wait for exit — through a
                // command that only answers if every one of those was plumbed through.
                let workspace = TestFiles.tempDir "yession-srt-"
                let policy = policyIn workspace []
                let spawner =
                    Sandboxes.AgentSandbox.srtClaudeSpawner (Sandboxes.SrtSandbox.wrapperFor (srtTools ()) policy)
                let! out, code = driveSpawner spawner "/bin/cat" [||] workspace policy.Env "round-trip"
                Expect.equal code 0 "the confined process exited cleanly"
                Expect.equal out "round-trip" "stdin reached it and its stdout came back"
            })

            // srt probes ripgrep by forking `which` under a one-second timeout, and reports
            // every way that fork can fail as `ripgrep (<path>) not found`. Taking a PATH
            // away is the deterministic member of that family — the others (a box too busy
            // to hand out a fork, EMFILE, ENOMEM) arrive by luck, which is how this cost a
            // whole tier twice in four runs while the file it named sat there, executable.
            // Linux only, because the refusal under test IS the Linux dependency probe:
            // initialize forks `which` for ripgrep/bwrap/socat there, and an empty PATH
            // fails it. On macOS initialize probes nothing — Seatbelt ships with the OS —
            // so `create` succeeds and an empty PATH surfaces at the first command's
            // shell resolution instead. Discovered the first time this tier ran on a Mac
            // (CI's Srt tier is Linux): the case errored on master, stock srt, same way.
            (if platform () = Node.Base.Platform.Darwin then
                ptestCase "a probe that could not run is not an answer, and is not remembered (Linux only: macOS initialize probes nothing)" (fun () -> ())
             else
             testCaseAsync "a probe that could not run is not an answer, and is not remembered" (async {
                let workspace = TestFiles.tempDir "yession-srt-"
                // Each sandbox's manager starts in a process of its own, inheriting this
                // one's environment as it stands — so the empty PATH below is the host's,
                // and its probe is asked fresh.
                let! refused =
                    Support.withEnv [ "PATH", Some "" ] (fun () ->
                        Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none (policyIn workspace []))
                match refused with
                | Ok _ -> failwith "srt started with no `which` to probe with, which it cannot do"
                | Error reason ->
                    Expect.isTrue
                        (reason.Contains "executable in this process")
                        (sprintf "the refusal contradicts srt's `not found` rather than repeating it: %s" reason)
                // And the box is itself again: the next sandbox starts, because nothing was
                // remembered from a question that never got an answer.
                let! sandbox = startSandbox (policyIn workspace [])
                let! run, _, _ = shell sandbox "true"
                Expect.equal (exitCode run) 0 "the sandbox after the refusal runs commands"
                do! sandbox.Dispose ()
            }))

            // A symlink is not a second way in. srt normalizes an allow to its realpath
            // while Seatbelt matches the path AS WRITTEN, which cuts both ways: the
            // spelling a process uses may be refused (see docs/GAPS.md), and a link
            // planted inside a granted directory must never reach past what was granted.
            // Only the second is a promise, so only the second is asserted here.
            (if platform () <> Node.Base.Platform.Darwin then
                ptestCase "a symlink is not a way into what nothing granted (macOS only: Seatbelt matches paths as written)" (fun () -> ())
             else
             testCaseAsync "a symlink is not a way into what nothing granted" (async {
                let workspace = TestFiles.tempDir "yession-srt-" |> Fs.canonical |> Option.get
                let elsewhere = TestFiles.tempDir "yession-srt-" |> Fs.canonical |> Option.get
                TestFiles.write (elsewhere + "/not-yours") "secret"
                // The link itself is inside the workspace, so it is granted and only its
                // target is not — the shape a policy cannot see by reading paths alone.
                TestFiles.symlink elsewhere (workspace + "/out")

                let! sandbox = startSandbox (policyIn workspace [])
                let! run, out, _ = shell sandbox ("cat " + workspace + "/out/not-yours")
                Expect.notEqual (exitCode run) 0 "reading through the link was refused"
                Expect.isFalse (out.Contains "secret") "and nothing of it came back"
                do! sandbox.Dispose ()
             }))

            // The second of the two guards the keyboard cases of `terminals` below are about, asked on its own: a
            // descriptor that reaches srt's wrapper past its three streams — whatever leaked
            // it, and whatever it is open on — is closed before the command srt confines runs.
            // bubblewrap passes everything it inherits straight through, so this is the last
            // place it can be stopped. Node opens nothing inheritable that a case could leak
            // on purpose, so bash opens one around the wrapper — `exec 9<` keeps it across the
            // `exec` — which is the shape of any descriptor this process might leak next.
            //
            // Linux only: the guard is (`SrtSandbox.holdingOnlyItsOwn` says why).
            (if platform () = Node.Base.Platform.Darwin then
                ptestCase "a descriptor srt's wrapper inherits does not reach the command it confines (Linux only)" (fun () -> ())
             else
             testCaseAsync "a descriptor srt's wrapper inherits does not reach the command it confines" (async {
                let workspace = TestFiles.tempDir "yession-srt-"
                let! argv =
                    Sandboxes.SrtSandbox.wrapperFor
                        (srtTools ())
                        (policyIn workspace [])
                        "/bin/sh"
                        [ "-c"; "if [ -e /proc/self/fd/9 ]; then echo held; else echo closed; fi" ]
                        (Some workspace)
                let ran =
                    SyncChildProcesses.spawnSync
                        "bash"
                        ([ "-c"; "exec 9</dev/null; exec \"$@\""; "bash" ] @ argv)
                        SyncOptions.none
                Expect.equal ran.stdout (Some "closed\n") (sprintf "descriptor 9 was closed inside; stderr: %A" ran.stderr)
             }))

            // srt confines by the argv that it writes. The pipes of a command are those of
            // the child, so nothing between the session and the command reads the bytes.
            testCaseAsync "the byte spawn changes no byte" (async {
                let workspace = TestFiles.canonical (TestFiles.tempDir "yession-srt-")
                let! sandbox = startSandbox (policyIn workspace [])
                do! bytesGoThroughUnchanged sandbox
                do! sandbox.Dispose ()
            })
        ])

// --- [Srt, Ports]: two sandboxes, one session ----------------------------------------------

let siblings =
    testList "Srt sandboxes side by side" [

        // Each sandbox's network policy is its own. srt reads the allowlist from the config
        // its manager was initialized with, and one manager used to serve every sandbox of a
        // session — so a second sandbox widened the first's, and each could reach whatever
        // either was allowed. Asked of the NARROWER sandbox while the wider one is still up,
        // which is the shape the union leaked in; the wider one reaching the same server
        // first is what says the refusal is the policy's and not a route this box lacks.
        testCaseAsync "a sibling's allowlist is not this sandbox's" (async {
            let host =
                match Sandboxes.hostAddressHere (Interop.hostname ()) SrtBackend with
                | Some host -> host
                | None -> failwith "srt is a backend with a route to the host"
            let server =
                createServer (fun _ res ->
                    res.writeHead (200, [ ResponseHeader.ContentType "text/plain" ])
                    res.``end`` "reached")
            // Every interface: on Linux srt's route to the host is `127.0.0.2`, which a
            // listener on `127.0.0.1` alone does not answer (`hostAddressFrom`).
            do! Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "0.0.0.0", fun () -> cont ()) |> ignore)
            let url = sprintf "http://%s:%d/" host (serverPort server)
            let workspace = TestFiles.tempDir "yession-srt-"
            let! wider =
                startSandbox (withStandIns (policyIn workspace (Sandboxes.hostRouteHere (Interop.ownAddresses ()) SrtBackend { Host = host; Port = serverPort server })))
            let! narrower = startSandbox (withStandIns (policyIn workspace []))
            // Node's `fetch` takes the proxy srt names only when told to.
            let fetch (sandbox: Sandbox) =
                runInSandbox
                    sandbox
                    (nodePath ())
                    (StandIn.command (StandIn.Fetch url))
                    (Map.ofList [ "NODE_USE_ENV_PROXY", "1" ])
                    None
            let! reached, reachedOut, reachedErr = fetch wider
            let! _, refusedOut, _ = fetch narrower
            do! wider.Dispose ()
            do! narrower.Dispose ()
            do! Async.FromContinuations (fun (cont, _, _) -> server.close (fun _ -> cont ()))
            if exitCode reached <> 0 || not (reachedOut.Contains "reached") then
                failwithf "the sandbox that named the host could not reach it, so nothing below means anything: %s" reachedErr
            Expect.isFalse (refusedOut.Contains "reached") "the sibling that named no host did not reach it"
        })
    ]

// --- [Sandbox]: what the agent's strings are to the programs the file tools run -------------

/// A policy for `workspace` whose home and temporary directory are in it. The start-up
/// check refuses a home that the sandbox cannot write, and srt on a Mac does not let a
/// sandbox write the home of the account.
let private ownedPolicyIn (workspace: string) : SandboxPolicy =
    let policy = policyIn workspace []
    { policy with
        Env =
            policy.Env
            |> Map.add "HOME" (workspace + "/home")
            |> Map.add "TMPDIR" (workspace + "/tmp") }

/// A confined workspace that `arrange` filled, and the file verbs over it: the sandbox that
/// ships, because the question is what ITS `find`, `grep` and `cat` make of an argument.
let private withFiles (name: string) (arrange: string -> unit) (act: SessionFiles.SessionFiles -> string -> Async<unit>) : Async<unit> =
    async {
        let workspace = TestFiles.canonical (TestFiles.tempDir "yession-operands-")
        arrange workspace
        let! host = hostOver (Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none) (ownedPolicyIn workspace) name
        do! act host.Files workspace
        do! host.Stop ()
    }

let private holdingA (workspace: string) = TestFiles.write (workspace + "/a.txt") "a\n"

let fileOperands =
    testList "The file tools' operands" [

        // `find "-delete" …` is `find . -delete …`: every file under where terminals start.
        testCaseAsync "find_files under -delete answers that there is no such directory" (async {
            do!
                withFiles "operands-find-missing" holdingA (fun files _ ->
                    async {
                        match! files.Find SandboxRef.defaultRef "*.txt" (Some "-delete") with
                        | Ok listed -> failwithf "a directory that is not there listed %A" listed
                        | Error reason -> Expect.stringContains reason "No such file or directory" "find's own words for a missing start point"
                    })
        })

        testCaseAsync "find_files under -delete deletes nothing" (async {
            do!
                withFiles "operands-find-delete" holdingA (fun files workspace ->
                    async {
                        let! _ = files.Find SandboxRef.defaultRef "*.txt" (Some "-delete")
                        Expect.isTrue (TestFiles.exists (workspace + "/a.txt")) "a.txt is still there"
                    })
        })

        testCaseAsync "find_files under a directory named -delete lists what is in it" (async {
            let arrange workspace =
                TestFiles.ensureDir (workspace + "/-delete")
                TestFiles.write (workspace + "/-delete/b.txt") "b\n"
            do!
                withFiles "operands-find-dash-dir" arrange (fun files _ ->
                    async {
                        let! listed = files.Find SandboxRef.defaultRef "*.txt" (Some "-delete")
                        Expect.equal listed (Ok "-delete/b.txt") "the path as the agent wrote it, not ./-delete/b.txt"
                    })
        })

        testCaseAsync "find_files with no path answers paths under ./, sorted, one per line" (async {
            let arrange workspace =
                holdingA workspace
                TestFiles.ensureDir (workspace + "/src")
                TestFiles.write (workspace + "/src/c.txt") "c\n"
                TestFiles.write (workspace + "/src/d.fs") "d\n"
            do!
                withFiles "operands-find-default" arrange (fun files _ ->
                    async {
                        let! listed = files.Find SandboxRef.defaultRef "*.txt" None
                        Expect.equal listed (Ok "./a.txt\n./src/c.txt") "the shape it had before the start point was typed"
                    })
        })

        // `cat -- -` reads stdin, which a housekeeping spawn closes empty.
        testCaseAsync "read_file of a file named - answers the file" (async {
            do!
                withFiles "operands-read-dash" (fun workspace -> TestFiles.write (workspace + "/-") "dash\n") (fun files _ ->
                    async {
                        let! read = files.Read SandboxRef.defaultRef "-"
                        Expect.equal read (Ok (FileContent.Text "dash\n")) "the file's content, not stdin's"
                    })
        })

        testCaseAsync "search_files for -r matches a line that holds -r" (async {
            do!
                withFiles "operands-search-pattern" (fun workspace -> TestFiles.write (workspace + "/flags.txt") "rm -r x\n") (fun files _ ->
                    async {
                        let! hits = files.Search SandboxRef.defaultRef "-r" None None
                        Expect.equal hits (Ok "./flags.txt:1:rm -r x\n") "the pattern is a pattern, not grep's -r"
                    })
        })

        testCaseAsync "search_files under -delete answers an error" (async {
            do!
                withFiles "operands-search-missing" holdingA (fun files _ ->
                    async {
                        let! hits = files.Search SandboxRef.defaultRef "a" (Some "-delete") None
                        Expect.isError hits "there is no directory named -delete"
                    })
        })

        testCaseAsync "search_files under -delete deletes nothing" (async {
            do!
                withFiles "operands-search-delete" holdingA (fun files workspace ->
                    async {
                        let! _ = files.Search SandboxRef.defaultRef "a" (Some "-delete") None
                        Expect.isTrue (TestFiles.exists (workspace + "/a.txt")) "a.txt is still there"
                    })
        })

        // `cd -- -` is `cd "$OLDPWD"`. This sandbox has an `OLDPWD`, so a `-` read that way
        // would land there, and set a profile or fail on what `cd -` prints.
        testCaseAsync "set_shell_profile to - is refused as a missing directory" (async {
            let workspace = TestFiles.canonical (TestFiles.tempDir "yession-operands-")
            let policy = ownedPolicyIn workspace
            let policy = { policy with Env = policy.Env |> Map.add "OLDPWD" workspace }
            let! host = hostOver (Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none) policy "operands-cd-dash"
            let agent = Authority.agentFor (Principal.Peer (PeerId.create "ada" |> expect))
            let! set = host.Terminals.SetProfile agent SandboxRef.defaultRef (Some "-")
            do! host.Stop ()
            match set with
            | Ok directory -> failwithf "a directory that is not there was set as %s" directory
            | Error reason -> Expect.stringContains reason "there is no directory -" "refused as a directory that is not there"
        })

        // The copy is `cp -- "$1" "$2"` and the weighing `wc -c < "$1"`, both with the path
        // as a `PathOperand`: `./-` is the file, wherever a program reads `-` as stdin.
        testCaseAsync "share_artifact of a file named - shares the file" (async {
            let workspace = TestFiles.canonical (TestFiles.tempDir "yession-operands-")
            TestFiles.write (workspace + "/-") "dash\n"
            let artifactsDir = workspace + "/artifacts"
            TestFiles.ensureDir artifactsDir
            let! host = hostOver (Sandboxes.SrtSandbox.create (srtTools ()) HostSpec.none) (ownedPolicyIn workspace) "operands-share-dash"
            let artifacts =
                Artifacts.create
                    host.Log
                    artifactsDir
                    (workspace + "/staged")
                    ignore
                    (fun _ -> host.Environment)
                    (fun _ -> artifactsDir)
                    (fun _ -> Some workspace)
                    TerminalShell.posix
            let! shared = artifacts.Share ActorRef.Agent SandboxRef.defaultRef "-" (Some "dash.txt")
            do! host.Stop ()
            match shared with
            | Error reason -> failwithf "the share was refused: %s" reason
            | Ok fact -> Expect.equal fact.Bytes 5L "the five bytes of the file named -"
        })

        // On Linux srt mounts a tmpfs of the job's own over a directory the policy does not
        // grant, so `cat > "$1"` there exits 0 and the file is gone with the job.
        testCaseAsync "write_file outside the policy's paths answers an error" (async {
            let outside = TestFiles.canonical (TestFiles.tempDir "yession-operands-")
            do!
                withFiles "operands-write-outside" ignore (fun files _ ->
                    async {
                        let! written = files.Write ActorRef.Agent SandboxRef.defaultRef (outside + "/lost.txt") "lost\n"
                        Expect.isError written "a write the sandbox does not keep is not reported as written"
                    })
        })

        // Linux only: srt sets $TMPDIR to a directory under /tmp, and on macOS Seatbelt
        // refuses `mkdir -p` at /tmp itself.
        (if platform () = Node.Base.Platform.Darwin then
            ptestCase "write_file under $TMPDIR writes the file (Linux only)" (fun () -> ())
         else
         testCaseAsync "write_file under $TMPDIR writes the file" (async {
            do!
                withFiles "operands-write-tmpdir" ignore (fun files _ ->
                    async {
                        match! files.Write ActorRef.Agent SandboxRef.defaultRef "$TMPDIR/kept.txt" "kept\n" with
                        | Error reason -> failwithf "the write was refused: %s" reason
                        | Ok () ->
                            match! files.Read SandboxRef.defaultRef "$TMPDIR/kept.txt" with
                            | Error reason -> failwithf "a second job did not find the file: %s" reason
                            | Ok text -> Expect.equal text (FileContent.Text "kept\n") "a second job reads what the first wrote"
                    })
         }))
    ]

// --- [Srt, Pty]: a terminal under srt, as a person drives one -------------------------------

/// A shell on a pty in an srt sandbox — the shell production opens, an interactive POSIX
/// `sh`, typed at like a person: the handle, what it has printed, and how it ended if it has.
let private openShell (sandbox: Sandbox) : Async<PtyHandle * (unit -> string) * (unit -> SandboxRun option)> =
    async {
        match sandbox.SpawnPty with
        | None -> return failwith "srt reports no pty here, where the Pty capability said there was one"
        | Some spawnPty ->
            let output = System.Text.StringBuilder ()
            let shell = TerminalShell.posix
            let exec =
                { Executable = shell.Executable
                  Arguments = shell.InteractiveArguments
                  Env = Map.empty
                  WorkingDirectory = None
                  Via = Entrypoint }
            match! spawnPty exec 80 24 (fun data -> output.Append data |> ignore) with
            | Error reason -> return failwithf "no shell on a pty under srt: %s" reason
            | Ok pty ->
                let mutable ended = None
                Async.StartImmediate (
                    async {
                        let! ending = pty.Exited
                        ended <- Some ending
                    })
                return pty, (fun () -> output.ToString ()), (fun () -> ended)
    }

/// One such shell in a fresh sandbox, for `body`; the sandbox goes when it returns.
let private withTerminal
    (body: PtyHandle -> (unit -> string) -> (unit -> SandboxRun option) -> Async<unit>)
    : Async<unit> =
    async {
        let workspace = TestFiles.canonical (TestFiles.tempDir "yession-srt-")
        let! sandbox = startSandbox (policyIn workspace [])
        let! pty, said, ended = openShell sandbox
        try
            do! body pty said ended
        finally
            pty.Kill ()
        do! sandbox.Dispose ()
    }

/// Poll until `condition` holds or 20s pass — a confined shell on a loaded box starts when it
/// starts, and a fixed sleep long enough to be safe is slow on every run.
let private within (condition: unit -> bool) : Async<bool> = settledWithin 20000 condition

let terminals =
    testList "Srt terminals" [

        // bubblewrap starts the sandbox in a new session, and a terminal is the controlling
        // terminal of at most one: given the pty by node-pty's fork, the shell inside had
        // none, no job control, and a ^C reached the only process group the terminal had —
        // the wrapper's, which died of it and took the shell along. Every ^C closed the
        // terminal, mid-command or at an idle prompt. The ^C waits for the job to say it has
        // started (under `sh -c`, so whichever of it or its sleep holds the terminal is
        // ended by it), and the echo after it can only print once the 30s sleep has gone.
        // The quotes inside each word keep the shell's echo of the typed line from matching.
        testCaseAsync "^C in a terminal under srt ends the job in front of it, and the shell lives on" <|
            withTerminal (fun pty said ended ->
                async {
                    pty.Write "sh -c 'echo st''arted; sleep 30'\r"
                    let! started = within (fun () -> (said ()).Contains "started" || Option.isSome (ended ()))
                    if not started || Option.isSome (ended ()) then
                        failwithf "the job never started, so nothing below means anything: %s" (said ())
                    pty.Write "\u0003"
                    pty.Write "echo al''ive-$((6*7))\r"
                    let! alive = within (fun () -> (said ()).Contains "alive-42" || Option.isSome (ended ()))
                    Expect.isTrue
                        (alive && Option.isNone (ended ()))
                        (sprintf "the shell answered after the ^C (it ended: %A); it printed: %s" (ended ()) (said ()))
                })

        // The pty is opened for the shell to TAKE, and the far end is opened again by name for
        // it: the descriptor `openpty` hands back is non-blocking, and a program whose stdin
        // is non-blocking reads EAGAIN where it meant to wait for a person to type. The line
        // goes in only once `head` has been seen to start — a poll later, by which time it is
        // waiting — because a line already there when it reads would be read either way.
        testCaseAsync "a program in a terminal under srt waits for what is typed at it" <|
            withTerminal (fun pty said ended ->
                async {
                    pty.Write "echo wai''ting; echo got-$(head -n1)\r"
                    let! waiting = within (fun () -> (said ()).Contains "waiting" || Option.isSome (ended ()))
                    if not waiting || Option.isSome (ended ()) then
                        failwithf "the program never started, so nothing below means anything: %s" (said ())
                    pty.Write "typed42\r"
                    let! got = within (fun () -> (said ()).Contains "got-typed42")
                    Expect.isTrue got (sprintf "head read the line it waited for; the terminal printed: %s" (said ()))
                })

        // A pty's MASTER is the keyboard of the shell on its far end: whatever writes it is
        // typed there. node-pty left every master it opened inheritable, so every program the
        // session started afterwards held the master of every terminal open at the time — and
        // bubblewrap passes an inherited descriptor straight into the sandbox. A command in
        // one terminal wrote `echo INJECTED` into another terminal's master, and it ran: one
        // person's sandboxed command, or the agent's, typing into somebody else's shell.
        //
        // Two guards, at two points (CLAUDE.md, Fixing bugs): node-pty makes every master
        // close-on-exec (nix/node-pty-cloexec.patch; `PtyIntegration` asks that on its own),
        // and srt's `Wrap` closes whatever a confined line inherited past three streams (the
        // last case of `tests` asks that on its own). The three cases here ask at the far end,
        // one per way a session starts a confined program, so each is red only when BOTH have
        // gone. This one is the shell of the next terminal somebody opens, asked through `ls`,
        // which holds what the shell would hand any command it runs.
        testCaseAsync "a terminal's shell under srt holds no other terminal's keyboard" <|
            async {
                let workspace = TestFiles.canonical (TestFiles.tempDir "yession-srt-")
                let! sandbox = startSandbox (policyIn workspace [])
                let! first, _, _ = openShell sandbox
                let! second, said, ended = openShell sandbox
                try
                    second.Write "echo mas''ters-$(ls -l /proc/self/fd | grep -c ptmx)\r"
                    let! answered = within (fun () -> (said ()).Contains "masters-" || Option.isSome (ended ()))
                    if not answered || Option.isSome (ended ()) then
                        failwithf "the shell never answered, so nothing below means anything: %s" (said ())
                    Expect.isTrue
                        ((said ()).Contains "masters-0")
                        (sprintf "the second shell holds no pty master; it printed: %s" (said ()))
                finally
                    first.Kill ()
                    second.Kill ()
                do! sandbox.Dispose ()
            }

        // Linux only: the probe reads `/proc`.
        if platform () = Node.Base.Platform.Darwin then
            ptestCase "a confined command holds no terminal's keyboard (Linux only: the probe reads /proc)" (fun () -> ())
            ptestCase "the confined agent CLI holds no terminal's keyboard (Linux only: the probe reads /proc)" (fun () -> ())
        else
            // A `Spawn`: the agent's tools, the git and file verbs, a start-up check.
            testCaseAsync "a confined command holds no terminal's keyboard" <|
                async {
                    let workspace = TestFiles.tempDir "yession-srt-"
                    let! sandbox = startSandbox (policyIn workspace [])
                    let! first = holdTerminal sandbox
                    let! second = holdTerminal sandbox
                    try
                        let! run, out, err = runInSandbox sandbox "/bin/sh" descriptorListing Map.empty None
                        Expect.equal (exitCode run) 0 (sprintf "the listing ran: %s" err)
                        Expect.isEmpty (ptyMasters out) (sprintf "the command held a terminal's master; it held:\n%s" out)
                    finally
                        first.Kill ()
                        second.Kill ()
                    do! sandbox.Dispose ()
                }

            // The agent CLI, which `AgentSandbox` starts through srt with no `Sandbox` around it —
            // the terminals are another sandbox's, and their masters this process's.
            testCaseAsync "the confined agent CLI holds no terminal's keyboard" <|
                async {
                    let workspace = TestFiles.tempDir "yession-srt-"
                    let policy = policyIn workspace []
                    let! sandbox = startSandbox policy
                    let! first = holdTerminal sandbox
                    let! second = holdTerminal sandbox
                    try
                        let spawner =
                            Sandboxes.AgentSandbox.srtClaudeSpawner (Sandboxes.SrtSandbox.wrapperFor (srtTools ()) policy)
                        let! out, code = driveSpawner spawner "/bin/sh" (Array.ofList descriptorListing) workspace policy.Env ""
                        Expect.equal code 0 (sprintf "the listing ran: %s" out)
                        Expect.isEmpty (ptyMasters out) (sprintf "the agent CLI held a terminal's master; it held:\n%s" out)
                    finally
                        first.Kill ()
                        second.Kill ()
                    do! sandbox.Dispose ()
                }

        // node-pty's `resize` reached the process it forked; here the shell is further down,
        // and the size has to be the pty's own for every process on it to read.
        testCaseAsync "the size a terminal under srt is resized to is the size its program sees" <|
            withTerminal (fun pty said ended ->
                async {
                    pty.Write "echo rea''dy\r"
                    let! ready = within (fun () -> (said ()).Contains "ready" || Option.isSome (ended ()))
                    if not ready || Option.isSome (ended ()) then
                        failwithf "the shell never answered, so nothing below means anything: %s" (said ())
                    pty.Resize 117 33
                    pty.Write "stty size\r"
                    let! sized = within (fun () -> (said ()).Contains "33 117")
                    Expect.isTrue sized (sprintf "stty reported the new size; the terminal printed: %s" (said ()))
                })
    ]
