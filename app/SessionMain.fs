module Yession.Host.SessionMain

// The Session entry (Phase 4, Steps 23–24): runs exactly ONE session,
// configured from the environment — the Manager's spawn contract — over the session's
// own data directory. Once listening it prints exactly one JSON readiness line to
// stdout; everything else it writes is logging. Environment authority arrives as a
// control endpoint + per-launch secret: the capability calls cross back to the
// Manager, which owns the registry and the engines.

open Fable.Core
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Link
open Yession.Domain.Tools
open Yession.Domain.Access
open Yession.Domain.Prs
open Yession.Domain.Terminals
open Yession.Session
open Yession.Host
open Yession.Manager

// This bin takes no options of its own — everything it needs arrives in the environment the
// Manager spawns it with. `--version` and `--help` still answer, before any configuration is
// read: no data directory, no ports, no Manager. They are the only things a Session
// will do without a session.
Interop.parseOrExit (Cli.spec "yession-session") Version.current |> ignore

// Before anything is read: does the environment still set something that moved into the
// operator's profile? Refused, every one named at once — see Retirements for why a moved
// setting must never be merely ignored.
match Retirements.found Retirements.session (fun name -> Interop.envOr name "") with
| [] -> ()
| stale -> failwith (Retirements.complaint stale)

/// How long the process had been running when this module's own code began: the first
/// statement here that is not an import, so every module this session is made of has been
/// read and evaluated by now. The first part of a boot (`BootPhase.Load`).
let private loadedAfter = Fable.NodeExtras.Processes.uptime ()

/// The process's one clock. Everything here that asks the time or waits some of it out —
/// the Host and all it composes, the provider polls below, the caches' freshness — is
/// handed this and nothing reaches for the system's own.
let private clock = Clock.system

let private expect =
    function
    | Ok v -> v
    | Error e -> failwith e

/// What the Manager minted for this launch, decoded ONCE. Blank means nobody launched us —
/// `Launch.unlaunched`, a bare `yession-session` — and a malformed envelope fails the boot
/// rather than booting under a fabricated identity.
///
/// TAKEN, not read: the envelope carries the launch's control secret, and every child this
/// process spawns with its own environment (the srt host helper among them) would inherit it.
let private launch = Launch.parse (Interop.takeEnv Launch.Variable "") |> expect

let private sessionId = launch.Session
let private port = launch.Port
// ABSOLUTE, whatever it was given. `Launch.unlaunched`'s is relative, and so is what the
// test harness passes; every path this session stores, binds into a sandbox, or reports to a
// person is derived from it. A relative one still WORKS for anything resolved once — which
// is why it survived this long — and silently breaks whatever resolves it twice. `Repos`
// guards its own boundary too (see `Repos.create`): that is the same rule at the place a
// relative path becomes a wrong answer rather than the place it is born.
let private dataDir = Fs.absolute launch.DataDir

/// The directory from which down each directory is Yession's own: the Manager's data
/// directory, which holds this session's. A sandbox on the host's userland lists the
/// directories above its tree, and this is where the host's directories start
/// (`SeatbeltAbove`). A session that no Manager told uses its own data directory.
let private ownRoot = launch.ManagerDataDir |> Option.map Fs.absolute |> Option.defaultValue dataDir

// The control channel to the Manager (Step 24): supervision reports, secrets custody,
// AND this launch's OAuth client registration all authenticate with the same
// per-launch secret. Absent (a bare `yession-session` run), the session runs
// unsupervised and its HTTP surface is ungated.
let private controlChannel = launch.Control |> Option.map (fun c -> c.Endpoint, c.Secret)

// The session-owned WorkSandbox (the sandbox seam): the backend comes from
// `YESSION_SESSION_WORK_BACKEND`, parsed fail-closed at boot — a typo refuses the start rather
// than silently dropping isolation.
//
// The default is `srt`: agent-issued commands are confined unless an operator says
// otherwise. That is the point of the seam, and a default of `host` meant every
// deployment that never read the documentation ran them unconfined. `host` is still
// there, and still honest about what it is — it just has to be asked for now.
// The fold over every checkout's `yession.yaml` (Plan 27). Filled once the Host exists,
// because it puts each declaration through the Host's own command gate — the same door the
// agent's `start_work_sandbox` goes through, which is the whole point.
let mutable private repoSandboxes : RepoSandboxes.RepoSandboxes = RepoSandboxes.none
//
// Declared HERE rather than beside the other cells below, because the sandbox manager built
// under it asks this for a sandbox's description, and F# scoping is top-down: a cell read at
// composition has to exist before the composition that reads it.

let private workBackend =
    match SandboxBackend.parse (Interop.envOr "YESSION_SESSION_WORK_BACKEND" "srt") with
    | Ok backend -> backend
    | Error e -> failwith e

// Which proxy holds the allowlist of a seatbelt sandbox (`YESSION_SESSION_SEATBELT_EGRESS`).
// `srt`, the default, is srt's filtering proxy, one for each sandbox. `yession` is this
// session's credential proxy (`CredentialProxy.Carriage.Confined`), which needs no srt. The
// session reads the value at boot, and a typo refuses the start.
let private seatbeltEgressByYession =
    match Interop.envOr "YESSION_SESSION_SEATBELT_EGRESS" "srt" with
    | "srt" -> false
    | "yession" -> true
    | other -> failwithf "YESSION_SESSION_SEATBELT_EGRESS is '%s'. Write 'srt' or 'yession'." other

// The backend a REPO's sandbox runs under when it declares the host's own userland
// (`YESSION_SESSION_REPO_BACKEND`). Unset is none, and none refuses such a sandbox: a
// repository's commands run on this host, and not in a container, only where its operator
// named what confines them. Parsed at boot and fail-closed, like the three above.
let private repoHostBackend : SandboxBackend option =
    match SandboxBackend.parseRepo (match Interop.envOr "YESSION_SESSION_REPO_BACKEND" "" with "" -> None | raw -> Some raw) with
    | Ok backend -> backend
    | Error e -> failwithf "repo sandbox: %s" e

/// The backend each repo's sandbox runs under, while it runs: set when its sandbox is
/// created, and removed when that sandbox is disposed (`SandboxRuntime.namedBackend`).
let private runningUnder = System.Collections.Generic.Dictionary<SandboxRef, SandboxBackend> ()

/// The backend a sandbox runs under, for whoever holds its NAME and no request: the one it
/// runs under, or by the body the last fold read for it. `SandboxRuntime.namedBackend` holds
/// the rule. This only fetches what the rule asks about.
let private backendOf (sandbox: SandboxRef) : SandboxBackend =
    SandboxRuntime.namedBackend
        workBackend
        repoHostBackend
        (SandboxRef.scope sandbox)
        (repoSandboxes.Declared ()
         |> Declarations.known
         |> Map.tryFind sandbox
         |> Option.map (fun declared -> SandboxBody.runtime declared.Body))
        (match runningUnder.TryGetValue sandbox with
         | true, backend -> Some backend
         | _ -> None)

// The operator's vocabulary (`YESSION_SESSION_RESOURCES`), read once at boot.
//
// Fail-closed like the backend above, and for a stronger reason: a profile is a statement
// about what this host will let a sandbox touch, and a deployment that started with a
// half-read one would be offering something nobody wrote. No profile at all is ordinary and
// declares nothing; a profile that cannot be read stops the session.
let private resourceProfile =
    match Interop.envOr "YESSION_SESSION_RESOURCES" "" with
    | "" -> None
    | path ->
        match OperatorResources.read path with
        | Ok read ->
            // What the analyzers found in the operator's own declarations, said where the
            // operator reads a boot: the file is honoured as written, as a repo's is.
            for located in read |> Option.map (fun r -> r.Findings) |> Option.defaultValue [] do
                eprintfn "%s: %s: %s" path (LocatedFinding.where located) located.Finding.Message
            // And the strategy the agent's prompt is planned with, which nothing else a session
            // reports says: the operator reads here which one their file chose.
            for r in Option.toList read do
                eprintfn "%s: agent prompt: %s" path (PromptStrategy.name r.Profile.Agent.Prompt)
                eprintfn "%s: agent web search: %s" path (if r.Profile.Agent.WebSearch then "on" else "off")
                eprintfn "%s: agent web fetch: %s" path (if r.Profile.Agent.WebFetch then "on" else "off")
                eprintfn "%s: agent network: %s" path (r.Profile.Agent.Network |> List.map AgentHost.value |> String.concat ", ")
                for server in r.Profile.Mcp do
                    eprintfn "%s: mcp: %s %s" path (McpServerName.value server.Name) (McpTransport.describe server.Transport)
            read |> Option.map (fun r -> r.Profile)
        | Error e -> failwith e

// The door of this session (`YESSION_SESSION_DOORS`): a socket in the operator's directory
// through which a program on the host runs a command in a sandbox (`EntryDoor`). No variable
// is ordinary, and the session then has no door. A directory that cannot hold the door
// stops the session, as a profile that cannot be read does: the operator asked for a door,
// and a session that started without one would look the same as one that has it.
let private doorSocket : string option =
    match Interop.envOr "YESSION_SESSION_DOORS" "" with
    | "" -> None
    | directory ->
        let longest = DoorPlace.longestPath (Node.Api.``process``.platform = Node.Base.Platform.Darwin)
        match DoorPlace.socket longest ownRoot directory sessionId with
        | Ok path -> Some path
        | Error reason -> failwith reason

// Who may enter through the door (`YESSION_SESSION_GRANT_CLAIM`): the key of an entry's
// claims that holds its grants. No variable is no policy. A value that names no key that a
// person could write stops the session, as a door that cannot listen does.
let private entryPolicy : EntryPolicy =
    match EntryPolicy.ofSetting (Interop.envOr "YESSION_SESSION_GRANT_CLAIM" "") with
    | Ok policy -> policy
    | Error reason -> failwith reason

/// The socket of the door, from the moment the door listens. The `sandbox` announcements
/// carry it.
let mutable private doorListensAt : string option = None

/// Close the door and remove its socket. Nothing, while this session has no door.
let mutable private closeDoor : unit -> unit = ignore

/// What the operator grants every work sandbox without it asking: the profile's `always`,
/// flattened once at boot.
///
/// Resolved here rather than per sandbox because it cannot differ between them — it is the
/// host's statement, not this sandbox's — and because a failure to resolve it is a failure of
/// the profile, which the decoder already refused. `[]` is a deployment that always grants
/// nothing, which is ordinary: the vocabulary exists and nothing is handed out unasked.
let private grantedLeaves : ResourceLeaf list =
    match resourceProfile with
    | None -> []
    | Some file ->
        match ResourceProfile.resolve file.Resources file.Always with
        | Ok closure -> ResourceClosure.leaves closure |> Set.toList
        | Error e -> failwith e

/// What one sandbox holds: what the host always grants, plus whatever the sandbox selected.
///
/// A selection naming something this host does not declare is refused HERE, with the profile
/// in hand, and the sentence lists what there is instead. That refusal is the whole of the
/// old ceiling check — a repo cannot exceed what the operator offered because it can only
/// name what the operator offered, which is a stronger arrangement than comparing two lists
/// and hoping the comparison is right.
let private grantsFor (uses: ResourceName list) (wants: ResourceName list) : Result<ResourceLeaf list * Set<ResourceLeaf>, string> =
    // The selection, the want filter, and the wants-only set all live in the domain
    // (`ResourceProfile.grants`) — the root only answers the one question the domain
    // cannot: whether this deployment has a profile at all. Wants stay silent either
    // way; a USE with no profile behind it is the refusal.
    match resourceProfile with
    | Some file -> ResourceProfile.grants file.Resources grantedLeaves uses wants
    | None when List.isEmpty uses -> Ok (grantedLeaves, Set.empty)
    | None ->
        Error (
            sprintf
                "this sandbox selects %s, but this host declares no resources at all. An operator sets YESSION_SESSION_RESOURCES to a profile that names them."
                (uses |> List.map ResourceName.value |> String.concat ", "))

// The AgentSandbox backend (`YESSION_SESSION_AGENT_BACKEND`): where the agent CLI process
// runs — host or srt, never docker (a work-sandbox-only backend). Both tiers go through
// the SDK's `spawnClaudeCodeProcess` seam with an allowlisted env and a scratch HOME
// (Agent.fs); srt adds the OS-level confinement around it. Parsed HERE, at boot, so a bad
// value fails the session at start rather than mid-turn. Fail closed, never a silent
// fallback, and read in exactly one place — `YES008` keeps it there, because this variable
// had two readers with two defaults and the weaker one was winning.
//
// The default is `host`, which is NOT the WorkSandbox's answer and is not what this ought
// to be. It is what the srt agent path has actually been proven to do: #364 made this
// `srt`, and the release gate's live turn then stalled its full 90s having streamed
// nothing. The live tier has since passed under `=srt` (docs/GAPS.md, the agent CLI entry,
// has the measurements; the Bun CLI does honour the proxy). The default stays `host` until a
// macOS run under `=srt` is measured, because the deployment it serves is macOS.
let private agentBackend =
    match SandboxBackend.parseAgent (Interop.envOr "YESSION_SESSION_AGENT_BACKEND" "host") with
    | Ok backend -> backend
    | Error e -> failwithf "agent sandbox: %s" e

// What the operator's profile asks of the agent, judged against the backend the CLI runs
// under, at boot: a network srt cannot hold the CLI to stops a session here, and not at
// the first turn (`AgentProfile.admits`).
do
    let agent = resourceProfile |> Option.map (fun profile -> profile.Agent) |> Option.defaultValue AgentProfile.defaults
    match AgentProfile.admits agentBackend agent with
    | Ok () -> ()
    | Error e -> failwith e
    // Said, because nothing else would: outside srt the list is the operator's words and
    // the CLI's reach is the host's.
    if agentBackend <> SrtBackend then
        eprintfn "agent network: the agent CLI runs unconfined under %A, so it reaches every host this machine reaches, whatever agent.network.allow lists" agentBackend

// The programs that yession's own jobs run (`FileJobs.programs`, and those of the start-up
// check), in each sandbox that the operator's profile declares. A sandbox on srt or seatbelt
// has on PATH only the directories of its exec grants, the directory of the session's git,
// and the PATH that its declaration sets (`Sandboxes.policyFor`). A sandbox without one of
// these programs fails its start-up check, and every file tool in it fails. So a session
// asks here, at boot, and does not start: the operator reads one list of what to grant, and
// not a refusal for each sandbox when something first opens it. A container has the programs
// of its image, which nothing here can read.
do
    match workBackend with
    | SrtBackend
    | SeatbeltBackend ->
        let required = SandboxVerification.required FileJobs.programs
        let gitDirectory =
            match (Interop.envOr "YESSION_BIN_GIT" "").Trim () with
            | path when path.LastIndexOf '/' > 0 -> [ path.Substring (0, path.LastIndexOf '/') ]
            | _ -> []
        // Each sandbox of the profile, applicatively: one refusal lists every sandbox that
        // lacks a program, and every program that it lacks.
        let held =
            resourceProfile
            |> Option.map (fun profile -> Map.toList profile.Sandboxes)
            |> Option.defaultValue []
            |> Validation.traverse (fun (name, decl) ->
                // A selection that the profile cannot give is refused where the sandbox
                // starts, in its own words. This asks only what a sandbox that starts holds.
                match grantsFor decl.Uses decl.Wants with
                | Error _ -> Validation.ok ()
                | Ok (leaves, _) ->
                    let declared =
                        match decl.EnvironmentVariables |> Map.tryFind "PATH" with
                        | Some (PlainValue path) -> path.Split ':' |> List.ofArray |> List.filter (fun d -> d <> "")
                        | _ -> []
                    match Sandboxes.unheld Fs.executable (Sandboxes.grantedPath leaves @ gitDirectory @ declared) required with
                    | [] -> Validation.ok ()
                    | missing -> Validation.error (sprintf "  %s: %s" (SandboxName.value name) (String.concat ", " missing)))
        match held with
        | Ok _ -> ()
        | Error unheld ->
            failwithf
                "a sandbox of the operator's profile (YESSION_SESSION_RESOURCES) has no program on its PATH that yession's file tools and its start-up check run:\n%s\n\nA sandbox on srt or seatbelt has on its PATH only the directories of its exec grants. Declare a resource with an exec leaf for each program, and select it in the sandbox with `uses:`. This session does not start without them, because each file tool would fail."
                (String.concat "\n" unheld)
    | HostBackend
    | DockerBackend -> ()

// The git sandbox's backend (`YESSION_SESSION_GIT_BACKEND`): where the session's own git
// verbs run — clone, fetch, switch, status, log and diff. host, srt or seatbelt, default srt
// (`SandboxBackend.parseGit` says why), parsed here at boot and fail closed like the two
// above. It is not the agent backend, which stays `host` until a macOS run under srt is
// measured (docs/GAPS.md, the agent CLI entry, has the measurements). That reason is the
// CLI's, not git's: git honours srt's proxy (the `Srt` suite drives it).
let private gitBackend =
    match SandboxBackend.parseGit (match Interop.envOr "YESSION_SESSION_GIT_BACKEND" "" with "" -> None | raw -> Some raw) with
    | Ok backend -> backend
    | Error e -> failwithf "git sandbox: %s" e

// srt's own configuration — the confinement tools and how far the nesting can go — is
// parsed here too, whenever any sandbox will use it. It would otherwise first be read
// where the sandbox is created: for the WorkSandbox that is the agent's first
// `ensure_environment`, minutes into a session, which is no place to discover a typo.
do
    // The seatbelt backend reads the same record: what stays readable on this host, and
    // where srt's package is, whose proxy it starts.
    if agentBackend = SrtBackend
       || workBackend = SrtBackend
       || workBackend = SeatbeltBackend
       || gitBackend = SrtBackend
       || gitBackend = SeatbeltBackend
       || Option.isSome repoHostBackend then
        match Sandboxes.SrtSandbox.toolsFrom (Sandboxes.ambientEnv ()) with
        | Ok _ -> ()
        | Error e -> failwithf "sandbox: %s" e
    // A backend only a Mac has is refused here too, for the same reason: at boot, in
    // words, and not at the first sandbox somebody asks for.
    if workBackend = SeatbeltBackend || gitBackend = SeatbeltBackend || repoHostBackend = Some SeatbeltBackend then
        match Sandboxes.SeatbeltSandbox.hostedHere () with
        | Ok () -> ()
        | Error e -> failwithf "sandbox: %s" e

// Secret references in the sandbox spec resolve over the control channel at sandbox
// spawn — the values go straight into the sandbox policy env and are dropped. Without
// a Manager there is nothing to resolve against; plain values still work.
let private resolveSecretRef : SecretName -> Async<Result<string, string>> =
    match controlChannel with
    | Some (url, secret) -> ControlClient.resolveSecret url secret
    | None -> fun name -> async { return Error (sprintf "no control channel to resolve secret '%s'" (SecretName.value name)) }

// The same control channel carries the collaborative title back to the Manager as the
// session's display name.
let private reportName =
    controlChannel |> Option.map (fun (url, secret) -> ControlClient.nameReporter url secret)

// ...and whether this session is in use, so the Manager can stop it when it is not
// (Plan 11). Absent without a control channel: a session with no Manager has nothing to
// report to, and nothing that would stop it.
let private reportActivity =
    controlChannel |> Option.map (fun (url, secret) -> ControlClient.activityReporter url secret)

// ...and what this session says about itself, so the Manager's roster can answer "which of
// six sessions wants me" without opening any of them. Absent without a control channel,
// like the two above: there is nobody to tell.
let private reportStatus =
    controlChannel |> Option.map (fun (url, secret) -> ControlClient.statusReporter url secret)

// ...and what this session announces to the hosts of the deployment, which the Manager
// relays in its registry stream. Absent without a control channel, as the three above are.
let private reportAnnouncements =
    controlChannel |> Option.map (fun (url, secret) -> ControlClient.announceReporter url secret)

// Secrets (Plan 06): the session's write/list/delete surface over the same channel,
// pre-bound to this session's own scope. Built after the session id parses (below).
let private secretsCapabilitiesFor (sessionId: SessionId) =
    controlChannel |> Option.map (fun (url, secret) -> ControlClient.secretsCapabilities url secret sessionId)

// The WorkSandbox composition: an unavailable backend (or one this build does not
// implement) refuses the boot with its reason. The environment itself stays lazy —
// nothing is created until the first signalled need.
// The session's repos directory (Plan 14): one host path both sandboxes see — the git
// verbs clone into it, the WorkSandbox reads and builds it. Created at boot so its
// existence is never a per-operation question, and living in the data dir so a checkout
// survives idle reaping and relaunch with the session. WHERE under the data dir is
// `Sandboxes.SessionLayout`'s to say, because the answer is a statement about the
// workspace a terminal opens in and not something this file can decide alone.
let private reposDir = Sandboxes.SessionLayout.prepareReposDir dataDir

// The session's artifacts directory, prepared at boot for the same reason and in the same
// place: it is the other half of what every sandbox sees of this session's content root,
// and a drop box that appeared only when something was first shared would be one the
// sandboxes running by then could not see.
let private artifactsDir = Sandboxes.SessionLayout.prepareArtifactsDir dataDir
let private stagedDir = Sandboxes.SessionLayout.prepareStagedDir dataDir

// Prepared HERE, at module scope beside the repos directory, because srt reads
// `CLAUDE_CODE_TMPDIR` off this process at every wrap: it has to be settled before the
// first sandbox is built, and every route to one goes through this file. Bound rather than
// discarded so the compiler keeps it, and so a reader can see the path the session's
// commands will write their temporary files to.
let private tmpDir = Sandboxes.SessionLayout.prepareTmpDir dataDir

/// Where a work sandbox works. Host-family sandboxes work under the session's own data
/// directory; a docker sandbox's workspace is the image's, which nothing here composes.
///
/// By the SANDBOX's backend (`backendOf`), not the session's configured one: a repo's
/// container is a container whatever `default` runs under, and answering with the srt
/// workspace for one gave every repo container a working directory shaped like a host
/// path — an empty volume mounted where nothing would look, while the checkout sat under
/// its bind.
///
/// Module level because two things need it and they are not near each other: the sandboxes
/// themselves, and the path a repo verb ANSWERS with — which is relative to the terminal's
/// working directory or it is not relative to anything.
let private workspaceFor (sandbox: SandboxRef) =
    (Sandboxes.SessionLayout.forSandbox dataDir (backendOf sandbox) sandbox).Workspace

/// Where this session's listeners (the git gateway, the credential proxy) also answer once a
/// native daemon gives the host an address on the session's Docker network. Set at boot when
/// they exist; no container starts before then.
let private reachListeners : (string -> Async<Result<unit, string>>) ref =
    ref (fun _ -> async { return Error "the session's listeners are not up yet" })

/// The session's containers share one network of their own (`DockerSandbox.Network`).
let private dockerNetwork : Sandboxes.DockerSandbox.Network =
    { Name = sprintf "yession-%s" (SessionId.value sessionId)
      Reached = fun gateway -> reachListeners.Value gateway
      Ceiling = resourceProfile |> Option.map (fun file -> file.Container) |> Option.defaultValue ContainerCeiling.none }

/// The session's WorkSandboxes (Plan 15, stage 2), by name — each in the workspace
/// `SessionLayout` gives it, all of them sharing the one repos directory, which is what
/// it is for. `credentials` is a parameter rather than a module value because resolving
/// one is a Plan 08 question answered further down this file (it needs the control channel
/// and the connection-status cache), and a composition root should not have to be read
/// backwards.
let private makeSandboxes
    (credentials: WorkSandboxes.CredentialSource list)
    (proxy: WorkSandboxes.ProxyProvider)
    : Yession.Session.EventLog<SessionEvent> -> Async<WorkSandboxes.WorkSandboxes> =
    let name = SessionId.value sessionId
    fun log ->
        let create (sandbox: SandboxRef) (requested: EnvironmentSpec) (provision: WorkSandboxes.Provision) =
            // The scope and the body decide the backend (`SandboxRuntime.backendFor`): the
            // session's own sandboxes keep the operator's configured backend, and a repo's
            // run under the one its body names.
            match SandboxRuntime.backendFor workBackend repoHostBackend (SandboxRef.scope sandbox) requested.Runtime with
            | Error e -> Error e
            | Ok backend ->

            let workSpec = Sandboxes.withSessionShares reposDir artifactsDir backend requested
            // The backend's own container/volume namespace has to differ per sandbox, or two
            // of them under docker would fight over one container name — and now that a repo
            // can declare its own, two REPOS' same-named sandboxes would too. The rule lives
            // on `SandboxRef`, where a cheap test reaches it; this composition only asks.
            // The credential proxy holds the allowlist of a seatbelt sandbox when the operator
            // asks for it. The sandbox dials the proxy's door on loopback, by the token that
            // `Confine` gives.
            let seatbeltEgress =
                if seatbeltEgressByYession then
                    Some (fun (policy: SandboxPolicy) ->
                        async {
                            return
                                proxy.Confine sandbox (policy.AllowedDomains |> Option.defaultValue [])
                                |> Result.map (fun door -> { Sandboxes.SrtSandbox.Egress.Proxy = door; Sandboxes.SrtSandbox.Egress.Close = ignore })
                        })
                else None
            match Sandboxes.forBackendWith seatbeltEgress (Some ownRoot) backend dockerNetwork (SandboxRef.objectName sessionId sandbox) workSpec with
            | Error e -> Error e
            | Ok createSandbox ->
                // What this session gives the sandbox: its workspace, its home, and whether
                // the checkouts are shared. One answer, from the sandbox's own identity —
                // these were three matches on the backend here, where nothing cheap could
                // read them and the container e2e hand-copied the docker answer instead.
                let layout = Sandboxes.SessionLayout.forSandbox dataDir backend sandbox
                layout.Workspace |> Option.iter Fs.ensureDir
                // Made AND seeded in one call: whatever this sandbox declared it needs to
                // find in its own home is there before anything runs in it.
                layout.Home |> Option.iter (fun path -> Sandboxes.prepareHomeHere path workSpec.Files)
                let prepare =
                    Sandboxes.preparePolicy
                        backend
                        resolveSecretRef
                        layout
                        grantsFor
                        workSpec
                // Every maintained volume this sandbox holds is leased for as long as it
                // lives (`VolumeLeases`); a sandbox holding none is created exactly as before.
                let createSandbox =
                    VolumeLeases.around
                        clock
                        (fun said -> eprintfn "[session %s] %s" (SessionId.value sessionId) said)
                        (resourceProfile |> Option.map (fun file -> file.Maintenance) |> Option.defaultValue Map.empty)
                        (SandboxRef.objectName sessionId sandbox)
                        createSandbox
                // While the sandbox runs, a reader that holds its name gets the backend it
                // runs under (`backendOf`).
                let createSandbox : CreateSandbox =
                    fun policy ->
                        async {
                            match! createSandbox policy with
                            | Error e -> return Error e
                            | Ok made ->
                                runningUnder.[sandbox] <- backend
                                return
                                    Ok
                                        { made with
                                            Dispose =
                                                fun () ->
                                                    async {
                                                        runningUnder.Remove sandbox |> ignore
                                                        do! made.Dispose ()
                                                    } }
                        }
                Ok (
                    SessionEnvironment.create
                        log
                        createSandbox
                        // What the forwarded credentials provisioned joins the policy env
                        // HERE, at the last moment before the sandbox comes up — the same
                        // place a `SecretRef` resolves, and for the same reason: a value
                        // that exists earlier than it must is a value with more places to
                        // leak from. The git config is APPENDED, because the docker
                        // baseline already spends a slot of the same count.
                        (fun () ->
                            async {
                                match! prepare () with
                                | Error e -> return Error e
                                | Ok policy ->
                                    return
                                        Ok
                                            { policy with
                                                Env =
                                                    Sandboxes.mergeEnv policy.Env provision.Env
                                                    |> Sandboxes.withGitConfig provision.GitConfig
                                                // A backend that filters egress (srt) admits
                                                // what the provision names; `None` filters
                                                // nothing and has nothing to widen.
                                                AllowedDomains =
                                                    policy.AllowedDomains
                                                    |> Option.map (fun domains -> List.distinct (domains @ provision.Domains))
                                                ReadPaths = List.distinct (policy.ReadPaths @ provision.Reads)
                                                // What the provision must be SEEN at — the
                                                // proxy's trust mounted into a container.
                                                Binds = List.distinct (policy.Binds @ provision.Binds)
                                                // What a Seatbelt profile must ALLOW for
                                                // the provision — the dial to the
                                                // credential proxy's port.
                                                SeatbeltRules = List.distinct (policy.SeatbeltRules @ provision.SeatbeltRules) }
                            })
                        (SandboxRuntime.preparation workSpec.Runtime)
                        (Sandboxes.summaryFor backend workSpec)
                        (sprintf "env-%s" (SandboxRef.objectName sessionId sandbox)))
        async {
            return! WorkSandboxes.create
                    { Backend =
                        // Described by NAME — the same rule the start goes through, minus
                        // its refusals: a repo's entry is the backend its declared body
                        // names, whether or not it has started yet.
                        fun (ref: SandboxRef) -> SandboxBackend.describe (backendOf ref)
                      // Asked of the fold rather than captured, because the sandbox manager is
                      // built before the first fold has run and a description arrives with it.
                      Describe = fun ref -> repoSandboxes.Described ref
                      CommitOf =
                        fun ref ->
                            match SandboxRef.scope ref with
                            | RepoOwned repo -> repoSandboxes.Commit repo
                            | SessionOwned -> None
                      // Answered from the ref's own scope: a repo's sandbox has that repo's
                      // checkout, at the one path every sandbox shares.
                      Checkout =
                        fun ref ->
                            match SandboxRef.scope ref with
                            | RepoOwned repo -> Some (Sandboxes.checkoutAt reposDir repo)
                            | SessionOwned -> None
                      // The credentials this session knows how to forward. GitHub is the one
                      // Plan 14 left deferred, and it is what makes `git push` from a terminal
                      // work; resolution is the Plan 08 precedence, unchanged.
                      Credentials = credentials
                      Proxy = proxy
                      // The Manager signs each token. A session with no control channel has
                      // nobody to sign one, and a sandbox that names the file is refused.
                      Identity =
                        match controlChannel with
                        | Some (url, secret) ->
                            IdentityTokens.provider dataDir backendOf (ControlClient.mintIdentityToken url secret) (eprintfn "[session %s] %s" (SessionId.value sessionId))
                        | None -> WorkSandboxes.IdentityProvider.none
                      Selection = fun spec -> grantsFor spec.Uses spec.Wants |> Result.map SelectionGrant.ofGrant
                      // What the operator declared, as the session's own sandboxes. A
                      // declaration that cannot become a request is the operator's file
                      // being wrong, and it stops the boot like a profile that cannot be read.
                      Standing =
                        resourceProfile
                        |> Option.map (fun profile -> profile.Sandboxes |> Map.toList)
                        |> Option.defaultValue []
                        |> List.map (fun (name, decl) ->
                            match SandboxDecl.toRequest None decl with
                            | Ok request -> name, request
                            | Error e -> failwithf "sandbox '%s' in the resources profile: %s" (SandboxName.value name) e)
                      Create = create
                      Log = log
                      Clock = clock.Now
                      Session = sessionId }
        }

// Where this session is reachable from outside, from the same two
// variables the Manager parsed, inherited by plain env. Fails the boot on a combination
// that cannot work, rather than registering a redirect URI no browser can reach.
let private publicAccess =
    match Interop.publicAccess () with
    | Ok access -> access
    | Error e -> failwith e

/// The path this session is served under: `""` unless the deployment path-mounts its
/// sessions. Known HERE, before the port is bound, because everything fixed at boot
/// depends on it — the shell's `<base href>`, the auth cookie's `Path`, and the prefix
/// stripped off every incoming request. (That is why a template may not put `{port}` in
/// its path.)
let private sessionMount = PublicAccess.sessionMount sessionId publicAccess

/// Where a client that has lost this session should ask for it back (Plan 11): the
/// Manager's public origin, baked into the shell.
///
/// Known synchronously, at boot, on EVERY deployment — including loopback, where
/// `PublicAccess` alone has no answer. The launch's control url is the Manager's own endpoint
/// URL, and that endpoint is the same HTTP server as the management UI, so it is precisely
/// the origin that serves `/sessions/{id}/open`. Same precedence as the Manager's OIDC
/// issuer, and by construction the same value.
/// Whether this deployment's sessions keep their address across launches (Plan 13). The
/// shell carries the negative so the client can qualify its local-first promise — which is
/// otherwise a lie on any deployment addressing sessions by port, including the default.
let private ephemeralStorage = not (PublicAccess.sessionAddressIsStable publicAccess)

let private managerOrigin =
    PublicAccess.managerUrlOr (controlChannel |> Option.bind (fst >> ControlEndpoint.url)) publicAccess

// User authorization: with a Manager, this session is an OIDC client of it; the RP
// configuration completes after listen (the redirect URI needs the bound port).
let private auth =
    controlChannel |> Option.map (fun _ -> SessionAuth.create sessionId sessionMount (Cookies.schemeFor publicAccess))

// Telemetry: this session is a direct OTel emitter — one OTel log record per completed turn.
// Destination (stdout / a collector / both / off) comes from the standard OTEL_* env the
// Manager passes through; identity (service.name=yession-session, service.instance.id=<id>,
// and the slot its metrics are recorded under) the Manager adapts per child. No Manager-side collector, no bespoke endpoint.
let private telemetry = Telemetry.fromEnv sessionId

// The reverse leg over the same control channel: subscribe to the Manager's notification
// stream so an out-of-band change can reach this session. Absent a control channel, the
// session simply runs without it (nothing pushes notifications in-process).
let private subscribeNotifications =
    launch.Control
    |> Option.map (fun c -> fun handler -> ControlClient.subscribeNotifications c.Endpoint c.Secret handler)

/// A built-in diagnostic runner (`YESSION_SESSION_AGENT=diagnostic`): exercises the session's
/// command capability end to end — open a terminal, queue, drain, run, read the output back —
/// without model credentials. The verify suite drives it across real process boundaries; it doubles
/// as a field smoke test.
let private diagnosticAgent : RunAgent =
    fun _ capabilities _signal onChunk ->
        async {
            // One call, because after stage 3b there is one door: `execute_command` opens the
            // agent terminal (which starts the environment), queues the command where every
            // peer can see it, drains it and waits for the exit code. That the whole path
            // collapses to this is the point of the merge, and driving the real one across
            // process boundaries is what makes this a smoke test rather than a mock. The
            // command is a shell builtin: a confined sandbox with no grant has no program on
            // PATH, and the smoke test must pass in that sandbox too.
            match! capabilities.Terminals.Execute (CommandRequest.ofCommand "echo diagnostic-ok") with
            | Error reason -> return AgentFailed (sprintf "diagnostic command failed: %s" reason, None)
            | Ok outcome ->
                match outcome.Status with
                | TerminalCommandRan (CommandSucceeded 0) ->
                    let output = outcome.Output.Trim ()
                    onChunk (AgentResponseChunk.Text output)
                    return AgentCompleted (sprintf "diagnostic: %s" output, None)
                | other -> return AgentFailed (sprintf "diagnostic command failed: %A" other, None)
        }

/// A built-in probe (`YESSION_SESSION_AGENT=usage-probe`, Plan 04): completes a turn with fixed,
/// non-zero usage and no credentials, so the cross-process telemetry e2e can assert the
/// counts reach the Manager collector over the real spawn + OTLP path.
let private usageProbeAgent : RunAgent =
    fun _ _ _ _ ->
        async {
            return
                AgentCompleted (
                    "usage probe",
                    Some
                        { InputTokens = 111
                          OutputTokens = 22
                          CacheReadTokens = 3
                          CacheCreationTokens = 4
                          Models =
                            [ { Model = "probe-model"
                                InputTokens = 111
                                OutputTokens = 22
                                CacheReadTokens = 3
                                CacheCreationTokens = 4
                                ContextWindow = None } ] })
        }

// Ambient credentials (the documented last resort, and how CI's LiveAgent tier feeds
// the agent): inherited from the Manager's shell, shared by every session and actor.
//
// Read as the same `(envVar, value)` PAIR a connected credential resolves to, because two
// things need it now: the agent gate, which only asks whether there is one, and the models
// lookup, which has to present it. A second reading of the same two variables somewhere
// else is how the two would come to disagree about what "ambient" means.
let private ambientCredential () : (string * string) option =
    match Interop.envOr "ANTHROPIC_API_KEY" "" with
    | "" ->
        match Interop.envOr "CLAUDE_CODE_OAUTH_TOKEN" "" with
        | "" -> None
        | token -> Some ("CLAUDE_CODE_OAUTH_TOKEN", token)
    | key -> Some ("ANTHROPIC_API_KEY", key)

let private envCreds = (ambientCredential ()).IsSome

// The session's live view of connected credentials (Plan 08): fed by the Manager's
// connection-status stream, metadata only. Availability is DYNAMIC — a sign-in
// mid-session flips the agent gate without a relaunch.
let mutable private connectionStatus : Map<ConnectionId, ConnectionStatus> = Map.empty

/// The MCP servers people declared in the scopes this launch reads, from the same frame as
/// `connectionStatus` (`ConnectionStatusList.McpServers`). A server's credential, if it has
/// one, is a row there under its id.
let mutable private mcpDeclarations : McpConnection list = []
/// How each person signed in here chose to let their open MCP servers be used while they are
/// away (`ConnectionStatusList.OpenAway`): what the Connections page shows them.
let mutable private mcpOpenAway : Map<UserId, OfflineChoice> = Map.empty

let private connectionsClient =
    controlChannel |> Option.map (fun (url, secret) -> ControlClient.connections url secret)

// The people here's records (the store's third family): where each one's trust in a repo is
// kept across their sessions. The Manager never reads them; `RepoTrusts` does.
let private recordsClient =
    controlChannel |> Option.map (fun (url, secret) -> ControlClient.records url secret)

// The repo manager (Plan 14): the agent's verbs, and — since Plan 15 — the `repos`
// query. Constructed once the event log exists (inside the boot async), so a
// module-level cell carries it to the per-turn dispatcher.
let mutable private reposService : Repos.ReposService option = None

// The query registry (Plan 15): every read-only view this session declares, surfaced to
// the agent as generated MCP tools and to the browser as one multiplexed SSE stream.
// Built beside the service that owns each query, for the same reason and in the same
// place.
let mutable private queryRegistry : Queries.QueryRegistry = Queries.empty

/// The `yession.yaml` fold, once per authority it is asked on, and then what it changed
/// told to whoever is reading. Every fold this file triggers goes through here — the
/// boot one, a repo verb's, an arrival's — so "fold, then invalidate the two queries it
/// feeds" is written once rather than at each of them.
///
/// The fold cause is asked of each authority, because at an arrival each one is its own
/// reason: Ada connecting is why the fold on Ada's authority ran.
/// What the watch on the checkouts' refs calls when a ref changed (`HeadWatch`). Set below,
/// where a read of the commits is defined.
let mutable private onHeadsMoved : unit -> unit = ignore

/// The watch on the refs of each checkout that the last fold listed. It only says when to
/// read the commits again (`HeadWatch`).
let private headWatch =
    HeadWatch.create Fable.NodeExtras.Files.watchDirectory Fable.NodeExtras.Timers.unheld 1000 (fun () -> onHeadsMoved ())

let private watchFolded () =
    headWatch.Watch (repoSandboxes.Folded () |> List.map (fun repo -> sprintf "%s/%s" reposDir (RepoRef.relativePath repo)))

let private foldFor (causeOf: CredentialFor -> FoldCause) (authorities: CredentialFor list) : Async<unit> =
    async {
        for onBehalfOf in authorities do
            do! repoSandboxes.Fold (causeOf onBehalfOf) onBehalfOf
        if not (List.isEmpty authorities) then
            queryRegistry.Invalidate RepoSandboxes.queryName
            queryRegistry.Invalidate WorkSandboxes.queryName
            watchFolded ()
    }

/// Read the commit of each checkout, and fold when one moved (`RepoSandboxes.Follow`). A fold
/// that this runs feeds the same two queries as every other fold.
let private followHeads (onBehalfOf: CredentialFor) : Async<Map<string, string>> =
    async {
        let! unread = repoSandboxes.Follow onBehalfOf
        queryRegistry.Invalidate RepoSandboxes.queryName
        queryRegistry.Invalidate WorkSandboxes.queryName
        watchFolded ()
        return unread
    }

// A ref that changed is read on nobody's authority, as the boot's fold is.
do onHeadsMoved <- fun () -> Async.StartImmediate (followHeads CredentialFor.Deployment |> Async.Ignore)

/// The pull requests this session watches (Plan 14 follow-on). A cell like the others:
/// the query surface is composed before the log exists, and the poller needs the log.
let mutable private prWatchers : PrWatches.PrWatchers = PrWatches.PrWatchers.none

/// The watch verbs over that poller, built once the log exists.
let mutable private prService : PrWatches.PrService option = None

/// What this session asks the Manager to forward: one hook subscription per watched repo.
/// Only where there is a control channel to declare it over — without one, polling is the
/// whole mechanism and always was.
let private prHooks : GitHubPrs.PrHooks =
    match controlChannel with
    | Some (url, secret) ->
        GitHubPrs.hooks
            (fun filter -> ControlClient.subscribeHook url secret { Filter = filter; Wake = None })
            (fun id -> ControlClient.unsubscribeHook url secret id)
    | None -> GitHubPrs.PrHooks.none

/// The doorbells this session leaves with the Manager: what starts it while it is stopped,
/// one for each watched pull request's number and head commit, for whoever's watch it is.
let private prWakes : GitHubPrs.PrWakes =
    match controlChannel with
    | Some (url, secret) ->
        GitHubPrs.wakes
            (fun filter person -> ControlClient.subscribeHook url secret { Filter = filter; Wake = Some person })
            (fun id -> ControlClient.unsubscribeHook url secret id)
    | None -> GitHubPrs.PrWakes.none

/// Reconcile BOTH halves from the same fold. The poller and the subscriptions answer to one
/// source — the log's watches — so they cannot drift into a session that polls a repo it
/// never subscribed to, or holds a subscription for a watch it stopped.
/// What this session's agent is doing, as the Host last said it. Kept beside the pull
/// requests because the Manager is sent the whole list, so whichever of the two moves sends
/// both, and because whether they are under way is half of what the agent's standing says.
let mutable private agentSituation : Standings.AgentSituation option = None
/// How far the agent's task list has got, as the Host last said it, sent with the standings.
let mutable private taskGauge : Standings.TaskGauge option = None

/// Tell the Manager where this session stands: its agent as its activity, its pull requests
/// as its outputs. Sent only where something MOVED — the agent's standing changed, a watch
/// started or stopped, or a look found news — so an unchanged report is not re-posted every
/// fifteen seconds, and the Manager's own "publish only when it changed" stays the one
/// de-duplication rather than the second of two.
let private publishStatus () =
    match reportStatus with
    | Some report ->
        let outputs = PrStatus.summary (PrWatches.standingsOf (prWatchers.Rows ())) |> Option.toList
        let activity =
            agentSituation
            |> Option.map (fun situation -> Standings.AgentStatus.standing situation (Standings.Output.anyUnderWay outputs))
        Async.StartImmediate (report (Standings.StatusReport.make activity outputs taskGauge))
    | None -> ()

/// Whether every Claude credential this session knows of wants somebody to sign in again,
/// with none in the environment to fall back on: the agent's next turn would fail.
let private claudeSignInRequired () =
    let claude = connectionStatus |> Map.filter (fun target _ -> target.Name = ClaudeConnection.secretName)
    not envCreds
    && not (Map.isEmpty claude)
    && claude
       |> Map.forall (fun _ status ->
           match status.Health with
           | SignInRequired _ -> true
           | ConnectionUsable -> false)

let private agentReport : Host.AgentReport option =
    reportStatus
    |> Option.map (fun _ ->
        { SignInRequired = claudeSignInRequired
          Report =
            fun situation gauge ->
                agentSituation <- Some situation
                taskGauge <- gauge
                publishStatus () })

let private reconcileWatches (watches: PrWatch list) =
    prWatchers.Apply watches
    prHooks.Apply (watches |> List.map (fun watch -> watch.Pr.Repo) |> List.distinct)
    prWakes.Apply (prWatchers.Rows ())
    publishStatus ()

// The session's named WorkSandboxes (Plan 15, stage 2). Built by the Host (it owns the
// log the registry appends to), so this cell is filled once `startFull` resolves — before
// which no turn can run, because nothing is listening.
let mutable private workSandboxes : WorkSandboxes.WorkSandboxes = WorkSandboxes.unavailable

/// The `sandbox` announcements of this session: one for each sandbox that it has. The
/// resources are the names that the sandbox holds on this host: what the operator always
/// grants, what the sandbox uses, and what it wants where the operator offers it.
let private sandboxAnnouncements () : Announcement list =
    workSandboxes.Listed ()
    |> List.map (fun sandbox ->
        let held =
            match resourceProfile with
            | Some file ->
                file.Always
                @ ResourceProfile.selected file.Resources sandbox.Request.Spec.Uses sandbox.Request.Spec.Wants
                |> List.distinct
            | None -> []
        ControlWire.SandboxAnnouncement.announce
            { Sandbox = SandboxRef.render sandbox.Ref
              Running = Option.isSome (sandbox.Environment.CurrentRef ())
              Backend = sandbox.Backend
              Resources = held |> List.map ResourceName.value
              Door = doorListensAt })

/// The set that the Manager has, as far as this session knows.
let mutable private announced : Announcement list option = None

/// Send the announcements of this session to the Manager when they are different from the
/// last set. Each append to the log calls this, because a sandbox changes its state before
/// it records the change. The comparison keeps the report to the changes.
let private publishAnnouncements () =
    match reportAnnouncements with
    | Some report ->
        let next = sandboxAnnouncements ()
        if announced <> Some next then
            announced <- Some next
            Async.StartImmediate (report next)
    | None -> ()


// The terminal manager (Plan 25 needs it here for the `shell_profile` query and the command
// that changes it). Filled from the Host beside the sandboxes above, and for the same
// reason: the Host owns the log both are built over.
let mutable private terminals : SessionTerminals.SessionTerminals = SessionTerminals.unavailable

/// The files inside each sandbox, filled from the Host beside `terminals`: the two commands
/// that change one run through the gate, whose table is built here.
let mutable private files : SessionFiles.SessionFiles = SessionFiles.unavailable

/// The session's artifacts, composed below once the Host has opened the log they are recorded
/// on. Unavailable until then, which is the honest answer for a session that cannot yet keep
/// one — the same posture every cell here takes.
let mutable private artifacts : Artifacts.SessionArtifacts = Artifacts.unavailable

/// The block-queueing door, filled from the Host beside `terminals` for the same reason: a
/// declared `setup:` becomes a command on the record, and the thing that puts one there is
/// built by the Host, which owns the doc every queue entry is written into.
let mutable private terminalCommands : TerminalCommands.TerminalCommands = TerminalCommands.unavailable

/// The session's event log, once boot has opened it. A getter for the same reason every
/// service above is one: this record is built before the async that fills the cells.
///
/// Absent DEGRADES rather than throws, which is the posture every cell above it takes —
/// `WorkSandboxes.unavailable`, `SessionTerminals.unavailable`, `RepoSandboxes.none` all
/// answer "this session has no X" instead of failing. A gated command is answerable to a
/// model reading its result, and an unexplained exception there is the one shape it cannot
/// act on. Nothing can reach this before boot fills it; the point is what happens if
/// something ever does.
let mutable private openedLog : EventLog<SessionEvent> option = None

let private freshMessageId () : MessageId =
    match MessageId.create (string (System.Guid.NewGuid ())) with
    | Ok id -> id
    | Error e -> failwithf "message id invariant violated: %s" e

/// Settle the offline asks the statuses now allow (`OfflineAccess.settle`), then wake the
/// agent for them. Asked wherever the statuses move, and once at boot for an ask a previous
/// process left open while the person allowed it.
let private settleOfflineAsks (wake: unit -> unit) : unit =
    match openedLog with
    | Some log ->
        Async.StartImmediate (
            async {
                let! settled = OfflineAccess.settle log connectionStatus freshMessageId
                if settled then wake ()
            })
    | None -> ()

// The MCP servers the operator's profile declares (`mcp:`). Composed HERE rather than by the
// Host because the set has two consumers: a turn's registry, which the Host builds, and the
// `mcp_servers` query, which is this module's. A host that declares none gets `none`.
let private mcpDeclared : McpServerSet =
    { Servers = resourceProfile |> Option.map (fun file -> file.Mcp) |> Option.defaultValue [] }

let private mcpServers =
    match mcpDeclared.Servers with
    | [] -> McpClient.McpConnections.none
    | _ -> McpClient.create ()

/// What the operator lets a person connect (`mcp-people:` in the profile): public https
/// servers, and the hosts on this host's networks the operator opened.
let private mcpPeoplePolicy : McpPeoplePolicy =
    resourceProfile |> Option.map (fun file -> file.McpPeople) |> Option.defaultValue McpPeoplePolicy.none

/// How a person's server, and every address it leads to, is reached (`McpDial.routeFor`):
/// the one rule a turn's dial, an add and the broker's posts all go by.
let private mcpRoute : McpConnect.Route =
    McpDial.routeFor mcpPeoplePolicy McpDial.proxied McpDial.lookup

/// People's own MCP servers, brought up turn by turn. A credential a server refuses is
/// reported as refused, as a Claude one is (`askProvider`), so its owner is asked to sign in
/// again.
let private mcpPeople : McpClient.McpPeople =
    match connectionsClient with
    | None -> McpClient.McpPeople.none
    | Some client ->
        McpClient.people
            (fun url ->
                async {
                    let! routed = mcpRoute url
                    return routed |> Result.mapError McpUrlRefusal.describe
                })
            (fun target reason ->
                async {
                    let! _ = client.Reject target reason
                    return ()
                })

/// The stored credential a repo verb would spend for this actor, if any — the one rule,
/// `GitHubConnection.spentTarget`, over what this session has heard.
let private githubTargetFor (credentialActor: CredentialFor) : ConnectionId option =
    GitHubConnection.spentTarget sessionId connectionStatus credentialActor

/// The ambient `GITHUB_TOKEN`, the last resort of the precedence below — read in one place,
/// so that "is there one" and "what is it" cannot answer from two.
let private ambientGitHubToken () : string option =
    match Interop.envOr "GITHUB_TOKEN" "" with
    | "" -> None
    | token -> Some token

/// The acting party's GitHub token for a repo network verb, over this session's state:
/// `GitHubConnection.tokenOver` holds the rule, so a suite runs the same one.
let private resolveGitHubToken : CredentialFor -> Async<string option> =
    GitHubConnection.tokenOver
        sessionId
        (fun () -> connectionStatus)
        (connectionsClient |> Option.map (fun client -> client.Resolve))
        ambientGitHubToken
        (eprintfn "[session %s] the connected github credential did not resolve: %s" (SessionId.value sessionId))

/// One owner's OWN connected GitHub, for a repo's sandbox: `GitHubConnection.ownTokenOver`
/// holds the rule.
let private resolveOwnGitHubToken : CredentialOwner -> Async<string option> =
    GitHubConnection.ownTokenOver
        (fun () -> connectionStatus)
        (connectionsClient |> Option.map (fun client -> client.Resolve))
        (eprintfn "[session %s] the connected github credential did not resolve: %s" (SessionId.value sessionId))

/// Each person's trust in a repo, read from and written to their own record, with the repo
/// named by the id GitHub gives it. Asked with the owner's own GitHub, because whether they can
/// see a private repo is theirs to answer.
let private repoTrustsOver (githubApi: string) : RepoTrusts =
    match recordsClient with
    | None -> RepoTrusts.none "this session has no Manager to keep anybody's trust in"
    | Some records ->
        RepoTrusts.over
            records.Read
            records.Write
            (fun owner repo ->
                async {
                    let! token = resolveOwnGitHubToken owner
                    match! GitHubRepos.idOver githubApi token repo with
                    | Ok id -> return Ok id
                    | Error failure ->
                        return
                            Error (
                                sprintf
                                    "GitHub could not identify %s: %s"
                                    (RepoRef.value repo)
                                    (GitHubRepos.LookupFailure.describe failure)
                            )
                })
            (fun owner -> GitHubConnection.ownsConnection connectionStatus owner)

/// A repo network verb failed while spending a connected credential.
///
/// git cannot say whether the credential is why: `Repository not found` is what github.com
/// answers BOTH for a token that may not see a private repo and for a repo that is not
/// there, so reading its stderr would confuse an expired sign-in with a typo. GitHub itself
/// can tell them apart, so ask it, and record a refusal only when it confirms one.
///
/// One extra request, only on a path that has already failed — and it is what turns four
/// days of a green panel over a dead credential into a panel that says "sign in again".
let private reportGitHubNetworkFailure (credentialActor: CredentialFor) (_gitSaid: string) : Async<unit> =
    async {
        match connectionsClient, githubTargetFor credentialActor with
        | Some client, Some target ->
            match! client.Resolve target with
            // The resolve path already reported this one, and its refusal is a better
            // answer than anything a second opinion could add.
            | Error _ -> return ()
            | Ok (_, token) ->
                match! GitHubConnection.refused token with
                | None -> return ()
                | Some reason ->
                    match! client.Reject target reason with
                    | Ok _ -> return ()
                    | Error e ->
                        eprintfn
                            "[session %s] could not report the refused github credential: %s"
                            (SessionId.value sessionId)
                            e
        | _ -> return ()
    }

/// What the session's gated commands are given: the services they run against, read as
/// getters because both the table and the per-turn bindings are built from cells the boot
/// async fills. The commands themselves live in `Commands.fs` — both halves of each, the
/// proposing one and the carrying-out one, beside each other where a test can reach them.
let private commandServices : Commands.CommandServices =
    { Repos = fun () -> reposService
      Sandboxes = fun () -> workSandboxes
      WorkCheckout = fun repo -> Sandboxes.checkoutAt reposDir repo
      DeclaredSandboxes = fun () -> repoSandboxes.Declared ()
      FollowHeads = followHeads
      Terminals = fun () -> terminals
      Files = fun () -> files
      Artifacts = fun () -> artifacts
      RunCommand = fun () -> terminalCommands
      Prs = fun () -> prService
      Invalidate = fun name -> queryRegistry.Invalidate name
      // Minted and appended HERE, which is what keeps a projection a pure fold: an item's id
      // has to come from the log, and a projection that minted one would give different
      // answers on every re-read of the same events. Through the same cell every other
      // service here reads, filled by the boot async.
      NoteSetup =
        fun sandbox command queued actor ->
            async {
                match openedLog with
                | None -> return ()
                | Some log ->
                let! _ =
                    log.Append
                        actor
                        (SessionEvent.SandboxSetupQueued
                            { MessageId = MessageId.create (string (System.Guid.NewGuid ())) |> Result.defaultWith failwith
                              Sandbox = sandbox
                              Command = command
                              Handle = (match queued with Ok handle -> Some handle | Error _ -> None)
                              Problem = (match queued with Ok _ -> None | Error reason -> Some reason)
                              Actor = actor })
                return ()
            }
      // What a repo verb does to the configuration. Handed as a function rather than the
      // fold itself because the cell is filled after this record is built — and because a
      // command's business is to say WHEN the configuration may have changed, never to know
      // what reading it involves.
      Refold = fun cause actor -> foldFor (fun _ -> cause) [ actor ]
      // The pane's two acts, straight onto the log — which is the whole mechanism: every
      // client folds it already, so a tab opened before somebody arrived is in their strip
      // when they get there. A session with no log open yet can show nobody anything, and
      // says so by doing nothing, exactly as `NoteSetup` above does.
      NoteTabOpened =
        fun view focus actor ->
            async {
                match openedLog with
                | None -> return ()
                | Some log ->
                    let! _ = log.Append actor (SessionEvent.TabOpened { TabOpened.Ref = view; TabOpened.Focus = focus })
                    return ()
            }
      NoteTabClosed =
        fun view actor ->
            async {
                match openedLog with
                | None -> return ()
                | Some log ->
                    let! _ = log.Append actor (SessionEvent.TabClosed { TabClosed.Ref = view })
                    return ()
            }
      NoteGalleryEdited =
        fun edit actor ->
            async {
                match openedLog with
                | None -> return ()
                | Some log ->
                    let! _ = log.Append actor (SessionEvent.GalleryEdited edit)
                    return ()
            } }

/// The credential a party's calls on the provider run on (Plan 08): the session's own
/// explicit credential first, then the actor's — fresh from the Manager, which lazily
/// refreshes a due OAuth grant. `Ok None` is the ambient env, the documented last resort;
/// `Error` is the message a person can act on, which always points at the Connections
/// panel because that is where the fix is.
///
/// One resolution, two callers: the turn dispatcher below and the models lookup. They ask
/// the same question — whose credential does this party get — and a second copy of the
/// precedence would be a second answer waiting to drift.
/// The stored Claude credential this actor's calls run on, if any. Named once, for the same
/// reason `githubTargetFor` is: spending a credential and reporting one refused must never
/// pick different targets.
let private claudeTargetFor (actor: CredentialFor) : ConnectionId option =
    ClaudeConnection.turnTargets sessionId actor
    |> List.filter (fun target -> Map.containsKey target connectionStatus)
    |> List.tryHead

let private resolveCredential (actor: CredentialFor) : Async<Result<(string * string) option, string>> =
    async {
        let targets = claudeTargetFor actor |> Option.toList
        match connectionsClient, targets with
        | Some client, target :: _ ->
            match! client.Resolve target with
            | Ok (kind, value) -> return Ok (Some (ClaudeConnection.envVarFor kind value))
            | Error e ->
                if envCreds then return Ok None
                else return Error (sprintf "could not use the connected Claude account: %s" e)
        | _ ->
            if envCreds then return Ok None
            else
                return
                    Error (
                        sprintf
                            "no Claude account connected for %s. Open Connections to sign in."
                            (ClaudeConnection.actorLabel actor))
    }

/// The models this session can run a turn on, looked up ONCE and kept for as long as the
/// session lives (`ModelCatalogue.cached`). The picker's whole supply, and the only place
/// the provider is asked what exists.
/// Ask the provider for its catalogue, and report a refusal of the credential we asked
/// with. This is the Claude counterpart of the GitHub check, and it is cheaper: the
/// catalogue request IS an authenticated call, so its status is a verdict already — no
/// second request, and nothing to parse.
///
/// It only ever runs where a lookup runs, and `ModelCatalogue.cached` keeps the first
/// SUCCESS for the session's life. So this catches a credential that was already dead, not
/// one that dies after a good lookup. For a brokered grant that gap is covered anyway — the
/// Manager sees the refresh refused — and it is only a pasted `sk-ant-` key, which cannot
/// refresh at all, that can die unseen mid-session.
let private askProvider
    (target: ConnectionId option)
    (credential: string * string)
    : Async<Result<AgentModel list, string>> =
    async {
        match! ClaudeConnection.models credential with
        | Ok models -> return Ok models
        | Error failure ->
            match target, connectionsClient with
            | Some target, Some client when failure.Refused ->
                let! _ = client.Reject target "the provider rejected this Claude sign-in"
                ()
            | _ -> ()
            return Error failure.Message
    }

/// The catalogue, kept between asks — under the credential it was fetched on
/// (`claudeTargetFor`, the same answer a turn is dispatched by), and only while it is
/// still fresh. `Forget` is called where the credential state moves, below.
let private modelCatalogue : ModelCatalogueCache =
    ModelCatalogue.keyed
        clock.Now
        ModelCatalogue.freshness
        claudeTargetFor
        (fun actor ->
            async {
                match! resolveCredential actor with
                | Error reason -> return Error reason
                | Ok (Some credential) -> return! askProvider (claudeTargetFor actor) credential
                | Ok None ->
                    match ambientCredential () with
                    // The ambient token is nobody's connection, so a refusal of it has no stored
                    // credential to mark — only the picker's note to explain it.
                    | Some credential -> return! askProvider None credential
                    // Unreachable: `Ok None` means the ambient credential is what a turn would
                    // run on, and that is exactly what `ambientCredential` has just answered.
                    | None -> return Error "no credential to ask the provider with"
            })

let private listModels : ListModels = modelCatalogue.List

let private logPersonServerFaults (faults: McpClient.PersonServerFault list) : unit =
    for fault in faults do
        eprintfn "[session %s] mcp server %s" (SessionId.value sessionId) (McpClient.PersonServerFault.describe fault)

/// The registries of `person`'s own MCP servers for one turn in this session
/// (`McpClient.turnServers`, then `McpClient.people`). Why any of theirs gave nothing is
/// logged, by server name only: the turn goes on with what answered, as it does when a host
/// server is down.
let private mcpServersFor (person: Principal) : Async<ToolRegistry list> =
    async {
        match connectionsClient with
        | None -> return []
        | Some client ->
            let! servers, unread =
                McpClient.turnServers
                    mcpPeoplePolicy
                    sessionId
                    (CredentialFor.Person person)
                    mcpDeclared.Servers
                    mcpDeclarations
                    (connectionStatus |> Map.toList |> List.map fst)
                    client.Resolve
            let! registries, faults = mcpPeople.ForTurn servers
            logPersonServerFaults (unread @ faults)
            return registries
    }

/// Per-turn credential dispatch (Plan 08): the turn runs on `resolveCredential`'s answer
/// for its actor. With no credential at all the turn fails gracefully, saying so.
///
/// `inner` also takes the way to ask for that credential again. The Manager renews an OAuth
/// token on its own clock, and the provider then refuses the token before it, so a long turn
/// can outlive the credential it started on. The runner asks again when that occurs
/// (`Agent.renewedOnce`). A resolve that fails answers `None`: the turn then ends on the
/// refusal it already has.
let private dispatching (inner: (unit -> Async<(string * string) option>) -> (string * string) option -> RunAgent) : RunAgent =
    fun context capabilities signal onChunk ->
        async {
            // The command verbs are rebound to THIS turn's actor here (Plan 14, Plan 15
            // stage 2): the acting party on the events is the agent, the credential is the
            // turn human's. The query surface is bound in the same place for a duller
            // reason — the registry is built in the boot async, and this is where a turn
            // first sees it.
            let capabilities = Commands.bindFor commandServices context.TurnActor capabilities
            let capabilities =
                { capabilities with
                    Queries =
                      { capabilities.Queries with
                          Declared = queryRegistry.Definitions
                          Read = queryRegistry.Read }
                    // Bound to this turn's person, over what this session has heard: the
                    // agent asks whoever's turn it is, and cannot name anybody else.
                    Tools =
                      { capabilities.Tools with
                          Contributed =
                            capabilities.Tools.Contributed
                            @ [ OfflineAccess.tool
                                    sessionId
                                    (fun () -> connectionStatus)
                                    (fun () -> openedLog)
                                    freshMessageId
                                    context.TurnActor ] } }
            // The turn's person's own MCP servers, beside the host's the Host already gave
            // it. Resolved here, at the turn's start, because a person's credential is
            // released for one turn and this is where a turn first knows whose it is.
            let! personal = mcpServersFor context.TurnActor
            let capabilities =
                { capabilities with
                    Tools = { capabilities.Tools with Foreign = capabilities.Tools.Foreign @ personal } }
            // A dispatch-level failure says nothing of its own: the reason is carried by
            // `AgentFailed`, and the conversation projection gives it an item where the turn
            // stopped. This used to stream the reason as a delta first, back when a turn that
            // said nothing failed into a silent red item — which by then meant every such
            // failure was printed twice, once as the body and once joined to it.
            let fail (reason: string) = AgentFailed (reason, None)
            let actor = CredentialFor.Person context.TurnActor
            let renew () =
                async {
                    match! resolveCredential actor with
                    | Ok credential -> return credential
                    | Error _ -> return None
                }
            match! resolveCredential actor with
            | Ok credential -> return! inner renew credential context capabilities signal onChunk
            | Error reason -> return fail reason
        }

/// A built-in probe (`YESSION_SESSION_AGENT=credential-probe`): completes immediately, naming
/// the env var the dispatcher resolved (or `env` for the ambient fallback) — the
/// deterministic cross-process proof that per-actor credential dispatch worked, same
/// convention as `diagnostic`/`usage-probe`.
let private credentialProbe (_renew: unit -> Async<(string * string) option>) (credential: (string * string) option) : RunAgent =
    fun _ _ _ onChunk ->
        async {
            let body =
                match credential with
                | Some (name, _) -> sprintf "credential: %s" name
                | None -> "credential: env"
            onChunk (AgentResponseChunk.Text body)
            return AgentCompleted (body, None)
        }

// The agent gate, read at every drain: built-in probes are always on; the real agent
// (and the probe below) runs when ambient credentials exist OR a relevant connection
// is live. Without either the session still works as a human-only collaborative
// session — messages drain to `MessageSent` with no turn.
let private connectedSomewhere () =
    connectionStatus
    |> Map.exists (fun target _ -> target.Name = ClaudeConnection.secretName)

/// Writing a few words, read at each pass (Plan 25), on whosever credential the caller names
/// — the session's creator, which the Host knows and this does not.
///
/// The gate is the DISPATCHER's own question, asked of that same credential rather than a
/// second question like it. `connectedSomewhere` counts a user scope, correctly, because a
/// turn names the acting person's own scope; gated that way this reads as connected wherever
/// ANY person is signed in, so a deployment whose creator had connected nothing would ask
/// about every chapter once, fail to resolve a credential every time, and never name another
/// chapter for the life of the process. The gate has to promise what the dispatcher can
/// deliver, which means asking about the same credential the dispatcher will go and get.
let private summarize (credential: CredentialFor) : Summarize option =
    // An account is written by the runner that runs a turn, so it is given what a turn's
    // runner is given (`runAgent`, below): the backend, the operator's network and the data
    // directory.
    let summarizeOn =
        ClaudeConnection.summarize
            agentBackend
            (resourceProfile |> Option.defaultValue ProfileFile.empty).Agent.Network
            dataDir
    if not (envCreds || (claudeTargetFor credential).IsSome) then None
    else
        Some (fun ask ->
            async {
                match! resolveCredential credential with
                | Error reason -> return Error reason
                | Ok (Some credential) -> return! summarizeOn credential ask
                | Ok None ->
                    match ambientCredential () with
                    | Some credential -> return! summarizeOn credential ask
                    // Unreachable, as at the catalogue: `Ok None` means the ambient credential
                    // is what this would run on, and that is what `ambientCredential` answers.
                    | None -> return Error "no credential to write with"
            })

/// The skills that a checkout holds now, for the read that a turn starts with
/// (`RepoSkills.refresh`). The boot makes the repo service before it starts the host, so a turn
/// finds it. Before that, there is no answer.
let private skillsOfRepo (repo: RepoRef) : Async<Result<Yession.Domain.Repos.SkillSummary list, string>> =
    match reposService with
    | Some service -> service.SkillsOf repo
    | None -> async { return Error "the repo service is not up yet" }

/// A person's own connections in the status frame this session holds now, read when a turn
/// starts for the person it runs for.
let private ownConnectionsOf (person: Principal) : OwnConnection list =
    OwnConnection.ofStatuses OfflineAccess.serviceOf person (connectionStatus |> Map.toList |> List.map snd)

let private runAgent () : RunAgent option =
    match Interop.envOr "YESSION_SESSION_AGENT" "" with
    | "diagnostic" -> Some diagnosticAgent
    | "usage-probe" -> Some usageProbeAgent
    | "credential-probe" ->
        if envCreds || connectedSomewhere () then Some (dispatching credentialProbe) else None
    | _ ->
        if envCreds || connectedSomewhere () then Some (dispatching (Agent.runRenewing (resourceProfile |> Option.defaultValue ProfileFile.empty).Agent dataDir agentBackend)) else None

/// Both ways stdin can end, and the resume that makes either happen: a paused stdin never
/// reaches either end, so the handlers are only ever called because of it.
let private onStdinClosed (handler: unit -> unit) : unit =
    let stdin = Node.Api.``process``.stdin
    stdin.on ("close", fun () -> handler ()) |> ignore
    stdin.on ("end", fun () -> handler ()) |> ignore
    stdin.resume () |> ignore

/// How long a session that is stopping waits for its Host to stop. The Manager kills a
/// session that has not ended `StopGraceMs` (3 s) after its SIGTERM, so this is less.
let private hostStopDeadline = System.TimeSpan.FromSeconds 2.0

/// `work`, over when it is done, when it fails, or when `deadline` has passed, whichever is
/// first. It never throws: the caller's next act is to end the process.
let private within (deadline: System.TimeSpan) (work: Async<unit>) : Async<unit> =
    Async.FromContinuations (fun (resolve, _, _) ->
        let settled = ref false
        let settle () =
            if not settled.Value then
                settled.Value <- true
                resolve ()
        Async.StartImmediate (
            async {
                try
                    do! work
                with _ -> ()
                settle ()
            })
        Async.StartImmediate (
            async {
                do! clock.After deadline
                settle ()
            }))

Async.StartImmediate (
    async {
        let log =
            EventStore.openLog (sprintf "%s/events.jsonl" dataDir) sessionId clock.Now
        // Filled before anything that could read it runs: the command table was built above
        // and holds a getter, not this value.
        openedLog <- Some log
        // The durations of turns and of sandbox starts, read off the log as it grows
        // (`SessionTimings`): this listener is the whole of the wiring, and the code that
        // runs a turn or starts a sandbox knows nothing of it.
        let mutable timings = Telemetry.SessionTimings.empty
        log.OnAppended (fun appended ->
            let next, timed = Telemetry.SessionTimings.step timings appended.Timestamp appended.Event
            timings <- next
            for metric, took in timed do
                telemetry.Time metric took)
        |> ignore
        // Read once, spent by the repo manager's name check and both endpoints below: a
        // second read of the same variable is a second default, and the two would disagree
        // the first time one moved.
        let githubApi = Interop.envOr "YESSION_GITHUB_API_URL" "https://api.github.com"
        // One reader of everybody's trust, for the fold that asks and the loans that spend.
        let repoTrusts = repoTrustsOver githubApi
        // The git gateway: how every git in this session reaches github.com without holding a
        // credential — a work sandbox's, and the repo manager's own clone and fetch, so it
        // starts before the repo manager does (`GitGateway`, rule 21).
        let doors = Sandboxes.hostDoorsHere ()
        let! gitGateway = GitGateway.start doors "https://github.com" (fun fault -> eprintfn "[session %s] git gateway: %s" (SessionId.value sessionId) fault)
        // The repo manager (Plan 14), over the same log, in the git sandbox (`gitBackend`). A
        // backend that cannot host it fails the boot — the same fail-closed stance as the
        // WorkSandbox composition above. Its route to the gateway is the one a
        // work sandbox on its backend would get; a backend with none cannot host it.
        let gitRouteDoor =
            match Sandboxes.hostDoorHere (Interop.hostname ()) gitGateway.PortAt gitBackend with
            | Some door -> door
            | None -> failwithf "repos: a %s git sandbox has no route to this session's git gateway" (SandboxBackend.describe gitBackend)
        do
            match Repos.create
                    { Backend = gitBackend
                      Own = Some ownRoot
                      Network = dockerNetwork
                      ReposDir = reposDir
                      StartsAt =
                        fun () ->
                            SandboxPath.resolvedFrom
                                (workspaceFor SandboxRef.defaultRef)
                                (ShellProfileProjection.workingDirectory SandboxRef.defaultRef (terminals.Profiles ())
                                 |> Option.map RootPath.value)
                      Root = workspaceFor SandboxRef.defaultRef
                      ExtraReadPaths = []
                      Git = Repos.gitExecutable (Sandboxes.ambientEnv ())
                      AllowedDomains =
                        Sandboxes.hostRouteHere (Interop.ownAddresses ()) gitBackend gitRouteDoor
                      AllowProtocol = "http"
                      Route = Repos.GitRoute.through gitGateway gitRouteDoor
                      CloneUrl = RepoRef.cloneUrl
                      ResolveToken = resolveGitHubToken
                      Canonical =
                        fun token repo ->
                            async {
                                match! GitHubRepos.canonicalOver githubApi token repo with
                                | Ok current -> return Some current
                                | Error _ -> return None
                            }
                      OnNetworkFailure = reportGitHubNetworkFailure
                      Tracer = telemetry.Tracer
                      Sleep = Resilience.Policy.sleep
                      Log = log } with
            | Ok service -> reposService <- Some service
            | Error e -> failwithf "repos: %s" e
        // Watching pull requests, over the same log and the same per-operation credential
        // rule every other GitHub verb follows. The poller appends its own transitions:
        // the baseline it compares against is only durable because what advanced it was
        // recorded, so a driver that could forget the append must not exist.
        //
        // ONE ledger per credential for github.com's budget, made here and handed to both
        // callers below. A GitHub allowance belongs to a credential rather than to a
        // process, so what a reply reports includes what every other session holding it has
        // spent — which is why reading the provider's own counter needs no coordination and
        // a count of our own would need all of it. Per credential, not one, because a
        // session spends several: each person's connection, and none at all.
        let githubLedgers = Resilience.Ledgers.create ()
        let githubSpending (spend: Resilience.Spend) =
            GitHubPrs.Spending.over githubLedgers clock.Now spend
        let githubLooking (spend: Resilience.Spend) =
            GitHubPrs.fetchOver githubApi (githubSpending spend)
        do
            // A watch that stops being readable, and why — or can be again. `System` on
            // the envelope for the transitions' reason: nobody in the session did it.
            let recordPrReadability (watcher: Principal) (pr: PrRef) (unreadable: string option) : Async<unit> =
                async {
                    match MessageId.create (string (System.Guid.NewGuid ())) with
                    | Error _ -> ()
                    | Ok messageId ->
                        let! _ =
                            log.Append
                                ActorRef.System
                                (SessionEvent.PrWatchReadability
                                    { MessageId = messageId; Pr = pr; Watcher = watcher; Unreadable = unreadable })
                        return ()
                }
            let recordPrTransitions
                (watcher: Principal)
                (pr: PrRef)
                (snapshot: PrSnapshot)
                (transitions: PrTransition list)
                : Async<unit> =
                async {
                    for transition in transitions do
                        match MessageId.create (string (System.Guid.NewGuid ())) with
                        | Error _ -> ()
                        | Ok messageId ->
                            // `ActorRef.System` on the envelope, because nobody in the
                            // session did this; the payload names whose watch noticed —
                            // the `McpServerAvailable` precedent, with a watcher.
                            let! _ =
                                log.Append
                                    ActorRef.System
                                    (SessionEvent.PrTransitioned
                                        { MessageId = messageId
                                          Pr = pr
                                          Transition = transition
                                          State = snapshot.State
                                          Checks = snapshot.Checks
                                          Watcher = watcher
                                          // When it happened, where GitHub says — the half of
                                          // `WatchChanged` only the look that found it knows.
                                          OccurredAt = PrTransition.occurredAt snapshot.Times transition
                                          Title = Some snapshot.Title })
                            ()
                }
            prWatchers <-
                PrWatches.create
                    GitHubPrs.provider
                    clock.Now
                    // Background: a watch yields the reserve, because the person asking for
                    // something is the one who should get the last of an hour's budget.
                    (githubLooking Resilience.Background)
                    resolveGitHubToken
                    (fun actor -> reportGitHubNetworkFailure actor "pull request poll")
                    recordPrTransitions
                    recordPrReadability
            // The verbs over it. `watchesNow` re-reads the log rather than the poller,
            // so the projection stays the one answer to what is watched — and a watch
            // recorded by this verb comes back the same way a restart's would.
            let watchesNow () =
                async {
                    let! page = log.Read None System.Int32.MaxValue
                    return
                        page.Events
                        |> List.fold PrWatchesProjection.applyEvent PrWatchesProjection.empty
                        |> fun projection -> projection.Watches
                }
            prService <-
                Some (
                    PrWatches.service
                        GitHubPrs.provider
                        (fun actor event ->
                            async {
                                let! _ = log.Append actor event
                                ()
                            })
                        watchesNow
                        // Foreground, both of them: somebody typed this, and the reserve is
                        // what it is for.
                        (githubLooking Resilience.Foreground)
                        (GitHubPrs.openOver githubApi (githubSpending Resilience.Foreground))
                        (GitHubPrs.mergeOver githubApi (githubSpending Resilience.Foreground))
                        (GitHubPrs.unmergeOver githubApi (githubSpending Resilience.Foreground))
                        (GitHubPrs.readyOver githubApi (githubSpending Resilience.Foreground))
                        (GitHubPrs.draftOver githubApi (githubSpending Resilience.Foreground))
                        (GitHubPrs.listOver githubApi (githubSpending Resilience.Foreground))
                        resolveGitHubToken
                        reconcileWatches)
        // The query registry (Plan 15): every read-only view this session declares, in
        // one place. A capability that could not start declares nothing rather than
        // declaring a query that always errors — an empty settings surface says "this
        // session has no repos capability" more honestly than a section that only ever
        // shows a failure.
        do
            let registrations =
                [ match reposService with
                  | Some service -> Repos.query service
                  | None -> ()
                  // Reads the cell rather than a value: the registry is the Host's, and
                  // the Host has not been started yet. By the time anyone reads it, it is.
                  WorkSandboxes.query (fun () -> workSandboxes)
                  OperatorResources.query (fun () -> resourceProfile)
                  ShellProfile.query (fun () -> terminals)
                  RepoSandboxes.query (fun () -> repoSandboxes)
                  McpClient.query (fun () -> mcpServers)
                  PrWatches.query (fun () -> prWatchers)
                  // A directory read each time it is asked, so this one takes a path rather
                  // than a cell: what has been shared is on the filesystem, and there is no
                  // service in between that could answer differently.
                  Artifacts.query artifactsDir ]
            match Queries.create registrations with
            | Ok registry -> queryRegistry <- registry
            | Error e -> failwithf "queries: %s" e
        let docStore = DocStore.openStore (sprintf "%s/doc.jsonl" dataDir)
        // The connection-status stream (Plan 08): each frame replaces the whole cache
        // (snapshot semantics), flipping the agent gate and the /claude status as
        // credentials connect and disconnect. Best-effort like the other reverse legs.
        //
        // The panel feed is composed below (it needs the status cache this stream fills), so
        // the way to tell it is held by a ref — the same forward reference the Manager's own
        // broadcast uses, and for the same reason: the subscription is opened before the
        // thing it notifies exists.
        let panelsChanged : (unit -> unit) ref = ref ignore
        // And the wake, by the same forward reference: a frame that moves the status can make
        // a turn the log already owes runnable — the agent had no credential at boot, or lost
        // it — and nothing else would look again until some unrelated event did. A frame
        // that owes nothing costs one read of the log; frames are rare.
        let wakeAgent : (unit -> unit) ref = ref ignore
        match controlChannel with
        | Some (url, secret) ->
            ControlClient.subscribeConnections url secret (fun list ->
                // The WHOLE status, not just its kind. What a session may read and whether
                // it still works arrive on the same frame, and keeping only half of it was
                // why a panel could show a green dot over a credential the Manager already
                // knew was finished.
                let updated = list.Connections |> List.map (fun s -> s.Id, s) |> Map.ofList
                // Read at each turn's start (`mcpServersFor`), and listed on the Connections
                // page: an open server is a declaration and no credential, so its arrival
                // moves no status and tells the drawers itself.
                let declarationsMoved = list.McpServers <> mcpDeclarations || list.OpenAway <> mcpOpenAway
                mcpDeclarations <- list.McpServers
                mcpOpenAway <- list.OpenAway
                // A frame that MOVES the status moves what a turn would run on: a sign-in
                // gives an actor a credential it had none for, a disconnect takes one away,
                // and a fresh sign-in under the same target is a different account behind
                // the same key. Each of those makes the kept catalogue an answer to a
                // question nobody is asking any more, so it is dropped where the state it
                // was keyed by changes — and nowhere else, because a caller that had to
                // remember is the reason the picker could sit on a stale refusal.
                // A frame that changes nothing (the snapshot a resubscribe opens with)
                // keeps it, or a dropped connection elsewhere would cost every session its
                // catalogue.
                if declarationsMoved && updated = connectionStatus then panelsChanged.Value ()
                if updated <> connectionStatus then
                    let arrived = ConnectionStatusList.arrivals connectionStatus updated
                    connectionStatus <- updated
                    modelCatalogue.Forget ()
                    // Somebody arrived — verified into this launch, or connected something
                    // — so a `forward:` the fold could not resolve for anybody may now
                    // resolve for them. Fold again on their authority: that is the one fact
                    // the boot fold lacked, and idling out and reopening the session used
                    // to lose every forwarding sandbox until a repo verb happened to run.
                    // Before the fold exists (this stream opens ahead of the Host) the
                    // frame is only kept, and the boot fold below reads who is here.
                    Async.StartImmediate (foldFor FoldCause.Connected arrived)
                    // And every open drawer is told, which is the whole of what the panels
                    // used to be probed for.
                    panelsChanged.Value ()
                    wakeAgent.Value ()
                    // An ask for offline access settles when the person's connection now
                    // reads as allowed here, from the card or from the settings alike.
                    settleOfflineAsks (fun () -> wakeAgent.Value ()))
            |> ignore
        | None -> ()
        // The connection panels as a read model, pushed on the read stream. Both builders
        // read the same status cache the Manager's stream fills, and `panelFeed.Changed`
        // below is what a frame landing there calls — so a browser is TOLD, rather than
        // probing a cache that may not have caught up with its own command yet.
        let panelFeed =
            match connectionsClient with
            | Some _ ->
                Queries.panels
                    (ClaudeConnection.panelFor
                        sessionId
                        (fun target -> Map.tryFind target connectionStatus)
                        (fun () -> envCreds || connectedSomewhere ())
                        listModels)
                    (GitHubConnection.panelFor sessionId (fun target -> Map.tryFind target connectionStatus))
                    (McpConnect.panelFor sessionId (fun () -> mcpDeclarations) (fun () -> mcpOpenAway) (fun () -> connectionStatus |> Map.toList |> List.map snd))
            | None -> Queries.noPanels
        panelsChanged.Value <- panelFeed.Changed
        // The browser-facing Claude connection surface: only meaningful with both a
        // login surface (cookie identity) and a control channel to broker through. Commands
        // only — the panel it used to answer for is pushed.
        let claudeRoutes =
            match auth, connectionsClient with
            | Some a, Some client -> Some (ClaudeConnection.routes sessionId a client sessionMount)
            | _ -> None
        // The GitHub connection surface (Plan 14) rides the same status cache and control
        // channel; the two panel handlers compose into the one extra-routes seam, each
        // claiming only its own paths.
        let connectionRoutes =
            let githubRoutes =
                match auth, connectionsClient with
                | Some a, Some client ->
                    Some (
                        GitHubConnection.routes
                            sessionId
                            a
                            client
                            // The resilience for this resource is composed HERE and nowhere
                            // else, per "composition at the top": the routes are handed a leg
                            // that has already spent its deadline and its retries, so they
                            // only ever see a settled answer and hold no notion of retrying.
                            (GitHubConnection.resilient Resilience.Policy.sleep Interop.random GitHubConnection.posting)
                            sessionMount)
                | _ -> None
            // The read surface (Plan 15): one SSE stream carrying every registered query and
            // both connection panels. This replaced the Repos panel's `/repos*` routes — the
            // listing became a query and the write actions were retired, so a human asks the
            // agent and watches the timeline instead of driving a second interface — and
            // then the panels' own status routes, for the race a fetch could not avoid.
            let queryRoutes =
                match auth with
                | Some a -> Some (Queries.routes a queryRegistry panelFeed sessionMount)
                | None -> None
            // What a person chooses a repo FROM: the provider's listing, on the caller's
            // credential by the same precedence a repo verb spends, against the same API
            // base the watches read.
            let repoRoutes =
                match auth with
                | Some a -> Some (GitHubRepos.routes a resolveGitHubToken githubApi sessionMount)
                | None -> None
            // What the content pane draws from: the artifacts an agent has shared, by path.
            // The only route here that answers with FILES, which is why it carries its own
            // containment check and its own conservative headers — both inside the store,
            // where the bytes are.
            let contentRoutes =
                match auth with
                // Read at the request, not here: the store is composed once the Host is up.
                | Some a ->
                    Some (
                        Artifacts.routes
                            a
                            (fun actor name declared body -> artifacts.Receive actor name declared body)
                            (fun upload declared body -> artifacts.Stage upload declared body)
                            artifactsDir
                            sessionMount)
                | None -> None
            // A person's own MCP servers: what one wants, and adding or removing it.
            let mcpRoutes =
                match auth, connectionsClient with
                | Some a, Some client ->
                    Some (
                        McpConnect.routes
                            { SessionId = sessionId
                              Policy = mcpPeoplePolicy
                              Route = mcpRoute
                              Host = mcpDeclared.Servers
                              Declared = fun () -> mcpDeclarations
                              Connections = client }
                            a
                            sessionMount)
                | _ -> None
            // Where a page says how its opening went, recorded by this process's emitter.
            let openingRoutes =
                Some (Telemetry.openReports (fun () -> clock.Now ()) telemetry auth sessionMount)
            [ claudeRoutes; githubRoutes; mcpRoutes; queryRoutes; repoRoutes; contentRoutes; openingRoutes ]
            |> List.choose id
            |> function
               | [] -> None
               | handlers -> Some (fun req res -> handlers |> List.exists (fun handler -> handler req res))
        // Transcripts live beside the event log and the doc sidecar, one `.cast` file per
        // terminal — a durable, replayable record of everything its commands printed.
        let transcriptStore = TranscriptStore.openStore (sprintf "%s/terminals" dataDir)
        // The credentials this session can forward into a sandbox (Plan 15, stage 2).
        // GitHub is what Plan 14 deferred, and it is what makes `git push` from a terminal
        // work. Forwarding it is a ROUTE through the git gateway, never the token: the
        // gateway lends the credential per request, resolved by the Plan 08 precedence
        // each time, so a refresh reaches a sandbox already running and a sandbox's env
        // never holds a value worth printing.
        // Both listen where this session's sandboxes reach this host (`hostDoorsHere`), and on
        // its Docker network's gateway once a native daemon makes one (`network` below).
        // The git gateway itself started before the repo manager, whose clone and fetch go
        // through it too.
        // The same idea for the API: a block's `gh` holds a stand-in, and the proxy swaps in
        // the credential of that block's act on the way to api.github.com.
        let! credentialProxy =
            CredentialProxy.start
                doors
                [ GitHubAccess.route ]
                [ GitHubAccess.gitRoute gitGateway ]
                CredentialProxy.Egress.internet
                CredentialProxy.direct
                (Sandboxes.SessionLayout.prepareTrustBundle dataDir)
                (fun fault -> eprintfn "[session %s] credential proxy: %s" (SessionId.value sessionId) fault)
        // Who commits in a BLOCK are by: the account behind the credential the block's act
        // spends, asked of GitHub and kept (`Repos.identityMemo`: hits for the session,
        // misses for a window). Nobody's profile takes the four variables away, so a block
        // cannot commit as whoever the shell was last lent to.
        let identities =
            Repos.identityMemo CredentialFor.token clock.Now Repos.identityMissWindow (fun owner ->
                async {
                    match! resolveGitHubToken owner with
                    | None -> return None
                    | Some token ->
                        match! GitHubConnection.profile token with
                        | Ok profile ->
                            let name, email = GitHubConnection.commitIdentity profile
                            return Some (Repos.identityEnv name email)
                        | Error reason ->
                            eprintfn "[session %s] no commit identity for %s: %s" (SessionId.value sessionId) (CredentialFor.token owner) reason
                            return None
                })
        let identityFor (owner: CredentialFor) : Async<BlockEnv> =
            async {
                let! identity = identities owner
                return
                    { BlockEnv.GitConfig = None
                      BlockEnv.Vars =
                        Repos.identityNames
                        |> List.map (fun name -> name, identity |> Option.bind (Map.tryFind name)) }
            }
        // Where THIS sandbox reaches a listener whose doors answer `portAt` — or none, for a
        // backend with no way to it, which is the one thing a start refuses over.
        let sandboxBackend (sandbox: SandboxRef) : SandboxBackend = backendOf sandbox
        let doorFor (portAt: string -> int option) (sandbox: SandboxRef) : Sandboxes.HostDoor option =
            sandboxBackend sandbox |> Sandboxes.hostDoorHere (Interop.hostname ()) portAt
        let gatewayDoorFor (sandbox: SandboxRef) : Sandboxes.HostDoor option = doorFor gitGateway.PortAt sandbox
        // The listeners exist now, so the session's Docker network can tell them where its
        // containers reach this host (`dockerNetwork`).
        reachListeners.Value <-
            fun gateway ->
                async {
                    match! gitGateway.Open gateway with
                    | Error reason -> return Error reason
                    | Ok () -> return! credentialProxy.Open gateway
                }
        let forwardableCredentials : WorkSandboxes.CredentialSource list =
            [ { Name = GitHubConnection.connectionName
                // `git` is the gateway, `api` the credential proxy (`GitHubAccess.route`).
                Routes = [ ConnectionRoute.Git; ConnectionRoute.Api ]
                // The routes, and only the routes: nobody's credential is named at a start.
                // Each block is lent its own act's below, and a sandbox whose blocks are
                // all somebody with no github connected is a sandbox where every push is
                // refused in words — not one that never came up.
                Provision =
                    fun sandbox routes ->
                        async {
                            // The API: refused under srt, and nothing to set up anywhere else.
                            // Decided first, so a refused start grants the gateway nothing.
                            let api =
                                if List.contains ConnectionRoute.Api routes then CredentialProxy.forwardApi seatbeltEgressByYession (sandboxBackend sandbox)
                                else WorkSandboxes.CredentialForwarding.Forwarded WorkSandboxes.Provision.empty
                            // The gateway's handler, through the door this sandbox's
                            // backend has (`GitHubAccess.gitDoor`).
                            let git () =
                                if not (List.contains ConnectionRoute.Git routes) then Ok WorkSandboxes.Provision.empty
                                else
                                    GitHubAccess.provideGit
                                        gitGateway
                                        credentialProxy
                                        (sandboxBackend sandbox)
                                        (doorFor credentialProxy.PortAt sandbox)
                                        (gatewayDoorFor sandbox)
                                        sandbox
                            match api with
                            | WorkSandboxes.CredentialForwarding.Unforwardable reason ->
                                return WorkSandboxes.CredentialForwarding.Unforwardable reason
                            | WorkSandboxes.CredentialForwarding.Forwarded api ->
                                match git () with
                                | Error reason -> return WorkSandboxes.CredentialForwarding.Unforwardable reason
                                | Ok git -> return WorkSandboxes.CredentialForwarding.Forwarded (WorkSandboxes.Provision.merge git api)
                        }
                Revoke = gitGateway.Revoke
                // What a block is lent, by the routes its sandbox forwards.
                Lend =
                    fun authority sandbox terminal block routes lentInto ->
                        async {
                            let owner = Authority.credential authority
                            // What may be lent, and whose. A session's own sandbox lends the
                            // act's credential by every route it forwards, as every GitHub verb
                            // spends it. A REPO's sandbox runs that repo's code, so it is lent
                            // only what the act's person trusts the repo with — their record,
                            // read for each block — and only their own GitHub: never the
                            // session's, the deployment's on their behalf, or the ambient token.
                            let! routes, resolve =
                                async {
                                    match SandboxRef.scope sandbox with
                                    | SessionOwned -> return routes, (fun () -> resolveGitHubToken owner)
                                    | RepoOwned repo ->
                                        match CredentialFor.person owner with
                                        | None -> return [], (fun () -> async { return None })
                                        | Some person ->
                                            let! granted = repoTrusts.Granted (RepoTrust.ownerOf person) repo routes
                                            return
                                                routes |> List.filter (fun route -> GrantedRoutes.allows route granted),
                                                (fun () -> resolveOwnGitHubToken (GrantedRoutes.owner granted))
                                }
                            // By `git`: the loan its git carries on every request to the
                            // gateway, answered there with the credential of the block's act —
                            // and the commit identity behind that same credential. The push a
                            // loan is spent on is written to the log by the block's author,
                            // which is how the person whose credential it was finds out.
                            let! git =
                                async {
                                    if not (List.contains ConnectionRoute.Git routes) then
                                        return BlockEnv.none
                                    else
                                        let! identity = identityFor owner
                                        match GitHubAccess.gitDoor (sandboxBackend sandbox) (gatewayDoorFor sandbox) with
                                        | None -> return identity
                                        | Some door ->
                                            let secret =
                                                gitGateway.Lend
                                                    (GitGateway.Routed.Sandbox sandbox)
                                                    (GitGateway.Borrower.Terminal terminal)
                                                    { Owner = owner
                                                      Resolve = resolve
                                                      Refused = fun () -> reportGitHubNetworkFailure owner "the git gateway was answered 401"
                                                      Spent =
                                                        fun repo ->
                                                            async {
                                                                let! _ =
                                                                    log.Append
                                                                        (Authority.author authority)
                                                                        (SessionEvent.GitCredentialSpent
                                                                            { GitCredentialSpent.MessageId =
                                                                                MessageId.create (string (System.Guid.NewGuid ()))
                                                                                |> Result.defaultWith failwith
                                                                              Sandbox = sandbox
                                                                              Terminal = terminal
                                                                              Block = Some block
                                                                              Owner = owner
                                                                              Repo = repo
                                                                              Actor = Authority.author authority })
                                                                return ()
                                                            } }
                                            return { identity with GitConfig = Some (GitGateway.loanConfig door secret) }
                                }
                            // By `api`: the API's stand-in, lent to the same act as the push,
                            // so a block's `gh` and its `git push` spend one person's
                            // credential — in the variables something bound it in, and no others.
                            let api =
                                if not (List.contains ConnectionRoute.Api routes) then BlockEnv.none
                                else
                                    CredentialProxy.lend
                                        credentialProxy
                                        GitHubAccess.route
                                        lentInto
                                        terminal
                                        { CredentialProxy.Lender.Owner = owner
                                          CredentialProxy.Lender.Resolve = resolve
                                          CredentialProxy.Lender.Refused =
                                            fun () -> reportGitHubNetworkFailure owner "the credential proxy was answered 401" }
                            return BlockEnv.merge git api
                        }
                Retire =
                    fun terminal ->
                        gitGateway.Retire (GitGateway.Borrower.Terminal terminal)
                        credentialProxy.Retire terminal } ]
        let! host = Host.startFull clock runAgent summarize ownConnectionsOf skillsOfRepo (Some (makeSandboxes forwardableCredentials (CredentialProxy.provider credentialProxy sandboxBackend doorFor))) (secretsCapabilitiesFor sessionId) (Some log) (Some docStore) (Some transcriptStore) reportName reportActivity agentReport telemetry.Emit subscribeNotifications mcpServers connectionRoutes sessionId auth sessionMount managerOrigin ephemeralStorage port
        // The Host built the sandbox registry (it owns the log), so the cell the turn
        // capabilities and the `work_sandboxes` query read is filled here — before the
        // readiness line, and therefore before any turn or any browser can ask.
        workSandboxes <- host.Sandboxes
        // The entries of the last process, then the door of this one. An entry is a command
        // that a program on the host runs in a sandbox, and the process that held the old
        // ones is gone. The door opens before the first announcement, which names it.
        let recordEntry (event: SessionEvent) : Async<unit> =
            async {
                let! _ = log.Append ActorRef.Session event
                return ()
            }
        let! written = log.Read None System.Int32.MaxValue
        do! EntryDoor.closeLeftOpen (written.Events |> List.map (fun envelope -> envelope.Event)) recordEntry
        match doorSocket with
        | None -> ()
        | Some socket ->
            let config : EntryDoor.Config =
                { SocketPath = socket
                  Limit = EntryDoor.entryLimit
                  Policy = entryPolicy
                  SpawnIn = EntryDoor.spawnIn (fun () -> workSandboxes)
                  Record = recordEntry
                  MintEntry =
                    fun () -> EntryId.create (string (System.Guid.NewGuid ())) |> Result.defaultWith failwith }
            match! EntryDoor.start config with
            | Error reason -> failwith reason
            | Ok door ->
                doorListensAt <- Some door.ListensAt
                // The socket goes with the process. A stop calls `closeDoor` before the
                // session sends itself the signal: a process that a signal ends does not
                // run its `exit` listeners, and the socket of each stopped session stayed
                // in the directory of the operator. The `exit` listener is for each other
                // end.
                closeDoor <- door.Close
                Fable.NodeExtras.Processes.onEnding "exit" door.Close
        // The first set, and then a look after each append. The registry stream of the
        // Manager thus shows each sandbox from boot.
        publishAnnouncements ()
        log.OnAppended (fun _ -> publishAnnouncements ()) |> ignore
        terminals <- host.Terminals
        files <- host.Files
        wakeAgent.Value <- host.Wake
        settleOfflineAsks host.Wake
        // Composed here rather than in the Host, because the artifacts directory is this
        // module's fact (`artifactsDir`, beside `reposDir`) and the Host is given a sandbox
        // registry rather than the layout under it. Everything else it needs is the Host's,
        // read from what it just handed back.
        artifacts <-
            Artifacts.create
                log
                artifactsDir
                stagedDir
                host.Drain
                host.Sandboxes.EnvironmentFor
                // The store as each sandbox sees it: the bind mount's target under docker, the
                // directory itself otherwise — the same answer `withSessionShares` mounts by,
                // so what the copy writes to is where this side then looks. By the SANDBOX,
                // whose own backend decides it (`artifactsVisibleTo`), and not by this
                // module's configured one: a repo's container is a container whatever
                // `default` runs under, and answering with the host path for one told it to
                // copy the bytes somewhere only the container could see.
                (Sandboxes.artifactsVisibleTo backendOf artifactsDir)
                (fun sandbox ->
                    ShellProfileProjection.workingDirectory sandbox (terminals.Profiles ()) |> Option.map RootPath.value)
                TerminalShell.posix
        host.ObserveRequests (Telemetry.traceRequest telemetry.Tracer sessionMount)
        host.SetStaging artifacts.Staging
        terminalCommands <- host.TerminalCommands
        repoSandboxes <-
            RepoSandboxes.create
                (fun () -> reposService)
                repoTrusts
                (fun person -> ConnectionStatusList.present connectionStatus person)
                (fun () -> workSandboxes)
                (Sandboxes.checkoutAt reposDir)
                host.RunGated
                terminals.Declare
                log
                // What a checkout asks for, as the backend each of its sandboxes runs on will
                // actually grant it. That backend is the one its body names — a container is
                // docker's, and a sandbox on the host's own userland is the operator's
                // choice for one — and the backends do not scope the same things, so judging
                // an ask against the session's configured one accepted asks docker cannot
                // grant and refused ones it can.
                //
                // The no-profile case goes through `grantsFor` so the sentence a repo gets
                // for selecting a name on a host that declares nothing is written once. It
                // cannot succeed — a non-empty selection with no profile is exactly what that
                // refusal is for — and `capabilitiesOn` has already answered the empty one.
                (fun repo ->
                    RepoSandboxes.capabilitiesOf
                        (fun body ->
                            Sandboxes.limitsHere (
                                SandboxRuntime.scopedBackend workBackend repoHostBackend (RepoOwned repo) (SandboxBody.runtime body)
                            ))
                        GitHubConnection.connectionName
                        (fun uses wants ->
                            match resourceProfile with
                            | None -> grantsFor uses wants |> Result.map (fun _ -> ResourceClosure.empty)
                            | Some file ->
                                ResourceProfile.resolve
                                    file.Resources
                                    (ResourceProfile.selected file.Resources uses wants)))
        // How each gated command is carried out, handed to the gate the Host owns. Here —
        // and not closed over a turn — because the table is built from the services, and the
        // services are composed here.
        host.SetCommandDispatch (Commands.dispatch commandServices)
        // Consent reaches the fold that knows what each repo asks for.
        host.SetTrustRepo (fun person repo shown ticked -> repoSandboxes.Trust person repo shown ticked)
        // A person's first repo goes through the same gate the agent's `add_repo` does.
        host.SetLaunchRepo (Commands.launchRepo telemetry.Tracer commandServices host.RunGated host.ResumeGated)
        // The declared servers connect LAST, after the query registry exists and the Host is
        // up: applying the set rebuilds a registry and invalidates a query, and both of those
        // have to be there first.
        //
        // Fire-and-forget: a handshake is a network round trip. A turn that begins
        // mid-handshake gets the registry as it stood — without the new server, never a
        // half-built one — and the tools appear on the next turn, which is what the
        // invalidation below tells the panel too.
        let note (name: McpServerName) (make: McpServerNoted -> SessionEvent) =
            async {
                match MessageId.create (string (System.Guid.NewGuid ())) with
                | Error _ -> return ()
                | Ok messageId ->
                    // `ActorRef.System`, because nobody in the session did this.
                    let! _ = log.Append ActorRef.System (make { MessageId = messageId; Name = name })
                    return ()
            }
        Async.StartImmediate (
            async {
                // Run even when the profile names none, so a server the operator removed is
                // still announced as gone. The delta is computed against the LOG — what this
                // session was last TOLD it had — so a plain restart emits nothing, and only a
                // profile that changed between boots is loud. Read before applying: `Apply`
                // is the slow part and the log does not move while it runs.
                let! page = log.Read None System.Int32.MaxValue
                let announced = McpNotes.announced (page.Events |> List.map (fun e -> e.Event))
                let gained, lost = McpNotes.delta announced mcpDeclared
                do! mcpServers.Apply mcpDeclared
                for name in gained do
                    do! note name SessionEvent.McpServerAvailable
                for name in lost do
                    do! note name SessionEvent.McpServerUnavailable
                queryRegistry.Invalidate McpClient.queryName
            })
        match mcpDeclared.Servers with
        | [] -> ()
        | _ ->
            // ...and keep asking. The profile says WHICH servers this session has; only
            // asking them says what they can do right now. A provider that starts after the
            // session, restarts, or grows tools as a device is plugged in is invisible
            // otherwise.
            Clock.every clock McpClient.PollInterval (fun () ->
                Async.StartImmediate (
                    async {
                        let! moved = mcpServers.Poll ()
                        if moved then queryRegistry.Invalidate McpClient.queryName
                    }))
            |> ignore
        // The watches this session already had, rebuilt from its own log — the baseline
        // included, so the first poll after a restart re-announces nothing and a change
        // that happened while the process was down still lands.
        Async.StartImmediate (
            async {
                let! page = log.Read None System.Int32.MaxValue
                let projection =
                    page.Events
                    |> List.fold PrWatchesProjection.applyEvent PrWatchesProjection.empty
                reconcileWatches projection.Watches
                queryRegistry.Invalidate PrWatches.queryName
            })
        // What a look that moved something owes — whichever driver ran it. A transition
        // recorded here landed behind no block and no turn, so nothing else would notice
        // it; the debt is in the log regardless, and this is promptness. Lifted out of the
        // timer so a PUSHED transition and a polled one are indistinguishable downstream by
        // construction rather than by two callers remembering to agree.
        let settle (moved: bool) =
            // Every look, moved or not: a head commit can move without anything the query
            // announces moving, and the doorbell for its checks has to follow it.
            prWakes.Apply (prWatchers.Rows ())
            if moved then
                queryRegistry.Invalidate PrWatches.queryName
                publishStatus ()
                host.Wake ()
        // A delivery the Manager forwarded says LOOK, and says it about a repo this session
        // reads off its own subscription record rather than out of the body. The poll is
        // still what produces every fact.
        host.SetNotificationHandler (fun notification ->
            match notification with
            | WebhookDelivered (subscription, _, _, _) ->
                match prHooks.RepoOf subscription with
                | Some repo ->
                    Async.StartImmediate (
                        async {
                            let! moved = prWatchers.Poke repo
                            settle moved
                        })
                // A subscription this session does not hold: it was dropped between the
                // Manager matching and the delivery arriving. Nothing to look at.
                | None -> ())
        // ...and keep asking, because a delivery is an accelerator and not a guarantee:
        // where no hook is configured, or one is missed, the interval is the whole answer.
        // The first look is at once: after a stop it is the catch-up — every watch compared
        // against what the log last recorded — and there is nothing to wait an interval for.
        Clock.everyFromNow clock PrWatches.TickInterval (fun () ->
            Async.StartImmediate (
                async {
                    let! moved = prWatchers.Poll ()
                    settle moved
                }))
        |> ignore
        // Register this launch's OAuth client with the Manager — HERE, after listen
        // (the redirect URI needs the OS-assigned port) and BEFORE the readiness line
        // (readiness implies the login surface works). A session that cannot register
        // cannot authorize users, so failure is fatal, never a half-open session.
        match controlChannel, auth with
        | Some (url, secret), Some auth ->
            // The address is the configured public one, inherited from
            // the Manager's env: behind a proxy the browser must land on a reachable
            // callback. Loopback when unset (the RFC 8252 default).
            let redirectUri =
                sprintf "%s/callback" (PublicAccess.sessionAddress sessionId host.Port publicAccess).Url
            match! ControlClient.registerClient url secret redirectUri with
            | Error e ->
                eprintfn "client registration with the manager failed: %s" e
                Interop.exit 1
            | Ok registration ->
                match! auth.Configure registration.Issuer registration.ClientId registration.ClientSecret redirectUri with
                | Error e ->
                    eprintfn "%s" e
                    Interop.exit 1
                | Ok () -> ()
        | _ -> ()
        // A session that stops takes its sandboxes down, and then ships its telemetry.
        // `host.Stop` is where a sandbox ends ("Sandbox lifetime = session lifetime").
        // Before this, no session process called it. A stop ended the process, and each
        // container and the session's docker network stayed on the daemon. A daemon has
        // about 30 subnets for bridge networks. After about 30 sessions, no session could
        // make its network, and no container sandbox started.
        //
        // `Stop` takes the sandboxes down before it closes the connections. So the
        // deadline cuts the sandboxes short only when the daemon itself is slow.
        // Once only: the Manager's death and its signal can arrive together.
        let ending = ref false
        let endThen (finish: unit -> unit) : unit =
            if not ending.Value then
                ending.Value <- true
                Async.StartImmediate (
                    async {
                        do! within hostStopDeadline (host.Stop ())
                        do! Telemetry.shutdownWithin clock Telemetry.shutdownDeadline telemetry
                        closeDoor ()
                        finish ()
                    })
        // Sessions never outlive their Manager: spawned under the guard, the Manager's
        // death closes our stdin (the kernel does this even on SIGKILL) and we exit.
        if launch.ParentGuard then
            onStdinClosed (fun () -> endThen (fun () -> Interop.exit 0))
        // The Manager stops a session with SIGTERM. The session then sends itself the
        // same signal with nothing listening for it, so the Manager reads a process that
        // the signal stopped (`Telemetry.endOnSignal` says why).
        [ "SIGTERM"; "SIGINT" ]
        |> List.iter (fun signal ->
            Fable.NodeExtras.Processes.onceSignalled signal (fun () ->
                endThen (fun () -> Fable.NodeExtras.Processes.signalSelf signal)))
        // The boot, timed in its two parts at the moment it is over. Only a boot that got
        // here is recorded: one that failed is the Manager's `SessionLaunch false`.
        telemetry.Time (Telemetry.Timing.SessionBoot Telemetry.BootPhase.Load) loadedAfter
        telemetry.Time
            (Telemetry.Timing.SessionBoot Telemetry.BootPhase.Start)
            (Fable.NodeExtras.Processes.uptime () - loadedAfter)
        // The one readiness line of the spawn contract — last, so the Manager can
        // treat everything before it as logs and everything after as a live session.
        // `version` lets the Manager notice it just launched a session from a different
        // release; a Manager old enough not to read the field simply ignores it.
        printfn "%s" (ReadyLine.encode { Port = host.Port; Version = Some Version.current })
        // The first fold (Plan 27) — AFTER readiness, and fire-and-forget, for the same
        // reason the MCP handshake is: a declaration can be a container to pull, and a boot
        // that waited for one would look to the Manager like a session that failed to
        // start. Nobody triggered this one, so it runs on nothing's authority; what it made
        // of each file is the `repo_config` query's answer, live from the moment it lands.
        //
        // Then once more for everyone already here. The connection stream opened before
        // the fold existed, so whoever verified into this launch while the Host was
        // starting arrived to nothing listening — a relaunch after an idle stop is exactly
        // that person, and their `forward:` sandboxes stayed down until a repo verb
        // happened to run. Read off the same frame the stream keeps, so the two cannot
        // disagree about who is here.
        Async.StartImmediate (
            foldFor
                (fun _ -> FoldCause.Booted host.Boot)
                (List.distinct (CredentialFor.Deployment :: ConnectionStatusList.arrivals Map.empty connectionStatus)))
    })
