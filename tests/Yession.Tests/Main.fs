module Yession.Tests.Main

open Fable.Pyxpecto

#if FABLE_COMPILER_JAVASCRIPT || FABLE_COMPILER_TYPESCRIPT
open Fable.Core.JsInterop
#endif

/// The repo's one test suite, shared by both runtimes Pyxpecto runs on. Each suite declares
/// what it NEEDS (`Tag.needs`), and the harness runs it only where those needs are met — so
/// the SAME list serves both targets with no `#if` here:
///   * Fable → JS on Node (`check` / `verify`): the model/protocol/WebRTC suites — the
///     JavaScript the product actually runs.
///   * .NET CLR (`dotnet run --project tests/Yession.Tests`): the real-browser E2E, driven
///     through the Microsoft.Playwright driver.
/// A suite with no needs runs on Node (the product runtime). `[Browser]` pins the .NET CLR;
/// every other need is a capability the run declares via `YESSION_TEST_CAPS` (e.g.
/// `check Browser Native`). `Native` marks suites that spawn the real Session
/// (which loads the node-datachannel addon), so they skip — rather than error — where
/// that addon is absent. Whatever this run cannot host or satisfy shows as one visible skip.
let all =
    testList "Yession" [
        Tag.needs "Domain" [] (fun () -> Domain.tests)
        Tag.needs "A2ui" [] (fun () -> A2ui.tests)
        Tag.needs "A2ui core" [] (fun () -> A2uiCore.tests)
        Tag.needs "Entities" [] (fun () -> Entities.tests)
        Tag.needs "Routes" [] (fun () -> Routes.tests)
        Tag.needs "Static assets" [] (fun () -> Assets.tests)
        Tag.needs "Idle reaping" [] (fun () -> Reaper.tests)
        Tag.needs "Turn timings" [] (fun () -> TurnTimings.tests)
        Tag.needs "Conversation compaction" [] (fun () -> Compacting.tests)
        Tag.needs "Open timings" [] (fun () -> OpenTimings.tests)
        Tag.needs "Sandbox start timings" [] (fun () -> SandboxTimings.tests)
        Tag.needs "Cli" [] (fun () -> Cli.tests)
        Tag.needs "Secrets" [] (fun () -> Secrets.tests)
        Tag.needs "Repo trust" [] (fun () -> RepoTrust.tests)
        Tag.needs "Connections" [] (fun () -> Connections.tests)
        Tag.needs "Queries" [] (fun () -> Queries.tests)
        Tag.needs "yession.yaml on disk" [] (fun () -> RepoConfig.tests)
        Tag.needs "the yession.yaml fold" [] (fun () -> RepoConfig.foldTests)
        Tag.needs "the watch on the refs of each checkout" [] (fun () -> HeadWatch.tests)
        Tag.needs "WorkSandboxes" [] (fun () -> WorkSandboxes.tests)
        Tag.needs "CommandGates" [] (fun () -> CommandGates.tests)
        // The route is the same registry over real HTTP — SSE has no meaningful in-memory
        // stand-in, and what it must prove (the door, and one connection carrying the
        // burst and every later change) is exactly what crosses the wire.
        Tag.needs "Query stream routes" [ Tag.Ports ] (fun () -> Queries.portsTests)
        // The model catalogue is an HTTP conversation on both sides — a provider's paged
        // reply, and the session's own gated route — and neither has an in-memory
        // stand-in that would exercise what the cases turn on.
        Tag.needs "Model catalogue" [] (fun () -> Models.tests)
        // Writing a few words is an HTTP conversation and nothing else: what is sent, how the
        // credential presents itself, and which useless answers are told apart.
        Tag.needs "Writing a few words" [ Tag.Ports ] (fun () -> Summaries.portsTests)
        // And one real request, because only the provider can say that it accepts the ask for
        // an account as this build sends it.
        Tag.needs "Writing an account, live" [ Tag.LiveAgent; Tag.Ports ] (fun () -> Summaries.liveTests)
        Tag.needs "GitHubRepos" [] (fun () -> GitHubRepos.tests)
        Tag.needs "Launch surface" [] (fun () -> LaunchSurface.tests)
        // Finding a repo is an HTTP conversation on both sides — the provider's listing and
        // the session's own gated route — with no in-memory stand-in for what the cases turn on.
        Tag.needs "GitHubRepos over HTTP" [ Tag.Ports ] (fun () -> GitHubRepos.portsTests)
        // The same conversations against GitHub itself: what no stub can say is that the
        // provider still answers the way the stubs were written to.
        Tag.needs "GitHub, for real" [ Tag.LiveGitHub ] (fun () -> LiveGitHub.tests)
        // What each provider request says on the wire, and what this host makes of the
        // answer. Cheap because none of it needs a provider: these are the decisions taken
        // BEFORE a conversation, and they used to be unreachable inside `[<Emit>]` strings.
        Tag.needs "Requests" [] (fun () -> Requests.tests)
        // The one decision above that only a socket can settle: that a request follows the
        // proxy the environment names.
        Tag.needs "Requests over a socket" [ Tag.Ports ] (fun () -> Requests.portsTests)
        Tag.needs "Tools" [] (fun () -> Tools.tests)
        // The layers above join here: what a model calls, and what it is told back.
        Tag.needs "Tool calls" [] (fun () -> ToolCalls.tests)
        Tag.needs "Mcp" [] (fun () -> Mcp.tests)
        // The contract a provider implements to get a terminal (Plan 19). Pure: what an
        // offer means, what this session will dial, and what a turn may be given.
        Tag.needs "ToolStreams" [] (fun () -> ToolStreams.tests)
        Tag.needs "MCP replies" [] (fun () -> McpReplies.tests)
        // The lifecycle IS the thing being tested, against a provider written by hand —
        // there is no in-memory stand-in for headers the protocol turns on.
        Tag.needs "Declared MCP servers" [ Tag.Ports ] (fun () -> Mcp.portsTests)
        Tag.needs "A person adding their own MCP server" [ Tag.Ports ] (fun () -> Mcp.addTests)
        // The loop both plans were built to close: the session's own client and its own
        // WebSocket attach, against the provider we ship. Real HTTP, real upgrade; only the
        // serial ENGINE is substituted, so it runs on a box with no hardware.
        Tag.needs "The serial provider" [ Tag.Ports ] (fun () -> Mcp.serialTests)
        // The half the provider's E2E substitutes away: the engine itself, against a socat
        // PTY pair. Needs the `serialport` addon, udevadm and socat — see `Serial`.
        Tag.needs "The serial engine" [ Tag.Serial ] (fun () -> SerialEngine.tests)
        // The same loop, closed around a provider written in another language on somebody
        // else's SDK: our client, their server, two real processes — see `Jumpstarter`.
        Tag.needs "The jumpstarter provider" [ Tag.Jumpstarter ] (fun () -> Jumpstarter.tests)
        // The other kind of integration: not a server the session talks to, but the process a
        // deployment's reverse proxy is fed by. A real Manager, a real session (so there is a
        // port to render), and the example following the one between them.
        Tag.needs "The proxy example" [ Tag.Ports; Tag.Native ] (fun () -> ProxyMap.tests)
        Tag.needs "Session" [] (fun () -> Session.tests)
        Tag.needs "Sync" [] (fun () -> Sync.tests)
        Tag.needs "Agent surfaces" [] (fun () -> AgentSurfaces.tests)
        Tag.needs "Offline asks" [] (fun () -> OfflineAsks.tests)
        Tag.needs "TerminalPattern" [] (fun () -> TerminalPattern.tests)
        Tag.needs "Terminals" [] (fun () -> Terminals.tests)
        Tag.needs "Keystrokes" [] (fun () -> Keystrokes.tests)
        Tag.needs "TabStrips" [] (fun () -> TabStrips.tests)
        Tag.needs "Timeline" [] (fun () -> Timeline.tests)
        Tag.needs "Timers" [] (fun () -> Timers.tests)
        // What the client makes of a frame needs no socket; carrying one does.
        Tag.needs "Foreign terminal attach, reading the wire" [] (fun () -> Attach.tests)
        // The upgrade IS the thing being tested, and there is no in-memory stand-in for it.
        Tag.needs "Foreign terminal attach" [ Tag.Ports ] (fun () -> Attach.portsTests)
        Tag.needs "Node platform bindings" [] (fun () -> NodeExtras.tests)
        Tag.needs "Node platform bindings, spawning" [ Tag.Ports ] (fun () -> NodeExtras.portsTests)
        Tag.needs "Node platform bindings, WebSocket" [ Tag.Ports ] (fun () -> NodeExtras.socketTests)
        // A session's protocol needs no browser: the frames a browser would send are fed to it.
        Tag.needs "Node platform bindings, the Chrome DevTools Protocol" [] (fun () -> NodeExtras.cdpTests)
        // Whether the browser agrees takes the browser, on Node: the launcher the camera uses.
        Tag.needs "Finding Chromium" [] (fun () -> CdpChromium.findingTests)
        Tag.needs "The CDP client against a real Chromium" [ Tag.Chromium ] (fun () -> CdpChromium.tests)
        Tag.needs "Closing Chromium" [ Tag.Chromium ] (fun () -> CdpChromium.closingTests)
        Tag.needs "Node platform bindings, aborting and relaying" [] (fun () -> NodeExtras.eventTests)
        Tag.needs "Node platform bindings, a given environment" [ Tag.Ports ] (fun () -> NodeExtras.seamTests)
        Tag.needs "Editor" [] (fun () -> Editor.tests)
        // The SDK binding, beside the adapter written over it. The live case spawns the
        // real CLI, so it needs `Ports` beside the credential.
        Tag.needs "Claude Agent SDK binding" [] (fun () -> ClaudeSdk.tests)
        Tag.needs "Claude Agent SDK live" [ Tag.LiveAgent; Tag.Ports ] (fun () -> ClaudeSdk.liveTests)
        Tag.needs "Agent" [] (fun () -> Agent.tests)
        // The zod bindings, built and asked to accept and refuse. Beside Agent because the
        // agent adapter is their one caller — a tool descriptor's JSON Schema becomes a zod
        // shape there — and zod is pure JavaScript, so this costs no capability.
        Tag.needs "Zod bindings" [] (fun () -> ZodBindings.tests)
        Tag.needs "Version" [] (fun () -> Version.tests)
        Tag.needs "Telemetry" [] (fun () -> Telemetry.tests)
        Tag.needs "Telemetry E2E" [] (fun () -> TelemetryE2E.tests)
        Tag.needs "WebRTC E2E" [ Tag.Ports; Tag.Native ] (fun () -> E2E.tests)
        Tag.needs "Client shell E2E" [ Tag.Ports; Tag.Native ] (fun () -> Client.tests)
        Tag.needs "Phase2" [] (fun () -> Phase2.tests)
        Tag.needs "Docker integration" [ Tag.Docker ] (fun () -> DockerIntegration.tests)
        Tag.needs "The declared dev container" [ Tag.Docker ] (fun () -> DevContainer.tests)
        Tag.needs "The dev container, self-hosting" [ Tag.Docker; Tag.Dogfood ] (fun () -> DevContainer.dogfood)
        Tag.needs "Srt integration" [ Tag.Srt ] (fun () -> SrtIntegration.tests)
        Tag.needs "Srt sandboxes side by side" [ Tag.Srt; Tag.Ports ] (fun () -> SrtIntegration.siblings)
        Tag.needs "Srt terminals" [ Tag.Srt; Tag.Pty ] (fun () -> SrtIntegration.terminals)
        Tag.needs "The file tools' operands" [ Tag.Sandbox ] (fun () -> SrtIntegration.fileOperands)
        // The backend whose profile is written here, where there is a Seatbelt to ask: the same
        // capability as srt's probes, because confinement is what is under test.
        Tag.needs "Seatbelt integration" [ Tag.Srt ] (fun () -> SeatbeltIntegration.tests)
        Tag.needs "Git integration" [] (fun () -> GitIntegration.tests)
        // The route a sandbox's git takes to github.com without holding a credential. Its
        // git-driven half asks for `Ports` inside.
        Tag.needs "The git gateway" [] (fun () -> GitGateway.tests)
        // The same idea for any HTTPS client: a stand-in in the sandbox, the credential swapped
        // in on the way to the provider. Its client-driven half asks for `Ports` inside.
        Tag.needs "The credential proxy" [] (fun () -> CredentialProxy.tests)
        Tag.needs "Pty integration" [ Tag.Pty ] (fun () -> PtyIntegration.tests)
        Tag.needs "Phase3" [] (fun () -> Phase3.tests)
        Tag.needs "EventsHttp" [] (fun () -> EventsHttp.tests)
        Tag.needs "TranscriptHttp" [] (fun () -> TranscriptHttp.tests)
        Tag.needs "ArtifactHttp" [] (fun () -> ArtifactHttp.tests)
        Tag.needs "Transport resilience" [] (fun () -> Resilience.tests)
        Tag.needs "Oidc" [] (fun () -> Oidc.tests)
        Tag.needs "Phase4" [] (fun () -> Phase4.tests)
        Tag.needs "the resources algebra" [] (fun () -> Resources.tests)
        Tag.needs "the Seatbelt profile" [] (fun () -> Seatbelt.tests)
        Tag.needs "the Seatbelt backend" [] (fun () -> Seatbelt.backendTests)
        // The process inside a seatbelt sandbox that ends its processes. The first list sends
        // no signal. The second starts real processes, and its entry runs with no profile.
        Tag.needs "the Seatbelt supervisor" [] (fun () -> Supervisor.tests)
        Tag.needs "the Seatbelt supervisor, with real processes" [ Tag.Ports ] (fun () -> Supervisor.processTests)
        // The spawn that carries bytes, on the host backend. It starts real processes.
        Tag.needs "The byte spawn on the host" [ Tag.Ports ] (fun () -> ByteSpawn.tests)
        // The door of a session. The first list starts nothing. The second listens on a real
        // socket and runs the `yession-enter` bin and real commands.
        Tag.needs "The entry wire" [] (fun () -> EntryDoors.wireTests)
        Tag.needs "The grants that admit an entry" [] (fun () -> EntryDoors.grantTests)
        Tag.needs "The door of a session" [ Tag.Ports ] (fun () -> EntryDoors.doorTests)
        Tag.needs "The door of a session process" [ Tag.Ports; Tag.Native ] (fun () -> EntryDoors.sessionTests)
        // The entries of one person that are open at the same time, as one visit.
        Tag.needs "The visits to a sandbox" [] (fun () -> Visits.tests)
        Tag.needs "Volume leases" [] (fun () -> VolumeLeases.tests)
        Tag.needs "seeded files" [] (fun () -> SeededFiles.tests)
        Tag.needs "Properties" [] (fun () -> Properties.tests)
        Tag.needs "Acceptance" [] (fun () -> Acceptance.tests)
        Tag.needs "InMemory" [] (fun () -> InMemory.tests)
        // What the Nix derivations may see of this repo. `Nix` because it evaluates the
        // derivation for real; it is the only check of a contract every CI route is blind to
        // (they build flake source copies, which git already filtered).
        Tag.needs "Nix build source" [ Tag.Nix ] (fun () -> NixSource.tests)
        // The source contract that guards a file no F# reads: what a checkout of devenv.lock
        // gives a machine that is not this one. The two source contracts that used to sit
        // beside it — who may write the process env, and who may read a confinement switch —
        // are now `YES007` and `YES008`, read off the typed tree by `lint`.
        Tag.needs "Committed lock" [] (fun () -> LockSource.tests)
        Tag.needs "Lock parity" [] (fun () -> LockSource.parity)
        // That the domain depends on nothing, read from the lockfile locked mode holds it to.
        Tag.needs "Domain references" [] (fun () -> DomainReferences.tests)
        // Where things live, read from the files git would commit: the root AGENTS.md within
        // what a session reads, the allowed helper scripts, no docs/plans, examples standalone.
        Tag.needs "Repo layout" [] (fun () -> RepoLayout.tests)
        // That the landing page names only files the site holds, and carries every hook its
        // program reads. Read from the rendered pages, so it needs no browser.
        Tag.needs "The landing page" [] (fun () -> Site.tests)
        // That every browser case waits through `Wait`, which asks the case's refusal and keeps
        // its own deadline, and none through Playwright's own waits. Read from the source, so
        // it needs no browser.
        Tag.needs "Playwright's own waits" [] (fun () -> PlaywrightWaits.tests)
        // That a test asserts through hooks and never through a Tailwind string: every literal in
        // the suite, read against the classes Style.fs composes.
        Tag.needs "Tailwind in tests" [] (fun () -> TailwindInTests.tests)
        // The PreToolUse hook that keeps agents on the task verbs, spawned with payloads on stdin
        // the way the harness runs it. Cheap: a shell and the devshell's `jq`, which `check` runs inside.
        Tag.needs "Direct tool hook" [] (fun () -> DirectToolHook.tests)
        Tag.needs "Control routes" [] (fun () -> ControlRoutes.tests)
        Tag.needs "Declared setup" [] (fun () -> DeclaredSetup.tests)
        // What may publish a release. `release.yml` runs on master alone, so this is the only
        // reader of its gate that runs before a release has already gone out through a hole.
        Tag.needs "Release gate" [] (fun () -> ReleaseGate.tests)
        // The gate in front of master: whether its merge queue waits longer than the jobs it
        // requires can run. Its settings live on GitHub, so reading them takes a token.
        Tag.needs "The merge queue, for real" [ Tag.LiveGitHub ] (fun () -> ReleaseGate.queueTests)
        // That the capabilities `check` probes, `verify` asks for and `help` prints (tasks.fsx)
        // are the cases of `Need` this very list is written in.
        Tag.needs "Tasks capabilities" [] (fun () -> TasksCapabilities.tests)
        // That the gate, spread over one runner per capability tier, still runs everything
        // declared in this very list. A suite whose needs no tier satisfies runs nowhere and
        // says nothing about it, which is the one failure a green gate cannot distinguish
        // itself from — so it is refused here, on a pull request.
        Tag.needs "Verify tiers" [] (fun () -> VerifyTiers.tests)
        // The rich editor rendering E2E stands alone: it needs a browser but NOT the native
        // WebRTC host, so it runs wherever Chromium exists ([Browser]). The full two-peer
        // convergence/persistence E2E spawns the real Session, so it also needs Native.
        Tag.needs "Editor rendering (browser)" [ Tag.Browser ] (fun () -> Browser.editorTests)
        // The waits every browser case makes, and what ends them early: a page that SAYS its
        // session's work sandbox did not start. Served from a page set in place, so it needs
        // a browser and no host.
        Tag.needs "Browser waits" [ Tag.Browser ] (fun () -> Browser.waitTests)
        // The servers the browser cases stand beside the product, and what they do with a
        // reply they cannot write. They live on the .NET CLR with the browser tier, which is
        // what `Browser` pins; the case itself drives no page.
        Tag.needs "Fixture servers (browser)" [ Tag.Browser ] (fun () -> Browser.fixtureServerTests)
        // Measuring, not asserting — and never part of `check` or `verify`, which is why it
        // needs a capability nothing else asks for. `tasks.fsx bench` is the only caller.
        Tag.needs "Client performance" [ Tag.Browser; Tag.Bench ] (fun () -> Bench.tests)
        Tag.needs "Browser E2E" [ Tag.Browser; Tag.Native ] (fun () -> Browser.tests)
        // A session served under a path, driven at its PUBLIC address through a
        // path-preserving proxy: the only check that `<base href>` resolution works in a
        // real browser rather than in reasoning about one (Plan 10).
        Tag.needs "Path-mounted session (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.mountedTests)
        // Creating a session behind a deployment's front door, pressed in a real browser: the
        // only place the difference between "the address answered" and "the session answered"
        // is observable, because it is the browser that acts on the answer.
        Tag.needs "Creating a session behind a front door (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.frontDoorTests)
        // Opening a stopped session from the Manager, in a browser that kept its shell and
        // history: only a browser with a service worker and a profile can keep either.
        Tag.needs "Opening a session this browser keeps (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.keptOpenTests)
        Tag.needs "A fronted deployment, for real (browser)" [ Tag.Browser; Tag.Native; Tag.Caddy ] (fun () -> Browser.frontedTests)
        // The one promise a filter chip makes that only a browser with a history can check:
        // Back undoes it. Needs a Manager, which spawns its default session (Native).
        Tag.needs "The management page's filters (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.filterTests)
        Tag.needs "Opening a session from an installed Manager (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.installedAppTests)
        Tag.needs "Pressing Create (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.pressTests)
        Tag.needs "A display name on the management page (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.hostileNameTests)
        Tag.needs "The opening page (browser)" [ Tag.Browser; Tag.Native ] (fun () -> Browser.openingTests)
        // LAST, and it has to be: it asks what is still open, which is only a question worth
        // asking once nothing else will open anything.
        Tag.needs "Live connections" [ Tag.Native ] (fun () -> LiveConnections.tests)
    ]

/// Node runs the suite through Pyxpecto, one case at a time. The .NET CLR runs only the browser
/// suites, and runs them several at once (`BrowserRunner`): one at a time, they spend much of
/// their time waiting on processes and pages, with the box less than half busy.
[<EntryPoint>]
let main argv =
    let suite = Tag.narrowed all |> RunEnd.guarded
#if FABLE_COMPILER
    !! Pyxpecto.runTests [||] suite
#else
    BrowserRunner.run suite
#endif
