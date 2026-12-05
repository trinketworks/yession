module Yession.Host.Sandboxes

// The sandbox backends behind the `CreateSandbox` seam. Every decision — backend
// choice, environment assembly, policy construction — is a pure F# function here,
// unit-testable in the cheap tier; the platform calls (spawn, wire streams, kill) go
// through the binding projects — `Fable.NodeExtras`, `Fable.NodePty`,
// `Fable.SandboxRuntime`, `Fable.Dockerode` — and never decide anything.
//
// The host backend passes the policy env to the child VERBATIM: no backend ever merges
// `process.env` into a spawned command again — that merge (the old Manager-side
// LocalProcessBackend) is exactly how `ANTHROPIC_API_KEY` leaked into every
// agent-issued command.

open System

open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Fable.SandboxRuntime
open Node.ChildProcess
#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif
open Yession.Domain
open Yession.Domain.Content
open Yession.Domain.Sandboxes

/// Abbreviated rather than opened: the SDK's `SpawnOptions` and `Fable.NodeExtras`' are two
/// unrelated types wearing one name, and a file that opened both would be deciding which it
/// meant by the order of its `open`s.
module Sdk = Fable.ClaudeAgentSdk

// --- Pure policy assembly ----------------------------------------------------------------

/// The variables a host-backend command may inherit from the Session's own
/// environment: what a shell needs to resolve and run programs, and nothing that
/// authenticates anything. An allowlist, so a variable is shared by decision, never by
/// default.
let hostBaselineNames : string list =
    [ "PATH"; "HOME"; "TMPDIR"; "TMP"; "TEMP"; "LANG"; "LC_ALL"; "LC_CTYPE"; "TZ"; "USER"; "LOGNAME"; "SHELL" ]

/// Filter an ambient environment down to the host baseline.
let hostBaseline (ambient: Map<string, string>) : Map<string, string> =
    ambient |> Map.filter (fun name _ -> List.contains name hostBaselineNames)

/// Right-biased merge: `overrides` win over `baseline`.
let mergeEnv (baseline: Map<string, string>) (overrides: Map<string, string>) : Map<string, string> =
    overrides |> Map.fold (fun acc key value -> Map.add key value acc) baseline

/// The host/srt pty's shell reads its input through readline (its interactive `/bin/sh -i` is
/// bash on macOS), and readline in a non-UTF-8 locale is byte-oriented with `convert-meta` on:
/// each high byte of a multibyte character an agent TYPES — an em-dash is `E2 80 94` — arrives
/// as `ESC` + a 7-bit char and fires a Meta keybinding (`M-b` backward-word, …) that moves the
/// cursor and displaces the line before the shell parses it, so `text — split` is submitted as
/// `splittext`. The docker baseline already floors this (its image ships no locale at all); the
/// host inherits the operator's, which is one of three cases. A UTF-8 locale is KEPT — the
/// operator's `de_DE.UTF-8` is theirs to have. An ABSENT one is seeded to `C.UTF-8` (the
/// observed fault: a Mac with `LANG`/`LC_*` all unset). A NON-UTF-8 one (`C`, `POSIX`, empty) is
/// DROPPED rather than floored under, because in glibc `LC_ALL`/`LC_CTYPE` outrank `LANG`, so a
/// floor beneath an inherited `LC_ALL=C` would never reach readline — removing every non-UTF-8
/// locale var is what leaves the floor, or a surviving UTF-8 one, in charge.
let localeForReadline (env: Map<string, string>) : Map<string, string> =
    let localeVars = [ "LANG"; "LC_ALL"; "LC_CTYPE" ]
    let isUtf8 (value: string) =
        let v = value.ToLowerInvariant ()
        v.Contains "utf-8" || v.Contains "utf8"
    let kept = env |> Map.filter (fun name value -> not (List.contains name localeVars) || isUtf8 value)
    if localeVars |> List.exists (fun name -> Map.containsKey name kept) then kept
    else Map.add "LANG" "C.UTF-8" kept

/// Append git config entries to an environment, in git's own env spelling
/// (`GIT_CONFIG_COUNT` + `GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n`).
///
/// Appended, never set: the count is one variable shared by everything that wants git to
/// know something, and the docker baseline already spends slot 0 on `safe.directory`. A
/// second contributor writing the trio as a plain env override replaced that slot with its
/// own — so every checkout the session mounts went back to "dubious ownership" the moment a
/// credential was forwarded. Reading the count first is what lets two contributors coexist
/// without either knowing about the other.
let withGitConfig (entries: (string * string) list) (env: Map<string, string>) : Map<string, string> =
    let existing =
        match Map.tryFind "GIT_CONFIG_COUNT" env |> Option.bind (fun raw -> match Int32.TryParse raw with | true, n when n >= 0 -> Some n | _ -> None) with
        | Some n -> n
        | None -> 0
    entries
    |> List.indexed
    |> List.fold
        (fun acc (i, (key, value)) ->
            acc
            |> Map.add (sprintf "GIT_CONFIG_KEY_%d" (existing + i)) key
            |> Map.add (sprintf "GIT_CONFIG_VALUE_%d" (existing + i)) value)
        env
    |> Map.add "GIT_CONFIG_COUNT" (string (existing + List.length entries))

/// Resolve the spec's environment variables: plain values verbatim, secret references
/// through the injected resolver. Called fresh at every sandbox (re)creation — the
/// resolved plaintext goes into the policy env and nowhere else.
/// A declaration's variables, as far as the session can settle them: every plain value and
/// resolved secret, and apart from them the templates only a backend can resolve.
[<RequireQualifiedAccess>]
type ResolvedVariables =
    { Settled : Map<string, string>
      Derived : Map<string, EnvTemplate> }

let resolveVariables
    (resolveSecret: SecretName -> Async<Result<string, string>>)
    (variables: Map<string, EnvironmentVariableRef>)
    : Async<Result<ResolvedVariables, string>> =
    let rec walk (settled: Map<string, string>) (derived: Map<string, EnvTemplate>) entries =
        async {
            match entries with
            | [] -> return Ok { ResolvedVariables.Settled = settled; ResolvedVariables.Derived = derived }
            | (name, PlainValue value) :: rest -> return! walk (Map.add name value settled) derived rest
            | (name, Derived template) :: rest -> return! walk settled (Map.add name template derived) rest
            // Not the sandbox's to hold: lent to each command instead (`WorkSandboxes`).
            | (_, Lent _) :: rest -> return! walk settled derived rest
            | (name, SecretRef secret) :: rest ->
                match! resolveSecret secret with
                | Error e -> return Error (sprintf "%s: %s" (SecretName.value secret) e)
                | Ok value -> return! walk (Map.add name value settled) derived rest
        }
    walk Map.empty Map.empty (Map.toList variables)

/// What a sandbox's processes are given: its policy's environment, with each template it
/// carries resolved over what lies beneath it — `image` (a container image's own `ENV`,
/// empty for a backend with no image) under everything the policy settled. The one place a
/// template becomes a value, so the three backends cannot resolve one three ways.
///
/// What lies beneath a name is what the sandbox has for that name without the template.
/// The policy can hold a value for the name of a template: the baseline's `PATH`, or a
/// variable that a resource granted. That value is beneath the template, over the image's.
/// This function once took each templated name out of the policy's side. On a backend
/// with no image, `PATH: /opt/tools:${env.PATH}` then lost the `PATH` of the baseline and
/// of each granted executable.
let environment (image: Map<string, string>) (policy: SandboxPolicy) : Map<string, string> =
    let beneath = mergeEnv image policy.Env
    mergeEnv policy.Env (EnvTemplate.resolveAll beneath policy.Derived)

/// Assemble a sandbox policy for the configured backend. Host (and srt) sandboxes get
/// the baseline allowlist under the spec's variables; a docker image supplies its own
/// base environment, so only the spec's variables inject there.
/// The domains the WORK sandbox may reach, as configured. `None` is unrestricted, which
/// is what the unconfining backends are and all srt can honestly report for them; srt
/// itself has no unrestricted mode, so a confined sandbox always carries a list —
/// `YESSION_SESSION_WORK_NET` (comma- or space-separated), the counterpart of the agent's
/// `agent.network.allow` in the operator profile.
///
/// Empty where the operator named none, and deliberately so: what hosts an agent's
/// commands legitimately need is not something this code can guess, and egress is the
/// side to fail closed on.
/// One operator statement, comma- or space-separated. Absent and empty are the same list,
/// which is what makes an unset variable and a blank one impossible to tell apart on
/// purpose: neither says anything.
let private listFrom (raw: string option) : string list =
    raw
    |> Option.map (fun text ->
        text.Split ([| ','; ' '; '\t'; '\n' |])
        |> Array.map (fun entry -> entry.Trim ())
        |> Array.filter (fun entry -> entry <> "")
        |> List.ofArray)
    |> Option.defaultValue []

/// Where a session's workspaces and its checkouts sit under its data directory.
///
/// One module because these are not independent facts. A terminal starts in the
/// workspace, so a checkout that is not under it is a checkout nobody sees without being
/// told its absolute path first — and an agent told to find one spends the turn looking.
/// Computed apart, in the composition root, they drifted into siblings: `ls` in
/// a fresh terminal showed an empty directory while the clones sat next door.
module SessionLayout =

    /// The workspace a host-family sandbox works in. `default` keeps the session's own
    /// `workspace` path, so nothing about an existing session changes; a named one gets
    /// its own, because two sandboxes exist precisely so that what happens in one does
    /// not happen in the other.
    let workspaceFor (dataDir: string) (sandbox: SandboxRef) : string =
        if sandbox = SandboxRef.defaultRef then sprintf "%s/workspace" dataDir
        else sprintf "%s/sandboxes/%s/workspace" dataDir (SandboxRef.slug sandbox)

    /// A work sandbox's own HOME, beside its workspace.
    ///
    /// Every toolchain keeps state under `$HOME` — dotnet a CLI home, npm a cache, uv and
    /// cargo their own — and a sandbox that inherits the operator's cannot write a byte of
    /// it. That is worse than having none: a tool with no HOME falls back, a tool with a
    /// HOME it cannot touch fails. dotnet reports it as "The user's home directory could not
    /// be determined."
    ///
    /// Not a new idea here — `agentHome` below has given the agent CLI exactly this since
    /// Plan 08, for exactly this reason. This is the same arrangement for the sandboxes a
    /// person's commands run in, and it is `workspaceFor`'s shape so the two cannot drift:
    /// `default` keeps the session's own directory, a named one gets its own.
    let homeFor (dataDir: string) (sandbox: SandboxRef) : string =
        if sandbox = SandboxRef.defaultRef then sprintf "%s/home" dataDir
        else sprintf "%s/sandboxes/%s/home" dataDir (SandboxRef.slug sandbox)

    /// The directories that a new home on `platform` has, as paths in the home.
    ///
    /// A program makes most of what it keeps in a home. It does not make what the system
    /// makes for each account, and a home that this session made has none of that. On a Mac
    /// that is `Library/Application Support`, where Foundation puts the data of a program.
    /// .NET answers with an empty path when that directory does not exist
    /// (`Environment.GetFolderPath`). Measured in a seatbelt sandbox: the .NET Android build
    /// joined its own directory to the empty path, and wrote its debug key into the checkout.
    ///
    /// Add a directory when you see a tool that takes it as given. A home off a Mac has
    /// none yet: nobody measured a tool there.
    let homeDirectories (platform: Node.Base.Platform) : string list =
        if platform = Node.Base.Platform.Darwin then [ "Library/Application Support" ] else []

    /// Make a sandbox's home, and put in it whatever the sandbox asked to find there.
    ///
    /// ONE verb, because a caller that made the directory and forgot the seeding would
    /// leave a sandbox whose toolchain fails on first use in a way nothing here explains —
    /// which is the whole failure this exists to prevent. `prepareTmpDir` above is the same
    /// shape for the same reason.
    ///
    /// Seeds are written only where nothing is already there. A home outlives a sandbox
    /// restart, so a tool that has since written its own version of one of these files owns
    /// it: overwriting on every start would silently undo work the sandbox did, and a seed
    /// is a starting point rather than a policy.
    ///
    /// `HomePath` has already refused anything that could land outside the home, so there
    /// is no second check here — one rule, in the type, reachable by the cheap tier.
    ///
    /// The platform is an argument for the reason `limitsFor`'s is. `prepareHomeHere` gives
    /// it the host's.
    let prepareHome (platform: Node.Base.Platform) (home: string) (files: Map<HomePath, string>) : unit =
        Fs.ensureDir home
        for directory in homeDirectories platform do
            Fs.ensureDir (sprintf "%s/%s" (home.TrimEnd '/') directory)
        for KeyValue (path, content) in files do
            let target = sprintf "%s/%s" (home.TrimEnd '/') (HomePath.value path)
            if not (Fs.exists target) then Fs.writeTextAtomic target content

    /// The session's repos directory, INSIDE the workspace a terminal opens in. One
    /// directory for the whole session — the git verbs clone into it, every work sandbox
    /// reads and builds it — so a NAMED sandbox reaches it at this same absolute path,
    /// carried as a write path rather than as a child of its own workspace.
    let reposDir (dataDir: string) : string =
        sprintf "%s/repos" (workspaceFor dataDir SandboxRef.defaultRef)

    /// The session's CONTENT root: everything the side pane can be asked to show, and what a
    /// `file:///` reference is relative to (`ContentRef`).
    ///
    /// It is the default sandbox's workspace — the directory `repos` already sits in — rather
    /// than a new place of its own. That is the whole reason artifacts need no second address
    /// space: `repos/owner/name/src/A.fs` and `artifacts/chart.png/0000-7f2a91` are two paths
    /// under one root, so showing a repo file later is this same route with a different first
    /// segment.
    let contentDir (dataDir: string) : string = workspaceFor dataDir SandboxRef.defaultRef

    /// Where the artifacts an agent has shared are kept, on THIS filesystem: one directory per
    /// name, one file per version (`ArtifactRef`). Under the content root, so the path a chip
    /// links to and the path on disk are the same string with the root cut off.
    let artifactsDir (dataDir: string) : string =
        sprintf "%s/%s" (contentDir dataDir) ArtifactRef.root

    /// Make it, and answer with it — the shape `prepareReposDir` has, for the same reason: a
    /// caller that had to remember to create it first is a caller that can share into a
    /// directory that is not there.
    let prepareArtifactsDir (dataDir: string) : string =
        let dir = artifactsDir dataDir
        Fs.ensureDir dir
        dir

    /// Where files attached to unsent messages wait (`StagedAttachments`): in the session's
    /// data directory and NOT under the content root, so no route serves them and no sandbox
    /// is given them. Made here, for `prepareArtifactsDir`'s reason.
    let prepareStagedDir (dataDir: string) : string =
        let dir = sprintf "%s/staged" dataDir
        Fs.ensureDir dir
        dir

    /// What the SESSION gives a sandbox of its own filesystem, and what it leaves to the
    /// backend.
    ///
    /// Three facts in one answer for the reason this module exists at all: they are decided
    /// by the same thing — which backend this sandbox runs on — so a caller deciding them
    /// one at a time is a caller that can decide two of them one way and the third the
    /// other, and nothing here would say so.
    type Contribution =
        { /// What this sandbox is called, which is what it is told it is called.
          ///
          /// Here rather than as a parameter beside the paths, because it is the same fact
          /// they are all derived FROM: a contribution is what the session gives one
          /// sandbox, and the name it answers to is part of that. A caller holding the name
          /// separately could hand one sandbox's paths another's name, and nothing would
          /// report it.
          Name : SandboxName
          /// Where a terminal in this sandbox starts.
          Workspace : string option
          /// The session's checkouts, reachable at this absolute path.
          SharedRepos : string option
          /// The session's artifacts store, reachable at this absolute path, which a
          /// `share_artifact` from this sandbox copies into.
          ///
          /// A write path of its own, as `SharedRepos` is, and for the same reason: the
          /// DEFAULT sandbox's workspace contains it, a named one's does not, and seatbelt
          /// refused a share out of a named sandbox at `mkdir` — "Operation not permitted" —
          /// because nothing named the store as writable.
          SharedArtifacts : string option
          /// The sandbox's own HOME, which it may write.
          Home : string option }

    /// A composition with no session directories to give: the in-process Manager, and the
    /// test harnesses that stand in for one. Not the same statement as the docker arm
    /// below, which is a sandbox whose backend brings its own — this is having none.
    ///
    /// It still NAMES the sandbox, because a command running here is running in one: what
    /// this composition lacks is directories, not an identity.
    let nothing (sandbox: SandboxRef) : Contribution =
        { Name = SandboxRef.name sandbox
          Workspace = None
          SharedRepos = None
          SharedArtifacts = None
          Home = None }

    /// The contribution `backend` takes, for the sandbox `sandbox` names.
    ///
    /// The host family works in directories this session makes and owns. A CONTAINER
    /// brings its own filesystem — the image has a home, the spec's `workdir` says where a
    /// terminal starts, and the checkouts arrive as a bind mount (`withSessionShares`)
    /// rather than as a host path it could not reach anyway — so the session contributes
    /// none of the three, and that is said once here instead of three times wherever a
    /// sandbox is composed.
    ///
    /// It DERIVES the repos directory rather than accepting one, which is the difference
    /// between a rule and a convention: a caller holding its own `reposDir` could hand this
    /// a different one, and a sandbox pointed at checkouts nobody else can see fails in a
    /// way that reads as an empty repo list.
    let forSandbox (dataDir: string) (backend: SandboxBackend) (sandbox: SandboxRef) : Contribution =
        match backend with
        | HostBackend
        | SrtBackend
        | SeatbeltBackend ->
            { Name = SandboxRef.name sandbox
              Workspace = Some (workspaceFor dataDir sandbox)
              SharedRepos = Some (reposDir dataDir)
              SharedArtifacts = Some (artifactsDir dataDir)
              Home = Some (homeFor dataDir sandbox) }
        | DockerBackend -> nothing sandbox

    /// The agent CLI's per-session scratch HOME. The CLI writes `~/.claude` state, which
    /// lives — and dies — with the session's data directory rather than the real HOME.
    /// Here with the other paths derived from a data dir, so the layout has one owner.
    let agentHome (dataDir: string) : string = sprintf "%s/agent-home" dataDir

    /// The session's temporary directory, prepared and ANNOUNCED to srt.
    ///
    /// One verb, because the three things it does are one decision seen three ways and a
    /// caller that did two of them would leave a sandbox pointed at a directory nothing
    /// allows. srt reads `CLAUDE_CODE_TMPDIR` from THIS process at wrap time and bakes the
    /// result into the child's `TMPDIR`, so the path srt will use and the path the policy
    /// allows have to be settled together or not at all.
    ///
    /// Canonical, for the reason `OperatorResources` refuses a path that is not: srt's own
    /// default is `/tmp/claude`, `/tmp` is a symlink on macOS, and a sandbox holding exactly
    /// that write path is denied it — measured, `W DENY /tmp/claude` in a sandbox whose
    /// policy named it. The same fault, arriving through a path this code writes rather than
    /// one an operator did.
    ///
    /// Under the session's data directory rather than a shared `/tmp/claude`, which is the
    /// second thing wrong with the default: every session on a host shared one temp
    /// directory, so a name one of them chose was a name the others could read and collide
    /// with. Per PROCESS, not per sandbox — srt reads this once from the process env, and
    /// mutating it per wrap is a race — so both sandboxes of one session share it, and that
    /// is said out loud rather than implied by a path that looks per-sandbox.
    let prepareTmpDir (dataDir: string) : string =
        let path = sprintf "%s/tmp" dataDir
        Fs.ensureDir path
        let settled = Fs.canonical path |> Option.defaultValue path
        Interop.setEnv "CLAUDE_CODE_TMPDIR" settled
        settled

    /// Where the sandbox's temporary files go, read from the same place srt reads it.
    ///
    /// Not a copy of the decision — the decision is `prepareTmpDir` above, which is what puts
    /// the value there. This asks what it settled on, so the three readers of it (the write
    /// list, the sandbox's own `TMPDIR`, and the child srt wraps) cannot become three
    /// answers. They already did once: the policy inherited the MANAGER's `/tmp` as `TMPDIR`,
    /// srt overrode the child to the session's own, and the two disagreed silently until a
    /// start-up check asked whether the policy's `TMPDIR` was writable and it was not.
    ///
    /// The fallback is srt's own, for a process that never prepared one (a test building a
    /// policy directly). It is what srt would use in that case, so they still agree.
    let tmpDir () : string = Interop.envOr "CLAUDE_CODE_TMPDIR" "/tmp/claude"

    /// Where the credential proxy's trust bundle is written, the directory made — canonical,
    /// because a container's bind of it names the path as written, and on macOS the session
    /// directory can sit behind a symlink.
    let prepareTrustBundle (dataDir: string) : string =
        let directory = sprintf "%s/credential-proxy" dataDir
        Fs.ensureDir directory
        sprintf "%s/trust.pem" (Fs.canonical directory |> Option.defaultValue directory)

    /// Where a session that predates the layout above left its checkouts: beside the
    /// workspace instead of inside it.
    let legacyReposDir (dataDir: string) : string = sprintf "%s/repos" dataDir

    /// The session's repos directory, ready to be cloned into: anything a pre-layout
    /// session left adopted, the directory itself created, the path returned.
    ///
    /// One verb rather than two calls, because the order between them is load-bearing and
    /// invisible — creating the directory first is exactly what would make the adoption
    /// find a live layout and decline — and the caller that gets that wrong strands
    /// somebody's work without any of this failing.
    ///
    /// The adoption is there because a session's data directory outlives its process, which
    /// is what makes a checkout survive idle reaping and relaunch. A session cloned into
    /// before this layout relaunches with its repos at the old path; left there they are
    /// not deleted, they are INVISIBLE — the listing scans the new path, reports nothing,
    /// and the agent re-clones over work that was never committed. It declines when both
    /// paths exist, because a rename onto a non-empty directory throws and this runs at
    /// boot: a session that somehow had both would fail to start instead. Delete the
    /// adoption once no live session predates the layout.
    let prepareReposDir (dataDir: string) : string =
        let legacy = legacyReposDir dataDir
        let current = reposDir dataDir
        if legacy <> current && Fs.exists legacy && not (Fs.exists current) then
            Fs.ensureDir (workspaceFor dataDir SandboxRef.defaultRef)
            Fs.rename legacy current
        Fs.ensureDir current
        current

/// A repo's checkout: ONE absolute path, the same on the host, in an srt sandbox and inside
/// a container. Every reader names the checkout with this string, so none of them can name
/// it differently.
///
/// The host-family backends share the repos directory by path. The docker backend cannot
/// share a host path by policy, so it carries the directory as a bind mount
/// (`withSessionShares`), and binds it at this same path. It used to bind it at `/repos`,
/// which gave one checkout two addresses. Everything that writes an absolute path into a
/// checkout then broke in the other view: a git worktree made in the `dev` container
/// recorded `/repos/…` as its gitdir, the session's own git could not read it, and the
/// failed listing left the session reading no `yession.yaml` at all (session TNQDWN3T).
/// Worktrees are one case of many: submodules, `core.worktree`, tool caches, and links
/// devenv and node write all record absolute paths. One address stops the whole class.
///
/// The cost is a longer path inside a container, and that path's length counts against the
/// 104-byte unix-socket limit for a socket made under the checkout. MSBuild, for one,
/// already binds its worker sockets under `/tmp` for that reason.
let checkoutAt (reposDir: string) (repo: RepoRef) : string =
    sprintf "%s/%s" reposDir (RepoRef.relativePath repo)

/// Where the session's artifacts directory is reachable from INSIDE a work sandbox — the
/// same story as `checkoutAt` one directory over, and the reason a share needs no bytes
/// to cross this process: the sandbox copies the file into a directory the host is holding
/// open, and the host reads what landed.
///
/// Unlike the checkouts it keeps a container address of its own: nothing writes a path INTO
/// the artifacts directory that another view must read back. It is a drop box, and a copy
/// in is the whole of its use.
let artifactsVisibleAt (backend: SandboxBackend) (hostArtifactsDir: string) : string =
    match backend with
    | HostBackend
    | SrtBackend
    | SeatbeltBackend -> hostArtifactsDir
    | DockerBackend -> "/artifacts"

/// The same answer for a SANDBOX, which is the form every caller outside this module wants.
///
/// A share is copied in by the sandbox, so the path it is told to write to has to be the store
/// as THAT sandbox sees it — and which backend a sandbox runs on is not the one the session was
/// configured with: a repo's sandbox runs under the backend its body names, whatever
/// `default` runs under (`SandboxRuntime.namedBackend`). Taking the sandbox, and a way to ask
/// which backend is its, is what makes that unforgettable, because the composition root has
/// no backend of its own left to get wrong.
///
/// It is the fault this exists to prevent, and it shipped: the root answered with the SESSION's
/// backend for every sandbox, so a share out of a repo container was told to write to a
/// host-shaped path. Inside a container that path is writable, so `mkdir -p` and `cp` both
/// succeeded and the bytes landed in the container's own filesystem — a copy that reported
/// success, with nothing in the mount the store reads.
let artifactsVisibleTo (backendOf: SandboxRef -> SandboxBackend) (hostArtifactsDir: string) (sandbox: SandboxRef) : string =
    artifactsVisibleAt (backendOf sandbox) hostArtifactsDir

/// What the SESSION adds to whatever was asked for. The checkouts are the session's,
/// shared by every sandbox in it, so they are not part of anybody's ask: a repo that
/// declared its own `dev` did not decline to see the repos directory.
///
/// The docker backend cannot share a host path by policy, so it rides the spec as a
/// bind mount at the directory's own path (`checkoutAt`) — beside the named workspace
/// volume, not replacing it.
/// Host-family backends share both by write path instead (`SessionLayout.forSandbox`'s
/// `SharedRepos` and `SharedArtifacts`, which `preparePolicy` writes into the policy).
/// The runtime union makes this branch structural rather than incidental: only the
/// docker arm can name a mount, because only it has a container to mount into.
///
/// It lives HERE, beside `checkoutAt`, because the mount and the paths that answer
/// for it must name the same place — and because the dev-container suite drives this
/// exact assembly rather than a hand-kept copy of it.
/// Both of the session's shared directories in ONE verb, because they are one fact: what
/// every sandbox in this session sees of it. A caller that added the checkouts and forgot
/// the artifacts would leave `share_artifact` copying into a directory that exists only
/// inside the container — a share that reports success and shows nothing.
let withSessionShares
    (reposDir: string)
    (artifactsDir: string)
    (backend: SandboxBackend)
    (requested: EnvironmentSpec)
    : EnvironmentSpec =
    match backend with
    | DockerBackend ->
        let container =
            match requested.Runtime with
            | Container container -> container
            // No container was asked for, under a backend that is one: its defaults. A
            // host body gets here only for a session sandbox on a docker session, where
            // `forBackend` refuses it before anything is mounted.
            | Confinement
            | OnHost _ -> ContainerSpec.defaults
        { requested with
            Runtime =
                Container
                    { container with
                        Mounts =
                            container.Mounts
                            @ [ { Source = HostPath reposDir
                                  // The directory's own path, so a checkout has one
                                  // address inside the container and out (`checkoutAt`).
                                  Target = reposDir
                                  Mode = ReadWrite }
                                { Source = HostPath artifactsDir
                                  Target = artifactsVisibleAt backend artifactsDir
                                  Mode = ReadWrite } ] } }
    | HostBackend
    | SrtBackend
    | SeatbeltBackend -> requested

/// What an operator's granted leaves add to a policy.
///
/// The operator's side of the ceiling/grant split. `YESSION_SESSION_READ` was a bound AND an
/// unconditional grant, so an operator could not offer a path without forcing it on
/// everything, and a repo asking for one could never obtain it. A resource in the profile's
/// `default` is the grant half, said once, by name, and visible in the `resources` query.
///
/// Not a second policy engine: this only maps primitives onto fields a policy already has.
/// What may be granted at all was settled by the algebra before anything reached here.
let private platform () : Node.Base.Platform = Node.Api.``process``.platform

/// What each backend on this host can actually distinguish about a grant.
///
/// Here, beside the backends, because it is a statement a backend makes about ITSELF — the
/// algebra takes it and cannot invent one, which is why `HostLimits` is private to its
/// module. Wrong here is a lie the whole layer then tells accurately.
///
/// srt splits by platform, and that split IS the fault this exists for: it scopes a unix
/// socket by path on macOS, through a `network-outbound` rule on the path, and cannot on
/// Linux, where the filter is seccomp-bpf and cannot read a socket path out of user-space
/// memory. Egress it scopes on both, through its own proxy.
///
/// docker binds a socket into the container by path, so it scopes that; it filters no egress
/// at all, which until now was `AllowedDomains = None` and unsaid. Neither has a union mount,
/// which is why no backend claims `OverlayMounts` — it is in the vocabulary because it is a
/// real distinction and this host cannot make it, not because somebody might.
///
/// The host backend confines nothing, so nothing is scoped and nothing is coarsened: a policy
/// it cannot enforce is not a degradation, it is the absence of a sandbox, said elsewhere.
let limitsFor (backend: SandboxBackend) (platform: Node.Base.Platform) : HostLimits =
    match backend with
    // Every CONFINEMENT distinction and not `unlimited`: allowing everything answers a
    // question about bounds. The PROVISIONS stay out — `NamedVolumes` because the host
    // backend has no volumes to provide, and `OverlayMounts` because a union mount is
    // equally something to provide, not something to permit: claimed here, an overlay
    // grant realised as-asked and died downstream with an internal-bug sentence, where
    // unclaimed it is withheld with the one that tells the operator what to write.
    //
    // A Seatbelt rule is in: a rule only allows, and this backend allows everything.
    | HostBackend ->
        HostLimits.of' [ HostDistinction.SocketsByPath; HostDistinction.EgressByHost; HostDistinction.SeatbeltRules ]
    | SrtBackend ->
        if platform = Node.Base.Platform.Darwin then
            HostLimits.of' [ HostDistinction.SocketsByPath; HostDistinction.EgressByHost ]
        else HostLimits.of' [ HostDistinction.EgressByHost ]
    // Seatbelt names a socket's path in a rule of its own, and its egress is the same
    // filtering proxy srt's is. A Mac's backend only, so there is no platform to split on.
    // It is the one backend that writes a Seatbelt profile, so it is the one that takes a
    // rule for it. srt on a Mac writes a profile of its own, and takes none.
    | SeatbeltBackend ->
        HostLimits.of' [ HostDistinction.SocketsByPath; HostDistinction.EgressByHost; HostDistinction.SeatbeltRules ]
    // `--device` passes a device of the host into the container at its own path, and
    // `--cap-add` adds a capability to the ones that the backend always gives.
    | DockerBackend ->
        HostLimits.of'
            [ HostDistinction.SocketsByPath
              HostDistinction.NamedVolumes
              HostDistinction.Devices
              HostDistinction.KernelCapabilities ]

/// What a backend can distinguish on the host this process is running on.
///
/// The one place that asks the process what it is. `limitsFor` takes the platform as an
/// argument precisely so that every claim about it is checkable from either machine, and a
/// second caller reading `process.platform` for itself would be a second answer that only
/// ever agrees with the first on the box it was written on.
let limitsHere (backend: SandboxBackend) : HostLimits = limitsFor backend (platform ())

/// `SessionLayout.prepareHome` on the host this process runs on: the same one-place reading
/// of the platform `limitsHere` is, for the same reason.
let prepareHomeHere (home: string) (files: Map<HomePath, string>) : unit =
    SessionLayout.prepareHome (platform ()) home files

/// The name by which a sandbox on this backend, on this platform, reaches a listener bound
/// on THIS host — none when it cannot. A fact about the backend, stated by the backend, so
/// that whatever hands a sandbox a route to this process (the git gateway) asks rather than
/// guesses. The platform is an argument for the reason `limitsFor`'s is: every claim about
/// it stays checkable from either machine.
///
/// docker: `host.docker.internal`, which every container is given as an alias
/// (`DockerSandbox.hostAlias`). That is the host's loopback under Colima and Docker Desktop,
/// and the session network's gateway under a native Linux daemon — which is why a listener
/// meant for a container binds loopback at start and opens the gateway when the network is
/// made (`hostDoorsFrom`, `DockerSandbox.Network`). host: loopback, there being no boundary.
///
/// srt: a name its filtering proxy will carry. The proxy sets `NO_PROXY` over `localhost`,
/// `127.0.0.1` and every private range, so any of those is dialled DIRECTLY — into a
/// network namespace with no route on Linux, a seatbelt deny on macOS. What is left splits
/// by platform, and the split IS the fault this takes the platform for: on Linux loopback
/// is the whole of `127/8`, so `127.0.0.2` is a loopback address `NO_PROXY` does not name —
/// it goes through the proxy and the parent dials it with no resolver involved. macOS
/// configures `.1` alone on `lo0`, so `127.0.0.2` is not up; the name there is the box's own
/// hostname, which macOS resolves for itself (mDNS) and reaches the every-interface listener.
/// The macOS answer assumes the box resolves its own name; where it does not, a confined git
/// gets a proxy error naming the host, not a route.
let hostAddressFrom (hostname: string) (platform: Node.Base.Platform) (backend: SandboxBackend) : string option =
    match backend with
    | DockerBackend -> Some "host.docker.internal"
    | HostBackend -> Some "127.0.0.1"
    | SrtBackend -> if platform = Node.Base.Platform.Darwin then Some hostname else Some "127.0.0.2"
    // srt's answer on macOS, for srt's reason: the proxy is the same proxy, and a client in
    // the sandbox is told to dial the loopback directly (`SeatbeltProxy.environment`).
    | SeatbeltBackend -> Some hostname

/// `hostAddressFrom` on the host this process runs on — the same one-place reading of the
/// platform `limitsHere` is, for the same reason.
let hostAddressHere (hostname: string) (backend: SandboxBackend) : string option =
    hostAddressFrom hostname (platform ()) backend

/// Where a listener meant for this session's sandboxes binds at start, of this host's
/// `interfaceAddresses`: what `hostAddressFrom` sends each backend to, as addresses, in
/// groups that share a port (`Interop.Doors`). Loopback, which the host backend and a
/// container on a daemon in a VM reach this host by; srt's. Never every interface: a
/// listener there also answers the host's other networks, and on a native daemon every
/// container of every session, which no sandbox needs. A native daemon's session network
/// gateway is opened later, when its first container starts.
///
/// srt on Linux dials `127.0.0.2`, a door with a port of its own. On macOS it dials this
/// host's NAME, which the resolver answers with one of its interface addresses, and which one
/// is the resolver's: so every interface address `hostRouteFrom` allows is a door there, all
/// on the one port the name's URL carries. Loopback is in that group, as the name can answer
/// it, and IPv6 link-local is not, as it binds only with a zone and is never answered.
let hostDoorsFrom (platform: Node.Base.Platform) (interfaceAddresses: string list) : string list list =
    if platform = Node.Base.Platform.Darwin then
        [ "127.0.0.1"
          :: (interfaceAddresses
              |> List.filter (fun a -> not (a.StartsWith "127.") && a <> "::1" && not (a.ToLowerInvariant().StartsWith "fe80:"))) ]
    else [ [ "127.0.0.1" ]; [ "127.0.0.2" ] ]

/// `hostDoorsFrom` on this host.
let hostDoorsHere () : string list list = hostDoorsFrom (platform ()) (NetworkInterfaces.addresses ())

/// The door, of `hostDoorsFrom`'s, whose port a sandbox on this backend is told: the one its
/// name (`hostAddressFrom`) arrives at, or one in the same group. srt on Linux: `127.0.0.2`.
/// Every other: loopback. srt on macOS arrives somewhere in loopback's group. A container on
/// a daemon in a VM arrives at loopback, which the daemon forwards. A container on a native
/// daemon arrives at its network's gateway, which is opened on the first door's port, which
/// is loopback's (`Interop.Doors`).
let hostDoorAddressFrom (platform: Node.Base.Platform) (backend: SandboxBackend) : string =
    match backend with
    | SrtBackend when platform <> Node.Base.Platform.Darwin -> "127.0.0.2"
    | SrtBackend
    | SeatbeltBackend
    | DockerBackend
    | HostBackend -> "127.0.0.1"

/// How a sandbox reaches one listener on this host: the name it dials, and the port of the
/// door that name arrives at. One value, so that a URL cannot pair a name with another
/// door's port.
type HostDoor = { Host : string; Port : int }

/// The `HostDoor` of the listener whose doors answer `portAt`, for a sandbox on this backend:
/// none when the backend has no route to this host (`hostAddressFrom`), or the listener has no
/// door where it arrives.
let hostDoorFrom
    (hostname: string)
    (platform: Node.Base.Platform)
    (portAt: string -> int option)
    (backend: SandboxBackend)
    : HostDoor option =
    match hostAddressFrom hostname platform backend, portAt (hostDoorAddressFrom platform backend) with
    | Some host, Some port -> Some { Host = host; Port = port }
    | _ -> None

/// `hostDoorFrom` on the host this process runs on.
let hostDoorHere (hostname: string) (portAt: string -> int option) (backend: SandboxBackend) : HostDoor option =
    hostDoorFrom hostname (platform ()) portAt backend

/// One allowlist entry for `address` at `port`, in the form srt reads: an IPv6 literal is
/// bracketed, or its colons would be read as the port's.
let private atPort (address: string) (port: int) : string =
    if address.Contains ":" then sprintf "[%s]:%d" address port else sprintf "%s:%d" address port

/// What a sandbox's egress must allow for it to reach the listener at `door` on THIS host
/// (`hostDoorFrom`) — that listener, and nothing else on the box.
///
/// srt on macOS is the case this exists for. Its proxy resolves an allowed NAME before
/// dialling and refuses any address assigned to one of this host's own interfaces, unless
/// that address and port are themselves on the allowlist (sandbox-runtime's resolved-address
/// guard, from 0.0.77). The name macOS gives is the box's own, so it resolves to exactly such
/// an address — under Tailscale, the tailnet one — and the name alone was refused on every
/// request: a confined `git push` answered 403 by srt's own proxy, "resolved to one of this
/// host's addresses". So the name comes with each of `ownAddresses` at its port, which is the
/// carve-out srt documents for this: reaching an address by name grants nothing its literal
/// entry does not, and the literal entry is one port.
///
/// On Linux the answer is an address (`127.0.0.2`), which the guard never re-judges, and a
/// backend that is not srt has no proxy to tell; both are given the route as it is.
let hostRouteFrom
    (ownAddresses: string list)
    (platform: Node.Base.Platform)
    (backend: SandboxBackend)
    (door: HostDoor)
    : string list =
    let namedWithItsAddresses =
        atPort door.Host door.Port :: (ownAddresses |> List.map (fun address -> atPort address door.Port))
    match backend with
    | SrtBackend when platform = Node.Base.Platform.Darwin -> namedWithItsAddresses
    // The same proxy with the same guard, on the one platform this backend has.
    | SeatbeltBackend -> namedWithItsAddresses
    | _ -> [ door.Host ]

/// `hostRouteFrom` on the host this process runs on.
let hostRouteHere (ownAddresses: string list) (backend: SandboxBackend) (door: HostDoor) : string list =
    hostRouteFrom ownAddresses (platform ()) backend door

/// What one set of granted leaves comes to, each channel beside the others because they
/// are one fact read by different consumers: the host family closes path SETS over the
/// host's own spellings (`Reads`/`Writes`), the container backend materialises each
/// mount at its declared target (`Binds`, `Volumes`), and both read the rest alike.
type GrantedLeaves =
    { Reads : string list
      Writes : string list
      Domains : string list
      Sockets : string list
      Env : Map<string, string>
      Binds : ResourceMount list
      Volumes : (string * string * ResourceMountMode) list
      /// Seatbelt rules, each as the operator wrote it. The seatbelt backend reads them.
      Rules : SeatbeltAllow list
      /// Devices of the host, by path. The docker backend reads them.
      Devices : string list
      /// Capabilities of the Linux kernel. The docker backend adds them.
      LinuxCapabilities : LinuxCapability list }

let grantsFrom (leaves: ResourceLeaf list) : Result<GrantedLeaves, string> =
    let rec fold (acc: GrantedLeaves) remaining =
        match remaining with
        | [] ->
            Ok
                { acc with
                    Reads = List.rev acc.Reads
                    Writes = List.rev acc.Writes
                    Domains = List.rev acc.Domains
                    Sockets = List.rev acc.Sockets
                    Binds = List.rev acc.Binds
                    Volumes = List.rev acc.Volumes
                    Rules = List.rev acc.Rules
                    Devices = List.rev acc.Devices
                    LinuxCapabilities = List.rev acc.LinuxCapabilities }
        | leaf :: rest ->
            match leaf with
            | Mount mount ->
                match mount.Mode with
                | ResourceMountMode.Read ->
                    fold { acc with Reads = mount.From :: acc.Reads; Binds = mount :: acc.Binds } rest
                | ResourceMountMode.Write ->
                    fold { acc with Writes = mount.From :: acc.Writes; Binds = mount :: acc.Binds } rest
                // Unreachable, and deliberately not a second refusal. An overlay is WITHHELD
                // by the realisation before it gets here — `HostDistinction.OverlayMounts` is
                // a distinction no backend on this host claims — so a leaf arriving in this
                // arm means something built a policy without realising it first, which is a
                // bug in the caller and not a configuration this can explain.
                | ResourceMountMode.Overlay ->
                    Error (
                        sprintf
                            "%s reached a policy, but it was not realised against this host. An overlay is withheld, never granted."
                            mount.From)
            // Its own axis, not two file grants. Connecting to a unix socket is a
            // permission of its own — macOS wants `network-outbound` on the path — and the
            // file halves do not add up to it: measured, a sandbox holding this readable
            // and writable, with `test -S` passing, was still refused by nix with "could
            // not connect to any lix socket".
            //
            // Still read and written too, because talking to one does both, and the
            // node has to be reachable before it can be connected to.
            | Socket path ->
                fold
                    { acc with
                        Reads = path :: acc.Reads
                        Writes = path :: acc.Writes
                        Sockets = path :: acc.Sockets }
                    rest
            | Endpoint host -> fold { acc with Domains = host :: acc.Domains } rest
            | Variable (name, VariableValue.Text value) -> fold { acc with Env = Map.add name value acc.Env } rest
            // What only the session can supply is not text a policy can carry: it reaches the
            // sandbox through its declaration, provided and lent there (`SelectionGrant`).
            | Variable (_, VariableValue.Composed _)
            | Variable (_, VariableValue.Token _) -> fold acc rest
            | Exec path -> fold { acc with Reads = path :: acc.Reads } rest
            // Only the container backend can hold one — everywhere else the realisation
            // withheld it before this fold ran — so this channel is filled exactly where
            // it can be consumed.
            | Volume (name, at, mode) -> fold { acc with Volumes = (name, at, mode) :: acc.Volumes } rest
            // A connection is provisioned by the credential source that forwards it — a
            // route and a per-block loan (`WorkSandboxes`) — and puts nothing into the
            // policy of its own.
            | Connection _ -> fold acc rest
            // Only the seatbelt backend takes one. The realisation withheld it from every
            // other backend before this fold ran, as for a volume.
            | Seatbelt rule -> fold { acc with Rules = rule :: acc.Rules } rest
            // Only the container backend passes one through. The realisation withheld it
            // from every other backend before this fold ran, as for a volume.
            | Device path -> fold { acc with Devices = path :: acc.Devices } rest
            // Only the container backend adds one. The realisation withheld it from every
            // other backend before this fold ran, as for a volume.
            | Capability name -> fold { acc with LinuxCapabilities = name :: acc.LinuxCapabilities } rest
    fold
        { Reads = []
          Writes = []
          Domains = []
          Sockets = []
          Env = Map.empty
          Binds = []
          Volumes = []
          Rules = []
          Devices = []
          LinuxCapabilities = [] }
        leaves

/// The directories of granted executables, for PATH.
let grantedPath (leaves: ResourceLeaf list) : string list =
    leaves
    |> List.choose (function
        | Exec path ->
            match path.LastIndexOf '/' with
            | index when index > 0 -> Some (path.Substring (0, index))
            | _ -> None
        | _ -> None)
    |> List.distinct


let policyFor
    (backend: SandboxBackend)
    /// What this host can express — `limitsFor backend (platform ())` in production, and the
    /// other platform's answer in a test.
    (limits: HostLimits)
    (ambient: Map<string, string>)
    (resolved: Map<string, string>)
    (workspace: string option)
    // The session's repos directory (Plan 14), shared into the WorkSandbox so a
    // bootstrap clone is visible the moment it lands. A write path in its own right
    // under the host-family backends, whether or not this sandbox's workspace already
    // contains it — the DEFAULT sandbox's does (`SessionLayout`), a named one's does
    // not, and a path named twice costs nothing while a path named never costs the
    // checkout. The docker backend carries it as a bind mount on the spec instead
    // (`SessionMain`), so it is None there.
    (reposDir: string option)
    // The session's artifacts store (`SessionLayout.artifactsDir`), which a share from this
    // sandbox copies into. The repos directory's rule again: a write path in its own
    // right under the host family, because only the DEFAULT sandbox's workspace contains
    // it. The docker backend mounts it (`withSessionShares`), so it is None there.
    (artifactsDir: string option)
    // This sandbox's own HOME (`SessionLayout.homeFor`), which it may write and which is
    // what `$HOME` says inside it. `None` only where the backend supplies its own — docker,
    // whose image has a home of its own that this process did not create.
    (home: string option)
    // What the OPERATOR grants every sandbox on this host without it asking — the profile's
    // `default`, already flattened. Distinct from the ceiling below: this is given, that is
    // merely allowed, and `YESSION_SESSION_READ` being both at once is the defect this pair
    // exists to separate.
    (granted: ResourceLeaf list)
    // The subset of `granted` that arrived through `wants:` alone — leaves nothing NEEDS.
    // A want's whole promise is "warm where the host makes it so and silently absent where
    // not", and the resolver honours the first half of "not" (a name the profile does not
    // declare selects nothing). This is the second half: a want the profile DOES declare
    // but this host cannot realise degrades to absent instead of refusing the sandbox.
    // A leaf reachable through `uses:` too is not in this set, and still refuses.
    (optional: Set<ResourceLeaf>)
    // What this sandbox ASKED to reach. Reconciled here, and only here, because here is
    // where the operator's ambient environment and the (partly repo-authored) spec are both
    // in hand — a caller that reconciled first would be a second copy of the ceiling rule.
    (spec: EnvironmentSpec)
    : Result<SandboxPolicy, string> =
    // What THIS host can actually make of it, before anything is built from it. The third
    // narrowing, and the only one that can widen — so it happens here, once, rather than in
    // each backend where three copies could disagree.
    //
    // The limits are PASSED, not discovered: a function that reached for `process.platform`
    // could only ever be tested on the platform running it, and the one thing worth testing
    // here is the host that cannot do what this one can.
    let realised = RealisedClosure.of' limits (Set.ofList granted)
    let differences = RealisedClosure.differences realised
    // A leaf this host cannot give AT ALL refuses the sandbox, and a leaf it gives more
    // coarsely does not. That is the whole difference between a degradation and a refusal —
    // a sandbox that works differently against one that does not work — and it is decided
    // here rather than by each caller's judgement about which is which. One exception, and
    // it is the caller SAYING so rather than judging: a withheld leaf held only through
    // `wants:` is the posture's own promise kept — absent, silently, exactly as it would be
    // on a host whose operator never offered it. (`held` already excludes it, so dropping
    // the refusal IS the drop.)
    match differences |> List.tryPick (fun (leaf, outcome) ->
            match outcome with
            | LeafRealisation.Withheld because when not (Set.contains leaf optional) -> Some (leaf, because)
            | _ -> None) with
    | Some (leaf, because) ->
        Error (sprintf "this host cannot grant %s: %s" (ResourceLeaf.describe leaf) because)
    | None ->

    // First, because everything below reads it: what the operator already gave, as this host
    // will actually give it.
    match grantsFrom (RealisedClosure.held realised |> Set.toList) with
    | Error e -> Error e
    | Ok granted' ->

    // The path lists in the SANDBOX's own spelling, which differs by family: the host
    // family confines the host's paths (a grant's `from`), while a container sees a
    // grant only where it was mounted (its `at`) plus its granted volumes. The start-up
    // checks probe these lists from INSIDE the sandbox, so the wrong spelling here
    // reports a healthy container broken — or proves nothing about a broken one.
    // (A granted executable stays host-family business: a host binary is not runnable
    // in a container's userland, so the docker arm does not list it.)
    let grantedReads, grantedWrites =
        match backend with
        | HostBackend
        | SrtBackend
        | SeatbeltBackend -> granted'.Reads, granted'.Writes
        | DockerBackend ->
            let at mode =
                granted'.Binds
                |> List.filter (fun b -> (b.Mode = ResourceMountMode.Read) = mode)
                |> List.map (fun b -> b.At)
            let volumesAt mode =
                granted'.Volumes
                |> List.filter (fun (_, _, m) -> (m = ResourceMountMode.Read) = mode)
                |> List.map (fun (_, at, _) -> at)
            (at true) @ (volumesAt true) @ granted'.Sockets,
            (at false) @ granted'.Sockets @ (volumesAt false)
    let grantedDomains = granted'.Domains
    let grantedSockets = granted'.Sockets
    let grantedEnv = granted'.Env

    // What every docker sandbox starts with before grants and its own spec: the
    // backend's own consequences, said by the backend rather than copied into every
    // repo's file (where this trio sat for a while, waiting to be cargo-culted).
    //
    // The trio is `safe.directory` in git's own env spelling. The session bind-mounts
    // its checkouts into the container, so they arrive owned by the operator's uid
    // while the container runs as the image's user — and git refuses to read a
    // repository its caller does not own. The `*` is wider than "the session's own
    // checkouts" now that mountPlan mounts operator-granted binds and volumes too: it
    // trusts a git repository ANYWHERE the sandbox can see, including one sitting in a
    // granted bind. That is still the right scope — a mount is granted by the operator
    // or declared by the repo, so everything visible was put there by somebody this
    // trio answers for — but the sentence it rests on is "every mount is consented",
    // not "every mount is a checkout". Baseline, so a spec that names any of these
    // keys still wins, like the rest of the baseline.
    let dockerBaseline =
        Map.ofList
            [ // The container's own `/tmp` is already private to the session, so it needs no
              // redirect — but it needs NAMING, because the prompt tells the agent that every
              // sandbox sets `$TMPDIR`, and an image that leaves it unset would make that
              // sentence false in the one backend where `/tmp` was fine all along.
              "TMPDIR", "/tmp"
              // A UTF-8 locale, because the image ships none: `nixos/nix` leaves LANG and
              // every LC_* empty, and the docker env is built from this baseline alone (the
              // host's inherited locale reaches the host/srt backends, not this one). In the
              // resulting C locale readline is not multibyte-aware, so it counts a UTF-8
              // character's BYTES as columns when it wraps a long line at the terminal edge —
              // and mis-wraps it, duplicating and displacing characters in the buffer the
              // shell then parses. An em-dash near the wrap column of a long command once
              // unbalanced a quote that way and dropped the shell into a PS2 continuation it
              // never came out of; the terminal wedged for a day. C.UTF-8 is built into
              // glibc (no locale archive to generate) and is what makes readline count that
              // character as the one column it occupies. Baseline, so a spec still wins.
              "LANG", "C.UTF-8"
              "GIT_CONFIG_COUNT", "1"
              "GIT_CONFIG_KEY_0", "safe.directory"
              "GIT_CONFIG_VALUE_0", "*" ]
    // A confined sandbox on the host has on PATH only what it was granted: the directories
    // of its `exec` grants and of the session's git, and what its spec says. It does not
    // get the PATH of the Manager. On a Mac that PATH is the one of launchd
    // (`/usr/bin:/bin:/usr/sbin:/sbin`), so `python3`, `git` and `make` were the shims of
    // the developer tools of Apple, which an operator did not grant. The jobs of yession
    // itself (the file tools, the start-up check) need nothing on PATH: they run as its own
    // program (`SandboxJob.exec`). The `host` backend confines nothing, so it keeps the
    // PATH of the Manager. A container has the PATH of its image.
    let pathIsGrantsOnly =
        match backend with
        | SrtBackend
        | SeatbeltBackend -> true
        | HostBackend
        | DockerBackend -> false
    // The PATH of a confined sandbox with no grant: a directory that holds no program. An
    // empty PATH is not "no directory": a shell reads an empty entry as the current
    // directory. `/var/empty` is empty and owned by root on macOS and on most Linux
    // systems, and a directory that does not exist gives the same result.
    let noDirectory = "/var/empty"
    let env =
        // The sandbox's own home replaces the inherited one IN THE BASELINE, so a spec that
        // names `HOME` still wins — the rule that the spec beats the baseline is one rule,
        // and carving `HOME` out of it would make it two.
        //
        // What this displaces is the Session's own `HOME`, which is the operator's:
        // a directory the sandbox is denied. A tool given no home falls back; a tool given
        // one it cannot touch fails, which is the shape dotnet reports as "The user's home
        // directory could not be determined."
        let inherited =
            // `TMPDIR` beside `HOME`, and for the same reason: the inherited one is the
            // MANAGER's, which the sandbox cannot write. srt then overrides the child's to
            // the session's own, so leaving the manager's here made the policy state one
            // thing and the child receive another — and a policy that lies about what it
            // grants is what the start-up checks read.
            let tmp = SessionLayout.tmpDir ()
            // The cache of xcrun in the temporary directory of the sandbox. On a Mac,
            // `/usr/bin/python3`, `/usr/bin/git` and each other tool in `/usr/bin` that
            // comes from the developer tools is a shim. The shim runs xcrun, and xcrun keeps
            // its cache in the temporary directory of the account (`DARWIN_USER_TEMP_DIR`
            // under `/var/folders`). It does not read `TMPDIR`. The profile refuses that
            // directory, so each such command wrote two errors "couldn't create cache
            // file". The command still ran. xcrun reads the path of its cache from
            // `xcrun_db` first. Off a Mac, no program reads the name.
            let baseline =
                localeForReadline (hostBaseline ambient)
                |> Map.add "TMPDIR" tmp
                |> Map.add "xcrun_db" (tmp + "/xcrun_db")
                |> fun env -> if pathIsGrantsOnly then Map.remove "PATH" env else env
            match home with
            // The same home under a second name. A program built on CoreFoundation does
            // not read `HOME`: it takes the home from the account, and it reads
            // `CFFIXED_USER_HOME` before that. Measured on macOS 26.5 in a seatbelt
            // sandbox: with `HOME` alone, Foundation gave the operator's home, and the
            // profile refuses that home. With this name, it gave the sandbox's. Only such
            // a program reads the name, on a Mac and off one, so it is here for every
            // host. A spec that names `HOME` names this one too, or the two differ.
            | Some home -> baseline |> Map.add "HOME" home |> Map.add "CFFIXED_USER_HOME" home
            | None -> baseline
        // Granted variables sit UNDER the spec's, like the rest of the baseline: an operator
        // says what a sandbox starts with, and a repo may still say otherwise about its own.
        // Granted executables join PATH in FRONT of the inherited one, so a toolchain the
        // operator named is the one that answers.
        //
        // The git this session NAMES joins them, for the same reason the repo verbs exec it
        // by path rather than by PATH: on macOS the `git` on an inherited PATH is Apple's
        // xcode-select shim, which dies under seatbelt reading `/var/select` before git
        // runs — so every `git` an agent typed into the default sandbox answered "No
        // developer tools were found" while the session held a working one in
        // `YESSION_BIN_GIT` the whole time. The read scope already admits it
        // (`SrtSandbox.toolsFrom`); this is the half that lets a terminal FIND it.
        // Only for the host-family backends, where the sandbox runs on the HOST's
        // filesystem and `YESSION_BIN_GIT` is a path a spawn there can actually exec — the
        // whole point being to put the session's git ahead of macOS's xcode-select shim
        // (`Repos.gitExecutable`). Under DOCKER it is neither needed nor safe: the container
        // brings its own git on its own PATH, the host store path is only reachable at all
        // because /nix is volume-mounted, and — the fault this guard exists for — a docker
        // env with no other grant had NO PATH from `fromGrants`, so the container used the
        // IMAGE's PATH (where cat/rm/mv/tail live). Adding a directory here made `fromGrants`
        // set PATH to that dir plus the MANAGER's launchd PATH (`/usr/bin:/bin:…`), which
        // has none of those, so the keepalive's `exec tail -f /dev/null` exited 127 and every
        // new docker sandbox died at start — surfacing three steps later as a 409 on the
        // exec that found the container already gone.
        let namedGitDirectory =
            match backend with
            | DockerBackend -> None
            | HostBackend
            | SrtBackend
            | SeatbeltBackend ->
                ambient
                |> Map.tryFind "YESSION_BIN_GIT"
                |> Option.map (fun path -> path.Trim ())
                |> Option.filter (fun path -> path <> "")
                |> Option.bind (fun path ->
                    match path.LastIndexOf '/' with
                    | index when index > 0 -> Some (path.Substring (0, index))
                    | _ -> None)
        let fromGrants =
            match grantedPath granted @ Option.toList namedGitDirectory |> List.distinct with
            | [] when pathIsGrantsOnly -> Map.add "PATH" noDirectory grantedEnv
            | [] -> grantedEnv
            | directories ->
                let combined =
                    match inherited |> Map.tryFind "PATH" with
                    | None | Some "" -> String.concat ":" directories
                    | Some existing -> String.concat ":" directories + ":" + existing
                Map.add "PATH" combined grantedEnv
        match backend with
        | HostBackend -> mergeEnv (mergeEnv inherited fromGrants) resolved
        // No credential helper for git under srt, and APPENDED after the spec rather than
        // under it, because this is confinement and not a default. srt routes egress through
        // its own proxy and names it with a credential in the URL
        // (`HTTP_PROXY=http://<user>:<token>@localhost:<port>`), and git hands a proxy
        // credential that worked to every configured helper to STORE — so each push and
        // fetch offered srt's proxy token to `osxkeychain`, which both the nix git and
        // Apple's bake in and neither `GIT_CONFIG_SYSTEM` nor `GIT_CONFIG_GLOBAL` reaches.
        // Seatbelt refused the keychain, and git printed "fatal: failed to store: -60008"
        // over every successful fetch; with the keychain reachable, the token would have
        // landed in the operator's login keychain. A sandbox's git has no use for a helper
        // anyway: github.com is reached through the gateway, which carries the credential
        // itself. An empty value is git's own spelling for "forget the helpers configured
        // before this", the same entry `Repos.hardenedEnv` gives the session's own git.
        //
        // Seatbelt's sandbox reaches the network through the same proxy, named the same way.
        | SrtBackend
        | SeatbeltBackend -> mergeEnv (mergeEnv inherited fromGrants) resolved |> withGitConfig [ "credential.helper", "" ]
        | DockerBackend -> mergeEnv (mergeEnv dockerBaseline fromGrants) resolved
    Ok
        { ReadPaths = grantedReads
          WritePaths =
            (workspace |> Option.toList)
            @ (reposDir |> Option.toList)
            @ (artifactsDir |> Option.toList)
            @ (home |> Option.toList)
            @ grantedWrites
          // Every domain a sandbox may reach is one an operator named in a resource
          // this sandbox holds. There is no ceiling to reconcile against any more,
          // because there is nothing left to reconcile: a repo selects names, and a
          // name it was not offered does not resolve.
          //
          // `None` is the unconfining backends, which restrict this axis not at all.
          AllowedDomains =
            match backend with
            | HostBackend
            | DockerBackend -> None
            | SrtBackend
            | SeatbeltBackend -> Some (List.distinct grantedDomains)
          Sockets = List.distinct grantedSockets
          // Both container channels filled from the same fold as the lists above — one
          // fact, several consumers. Under the host family `Volumes` is structurally
          // empty (the leaf is withheld by realisation) and `Binds` is unread.
          Binds = granted'.Binds
          Volumes = granted'.Volumes
          SeatbeltRules = granted'.Rules
          Devices = granted'.Devices
          LinuxCapabilities = granted'.LinuxCapabilities
          Realisation = differences
          Env = env
          // What the sandbox ASKED to start in, RESOLVED — the workspace when it asked
          // for nothing, and otherwise the spec's path acquiring its meaning here.
          //
          // `toRequest` resolves a repo's `workdir` against the checkout as everything
          // OUTSIDE a sandbox says it, and that vocabulary is relative on purpose:
          // `SessionMain` hands out `repos/octo/hello` (via `SandboxPath.reachedFrom`)
          // so a person, `set_shell_profile` and the repo verbs all say one short
          // thing. What comes back is therefore relative, and this is the last place
          // holding the root it is relative TO — so this is where it stops being a
          // path in that vocabulary and becomes a directory.
          //
          // It used to say `Option.orElse workspace`, which honoured the relative form
          // verbatim: a repo declaring `workdir: .` produced a policy whose directory
          // was `repos/octo/hello`, the backend then `mkdir`'d it against the SESSION
          // PROCESS's cwd, and every repo-declared sandbox failed to start with
          // `ENOENT: no such file or directory, mkdir 'repos/octo/hello'`. It is also
          // the root `resolvedFrom` resolves each spawn's own directory against, so a
          // relative one made every later resolution relative too.
          //
          // Before that it was `workspace` outright, which dropped a repo's `workdir`
          // entirely — a file that read as applied and was not. `resolvedFrom` is both
          // fixes at once, and it is `reachedFrom`'s own inverse: the pair that made
          // the path short is the pair that makes it a directory again.
          //
          // The write root stays the workspace either way (`WritePaths` above): a
          // sandbox that starts in its checkout still writes where it always did.
          WorkingDirectory = SandboxPath.resolvedFrom workspace spec.WorkingDirectory
          Filesystem = Confined
          Derived = Map.empty }

/// A one-line description of the backend + spec for the start-requested event.
let summaryFor (backend: SandboxBackend) (spec: EnvironmentSpec) : string =
    match spec.Runtime with
    | Container { Image = Some image } -> sprintf "docker:%s" (ContainerImage.render image)
    | Container _
    | Confinement
    | OnHost _ -> SandboxBackend.describe backend

/// Name by name through the binding, which answers nothing for a variable that is not there
/// — the same reading the `typeof v === 'string'` filter this replaced was making of the
/// entries.
let private ambientEntries () : (string * string) array =
    ProcessEnv.names () |> Array.choose (fun name -> ProcessEnv.get name |> Option.map (fun value -> name, value))

/// The Session's own environment, as data (the input `policyFor` filters).
let ambientEnv () : Map<string, string> = ambientEntries () |> Map.ofArray

/// The per-(re)creation policy thunk `SessionEnvironment.create` consumes: resolve the
/// spec's secret references fresh, then assemble the policy.
let preparePolicy
    (backend: SandboxBackend)
    (resolveSecret: SecretName -> Async<Result<string, string>>)
    // What the session gives this sandbox of its own filesystem, as ONE value
    // (`SessionLayout.forSandbox`). Three separate options is what this took until the
    // composition root was deciding all three by hand, one match each — and a caller can
    // get that combination wrong in ways nothing reports: a workspace with no home, a home
    // with checkouts nobody else can see. Asking the layout removes the combination.
    (layout: SessionLayout.Contribution)
    // What this sandbox holds, resolved: the operator's `default` together with whatever the
    // sandbox itself selected. ONE function rather than a list and a resolver, because the
    // two are the same question asked about different names, and a caller that could resolve
    // one without the other would be a caller that could forget half. The set beside the
    // list is the leaves held through `wants:` alone, which `policyFor` may drop where this
    // host cannot realise them instead of refusing the sandbox.
    (grantsFor: ResourceName list -> ResourceName list -> Result<ResourceLeaf list * Set<ResourceLeaf>, string>)
    (spec: EnvironmentSpec)
    : unit -> Async<Result<SandboxPolicy, string>> =
    fun () ->
        async {
            match! resolveVariables resolveSecret spec.EnvironmentVariables with
            | Error e -> return Error e
            | Ok variables ->
                let resolved = variables.Settled
                // What a sandbox is told it is. A file that has to work on a laptop, in CI,
                // in a Claude Code container and in one of these can then BRANCH rather than
                // sniff — and sniffing is what it did, badly: an agent in this repo's own
                // dev container reconstructed the wrong shell incantation from prose written
                // for a laptop, because nothing in the environment said where it was.
                //
                // Added over the resolved spec rather than under it, unlike the baseline: a
                // repo may say what its sandbox holds, but not what sandbox it is. That is
                // `YESSION_LAUNCH`'s rule — the session mints it, nobody else writes it —
                // and the reason is the same, that a name which can be spoofed is a name
                // nothing can be decided on.
                let resolved = Map.add "YESSION_SANDBOX" (SandboxName.value layout.Name) resolved
                match grantsFor spec.Uses spec.Wants with
                | Error e -> return Error e
                | Ok (granted, optional) ->
                    return
                        policyFor
                            backend (limitsHere backend) (ambientEnv ()) resolved
                            layout.Workspace layout.SharedRepos layout.SharedArtifacts layout.Home
                            granted optional spec
                        |> Result.map (fun policy -> { policy with Derived = variables.Derived })
        }

// --- A buffered one-shot: settle once, deliver to every (even late) awaiter --------------

type private OneShot<'a> () =
    let mutable outcome : 'a option = None
    let mutable waiters : ('a -> unit) list = []
    member _.Settle (value: 'a) =
        match outcome with
        | Some _ -> ()
        | None ->
            outcome <- Some value
            let pending = waiters
            waiters <- []
            pending |> List.iter (fun w -> w value)
    member _.Await : Async<'a> =
        Async.FromContinuations (fun (cont, _, _) ->
            match outcome with
            | Some value -> cont value
            | None -> waiters <- cont :: waiters)

// --- Child processes: the one place this module spawns anything --------------------------

/// `node:child_process` behind a handle-shaped surface. Both unconfined backends run
/// their processes through here — the host backend spawns the command itself, the srt
/// backend spawns the argv srt wrapped it in — so process-group kill, stream wiring and
/// exit reporting have one implementation and behave identically under both.
module private Children =

    /// A start directory as the spawn options say it: the empty string this seam is handed
    /// for "no directory" is `None`, which inherits this process's.
    let private startIn (cwd: string) : string option =
        match cwd with
        | null
        | "" -> None
        | directory -> Some directory

    /// `detached` makes the child its own process group leader, so `Kill` can take the whole
    /// tree with one signal to `-pid`. `Pipe` for all three streams: stdout and stderr are
    /// read below, stdin is written by whoever holds the handle.
    ///
    /// The environment REPLACES rather than adds: `env` is the sandbox's own, already built
    /// whole from a policy baseline that deliberately keeps only the names `hostBaseline`
    /// lists — so a command that ALSO inherited this process's would see everything the
    /// baseline exists to withhold.
    let private spawnChild (executable: string) (args: string list) (cwd: string) (env: Map<string, string>) : ChildProcess =
        ChildProcesses.spawn
            executable
            args
            { Cwd = startIn cwd
              Env = ChildEnv.Replacing env
              Streams = { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Pipe }
              Detached = true }

    // Writing to — or closing — the stdin of a child that has already gone throws, and a
    // keystroke that arrived after the process exited is not something a caller can act on.
    // Swallowed here rather than in the binding, so what is ignored is F# anyone can read.
    let private writeStdin (child: ChildProcess) (text: string) : unit =
        try child.stdin.write text |> ignore with _ -> ()

    /// The bytes as they are. `writeStdin` encodes its text as UTF-8.
    let private writeStdinBytes (child: ChildProcess) (bytes: byte []) : unit =
        try (ChildProcessStreams.stdin child).writeByteArray bytes |> ignore with _ -> ()

    let private endStdin (child: ChildProcess) : unit =
        try child.stdin.``end`` () with _ -> ()

    /// The group first — `detached: true` made the child its own leader, so one signal to
    /// its group takes the whole tree. Where the kernel does not take that signal, the child
    /// itself is the fallback, and a child that is already gone is what the outer ignore is
    /// for.
    ///
    /// A child that did not start gets neither signal. It has no pid, and thus no group and
    /// no process to end, and each of the two signals can reach the process group of this
    /// session in its place. So the two verbs send nothing for such a child
    /// (`ChildProcesses.signalGroup`, `signal`).
    let private killTree (child: ChildProcess) : unit =
        if not (ChildProcesses.signalGroup child "SIGKILL") then
            try ChildProcesses.signal child "SIGKILL" |> ignore with _ -> ()

    /// A live registry of the children a sandbox spawned, so `Dispose` can take down
    /// whatever is still running when the session's environment stops.
    type Registry () =
        let mutable live : (int * (unit -> unit)) list = []
        let mutable next = 0

        /// Start one child, keep it in the registry, and report its end. `read` attaches
        /// the readers of its two outputs, as text or as bytes. The text spawn and the byte
        /// spawn are this one start, so the kill, the registry and the end are the same for
        /// the two.
        let start
            (executable: string)
            (arguments: string list)
            (cwd: string)
            (env: Map<string, string>)
            (read: ChildProcess -> unit)
            : ChildProcess * Async<SandboxRun> =
            let child = spawnChild executable arguments cwd env
            // A write to a child that has gone can be an EPIPE on its input, and Node ends a
            // process for an `error` that nobody hears. The end of the child is what reports
            // it. A seatbelt sandbox's supervisor is such a child for the life of its sandbox.
            (ChildProcessStreams.stdin child).onError ignore
            let id = next
            next <- next + 1
            live <- (id, fun () -> killTree child) :: live
            let forget () = live <- live |> List.filter (fun (other, _) -> other <> id)
            let ended = OneShot<SandboxRun> ()
            read child
            ChildProcessStreams.onError child (fun error -> forget (); ended.Settle (SandboxRunFailed (StreamError.describe error)))
            // -1, "the OS gave us none", for a child a signal took.
            ChildProcessStreams.onClose child (fun code -> forget (); ended.Settle (SandboxExited (code |> Option.defaultValue -1)))
            child, ended.Await

        member _.Spawn
            (executable: string, arguments: string list, cwd: string, env: Map<string, string>)
            (onChunk: OutputStream * string -> unit)
            : SandboxProcessHandle =
            let child, exited =
                start executable arguments cwd env (fun child ->
                    Readables.text (ChildProcessStreams.stdout child) (fun text -> onChunk (Stdout, text))
                    Readables.text (ChildProcessStreams.stderr child) (fun text -> onChunk (Stderr, text)))
            { WriteStdin = writeStdin child
              CloseStdin = fun () -> endStdin child
              Kill = fun () -> killTree child
              Exited = exited }

        /// `Spawn`, with bytes on the three streams. Nothing decodes an output, and nothing
        /// encodes the input.
        member _.SpawnBytes
            (executable: string, arguments: string list, cwd: string, env: Map<string, string>)
            (onChunk: OutputStream * byte [] -> unit)
            : SandboxByteHandle =
            let child, exited =
                start executable arguments cwd env (fun child ->
                    Readables.bytes (ChildProcessStreams.stdout child) (fun bytes -> onChunk (Stdout, bytes))
                    Readables.bytes (ChildProcessStreams.stderr child) (fun bytes -> onChunk (Stderr, bytes)))
            { WriteBytes = writeStdinBytes child
              CloseInput = fun () -> endStdin child
              Kill = fun () -> killTree child
              Exited = exited }

        member _.KillAll () =
            live |> List.iter (fun (_, kill) -> kill ())
            live <- []

// --- Pseudo-terminals: the one place this module opens a pty -----------------------------
//
// `node-pty`, built from source into the Nix `nodeModules` derivation (nix/node-pty.nix).
// It is loaded LAZILY and through a try, because its absence is a first-class answer rather
// than a failure: off Nix the addon may not be there, and a backend that cannot open a pty
// reports `SpawnPty = None` instead of throwing when someone runs `vim`.
module private Pty =

    /// Absent is an ANSWER here, not a failure: `null` is what `available` reads, and a
    /// throw — no addon, or a require that is not defined at all — is the same answer.
    /// `Interop.loadNodePty` rather than a static `import`: node-pty is CJS-only, and a
    /// missing package would fail the whole module's load rather than this one lookup.
    let private tryRequire () : Fable.NodePty.Exports =
        try Interop.loadNodePty () with _ -> null

    /// Resolved once. `require` is not free and the answer cannot change within a process.
    let private modul = lazy (tryRequire ())

    let available () : bool = not (isNull (modul.Force ()))

    /// node-pty reports an exit code AND a signal, and a process a signal ended is said to
    /// have been — by the signal's name, which is what a person reading why their terminal
    /// closed can act on. It used to be `-1` here, "the OS gave us none", when the OS had in
    /// fact said exactly what happened: a ^C that reached the wrong process closed terminals
    /// as "the shell exited with code -1", which pointed nowhere. node-pty says "no signal" as
    /// `0` as readily as by leaving it out.
    let private ended (exit: Fable.NodePty.Exit) : SandboxRun =
        match exit.signal with
        | Some signal when signal <> 0 ->
            SandboxSignalled (Signals.name signal |> Option.defaultValue (sprintf "signal %d" signal))
        | Some _
        | None -> SandboxExited exit.exitCode

    /// The start directory as node-pty's options say it: the empty string this seam is handed
    /// for "no directory" is `None`, which starts the pty where this process is.
    let private startIn (cwd: string) : string option =
        match cwd with
        | null
        | "" -> None
        | directory -> Some directory

    /// Open a pty running `executable args`. Output is one stream, not two: a tty has a
    /// single device and stdout/stderr are indistinguishable on it by construction.
    let spawn
        (executable: string)
        (arguments: string list)
        (cwd: string)
        (env: Map<string, string>)
        (cols: int)
        (rows: int)
        (onOutput: string -> unit)
        : Result<PtyHandle, string> =
        match modul.Force () with
        | null -> Error "node-pty is not available on this host"
        | m ->
            try
                let exited = OneShot<SandboxRun> ()
                let proc =
                    m.spawn (
                        executable,
                        Array.ofList arguments,
                        { Fable.NodePty.ForkOptions.name = "xterm-256color"
                          Fable.NodePty.ForkOptions.cols = cols
                          Fable.NodePty.ForkOptions.rows = rows
                          Fable.NodePty.ForkOptions.cwd = startIn cwd
                          Fable.NodePty.ForkOptions.env = Fable.NodePty.Environment.ofMap env }
                    )
                proc.onData onOutput
                proc.onExit (fun exit -> exited.Settle (ended exit))
                Ok
                    { Write = proc.write
                      Resize = fun cols rows -> proc.resize (cols, rows)
                      Kill = fun () -> proc.kill ()
                      Exited = exited.Await }
            with ex -> Error ex.Message

    /// Open a pty and run `executable arguments` on it for that process to make its OWN
    /// controlling terminal — where `spawn` makes it the controlling terminal of the process
    /// it forks, on the way in.
    ///
    /// The difference is everything under a wrapper that starts a new session, which
    /// bubblewrap does (`--new-session`, unconditionally, in srt's Linux profile). A terminal
    /// is the controlling terminal of at most one session, so once node-pty's child holds it
    /// nothing further down can take it: the shell inside ran with no controlling terminal and
    /// no job control, and ^C — which the line discipline turns into SIGINT for the terminal's
    /// foreground process group — reached the one group it had, the wrapper's. It died of it
    /// and the shell with it: every ^C, running or idle, closed the terminal.
    ///
    /// Opened here, the pty is NOBODY's controlling terminal: this process opens the far end
    /// `O_NOCTTY`, hands it to the child as all three streams, and lets go of it. The child is
    /// expected to start with something that takes it — `setsid --ctty`, inside the sandbox —
    /// and from there it is an ordinary terminal: the shell has job control, ^C reaches the job
    /// in the foreground, and a resize reaches it as SIGWINCH.
    ///
    /// Confinement is untouched. The new session bubblewrap starts is still a new session; the
    /// terminal the sandbox's shell takes is the one this sandbox was given, whose other end
    /// only this process holds.
    let spawnAdopting
        (executable: string)
        (arguments: string list)
        (cwd: string)
        (env: Map<string, string>)
        (cols: int)
        (rows: int)
        (onOutput: string -> unit)
        : Result<PtyHandle, string> =
        match modul.Force () with
        | null -> Error "node-pty is not available on this host"
        | m when isNull m.native -> Error "node-pty cannot open a pty on its own on this platform"
        | m ->
            try
                let pty = m.native.``open`` (cols, rows)
                // The child holds the far end now; this process must not, or the master never
                // reads end-of-file and a terminal whose shell has gone looks like one that is
                // merely quiet. Closed in the same turn it was opened in, so no other spawn can
                // inherit it even from a node-pty that leaves it inheritable — npm's does; the
                // one Nix builds makes both ends close-on-exec (nix/node-pty-cloexec.patch).
                let child =
                    try spawnOnTerminal executable arguments (startIn cwd) (ChildEnv.Replacing env) pty.slave
                    finally Node.Api.fs.closeSync pty.slave
                let exited = OneShot<SandboxRun> ()
                let writer = DescriptorWriter pty.master
                let reader = openTty pty.master
                let mutable released = false
                // The master goes once nothing can be read from it — EIO, which is what a pty
                // says when the last holder of its far end has gone, AFTER the output still in
                // it — and not at the exit, which can arrive before that output has been read.
                // Destroying the reader CLOSES the master: libuv reopens a far end it is handed
                // (which is why `openTty`'s other callers close theirs) but takes a master as
                // it is. So the writer stops first, before its descriptor's number is free for
                // the next thing this process opens.
                let release () =
                    if not released then
                        released <- true
                        writer.Close ()
                        reader.destroy ()
                Readables.text reader onOutput
                reader.onError (fun _ -> release ())
                ChildProcessStreams.onError child (fun error ->
                    exited.Settle (SandboxRunFailed (StreamError.describe error)))
                ChildProcessStreams.onExit child (fun code ->
                    match code, signalCode child with
                    | Some code, _ -> exited.Settle (SandboxExited code)
                    | None, Some signal -> exited.Settle (SandboxSignalled signal)
                    | None, None -> exited.Settle (SandboxExited -1))
                Ok
                    { Write = writer.Write
                      Resize =
                        fun cols rows ->
                            if not released then
                                try m.native.resize (pty.master, cols, rows) with _ -> ()
                      // SIGHUP, as a terminal closing sends and as node-pty's own `kill` does.
                      // A child that did not start gets none (`ChildProcesses.signal`).
                      Kill = fun () -> try ChildProcesses.signal child "SIGHUP" |> ignore with _ -> ()
                      Exited = exited.Await }
            with ex -> Error ex.Message

// --- The host's own userland: what a process there is started as -------------------------

/// The argv a process runs as on the host's own userland (`ProcessEntry`): work behind the
/// entrypoint its sandbox declared, and the session's housekeeping bare. One rule for the
/// three backends that run there, so a `host:` sandbox means the same thing under each. A
/// container has a rule of its own (`DockerSandbox.argvFor`), because its work also sets
/// what it runs with.
let entered (host: HostSpec) (exec: SandboxExec) : string * string list =
    match exec.Via, host.Entrypoint with
    | Entrypoint, Some (first :: rest) -> first, rest @ exec.Executable :: exec.Arguments
    | Entrypoint, Some []
    | Entrypoint, None
    | Direct, _ -> exec.Executable, exec.Arguments

// --- The job program: yession's own work in a sandbox on the host -----------------------

/// yession's job program (`SandboxJobs`), as a sandbox on the host runs it (`Sandbox.Jobs`):
/// the interpreter that runs this session, and the entry `SandboxJob.js`.
[<RequireQualifiedAccess>]
module JobProgram =

    /// Where the entry of the job program is: beside this module, which a bundle flattens
    /// into the bin's own file, so the packaged entry sits beside the packaged session.
    let entry () : string = FileUrls.toPath (Interop.urlBesideModule "./SandboxJob.js")

    /// How a sandbox on the host runs the job program.
    let runner () : JobRunner = { Interpreter = Node.Api.``process``.execPath; Entry = entry () }

    /// The relative imports of a module, as Fable writes them: `from "./x.js"` and
    /// `import "./x.js"`.
    let private importsOf (text: string) : string list =
        System.Text.RegularExpressions.Regex.Matches (text, """(?:\bfrom|\bimport)\s*["'](\.{1,2}/[^"']+)["']""")
        |> Seq.map (fun found -> found.Groups.[1].Value)
        |> List.ofSeq

    /// The directories of the modules of the job program: the entry, each module that it
    /// imports, and their imports in turn. `read` gives the text of a module, and `None`
    /// for a file that is not there. A package bundles the program into one file, so there
    /// it is the bin's own directory.
    ///
    /// Not the install prefix of the entry (`SrtSandbox.installPrefix`), and not a directory
    /// above the modules. In a checkout, both hold the data of a session that runs in the
    /// checkout. On Linux, bubblewrap mounts a read path over the write paths below it, so
    /// the home of that session became read-only (measured in CI, on the Phase4 child
    /// Session).
    let directoriesOf (read: string -> string option) (entry: string) : string list =
        let rec walk (seen: Set<string>) (pending: string list) =
            match pending with
            | [] -> seen
            | file :: rest when seen.Contains file -> walk seen rest
            | file :: rest ->
                match read file with
                | None -> walk seen rest
                | Some text ->
                    let imported =
                        importsOf text
                        |> List.map (fun relative -> Node.Api.path.resolve (Node.Api.path.dirname file, relative))
                    walk (seen.Add file) (imported @ rest)
        walk Set.empty [ entry ]
        |> Seq.map Node.Api.path.dirname
        |> Seq.distinct
        |> Seq.sort
        |> List.ofSeq

    /// `directoriesOf` for this session's entry, read once.
    let private walked : Lazy<string list> =
        lazy (directoriesOf (fun file -> if Fs.exists file then Some (Fs.readText file) else None) (entry ()))

    /// The directories that a sandbox reads the job program from (`directoriesOf`).
    let directories () : string list = walked.Force ()

    /// The `package.json` that Node reads before it runs the entry: the nearest one in the
    /// directories above it. Without it, Node does not start the entry. `exists` says
    /// whether a file is there.
    let manifest (exists: string -> bool) : string option =
        SeatbeltAbove.directories (entry ())
        |> List.map (fun directory -> directory + "/package.json")
        |> List.tryFind exists

// --- Host: explicitly unsandboxed --------------------------------------------------------

/// Plain child processes of the Session. No confinement — chosen deliberately
/// now that srt is the default — but the env discipline still holds: the child sees
/// exactly the policy env plus the request's, never the parent's.
module HostSandbox =

    let create (host: HostSpec) : CreateSandbox =
        fun policy ->
            async {
                policy.WorkingDirectory |> Option.iter Fs.ensureDir
                let children = Children.Registry ()
                // What a process of this sandbox starts as: the argv behind the entry, the
                // directory and the environment. The text spawn and the byte spawn start
                // the same process.
                let started (exec: SandboxExec) =
                    let env = mergeEnv (environment Map.empty policy) exec.Env
                    let cwd =
                        SandboxPath.resolvedFrom policy.WorkingDirectory exec.WorkingDirectory
                        |> Option.toObj
                    let executable, arguments = entered host exec
                    executable, arguments, cwd, env
                let spawn (exec: SandboxExec) (onChunk: OutputStream * string -> unit) =
                    async { return Ok (children.Spawn (started exec) onChunk) }
                let spawnBytes (exec: SandboxExec) (onChunk: OutputStream * byte [] -> unit) =
                    async { return Ok (children.SpawnBytes (started exec) onChunk) }
                return
                    Ok
                        { Ref = "host"
                          Spawn = spawn
                          SpawnBytes = spawnBytes
                          SpawnPty =
                            if not (Pty.available ()) then None
                            else
                                Some (fun exec cols rows onOutput ->
                                    async {
                                        let env = mergeEnv (environment Map.empty policy) exec.Env
                                        let cwd =
                                            SandboxPath.resolvedFrom policy.WorkingDirectory exec.WorkingDirectory
                                            |> Option.toObj
                                        let executable, arguments = entered host exec
                                        return Pty.spawn executable arguments cwd env cols rows onOutput
                                    })
                          Shell = None
                          // The job program of this session. Nothing confines it.
                          Jobs = Some (JobProgram.runner ())
                          Dispose = fun () -> async { children.KillAll () } }
            }

// --- Docker: a full isolated userland ----------------------------------------------------

/// Resize a running exec. Fire-and-forget: a resize that loses a race with the process
/// exiting is not an error worth failing a terminal over, so the rejection is swallowed
/// here, where what is ignored is F# anyone can read.
let private execResize (exec: Fable.Dockerode.Exec) (rows: int) (cols: int) : unit =
    exec.resize { Fable.Dockerode.ExecSize.h = rows; Fable.Dockerode.ExecSize.w = cols }
    |> Promise.catchEnd ignore

/// Docker-backed sandboxes through the `Fable.Dockerode` bindings (the Engine API over
/// the local socket — no `docker` CLI). The container and its workspace volume are
/// named by the sandbox name (the session id — always a valid Docker object name) and
/// labelled `yession-session=<name>`, so the existing cleanup sweep keeps working.
module DockerSandbox =

    module DK = Fable.Dockerode

    /// Docker reports no exit code for a container that was killed rather than exiting, and
    /// that reads the way it reads everywhere else in this module: -1, "the OS gave us none".
    let private exitCodeOf (inspect: DK.ExecInspect) : int =
        match inspect.ExitCode with
        | Some code -> code
        | None -> -1

    /// Resolve the container's image (default `alpine:3`) to a `name:tag` string.
    let private imageRef (container: ContainerSpec) : string =
        match container.Image with
        | Some i -> i.Name + (i.Tag |> Option.map ((+) ":") |> Option.defaultValue "")
        | None -> "alpine:3"

    /// One `HostConfig.Mounts` entry from a typed mount.
    let private mountFor (name: string) (m: ContainerMount) : DK.Mount =
        let source, kind =
            match m.Source with
            | HostPath p -> p, DK.MountType.Bind
            | NamedVolume v -> v, DK.MountType.Volume
            | SessionWorkspace -> name, DK.MountType.Volume
        jsOptions<DK.Mount> (fun mount ->
            mount.Type <- kind
            mount.Source <- source
            mount.Target <- m.Target
            mount.ReadOnly <- (m.Mode = ReadOnly))

    /// What every docker object this module makes is labelled with: the session it belongs
    /// to, which is what the cleanup sweep and `countByLabel` find it by.
    let private sessionLabelName = "yession-session"
    let private sessionLabels (name: string) : DK.Labels = DK.Labels.ofList [ sessionLabelName, name ]

    /// Removed even while it runs.
    let private forced () : DK.RemoveOptions = jsOptions<DK.RemoveOptions> (fun o -> o.force <- true)

    /// The network a session's containers share — one per session, so a container reaches
    /// its own session's containers and no other's — and how the session hears where they
    /// reach this host.
    type Network =
        { /// The docker network's name.
          Name : string
          /// Told the address this host has on the network, before a container on it starts,
          /// when this host has one: a native daemon's bridge. A listener meant for the
          /// session's containers then binds there, and not on every interface. A daemon in a
          /// VM (Colima, Docker Desktop) gives the host no address on the network, and its
          /// containers reach the host by its loopback, so nothing is told.
          Reached : string -> Async<Result<unit, string>>
          /// The operator's ceiling on every container this session makes on the network
          /// (`ContainerCeiling`), from the profile's `container:` block.
          Ceiling : ContainerCeiling }

    /// How a container on the network names this host (`hostAddressFrom`'s
    /// `host.docker.internal`): the network's gateway where this host `owns` it, and the
    /// daemon's `host-gateway` where it does not.
    ///
    /// The gateway is the bridge interface the daemon gave the host. On a native daemon it is
    /// this host's own address, and a listener bound there is reached by this network's
    /// containers and not by the host's other networks. `host-gateway` would name the
    /// daemon's DEFAULT bridge instead, which is not the network these containers are on. On
    /// a daemon in a VM the gateway is the VM's, and `host-gateway` is the host loopback the
    /// daemon forwards.
    let hostAlias (gateway: string) (owns: bool) : string * string option =
        if owns then "host.docker.internal:" + gateway, Some gateway
        else "host.docker.internal:host-gateway", None

    /// Whether this host can bind `address`, which is whether the address is this host's.
    /// Asked by binding rather than of `os.networkInterfaces()`, which leaves out an
    /// interface that is down — and a bridge with no container on it yet is down.
    let private ownsAddress (address: string) : Async<bool> =
        Async.FromContinuations (fun (cont, _, _) ->
            let probe = createServer (fun _ res -> res.``end`` "")
            probe.onceError (fun _ -> cont false)
            probe.listen (0, address, fun () -> probe.close (fun _ -> cont true)) |> ignore)

    /// How old a network with no container must be before another session may remove it.
    /// A session makes its network and then starts the first container on it, so a new
    /// network has no container for a moment. Ten minutes is much longer than that moment.
    let private reclaimAge = "10m"

    /// Remove each network that has one of `labels`, has no container on it, and is older
    /// than `age` (a time back from now, as the daemon reads one: "10m"). The answer is the
    /// names that the daemon removed.
    ///
    /// For a session that ended with no chance to remove its network: one that the Manager
    /// killed, or one that crashed. Such a network holds one of the daemon's subnets, of which
    /// there are about 30. The session that owns a removed network loses nothing: it makes the
    /// network again at its next container (`ensureNetwork`).
    let reclaimNetworks (labels: string list) (age: string) : Async<string list> =
        async {
            let client = DK.create ()
            try
                let! pruned =
                    client.pruneNetworks (
                        jsOptions<DK.NetworkPruneOptions> (fun o ->
                            o.filters <-
                                jsOptions<DK.NetworkPruneFilters> (fun f ->
                                    f.label <- List.toArray labels
                                    f.until <- [| age |]))
                    )
                    |> Interop.awaitPromise
                return pruned.NetworksDeleted |> Option.map List.ofArray |> Option.defaultValue []
            with _ -> return []
        }

    /// The session's network, made on the first container that needs it, and its gateway.
    /// Two sandboxes that start at once both ask; the second one's create is refused as a
    /// duplicate, and it reads the network the first made.
    let private ensureNetwork (client: DK.Docker) (network: Network) : Async<Result<string, string>> =
        async {
            let gatewayOf () =
                async {
                    let! inspected = client.getNetwork(network.Name).inspect () |> Interop.awaitPromise
                    return DK.NetworkInspect.gateway inspected
                }
            // The daemon's own words for a create that it refused, kept for the error. This
            // used to discard them. A daemon with no subnet left then read as "could not be
            // made, or has no IPv4 gateway", which named no cause.
            let made () : Async<Result<string, string>> =
                async {
                    let! refused =
                        async {
                            try
                                do!
                                    client.createNetwork (
                                        jsOptions<DK.NetworkCreateOptions> (fun o ->
                                            o.Name <- network.Name
                                            o.Driver <- "bridge"
                                            o.Labels <- sessionLabels network.Name)
                                    )
                                    |> Interop.awaitPromise
                                    |> Async.Ignore
                                return None
                            with ex -> return Some ex.Message
                        }
                    // Read again after a refusal too: the refusal can be the duplicate of the
                    // doc comment above, and the network is then there.
                    match! async { try return! gatewayOf () with _ -> return None } with
                    | Some gateway -> return Ok gateway
                    | None ->
                        match refused with
                        | Some reason ->
                            return Error (sprintf "docker network '%s' could not be made. The daemon said: %s" network.Name reason)
                        | None -> return Error (sprintf "docker network '%s' has no IPv4 gateway" network.Name)
                }
            let! existing = async { try return! gatewayOf () with _ -> return None }
            match existing with
            | Some gateway -> return Ok gateway
            | None ->
                match! made () with
                | Ok gateway -> return Ok gateway
                | Error refusal ->
                    // The usual cause is a daemon with no subnet left, and the usual holders
                    // are networks of sessions that ended with no chance to remove them. So
                    // remove those and ask once more. When there was none to remove, the
                    // first refusal is the answer.
                    match! reclaimNetworks [ sessionLabelName ] reclaimAge with
                    | [] -> return Error refusal
                    | _ -> return! made ()
        }

    /// Drain a pull's progress stream. A pull that fails after the daemon answered 200 ends
    /// the stream normally, with its error as the last event, so the events are read too.
    let drainProgress (client: DK.Docker) (stream: DK.Stream) : Async<Result<unit, string>> =
        Async.FromContinuations(fun (cont, _, _) ->
            client.modem.followProgress (stream, fun err events ->
                match err with
                | Some error -> cont (Error (StreamError.describe error))
                | None ->
                    match events |> Array.tryPick DK.ProgressEvent.reason with
                    | Some reason -> cont (Error reason)
                    | None -> cont (Ok ())))

    /// Count containers (running or not) carrying a `yession-session` label value — lets
    /// tests assert a stopped session leaves nothing behind.
    let countByLabel (label: string) : Async<int> =
        async {
            let client = DK.create ()
            let! arr =
                client.listContainers (
                    jsOptions<DK.ListContainersOptions> (fun o ->
                        o.all <- true
                        o.filters <- jsOptions<DK.ContainerFilters> (fun f -> f.label <- [| label |]))
                )
                |> Interop.awaitPromise
            return arr.Length
        }

    /// Whether the daemon has a network of that name. A test uses it to show that a
    /// stopped session leaves no network.
    let networkExists (name: string) : Async<bool> =
        async {
            let client = DK.create ()
            try
                do! client.getNetwork(name).inspect () |> Interop.awaitPromise |> Async.Ignore
                return true
            with _ -> return false
        }

    /// Every mount this container gets, decided in ONE place: what the spec declared,
    /// what the operator granted (host binds, socket paths, named volumes), and — only
    /// where none of those already provides the workspace path — the sandbox's own
    /// workspace volume. The granted binds are what makes a docker grant TRUE: until
    /// this existed the policy carried them, `limitsFor` claimed docker scopes a socket
    /// by path, and the backend dropped every one on the floor — a grant that read as
    /// held and reached nothing.
    ///
    /// A named volume mounts empty-or-warm and dockerd seeds an empty one from the
    /// image's content at that path on first use, so a volume over /nix does not shadow
    /// the image's own store.
    let mountPlan (workspaceTarget: string) (declared: ContainerMount list) (policy: SandboxPolicy) : ContainerMount list =
        let granted =
            (policy.Binds
             |> List.map (fun b ->
                 { Source = HostPath b.From
                   Target = b.At
                   Mode = if b.Mode = ResourceMountMode.Read then ReadOnly else ReadWrite }))
            @ (policy.Sockets
               |> List.distinct
               |> List.map (fun path -> { Source = HostPath path; Target = path; Mode = ReadWrite }))
            @ (policy.Volumes
               |> List.map (fun (volume, at, mode) ->
                   { Source = NamedVolume volume
                     Target = at
                     Mode = if mode = ResourceMountMode.Read then ReadOnly else ReadWrite }))
        let all = declared @ granted
        let workspaceProvided = all |> List.exists (fun m -> ContainerMount.provides m.Target workspaceTarget)
        (if workspaceProvided then []
         else [ { Source = SessionWorkspace; Target = workspaceTarget; Mode = ReadWrite } ])
        @ all

    /// The container's own process — the declared command, or the idle that exists to be
    /// exec'd into — wrapped in the one fix every nix-built image needs on today's
    /// daemons. Docker 29 resolves an exec's user through Go's os.Root guard, which
    /// refuses the ABSOLUTE symlinks such images use for /etc/passwd and /etc/group: so
    /// `docker run` works and every `docker exec` dies with "path escapes from parent".
    /// Materialising the files at start (the run path, which works) makes every later
    /// exec resolve against real files. Measured on 29.2.1; the regression is
    /// containerd's (https://github.com/containerd/containerd/issues/12683, Go 1.24's
    /// stricter os.Root) — drop the wrap when a fix ships in the daemons people run.
    /// Harmless elsewhere — a real file is left alone, and a missing one skipped.
    ///
    /// The wrap COSTS three things, stated here because nothing else will say them: the
    /// image must carry `sh` and `cat`/`rm`/`mv` (a distroless image with a declared
    /// command cannot start — the daemon reports whatever exec'ing `sh` fails as); a
    /// materialised /etc/shadow is re-created with the shell's umask, not the
    /// symlink target's mode (container root reads it either way, but an image that
    /// added an unprivileged user changes observably); and the declared command is
    /// pasted after the fixes without `exec`, so sh stays the process the init runs (see
    /// `Init` at the create site) and signals reach the command only as sh forwards them
    /// — the idle arm execs, a declared one does not, because a declared string may be a
    /// sequence.
    ///
    /// The daemon's regression, so the backend carries the workaround: it sat in
    /// yession.yaml for a while, where every repo adopting a nix-built image would have
    /// had to copy it and keep copying it after the daemon is fixed.
    /// One argv word as `sh -c` reads it back: single-quoted, any quote inside closed,
    /// escaped and reopened.
    let private shellQuote (word: string) : string = "'" + word.Replace ("'", "'\\''") + "'"

    /// The argv a process actually runs as (`ProcessEntry`). Housekeeping runs bare, at
    /// the container's own OOM score. Work first raises its own score to `work`, then runs
    /// behind the container's entrypoint when one is declared: the entrypoint is work too,
    /// and everything it starts inherits the score (`OomScoreAdj`). Raising needs no
    /// capability. A write the kernel refuses stops the work, saying why on stderr, rather
    /// than run it ranked with the processes that keep the container up. The raise is an
    /// `sh -c`, so work needs `sh` in the image, as the start command already does.
    let private argvFor (entrypoint: string list option) (work: OomScoreAdj) (exec: SandboxExec) : string list =
        match exec.Via with
        | Direct -> exec.Executable :: exec.Arguments
        | Entrypoint ->
            [ "sh"
              "-c"
              sprintf "echo %d > /proc/self/oom_score_adj && exec \"$@\"" (OomScoreAdj.value work)
              "sh" ]
            @ (entrypoint |> Option.defaultValue [])
            @ (exec.Executable :: exec.Arguments)

    /// What the start command prints once its fixes are in — the line `awaitStarted`
    /// waits for before the first exec.
    let startedMark = "yession:started"

    /// Wait for the container's start command to have run its fixes: its stdout is
    /// followed until `startedMark` comes through, or the stream ends (the process
    /// exited before saying it — a start that failed). Not a poll and not an exec: an exec
    /// before the fixes trips Docker 29's own exec-user resolution on the symlinked /etc
    /// the fixes materialise ("openat etc/group: path escapes from parent"), which is
    /// exactly how the first exec after `start` — the shell detection — failed on the
    /// nix image while every later one passed.
    let private awaitStarted (client: DK.Docker) (container: DK.Container) : Async<Result<unit, string>> =
        async {
            try
                let! stream =
                    container.logs (
                        jsOptions<DK.LogsOptions> (fun o ->
                            o.follow <- true
                            o.stdout <- true
                            o.stderr <- true)
                    )
                    |> Interop.awaitPromise
                let stdout = DK.createPassThrough ()
                let stderr = DK.createPassThrough ()
                client.modem.demuxStream (stream, stdout, stderr)
                let said = System.Text.StringBuilder ()
                let! outcome =
                    Async.FromContinuations (fun (cont, _, _) ->
                        let mutable settled = false
                        let settle (answer: Result<unit, string>) =
                            if not settled then
                                settled <- true
                                (try stream.destroy () with _ -> ())
                                cont answer
                        Readables.text stdout (fun text ->
                            said.Append text |> ignore
                            if said.ToString().Contains startedMark then settle (Ok ()))
                        Readables.text stderr (fun text -> said.Append text |> ignore)
                        stream.onEnd (fun () ->
                            settle (Error (sprintf "the container's start command ended before it reported a start. It said: %s" (said.ToString().Trim ()))))
                        stream.onError (fun error -> settle (Error (StreamError.describe error))))
                return outcome
            with ex -> return Error (sprintf "could not follow the container's output: %s" ex.Message)
        }

    let startCommand (entrypoint: string list option) (declared: string option) : string array =
        let materialiseEtc =
            "for f in passwd group shadow; do if [ -L /etc/$f ]; then cat /etc/$f > /etc/.$f && rm /etc/$f && mv /etc/.$f /etc/$f; fi; done"
        // The OTHER reader of the bind-mounted checkouts' ownership. The docker policy's
        // GIT_CONFIG env trio covers the git CLI, which reads git's env spelling —
        // libgit2 does not, and nix's flake fetcher IS libgit2, so `nix develop` in a
        // checkout died with "repository path … is not owned by current user (libgit2
        // error code = 7)" on any daemon that does not mask ownership (a real Linux
        // dockerd; Colima presents everything as root, which is how every Mac lap was
        // green while CI's Dogfood run went straight to the wall). NOT belt-and-braces:
        // the two mechanisms have disjoint readers, each measured — libgit2 honours
        // /etc/gitconfig and ignores the env; the nixpkgs-built git CLI honours the env
        // and never reads /etc/gitconfig, because its compiled sysconfdir is in the
        // store. Delete either and one reader goes back to refusing.
        let trustMounts =
            "grep -qs 'directory = \\*' /etc/gitconfig 2>/dev/null || printf '[safe]\\n\\tdirectory = *\\n' >> /etc/gitconfig"
        // The declared command keeps its meaning — a shell sequence — behind an entrypoint
        // too: it becomes `sh -c` of the sequence, run as the entrypoint's command, which
        // is what compose composes from the two.
        let own =
            match declared, entrypoint with
            | None, _ -> "exec tail -f /dev/null"
            | Some sequence, None -> sequence
            | Some sequence, Some prefix ->
                "exec " + (prefix @ [ "sh"; "-c"; sequence ] |> List.map shellQuote |> String.concat " ")
        // Said once the fixes are in, on the container's own stdout: the one channel that
        // does not go through the exec path the fixes exist to repair. `awaitStarted`
        // reads it; an exec before it would trip the very bug the prelude repairs.
        [| "sh"
           "-c"
           sprintf "%s\n%s\necho %s\n%s" materialiseEtc trustMounts startedMark own |]

    /// The container's own memory counters, read with a bare exec of `cat`: no entrypoint,
    /// no shell, so it costs one exec and nothing a devshell would add. A docker container
    /// on cgroup v2 has a private cgroup namespace, so `MemoryEvents.path` is its own cgroup.
    /// `Error` says which way the read failed, stderr and all, because the failure that
    /// matters is the one right after an OOM kill, and nothing else will ever say why.
    let private memoryEvents (spawn: SandboxSpawn) : Async<Result<MemoryEvents, string>> =
        async {
            try
                let said = System.Text.StringBuilder ()
                let complained = System.Text.StringBuilder ()
                let exec =
                    { Executable = "cat"
                      Arguments = [ MemoryEvents.path ]
                      Env = Map.empty
                      WorkingDirectory = None
                      Via = Direct }
                let onChunk (stream, chunk: string) =
                    match stream with
                    | Stdout -> said.Append chunk |> ignore
                    | Stderr -> complained.Append chunk |> ignore
                match! spawn exec onChunk with
                | Error reason -> return Error (sprintf "the exec did not start: %s" reason)
                | Ok handle ->
                    match! handle.Exited with
                    | SandboxExited 0 ->
                        match MemoryEvents.parse (said.ToString ()) with
                        | Some counters -> return Ok counters
                        | None -> return Error (sprintf "%s said %A" MemoryEvents.path (said.ToString ()))
                    | ended -> return Error (sprintf "cat ended %A: %s" ended (complained.ToString().Trim ()))
            with ex -> return Error ex.Message
        }

    /// Where each dialect's shell is on the far side of the entrypoint, by asking: one
    /// `sh -c "command -v …"` behind it, whose output is the paths found, one per line, in
    /// the order asked. The first found is the answer — or the declared dialect, when the
    /// repo named one and it is there.
    let private detectShell (spawn: SandboxExec -> (OutputStream * string -> unit) -> Async<Result<SandboxProcessHandle, string>>) (container: ContainerSpec) : Async<Result<TerminalShell, string>> =
        async {
            let asked =
                match container.Dialect with
                | Some dialect -> [ dialect ]
                | None -> TerminalShell.dialects
            let said = System.Text.StringBuilder ()
            let exec =
                { Executable = "sh"
                  // `command -v` prints a path per name found and nothing for one that is
                  // not, so `printf` tags each line with the name it answers.
                  Arguments =
                    [ "-c"
                      (asked
                       |> List.map (fun dialect -> sprintf "p=$(command -v %s) && printf '%%s %%s\\n' %s \"$p\"" dialect dialect)
                       |> String.concat "; ")
                      + "; true" ]
                  Env = Map.empty
                  WorkingDirectory = None
                  Via = Entrypoint }
            match! spawn exec (fun (_, chunk) -> said.Append chunk |> ignore) with
            | Error reason -> return Error (sprintf "could not look for a shell behind the entrypoint: %s" reason)
            | Ok handle ->
                match! handle.Exited with
                | SandboxRunFailed reason -> return Error (sprintf "could not look for a shell behind the entrypoint: %s" reason)
                | SandboxSignalled signal ->
                    return Error (sprintf "the look for a shell behind the entrypoint was ended by %s" signal)
                | SandboxKilledForMemory kill ->
                    return Error (sprintf "the look for a shell behind the entrypoint was %s" (MemoryKill.described kill))
                // The look itself ends `; true`, so it exits 0 whatever it found: any other
                // code is the ENTRYPOINT failing before the look ran — `nix develop` losing a
                // fetch, say. Reported as that, with its code, rather than as "found none",
                // which sent a reader hunting for a missing shell in a devshell that was never
                // assembled.
                | SandboxExited code when code <> 0 ->
                    let what =
                        match container.Entrypoint with
                        | Some prefix -> sprintf "the entrypoint (%s)" (String.concat " " prefix)
                        | None -> "the look for a shell"
                    return
                        Error
                            (sprintf
                                "%s exited %d before a shell could be looked for behind it. It said: %s"
                                what
                                code
                                (let text = said.ToString().Trim () in if text = "" then "nothing" else text))
                | SandboxExited _ ->
                    let found =
                        said.ToString().Split '\n'
                        |> Array.choose (fun line ->
                            match line.Trim().Split ([| ' ' |], 2) with
                            | [| dialect; path |] when List.contains dialect asked && path <> "" -> Some (dialect, path)
                            | _ -> None)
                        |> List.ofArray
                    let chosen =
                        asked |> List.tryPick (fun dialect -> found |> List.tryFind (fun (d, _) -> d = dialect))
                    match chosen |> Option.bind (fun (dialect, path) -> TerminalShell.forDialect dialect path) with
                    | Some shell -> return Ok shell
                    | None ->
                        let where =
                            match container.Entrypoint with
                            | Some prefix -> sprintf " behind the entrypoint (%s)" (String.concat " " prefix)
                            | None -> ""
                        return
                            Error
                                (sprintf
                                    "no shell that a terminal can instrument%s. It looked for %s on PATH and found none. It said: %s"
                                    where
                                    (String.concat ", " asked)
                                    (let text = said.ToString().Trim () in if text = "" then "nothing" else text))
        }

    /// `ContainerBuildSpec.ownerArgs` for this process, which is the session's.
    let private ownerBuildArgs () : (string * string) list =
        ContainerBuildSpec.ownerArgs (int (Node.Api.``process``.getuid ())) (int (Node.Api.``process``.getgid ()))

    /// The docker CLI that builds images: `YESSION_BIN_DOCKER`, else `docker` on PATH.
    let private dockerCli () : string = Interop.envOr "YESSION_BIN_DOCKER" "docker"

    /// How many lines of a failed build's output its error keeps. BuildKit's plain progress
    /// ends with the step that failed, the Dockerfile lines around it and the error.
    let private buildTailLines = 30

    /// The output a build may write before Node kills it. Node's default is 1 MiB, which a
    /// long build's progress passes.
    let private buildMaxBuffer = 64 * 1024 * 1024

    /// `DOCKER_HOST` for the CLI, set to the daemon that `client` reaches. Without it the CLI
    /// uses its current context, which can name another daemon than dockerode's default
    /// socket, and `createContainer` then does not find the image.
    let private cliDaemon (client: DK.Docker) : Async<Map<string, string>> =
        async {
            match ProcessEnv.get "DOCKER_HOST" with
            | Some host when host <> "" -> return Map.empty
            | _ ->
                let! socket = client.modem.getSocketPath () |> Interop.awaitPromise
                let scheme = if socket.StartsWith "//./pipe/" then "npipe://" else "unix://"
                return Map.ofList [ "DOCKER_HOST", scheme + socket ]
        }

    /// Build `tag` from `build` with `docker buildx build` on the daemon's own BuildKit.
    /// The Engine API builds with BuildKit only for a client that holds a session, which the
    /// CLI does and dockerode does not. Without a session the daemon either uses the classic
    /// builder, which refuses `RUN --mount`, `COPY --parents` and `**`, or cannot pull a base
    /// image ("no active sessions"). The CLI also reads `.dockerignore` as docker does.
    ///
    /// The build has no memory ceiling: buildx accepts `--memory` and ignores it.
    let private buildImage (client: DK.Docker) (tag: string) (build: ContainerBuildSpec) : Async<Result<unit, string>> =
        async {
            let docker = dockerCli ()
            let! daemon = cliDaemon client
            let run (arguments: string list) =
                AsyncChildProcesses.execFile
                    docker
                    arguments
                    { Cwd = None
                      Env = ChildEnv.Adding daemon
                      MaxBuffer = Some buildMaxBuffer
                      Timeout = None
                      KillSignal = None
                      Input = Some "" }
            let said (result: ExecResult) =
                [ result.Stderr; result.Stdout ]
                |> List.choose id
                |> String.concat "\n"
                |> fun text -> text.Split '\n'
                |> Array.map (fun line -> line.TrimEnd ())
                |> Array.filter (fun line -> line <> "")
                |> fun lines -> Array.skip (max 0 (lines.Length - buildTailLines)) lines
                |> String.concat "\n"
            let! buildx = run [ "buildx"; "version" ]
            match buildx.Status with
            | None ->
                return
                    Error (
                        sprintf
                            "docker sandbox failed: an image build runs the docker CLI, and '%s' did not start. Install docker with its buildx plugin, or name the CLI with YESSION_BIN_DOCKER."
                            docker
                    )
            | Some status when status <> 0 ->
                return
                    Error (
                        sprintf
                            "docker sandbox failed: an image build needs docker's buildx plugin, and `%s buildx version` exited %d: %s"
                            docker
                            status
                            (said buildx)
                    )
            | Some _ ->
                let file =
                    match build.DockerfilePath with
                    | Some dockerfile -> [ "--file"; Node.Api.path.resolve (build.ContextPath, dockerfile) ]
                    | None -> []
                let args = ownerBuildArgs () |> List.collect (fun (name, value) -> [ "--build-arg"; name + "=" + value ])
                let! built =
                    run (
                        [ "buildx"; "build"; "--builder"; "default"; "--load"; "--progress"; "plain"; "--tag"; tag ]
                        @ file
                        @ args
                        @ [ build.ContextPath ]
                    )
                match built.Status with
                | Some 0 -> return Ok ()
                | status ->
                    let ended =
                        match status with
                        | Some code -> sprintf "exited %d" code
                        | None -> "did not finish"
                    return Error (sprintf "docker sandbox failed: image build failed: `docker buildx build` %s:\n%s" ended (said built))
        }

    let create (network: Network) (name: string) (spec: EnvironmentSpec) (container: ContainerSpec) : CreateSandbox =
        fun policy ->
            async {
                try
                    // The declaration, under a name the docker object below does not shadow.
                    let declared = container
                    let entrypoint = container.Entrypoint
                    let work = OomScoreAdj.forWork container.OomScoreAdj
                    let client = DK.create ()
                    // The limits, decided before anything is pulled or built: the memory
                    // default is a share of what THIS daemon has, which only the daemon can
                    // say, and a declaration above the operator's ceiling or this host's
                    // total is refused before it costs a pull (`ContainerSpec.forDaemon`).
                    // The cgroup parent likewise: whether a name is one this daemon takes
                    // depends on its cgroup driver, and a bare name is spelled for
                    // it (`CgroupParent.forDriver`).
                    let! daemon = client.info () |> Interop.awaitPromise
                    let limits = ContainerSpec.forDaemon container network.Ceiling (int64 daemon.MemTotal) daemon.CgroupDriver
                    match limits with
                    | Error reason -> return Error reason
                    | Ok limits ->
                    let memory = limits.Memory
                    // Resolve the image: build it from the context, or pull the named image.
                    let! imageResult =
                        async {
                            match container.Build with
                            | Some build ->
                                let tag = "yession-build-" + name.ToLower ()
                                let! built = buildImage client tag build
                                return built |> Result.map (fun () -> tag)
                            | None ->
                                let image = imageRef container
                                // Pull only when the image is absent locally — matches
                                // `docker run`, and avoids re-hitting the registry (and its
                                // transient failures) on every container start.
                                let! present =
                                    async {
                                        try
                                            do! client.getImage(image).inspect () |> Interop.awaitPromise |> Async.Ignore
                                            return true
                                        with _ -> return false
                                    }
                                if present then return Ok image
                                else
                                    let! stream = client.pull image |> Interop.awaitPromise
                                    let! drained = drainProgress client stream
                                    return
                                        drained
                                        |> Result.map (fun () -> image)
                                        |> Result.mapError (sprintf "docker sandbox failed: image pull failed: %s")
                        }
                    match imageResult with
                    | Error reason -> return Error reason
                    | Ok image ->
                        // `policyFor` has already folded the spec's working directory in,
                        // so the policy is the single answer to "where does this start".
                        // This used to ask the spec again when the policy said nothing —
                        // which was the only thing keeping `workdir` alive under docker,
                        // and by accident: docker is the backend that passes no workspace.
                        let workspaceTarget =
                            policy.WorkingDirectory |> Option.defaultValue "/workspace"
                        let plan = mountPlan workspaceTarget container.Mounts policy
                        let mounts = plan |> List.map (mountFor name)
                        // What lies beneath a template is the image's own `ENV`, which is
                        // only knowable now that the image is here.
                        let! imageEnv =
                            async {
                                if Map.isEmpty policy.Derived then return Map.empty
                                else
                                    let! inspected = client.getImage(image).inspect () |> Interop.awaitPromise
                                    return DK.ImageInspect.environment inspected
                            }
                        let env =
                            environment imageEnv policy |> Map.toList |> List.map (fun (k, v) -> sprintf "%s=%s" k v) |> List.toArray
                        // The named volume persists across container restarts by design;
                        // the label lets cleanup find it (see the workflow teardown). Made
                        // only when the plan mounts it: a sandbox whose workspace is another
                        // mount (the checkouts' bind) used to get one anyway, which nothing
                        // mounted and nothing removed, one per sandbox per session.
                        if plan |> List.exists (fun m -> m.Source = SessionWorkspace) then
                            do!
                                client.createVolume (
                                    jsOptions<DK.VolumeCreateOptions> (fun o ->
                                        o.Name <- name
                                        o.Labels <- sessionLabels name)
                                )
                                |> Interop.awaitPromise
                                |> Async.Ignore
                        // The session's network, and the name this host has on it — told to the
                        // session first, so its listeners answer there before the container
                        // can dial them.
                        let! reached =
                            async {
                                match! ensureNetwork client network with
                                | Error reason -> return Error reason
                                | Ok gateway ->
                                    let! owns = ownsAddress gateway
                                    match hostAlias gateway owns with
                                    | alias, Some own ->
                                        let! told = network.Reached own
                                        return told |> Result.map (fun () -> alias)
                                    | alias, None -> return Ok alias
                            }
                        match reached with
                        | Error reason -> return Error reason
                        | Ok alias ->
                        // Clear a same-named crash leftover so `createContainer` can reuse the name.
                        try do! client.getContainer(name).remove (forced ()) |> Interop.awaitPromise |> Async.Ignore
                        with _ -> ()
                        let! container =
                            client.createContainer (
                                jsOptions<DK.ContainerCreateOptions> (fun o ->
                                    o.name <- name
                                    o.Image <- image
                                    o.Labels <- sessionLabels name
                                    o.Env <- env
                                    o.WorkingDir <- workspaceTarget
                                    // The sandbox's own process when it declared one, and
                                    // otherwise the idle command that has always kept the
                                    // container up for `exec` to reach — either way behind
                                    // the daemon workaround (`startCommand`).
                                    o.Cmd <- startCommand entrypoint container.Command
                                    o.HostConfig <-
                                        jsOptions<DK.HostConfig> (fun host ->
                                            host.Mounts <- List.toArray mounts
                                            // The host, by the name `hostAddressFrom`
                                            // promises, on this session's network
                                            // (`hostAlias` says which address).
                                            host.NetworkMode <- network.Name
                                            host.ExtraHosts <- [| alias |]
                                            // Everything dropped, then the file-ownership
                                            // capabilities added back. "Nothing it runs
                                            // legitimately needs a capability" was measured
                                            // false: a nix source build's tar unpack
                                            // preserves the archive's uid/gid (CHOWN), later
                                            // chmods the result (FOWNER), and root then
                                            // reads files it just gave away (DAC_OVERRIDE).
                                            // All three verified against a raw container;
                                            // still far below docker's own default set — no
                                            // NET_RAW, no SETUID/SETGID, no MKNOD — and
                                            // no-new-privileges stays. An operator can
                                            // grant one more to a sandbox by name (the
                                            // `capability:` kind, `CapAdd` below).
                                            // The devices the operator granted, each at its
                                            // own path. `rw` and not `rwm`: the container
                                            // opens the node docker made, and makes none.
                                            // No capability is added for one: root opens
                                            // a node with the DAC_OVERRIDE below.
                                            host.Devices <-
                                                policy.Devices
                                                |> List.map (fun path ->
                                                    jsOptions<DK.DeviceMapping> (fun device ->
                                                        device.PathOnHost <- path
                                                        device.PathInContainer <- path
                                                        device.CgroupPermissions <- "rw"))
                                                |> List.toArray
                                            host.CapDrop <- [| "ALL" |]
                                            // The three of the backend first, then each
                                            // one that the operator granted this sandbox
                                            // (`capability:` in the profile). The daemon
                                            // refuses a name that its kernel does not
                                            // have, and the create fails in its words.
                                            host.CapAdd <-
                                                [ "CHOWN"; "FOWNER"; "DAC_OVERRIDE" ]
                                                @ (policy.LinuxCapabilities |> List.map LinuxCapability.text)
                                                |> List.distinct
                                                |> List.toArray
                                            host.SecurityOpt <- [| "no-new-privileges" |]
                                            // A memory ceiling, so a container that
                                            // overruns is the one the kernel kills
                                            // (`ContainerMemory` says why, and what it
                                            // cannot do). Swap equal to it, which is none:
                                            // swap is the host's as much as memory is, and
                                            // a build thrashing a shared VM's disk is the
                                            // overrun moved, not contained.
                                            host.Memory <- float (ContainerMemory.bytes memory)
                                            host.MemorySwap <- float (ContainerMemory.bytes memory)
                                            // The container's own processes at 0: above
                                            // the daemon's own, below the work, which
                                            // raises itself (`argvFor`, `OomScoreAdj`).
                                            host.OomScoreAdj <- OomScoreAdj.value OomScoreAdj.container
                                            // A bound on processes, so a fork bomb uses
                                            // up this container, not the host (`PidsLimit`).
                                            host.PidsLimit <-
                                                PidsLimit.value limits.PidsLimit
                                            // Only when the operator names one: absent, the daemon's
                                            // own parent (`CgroupParent`).
                                            limits.CgroupParent |> Option.iter (fun parent -> host.CgroupParent <- CgroupParent.value parent)
                                            // /dev/shm, above docker's 64MB default.
                                            // Chromium composites through shared memory
                                            // and starves the moment more than one page
                                            // paints at once: measured under this exact
                                            // HostConfig, six concurrent headless pages
                                            // leave two standing at 64MB and all six at
                                            // 1GB, that being the only thing changed. A
                                            // repo cannot reach this from its yession.yaml
                                            // — the container block has image, build,
                                            // volumes, cmd, entrypoint and limits, no shm — so a browser
                                            // suite run in here (Playwright, Cypress) could
                                            // not fix a too-small /dev/shm from the outside.
                                            // tmpfs is a ceiling, not a reservation: a
                                            // container that never opens a browser writes
                                            // nothing here and pays nothing for the headroom.
                                            host.ShmSize <- 1073741824
                                            // An init as PID 1, reaping what the sandbox
                                            // orphans. Whatever the start command leaves
                                            // there — `tail` idling, or a repo's declared
                                            // command — never waits on children it did not
                                            // start, and every process whose parent exits
                                            // is reparented to it: a dev sandbox a few days
                                            // into a session's work stood at 431 zombies,
                                            // every one with ppid 1 (some 160 dotnet, 129
                                            // chrome, 40 crashpad handlers, 42 git). The
                                            // daemon's own init, rather than a reaper loop
                                            // in `startCommand`'s shell, because the loop
                                            // would cover only the idle arm: a declared
                                            // command is the repo's, and whatever it is
                                            // runs as PID 1 with the same blind spot. It
                                            // forwards signals too, which `tail` as PID 1
                                            // ignored. Stdout passes straight through, so
                                            // `awaitStarted` reads the mark as before.
                                            host.Init <- true))
                            )
                            |> Interop.awaitPromise
                        do! container.start () |> Interop.awaitPromise |> Async.Ignore
                        match! awaitStarted client container with
                        | Error reason ->
                            try
                                do! client.getContainer(container.id).remove (forced ()) |> Interop.awaitPromise |> Async.Ignore
                            with _ -> ()
                            return Error reason
                        | Ok () ->

                        // Where an exec runs, resolved against the container's own working
                        // directory, and its environment with `PWD` set to that — because
                        // `docker exec` sets the directory and not the variable, and a
                        // process exec'd bare then has no `$PWD` where one started by a
                        // shell would. devenv's flake reads it under `--impure`, so an
                        // entrypoint of `nix develop --impure --command` died exec'd bare
                        // with an error nowhere near the cause. An exec that names its own
                        // `PWD` keeps it.
                        let execWorkingDir (exec: SandboxExec) =
                            SandboxPath.resolvedFrom (Some workspaceTarget) exec.WorkingDirectory
                        let execEnv (exec: SandboxExec) =
                            let pwd = execWorkingDir exec |> Option.defaultValue workspaceTarget
                            (if Map.containsKey "PWD" exec.Env then exec.Env else Map.add "PWD" pwd exec.Env)
                            |> Map.toList
                            |> List.map (fun (k, v) -> sprintf "%s=%s" k v)
                            |> List.toArray
                        // One exec with pipes: the stream that carries its input, its two
                        // outputs, and its end. Nothing reads the two outputs here: the text
                        // spawn and the byte spawn each attach their own readers. An output
                        // holds its chunks until a reader attaches.
                        let piped (exec: SandboxExec) =
                            async {
                                let execOpts =
                                    jsOptions<DK.ExecOptions> (fun o ->
                                        o.Cmd <- List.toArray (argvFor entrypoint work exec)
                                        o.AttachStdin <- true
                                        o.AttachStdout <- true
                                        o.AttachStderr <- true
                                        o.Env <- execEnv exec
                                        // Resolved against the container's own working
                                        // directory, which is what it was CREATED with — so
                                        // an exec naming nothing lands exactly where it
                                        // always did, and one naming a relative directory
                                        // means the same thing here as it does everywhere
                                        // else in the session.
                                        execWorkingDir exec |> Option.iter (fun w -> o.WorkingDir <- w))
                                let! started = container.exec execOpts |> Interop.awaitPromise
                                // Hijack the connection so stdin rides the same socket the
                                // output is demuxed from.
                                let! stream =
                                    started.start (
                                        jsOptions<DK.ExecStartOptions> (fun o ->
                                            o.hijack <- true
                                            o.stdin <- true)
                                    )
                                    |> Interop.awaitPromise
                                let stdout = DK.createPassThrough ()
                                let stderr = DK.createPassThrough ()
                                client.modem.demuxStream (stream, stdout, stderr)
                                let ended = OneShot<SandboxRun> ()
                                let finish () =
                                    Async.StartImmediate (
                                        async {
                                            try
                                                let! inspect = started.inspect () |> Interop.awaitPromise
                                                ended.Settle (SandboxExited (exitCodeOf inspect))
                                            with ex -> ended.Settle (SandboxRunFailed ex.Message)
                                        })
                                stream.onEnd finish
                                stream.onError (fun error -> ended.Settle (SandboxRunFailed (StreamError.describe error)))
                                return stream, stdout, stderr, ended.Await
                            }
                        let spawn (exec: SandboxExec) (onChunk: OutputStream * string -> unit) =
                            async {
                                try
                                    let! stream, stdout, stderr, exited = piped exec
                                    Readables.text stdout (fun text -> onChunk (Stdout, text))
                                    Readables.text stderr (fun text -> onChunk (Stderr, text))
                                    return
                                        Ok
                                            { WriteStdin = fun text -> stream.write text |> ignore
                                              CloseStdin = fun () -> stream.``end`` ()
                                              // The Engine API cannot signal an exec's process;
                                              // closing our side of the stream is the most a
                                              // caller's Kill can do (the container itself dies
                                              // with Dispose).
                                              Kill = fun () -> stream.``end`` ()
                                              Exited = exited }
                                with ex -> return Error ex.Message
                            }
                        // The same exec, with bytes on the three streams. Docker frames the
                        // two outputs on one connection, and `demuxStream` gives each frame
                        // to its output as bytes. Nothing here decodes them.
                        let spawnBytes (exec: SandboxExec) (onChunk: OutputStream * byte [] -> unit) =
                            async {
                                try
                                    let! stream, stdout, stderr, exited = piped exec
                                    Readables.bytes stdout (fun bytes -> onChunk (Stdout, bytes))
                                    Readables.bytes stderr (fun bytes -> onChunk (Stderr, bytes))
                                    return
                                        Ok
                                            { WriteBytes = fun bytes -> stream.writeBytes bytes |> ignore
                                              CloseInput = fun () -> stream.``end`` ()
                                              // As for the text spawn: the Engine API cannot
                                              // signal the process of an exec.
                                              Kill = fun () -> stream.``end`` ()
                                              Exited = exited }
                                with ex -> return Error ex.Message
                            }

                        // The same exec, on a terminal. Three things differ from the piped
                        // spawn above, and all three are what a tty IS rather than options.
                        //
                        // `Tty: true` gives the process a controlling terminal, so it can ask
                        // whether it is interactive and take the alternate screen. There is NO
                        // demux: docker multiplexes stdout and stderr only when there is no
                        // tty, because a terminal has one device and the two streams are
                        // indistinguishable on it — running the demuxer here would parse
                        // ordinary output as though it were frame headers. And the exec-resize
                        // endpoint is what makes SIGWINCH reach the program.
                        let spawnPty (exec: SandboxExec) (cols: int) (rows: int) (onOutput: string -> unit) =
                            async {
                                try
                                    let execOpts =
                                        jsOptions<DK.ExecOptions> (fun o ->
                                            o.Cmd <- List.toArray (argvFor entrypoint work exec)
                                            o.AttachStdin <- true
                                            o.AttachStdout <- true
                                            o.AttachStderr <- true
                                            o.Tty <- true
                                            o.Env <- execEnv exec
                                            execWorkingDir exec |> Option.iter (fun w -> o.WorkingDir <- w))
                                    let! started = container.exec execOpts |> Interop.awaitPromise
                                    // `Tty` on the START as well as on the create: the Engine
                                    // API's exec-start takes its own, and without it the daemon
                                    // multiplexes the stream as it would for a pipe — eight
                                    // bytes of frame header in front of every chunk, in the
                                    // middle of a shell's output. Unseen for as long as no
                                    // docker terminal ran a shell through the Host; the first
                                    // one printed `\x01\x00…\x14sed (GNU sed) 4.10`.
                                    let! stream =
                                        started.start (
                                            jsOptions<DK.ExecStartOptions> (fun o ->
                                                o.hijack <- true
                                                o.stdin <- true
                                                o.Tty <- true)
                                        )
                                        |> Interop.awaitPromise
                                    Readables.text stream onOutput
                                    // Size it before anything runs: a program that reads its
                                    // dimensions at startup must not read 80x24 and then be
                                    // told the truth afterwards.
                                    execResize started rows cols
                                    let ended = OneShot<SandboxRun> ()
                                    let finish () =
                                        Async.StartImmediate (
                                            async {
                                                try
                                                    let! inspect = started.inspect () |> Interop.awaitPromise
                                                    ended.Settle (SandboxExited (exitCodeOf inspect))
                                                with ex -> ended.Settle (SandboxRunFailed ex.Message)
                                            })
                                    stream.onEnd finish
                                    stream.onError (fun error -> ended.Settle (SandboxRunFailed (StreamError.describe error)))
                                    return
                                        Ok
                                            // Written whole. Docker's double-PTY proxy is
                                            // known to drop data on large writes, which Warp
                                            // answers by chunking container exec writes at
                                            // 4KB with delays. It does not bite here yet
                                            // because instrumentation goes in at launch
                                            // rather than by typing, so the only large write
                                            // is a very long command line — but a caller that
                                            // starts streaming bytes through this should
                                            // chunk rather than assume the write survives.
                                            { Write = fun text -> stream.write text |> ignore
                                              Resize = fun c r -> execResize started r c
                                              // As with the piped exec: the Engine API cannot
                                              // signal an exec's process, so closing our side
                                              // of the stream is the most Kill can do.
                                              Kill = fun () -> stream.``end`` ()
                                              Exited = ended.Await }
                                with ex -> return Error ex.Message
                            }
                        let dispose () =
                            async {
                                try
                                    do! client.getContainer(container.id).remove (forced ()) |> Interop.awaitPromise |> Async.Ignore
                                with ex ->
                                    eprintfn "[sandbox %s] docker remove failed: %s" name ex.Message
                                // The network goes with the session's last container. The
                                // daemon refuses while another is attached, which is that
                                // container's to finish.
                                try do! client.getNetwork(network.Name).remove () |> Interop.awaitPromise |> Async.Ignore
                                with _ -> ()
                            }
                        // Which shell a terminal here opens: looked for on the far side of
                        // the entrypoint, once, at start — `command -v` for the dialects
                        // in order of what they can be instrumented to say, or the one the
                        // repo named. Behind the entrypoint on purpose, twice over: the
                        // shell a terminal runs is the one the entrypoint's PATH resolves,
                        // and asking costs the entrypoint's start — a devshell's evaluation
                        // — which is then paid here, once, off the first terminal, rather
                        // than inside whatever command happens to be first.
                        //
                        // A container with none of the three is refused, with the reason: a
                        // sandbox whose terminals could only ever run one process per block
                        // is not the sandbox the repo declared.
                        match! detectShell spawn declared with
                        | Error reason ->
                            do! dispose ()
                            return Error reason
                        | Ok shell ->
                        return
                            Ok
                                { Ref = container.id
                                  Spawn =
                                      MemoryWatch.watched
                                          Clock.system
                                          (fun () -> memoryEvents spawn)
                                          (eprintfn "[sandbox %s] %s" name)
                                          spawn
                                  // No memory watch here. A caller of the byte spawn gets
                                  // exit 137 for a process that the kernel killed for memory.
                                  SpawnBytes = spawnBytes
                                  SpawnPty = Some spawnPty
                                  Shell = Some shell
                                  Jobs = None
                                  Dispose = dispose }
                with ex -> return Error (sprintf "docker sandbox failed: %s" ex.Message)
            }

// --- srt: OS-level confinement -----------------------------------------------------------

/// How strongly a Linux srt sandbox nests. Both profiles nest the same user namespaces
/// and leave a command the same capabilities. Only the strict one mounts a fresh `/proc`
/// for it, and a container that covers part of `/proc` (Docker's default does) refuses
/// that mount. `Weak` is srt's documented answer there: the command sees the host's
/// `/proc` instead. It is a real reduction in confinement, so it is a configured choice,
/// never a fallback the runtime picks when the strict profile fails. What refuses both
/// profiles, where `Weak` does not help, is in docs/GAPS.md.
type SandboxNesting =
    | StrictNesting
    | WeakNesting

/// How this host must be driven to confine: the tools srt shells out to, named rather
/// than looked up on PATH (srt treats a named path as a directive and reports it missing;
/// a PATH lookup would silently take someone else's build), how far the nesting can go,
/// and what stays readable once everything else is denied. Both tool paths are `None` on
/// macOS, where Seatbelt ships with the OS and needs neither.
type SrtTools =
    { Bwrap : string option
      Socat : string option
      /// srt scans for the files it must deny outright (keys, shell rc files, git hooks)
      /// with ripgrep. It is as much a dependency as bubblewrap — a sandbox does not start
      /// without one — and naming it is what stops a host's incidental `rg` from deciding
      /// how a session confines.
      Ripgrep : string option
      /// util-linux's `setsid`, which a terminal's shell is started under INSIDE the sandbox
      /// so that it takes the pty as its controlling terminal (`Pty.spawnAdopting` says why
      /// nothing else can). `Some` on Linux — the path named, or `setsid` for the sandbox's
      /// own `PATH` to find, as an unnamed bubblewrap is found — and `None` on macOS, where
      /// Seatbelt starts no session of its own and the terminal node-pty hands the shell
      /// reaches it untouched.
      Setsid : string option
      Nesting : SandboxNesting
      /// The host files every sandbox on this box may read whatever its policy says: the
      /// interpreter its commands run, the libraries that interpreter links, the trust
      /// store a TLS client opens, and srt's own vendored helper. A property of the HOST,
      /// not of a policy — which is why it sits beside the tool paths rather than on
      /// `SandboxPolicy`, and why both sandboxes take the same list.
      Runtime : string list }

/// The srt runtime configuration a policy becomes. Assembled as data so the mapping is
/// checkable without a sandbox: what is denied, what is re-allowed, and where egress may
/// go are decisions, and decisions belong in F#.
type SrtConfig =
    { /// Regions read access is removed from, before `AllowRead` opens holes in them.
      DenyRead : string list
      AllowRead : string list
      AllowWrite : string list
      /// The egress allowlist. Empty means no egress: srt has no "unrestricted", so a
      /// policy that names no domains gets none.
      AllowedDomains : string list
      /// Unix sockets a spawn may connect to (srt's `network.allowUnixSockets`). Empty
      /// means none, which is srt's default — a socket nobody named is not reachable.
      AllowUnixSockets : string list
      /// srt's `network.allowAllUnixSockets`: every unix socket, because this host cannot
      /// scope one. The materialisation of a `Coarsened` socket — on Linux the path list
      /// above is not read at all, so this is the only way a granted socket works there, and
      /// it is set only when the policy already SAID it would be.
      AllowAllUnixSockets : bool
      Bwrap : string option
      Socat : string option
      Ripgrep : string option
      WeakNesting : bool
      /// srt denies writes to `.git/config` unless told otherwise, and a `git clone`
      /// writes one. So this is on — and it is on for EVERY sandbox. It was forced there
      /// while one manager served a whole session, because srt reads the flag from the
      /// config the manager was initialized with; each sandbox now initializes its own, so
      /// the git sandbox alone could ask for it, and has not yet been made to. What that
      /// costs is stated in docs/GAPS.md; the hooks deny (the execution vector) is separate
      /// and stays.
      AllowGitConfig : bool
      /// srt's `filesystem.disabled`: no read or write rules, and none of the mandatory
      /// denies either — the only way to write a checkout carrying a name srt refuses.
      /// All-or-nothing by construction: srt scopes it per SPAWN, never per path.
      /// Egress and credential env scrubbing are untouched. Undo when it can be a path.
      FilesystemDisabled : bool }

/// What a manager start that FAILED actually settled — and so whether the sandbox after
/// it is handed that refusal or starts one of its own.
///
/// srt's dependency check is not a stat. `whichSync` forks `which` — a shell script on a
/// Debian-derived host, so two execs — under a one-second timeout, and reports EVERY way
/// that fork can fail as `<tool> not found`: no `which` on this process's PATH, a box too
/// busy to hand out a fork inside a second, EMFILE, ENOMEM. A NAMED bwrap or socat escapes
/// that (srt checks those with `accessSync(X_OK)`); only ripgrep's named path goes through
/// `which`. Which is why the whole tier fails on that one line, about a file sitting right
/// there, executable, while the other two tools it needs are never mentioned.
type StartFailure =
    /// A tool the config names cannot be executed by this process either. Nothing about
    /// that changes while the process lives, so the refusal is kept and every later
    /// sandbox is given it instead of paying to rediscover it.
    | HostCannotConfine
    /// Every tool the config names is executable right here, so a refusal that blames one
    /// of them settled nothing about this host: srt's probe did not run. Forgotten, and
    /// the next sandbox asks again.
    | NothingSettled

/// OS-level confinement via `@anthropic-ai/sandbox-runtime` (bubblewrap on Linux,
/// Seatbelt on macOS): a wrapped spawn, no container, and egress that is ENFORCED —
/// the network namespace is unshared, so the only route out is srt's filtering proxy.
module SrtSandbox =


    // --- What stays readable once everything else is denied -----------------------------
    //
    // A sandbox that denies every read denies the interpreter its own commands run on, so
    // the deny is only half of a read scope: the other half is the host runtime, named
    // here. It is deployment-specific by nature — the interpreter can be anywhere — so it
    // is assembled from two sources rather than guessed at: the platform's ordinary
    // locations and the prefix whatever is ALREADY running was installed under. A
    // toolchain neither of those finds is a resource the operator declares and a sandbox
    // selects, and it arrives through the policy rather than through this list.

    /// The ordinary locations a Linux host keeps its runtime in. Coarse for executables and
    /// their libraries — those are the files every PATH lookup already reaches — and fine
    /// for `/etc`, which is the one region here that also holds an operator's secrets
    /// (`/etc/shadow` stays denied). srt skips an allow path that does not exist, so this
    /// is the union across distributions rather than a guess at which one is underneath.
    let linuxRuntimePaths : string list =
        [ "/usr"; "/bin"; "/sbin"; "/lib"; "/lib32"; "/lib64"; "/libx32"
          // Certificates: a command that cannot verify TLS cannot use the egress it was
          // granted. `/etc/static` is where NixOS keeps the real files /etc points at.
          "/etc/ssl"; "/etc/pki"; "/etc/ca-certificates"; "/etc/ca-certificates.conf"
          "/etc/static"
          // Users, hosts, resolution, time: what libc reads before `main`.
          "/etc/passwd"; "/etc/group"; "/etc/hosts"; "/etc/hostname"; "/etc/resolv.conf"
          "/etc/nsswitch.conf"; "/etc/localtime"
          // The loader, and the symlink farm a distribution's binaries resolve through.
          "/etc/ld.so.cache"; "/etc/ld.so.conf"; "/etc/ld.so.conf.d"; "/etc/alternatives"
          // A terminal's capabilities, a shell's startup files, git's system config.
          "/etc/terminfo"; "/etc/inputrc"; "/etc/profile"; "/etc/profile.d"
          "/etc/bash.bashrc"; "/etc/shells"; "/etc/gitconfig" ]

    /// The same for macOS. UNVERIFIED by any run here: no job in this repository executes a
    /// suite on darwin (pr.yaml's macos job builds the package and enters the dev shell),
    /// and the box that verified the Linux list is Linux. It is what a Seatbelt profile
    /// conventionally allows back; if it is short, the failure is loud and local — a
    /// command cannot find its interpreter — and the answer is a resource the operator
    /// declares and the sandbox selects.
    let darwinRuntimePaths : string list =
        [ "/usr"; "/bin"; "/sbin"; "/System"; "/Library"; "/opt/homebrew"; "/nix"
          "/private/etc"; "/private/var/db"; "/private/var/select" ]

    /// Where a runtime installed at `path` has to be readable FROM.
    ///
    /// Nix gives every dependency its own store path, so the executable's own prefix is not
    /// enough — the store is the unit. An npm install puts a package's siblings beside it
    /// under one `node_modules`, so the tree that owns it is. Anywhere else it is the prefix
    /// above `bin`.
    ///
    /// A one-segment answer (`/usr`, `/opt`, `/home`) is dropped rather than returned:
    /// either the platform list already names it, or it is a region vastly larger than the
    /// thing installed in it — which is how an allow-back quietly hands back the filesystem
    /// the deny just took.
    let installPrefix (path: string) : string option =
        let store = "/nix/store/"
        let modules = "/node_modules/"
        let candidate =
            if path.StartsWith store then Some "/nix/store"
            elif path.Contains modules then Some (path.Substring (0, path.IndexOf modules))
            else
                match path.LastIndexOf '/' with
                | -1 -> None
                | last ->
                    let dir = path.Substring (0, last)
                    match dir.LastIndexOf '/' with
                    | -1 -> None
                    | up -> Some (dir.Substring (0, up))
        candidate
        |> Option.filter (fun prefix ->
            prefix.Split '/' |> Array.filter (fun segment -> segment <> "") |> Array.length >= 2)

    /// What a confined sandbox may read beyond the paths its own policy names. `installed`
    /// is what is already running on this host — the interpreter, srt's own files — read
    /// back through `installPrefix`.
    ///
    /// An install prefix that IS the operator's home is dropped, and this is the one place
    /// the home is still named. `npm i yession` run in a home directory puts the tree at
    /// `~/node_modules`, whose owning prefix is the home itself — so the allow-back would
    /// hand back the entire region this scope exists to deny, and it would do it silently.
    /// Refusing it fails the other way instead: that layout cannot start a command until an
    /// operator declares a narrower path as a resource and the sandbox selects it. That path
    /// arrives through the policy and not through this list, so nothing here drops it — an
    /// operator granting their home means it.
    let runtimeReadPaths (platform: Node.Base.Platform) (installed: string list) (ambient: Map<string, string>) : string list =
        let platformPaths =
            match platform with
            | Node.Base.Platform.Darwin -> darwinRuntimePaths
            | _ -> linuxRuntimePaths
        let home =
            ambient
            |> Map.tryFind "HOME"
            |> Option.map (fun path -> path.TrimEnd '/')
            |> Option.filter (fun path -> path <> "")
        let prefixes =
            installed
            |> List.choose installPrefix
            |> List.filter (fun prefix -> Some prefix <> home)
        // The platform's own paths and the runtimes this process names, and nothing else.
        //
        // `YESSION_SESSION_READ` used to be folded in here as well as being the ceiling a
        // repo's `read:` was held to — one variable that was a bound AND an unconditional
        // grant, so a repo's ask could never obtain anything and an operator could not offer
        // a path without forcing it on everything. What an operator hands out is now a
        // resource somebody selects, and it arrives through the policy like every other
        // grant rather than through this list.
        platformPaths @ prefixes |> List.distinct

    /// Quote one argument for the shell srt wraps the command in. srt's Linux and macOS
    /// wrappers take a COMMAND STRING (the profile ends in `<shell> -c <wrapped>`), so an
    /// argv has to survive a shell round-trip: single-quote everything, and close/escape/
    /// reopen around any embedded quote. Nothing else is interpreted inside single quotes.
    let quoteArg (arg: string) : string =
        "'" + arg.Replace ("'", "'\\''") + "'"

    let commandLine (executable: string) (arguments: string list) : string =
        executable :: arguments |> List.map quoteArg |> String.concat " "

    /// `line`, run holding no descriptor but its own three — every command srt confines is
    /// started this way, by `confine`'s `Wrap`, so no caller can wrap one that is not.
    ///
    /// bubblewrap passes whatever it inherits straight into the sandbox, so a descriptor this
    /// process leaks to a child is one the confined program holds — and node-pty leaked the
    /// MASTER of every terminal open at the time, which is that terminal's keyboard: a command
    /// in one terminal typed `echo INJECTED` into another's shell, and it ran. That leak is
    /// closed where it was made (nix/node-pty-cloexec.patch); this is the guard for the next
    /// one, whatever it is open on, at the last point before a confined program exists to
    /// hold it. It runs first in the shell srt starts inside the sandbox, which is bash (srt's
    /// default, which this module does not override), and bash is what can name a descriptor
    /// past 9.
    ///
    /// The loop carries NO redirection of its own. A compound command's `2>/dev/null` is made
    /// by saving stderr to a descriptor past 9 and restoring it afterwards — and that saved
    /// copy is in `/proc/self/fd` too, so the loop would close it and the command would come
    /// out with its stderr on `/dev/null`. Closing a descriptor that is already gone (the
    /// glob's own) is not an error to bash.
    ///
    /// Linux only, which is where the leak was measured. macOS has no `/proc` to read the list
    /// from, and both libuv and node-pty start a child there through `posix_spawn` with
    /// `POSIX_SPAWN_CLOEXEC_DEFAULT`, which already hands it nothing but what it was given.
    let private holdingOnlyItsOwn (platform: Node.Base.Platform) (line: string) : string =
        match platform with
        | Node.Base.Platform.Darwin -> line
        | _ ->
            "for fd in /proc/self/fd/*; do fd=${fd##*/}; if [ \"$fd\" -gt 2 ]; then eval \"exec $fd>&-\"; fi; done; "
            + line

    /// The line a terminal's shell is started with under srt on Linux: under `setsid --ctty`,
    /// so it takes the pty `Pty.spawnAdopting` opens for it as its controlling terminal.
    /// Holding no descriptor but its own three, as every confined line does
    /// (`holdingOnlyItsOwn`, which `Wrap` puts in front of this one) — which was a loop here
    /// first, for this line alone, while every other command srt confined still held the
    /// master of every open terminal.
    ///
    /// `--wait`, because `setsid` forks when it already leads a process group, and a parent
    /// that returned at once would end the sandbox with the shell barely started.
    let adoptingLine (setsid: string) (executable: string) (arguments: string list) : string =
        "exec " + commandLine setsid ("--ctty" :: "--wait" :: executable :: arguments)

    /// A policy as an srt configuration.
    ///
    /// Reads are deny-then-allow, and what is denied is EVERYTHING. srt starts readable
    /// everywhere, so anything short of a root deny leaves whatever nobody thought to name
    /// — another session's data directory, a checkout this session was never given, `/etc`
    /// — readable by every command the agent issues. Denying only the invoking user's home
    /// was exactly that, and measurably so. srt expands a root deny into the children of
    /// `/` at each spawn, so a region that appears after this session started is denied
    /// too, without anything here being re-configured.
    ///
    /// The holes in it are three, and each is a thing without which the sandbox is not a
    /// place to work: what the policy names, everything the policy may WRITE (a workspace
    /// that could be written but not read is no workspace), and the host runtime — the
    /// interpreter, its libraries, srt's own vendored helper — which is a property of the
    /// box rather than of the policy, and so arrives on `SrtTools`.
    ///
    /// Writes are unchanged: allow-only, exactly the policy's paths, plus the temp
    /// directory srt points the sandbox at and the standard streams a process expects to
    /// be able to write.
    ///
    /// Measured, not assumed: wrap+spawn of a trivial command is indistinguishable with the
    /// root deny on and off (~20ms wrap either way), and the same egress probes behave
    /// identically — srt's proxy plumbing does not live anywhere the deny hides. So there is
    /// no performance argument for trading this back for a curated list of denied roots,
    /// which would fail open at the first root nobody thought to name.
    let configFor (tools: SrtTools) (policy: SandboxPolicy) : SrtConfig =
        let distinct (paths: string list) = paths |> List.distinct
        // Everything writable, named once — and the readable set is DERIVED from it rather
        // than listed beside it.
        //
        // A path that can be written and not read is not a path. Under `DenyRead = ["/"]`
        // a process can create a file in a directory it cannot stat, and that is not a
        // theoretical shape: `tmpDir` and the three devices below were in the write list
        // and nowhere in the read one, so the temp dir srt redirects TMPDIR to was
        // writable and invisible at once — which is what a runtime that stats its own temp
        // directory before using it (.NET's named mutexes do) reports as a bare EPERM.
        //
        // Derived, so the containment is structural. Two lists that have to agree by
        // inspection are two lists that drift, and this pair already had.
        let writable = distinct (policy.WritePaths @ [ SessionLayout.tmpDir (); "/dev/stdout"; "/dev/stderr"; "/dev/null" ])
        { DenyRead = [ "/" ]
          AllowRead = distinct (policy.ReadPaths @ writable @ tools.Runtime)
          AllowWrite = writable
          AllowedDomains = policy.AllowedDomains |> Option.defaultValue []
          AllowUnixSockets = policy.Sockets
          // The other half of what the policy REPORTED. A host that said it could not scope
          // a socket has to then give the wider thing it said it would give, or the report is
          // a warning about something that did not happen and the sandbox holds less than the
          // person approved. srt's own knob is all-or-nothing here, which is exactly the
          // distinction it could not make.
          AllowAllUnixSockets =
            policy.Realisation
            |> List.exists (fun (leaf, outcome) ->
                match leaf, outcome with
                | Socket _, LeafRealisation.Coarsened _ -> true
                | _ -> false)
          Bwrap = tools.Bwrap
          Socat = tools.Socat
          Ripgrep = tools.Ripgrep
          WeakNesting = (tools.Nesting = WeakNesting)
          AllowGitConfig = true
          FilesystemDisabled = (policy.Filesystem = Unconfined) }

    let private execPath () : string = Node.Api.``process``.execPath

    /// Where srt itself is installed. The wrapped argv execs a vendored helper
    /// (`vendor/seccomp/<arch>/apply-seccomp`) from INSIDE the sandbox, so a profile that
    /// hides srt's own files fails every command with exit 127 before the command runs.
    /// Empty when it cannot be resolved, which `toolsFrom` turns into a refused boot: a
    /// session that cannot find it would confine nothing, because nothing would run.
    let private resolveSrt () : string =
        try Interop.resolveModule "@anthropic-ai/sandbox-runtime/package.json" with _ -> ""

    /// How this host confines, as configured. A blank tool path is an absent one: the dev
    /// shell and the installable set these per platform, and on macOS they are empty.
    /// The nesting is parsed fail-closed — an unrecognised value is a loud error rather
    /// than a guess at which way the operator meant to err.
    ///
    /// Not pure, unlike the rest of this module: the read scope's allow-back has to know
    /// what is already running on this box (`process.execPath`, srt's own installation),
    /// and a caller that had to look those up first is a caller that can forget to. The
    /// DECISIONS underneath it — `installPrefix`, `runtimeReadPaths` — stay pure and are
    /// where the cheap tier pins this.
    let toolsFrom (ambient: Map<string, string>) : Result<SrtTools, string> =
        let named name =
            ambient
            |> Map.tryFind name
            |> Option.map (fun value -> value.Trim ())
            |> Option.filter (fun value -> value <> "")
        let nesting =
            match ambient |> Map.tryFind "YESSION_NESTED_SANDBOX" |> Option.defaultValue "strict" with
            | value ->
                match value.Trim().ToLowerInvariant () with
                | ""
                | "strict" -> Ok StrictNesting
                | "weak" -> Ok WeakNesting
                | other ->
                    Error (sprintf "unknown sandbox nesting '%s' (expected strict, or weak where strict's fresh /proc is refused)" other)
        nesting
        |> Result.bind (fun nesting ->
            match resolveSrt () with
            | "" ->
                Error
                    "cannot locate @anthropic-ai/sandbox-runtime's own files. Every confined command execs them."
            | srtPackage ->
                Ok
                    { Bwrap = named "YESSION_BIN_BWRAP"
                      Socat = named "YESSION_BIN_SOCAT"
                      Ripgrep = named "YESSION_BIN_RIPGREP"
                      Setsid =
                        match platform () with
                        | Node.Base.Platform.Darwin -> None
                        // By its path. A confined sandbox has only its grants on PATH
                        // (`policyFor`), so the bare name finds nothing there. Without
                        // the variable, the PATH of this process says where it is.
                        | _ ->
                            named "YESSION_BIN_SETSID"
                            |> Option.orElse (
                                named "PATH"
                                |> Option.bind (fun path ->
                                    path.Split ':'
                                    |> Array.filter (fun directory -> directory <> "")
                                    |> Array.map (fun directory -> directory.TrimEnd '/' + "/setsid")
                                    |> Array.tryFind Fs.executable))
                            |> Option.defaultValue "setsid"
                            |> Some
                      Nesting = nesting
                      // The binaries a confined spawn execs but the platform list cannot
                      // know the location of: the claude CLI the AgentSandbox starts, the
                      // git the repo verbs run, and the job program of this session with
                      // the manifest that Node reads for it.
                      Runtime =
                        runtimeReadPaths
                            (platform ())
                            ([ execPath (); srtPackage ]
                             @ ([ "YESSION_BIN_CLAUDE"; "YESSION_BIN_GIT"; "YESSION_BIN_SETSID" ] |> List.choose named))
                            ambient
                        @ JobProgram.directories ()
                        @ Option.toList (JobProgram.manifest Fs.exists)
                        |> List.distinct })

    /// The config object srt itself reads.
    ///
    /// Which FIELDS it has is a decision: every optional one is left unassigned when this
    /// policy has nothing to say about it, and unassigned is absent, which is what srt reads
    /// as "you decide" (see `Fable.SandboxRuntime`). A flag this policy does not raise is
    /// absent rather than `false`, for the same reason. A blank tool path is an absent one,
    /// as the ternaries this replaced read it: `toolsFrom` already refuses to make one, and
    /// a config that slipped one through would fail srt's own schema instead of falling back.
    let private toJs (config: SrtConfig) : RuntimeConfig =
        let named (value: string option) : string option = value |> Option.filter (fun named -> named <> "")
        jsOptions<RuntimeConfig> (fun srt ->
            srt.network <-
                jsOptions<NetworkConfig> (fun network ->
                    network.allowedDomains <- List.toArray config.AllowedDomains
                    network.deniedDomains <- [||]
                    network.strictAllowlist <- true
                    network.allowUnixSockets <- List.toArray config.AllowUnixSockets
                    if config.AllowAllUnixSockets then network.allowAllUnixSockets <- true)
            srt.filesystem <-
                jsOptions<FilesystemConfig> (fun filesystem ->
                    filesystem.denyRead <- List.toArray config.DenyRead
                    filesystem.allowRead <- List.toArray config.AllowRead
                    filesystem.allowWrite <- List.toArray config.AllowWrite
                    filesystem.denyWrite <- [||]
                    filesystem.allowGitConfig <- config.AllowGitConfig
                    filesystem.disabled <- config.FilesystemDisabled)
            named config.Bwrap |> Option.iter (fun path -> srt.bwrapPath <- path)
            named config.Socat |> Option.iter (fun path -> srt.socatPath <- path)
            named config.Ripgrep
            |> Option.iter (fun command -> srt.ripgrep <- jsOptions<RipgrepConfig> (fun ripgrep -> ripgrep.command <- command))
            if config.WeakNesting then srt.enableWeakerNestedSandbox <- true)

    /// How srt is told "no directory": its wrapper takes the child's start directory and
    /// reads a missing one as "wherever this process is". This seam is handed the empty
    /// string for that, and says so in srt's spelling here rather than at a caller who would
    /// otherwise have to know which of srt and `spawn` reads which spelling.
    let private startIn (cwd: string) : string option =
        match cwd with
        | null
        | "" -> None
        | directory -> Some directory

    let private wrapCwd (directory: string option) : string option = directory

    /// The confined command line for `command` under this sandbox's config.
    let private wrapArgv (srt: SandboxManager) (command: string) (custom: RuntimeConfig) (cwd: string option) : JS.Promise<Wrapped> =
        srt.wrapWithSandboxArgv (command, None, custom, None, cwd)

    /// The tools this config names srt must run. macOS names none — Seatbelt ships with
    /// the OS — so the list is empty there, and so is what a failed start there settles.
    let namedTools (config: SrtConfig) : string list =
        [ config.Bwrap; config.Socat; config.Ripgrep ] |> List.choose id

    /// What a failed start settled, read against what this process can see of the tools it
    /// named. Pure in the predicate, so the decision is pinned in the cheap tier — without
    /// a sandbox, and without a box that has to be having a bad minute.
    let startFailure (executable: string -> bool) (config: SrtConfig) : StartFailure =
        if namedTools config |> List.forall executable then NothingSettled else HostCannotConfine

    /// How many times a start that settled nothing is asked again, and how long it waits in
    /// between. A fork that could not be taken is a condition that passes — but only for
    /// somebody who waits and asks again, and srt asks exactly once.
    let private startAttempts = 3
    let private startBackoffMs = 250

    /// A start that failed, as the retry policy reads it: what this host's own tools say the
    /// failure MEANS, and the exception itself — kept because a host that cannot confine
    /// re-raises the provider's own error rather than a sentence written here.
    type StartFault = StartFailure * exn

    /// The shipped pace for a start that settled nothing: two further attempts, a quarter of
    /// a second apart. Constant and unjittered, because what is being waited out is a fork
    /// this box could not take just then — no provider to collide with, and no reason for the
    /// second wait to be longer than the first.
    let startPolicy (sleep: TimeSpan -> Async<unit>) : Resilience.Policy<StartFault> =
        { Schedule = Resilience.Schedule.constant (TimeSpan.FromMilliseconds (float startBackoffMs)) (startAttempts - 1)
          // A host that cannot confine says so on the first attempt and says it again on the
          // third: the tools it needs are not going to appear while it waits.
          Classify =
            fun (failure, _) ->
                match failure with
                | HostCannotConfine -> Resilience.Fatal
                | NothingSettled -> Resilience.Retry
          Sleep = sleep
          Observe = ignore }

    /// What a start that asked and never got an answer says. srt's own sentence — `ripgrep
    /// (/nix/store/…-ripgrep-15.2.0/bin/rg) not found` — sends whoever reads it to look for
    /// a tool that is right there, so it is quoted rather than passed on, next to the thing
    /// that contradicts it.
    let probeDidNotRun (config: SrtConfig) (attempts: int) (reason: string) : string =
        sprintf
            "srt refused to start %d times running: %s. Every tool it needs is executable in this process (%s). The failure is thus in srt's own dependency probe, not in the tool it names. That probe is a forked `which` under a one-second timeout. When it cannot take a fork, it reports the tool as not there."
            attempts
            reason
            (namedTools config |> String.concat ", ")

    /// Name srt's own egress bridge sockets in the read set, so a confined command can
    /// reach them.
    ///
    /// srt bind-mounts these sockets into every command it wraps, and the in-sandbox
    /// socat connects to them to carry proxied traffic back to the parent proxy. But a
    /// root-deny filesystem lays a tmpfs over the directory they live in — the system
    /// temp — and re-binds only the paths the policy named. Unnamed, the socket is
    /// masked: the socat connects to nothing, and every egress request comes back an
    /// empty reply with the destination never dialled. Naming it is what makes srt
    /// re-bind it AFTER the tmpfs.
    ///
    /// The socket stays where srt put it — a SHORT path in the system temp. Moving it
    /// under the session directory instead (so the existing tmp grant would cover it)
    /// overflows the unix-socket `sun_path` limit the moment that directory is deep,
    /// and srt cannot open the socket at all: `listen EINVAL`, no sandbox, no command.
    /// Both paths are absent off Linux, where Seatbelt needs no bridge; a socks path
    /// that reuses the http one in mux mode is de-duplicated, and only real files are
    /// named — a `--bind` of a path that does not exist fails the whole spawn.
    let private withBridgeSockets (srt: SandboxManager) (config: SrtConfig) : SrtConfig =
        let sockets =
            [ srt.getLinuxHttpSocketPath (); srt.getLinuxSocksSocketPath () ]
            |> List.choose id
            |> List.filter Fs.exists
            |> List.distinct
        match sockets with
        | [] -> config
        | _ -> { config with AllowRead = List.distinct (config.AllowRead @ sockets) }

    /// What passes between a session and the process that holds ONE sandbox's srt manager:
    /// a line of JSON each way, over the host's stdin and stdout.
    ///
    /// srt's manager is a process-wide singleton — one filtering proxy pair, one allowlist,
    /// one set of intercepted hosts, all read from the config it was initialized with and
    /// never from a spawn's own. One manager per sandbox is therefore one PROCESS per
    /// sandbox, and this is how the session talks to it. The session still spawns every
    /// command itself — the pty, the process group and the transcript stay where they are;
    /// what crosses is a command line in and a confined command line out.
    module HostWire =

        type Request =
            /// Initialize the manager with this sandbox's config. The first line, and once.
            | Start of SrtConfig
            | Wrap of id: int * command: string * cwd: string option

        type Reply =
            /// The manager is up, and this is where its filtering proxy listens. `None` is
            /// a manager that started none, which a backend that needs one refuses.
            | Ready of proxy: SeatbeltProxy option
            /// The manager did not start, in words; the host exits after saying so.
            | Refused of reason: string
            | Confined of id: int * argv: string list
            | Unconfined of id: int * reason: string

        let private strings (values: string list) : JsonValue = values |> List.map Encode.string |> Encode.list

        let private encodeConfig (config: SrtConfig) : JsonValue =
            let optional name (value: string option) = value |> Option.map (fun value -> name, Encode.string value)
            Encode.object (
                [ "denyRead", strings config.DenyRead
                  "allowRead", strings config.AllowRead
                  "allowWrite", strings config.AllowWrite
                  "allowedDomains", strings config.AllowedDomains
                  "allowUnixSockets", strings config.AllowUnixSockets
                  "allowAllUnixSockets", Encode.bool config.AllowAllUnixSockets
                  "weakNesting", Encode.bool config.WeakNesting
                  "allowGitConfig", Encode.bool config.AllowGitConfig
                  "filesystemDisabled", Encode.bool config.FilesystemDisabled ]
                @ List.choose
                    id
                    [ optional "bwrap" config.Bwrap
                      optional "socat" config.Socat
                      optional "ripgrep" config.Ripgrep ]
            )

        let private decodeConfig : Decoder<SrtConfig> =
            let strings = Decode.list Decode.string
            Decode.object (fun get ->
                { DenyRead = get.Required.Field "denyRead" strings
                  AllowRead = get.Required.Field "allowRead" strings
                  AllowWrite = get.Required.Field "allowWrite" strings
                  AllowedDomains = get.Required.Field "allowedDomains" strings
                  AllowUnixSockets = get.Required.Field "allowUnixSockets" strings
                  AllowAllUnixSockets = get.Required.Field "allowAllUnixSockets" Decode.bool
                  Bwrap = get.Optional.Field "bwrap" Decode.string
                  Socat = get.Optional.Field "socat" Decode.string
                  Ripgrep = get.Optional.Field "ripgrep" Decode.string
                  WeakNesting = get.Required.Field "weakNesting" Decode.bool
                  AllowGitConfig = get.Required.Field "allowGitConfig" Decode.bool
                  FilesystemDisabled = get.Required.Field "filesystemDisabled" Decode.bool })

        let request (request: Request) : string =
            match request with
            | Start config -> Encode.object [ "start", encodeConfig config ]
            | Wrap (id, command, cwd) ->
                Encode.object [
                    "wrap",
                    Encode.object (
                        [ "id", Encode.int id; "command", Encode.string command ]
                        @ (cwd |> Option.map (fun cwd -> "cwd", Encode.string cwd) |> Option.toList)
                    )
                ]
            |> Encode.toString 0

        let private decodeRequest : Decoder<Request> =
            Decode.oneOf [
                Decode.field "start" decodeConfig |> Decode.map Start
                Decode.field
                    "wrap"
                    (Decode.object (fun get ->
                        Wrap (
                            get.Required.Field "id" Decode.int,
                            get.Required.Field "command" Decode.string,
                            get.Optional.Field "cwd" Decode.string
                        )))
            ]

        let reply (reply: Reply) : string =
            match reply with
            | Ready proxy ->
                Encode.object [
                    "ready",
                    Encode.object (
                        match proxy with
                        | Some proxy -> [ "port", Encode.int proxy.Port; "token", Encode.string proxy.Token ]
                        | None -> []
                    )
                ]
            | Refused reason -> Encode.object [ "refused", Encode.string reason ]
            | Confined (id, argv) -> Encode.object [ "confined", Encode.object [ "id", Encode.int id; "argv", strings argv ] ]
            | Unconfined (id, reason) ->
                Encode.object [ "unconfined", Encode.object [ "id", Encode.int id; "reason", Encode.string reason ] ]
            |> Encode.toString 0

        let private decodeReply : Decoder<Reply> =
            Decode.oneOf [
                Decode.field
                    "ready"
                    (Decode.object (fun get ->
                        match get.Optional.Field "port" Decode.int, get.Optional.Field "token" Decode.string with
                        | Some port, Some token -> Ready (Some { SeatbeltProxy.Port = port; SeatbeltProxy.Token = token })
                        | _ -> Ready None))
                Decode.field "refused" Decode.string |> Decode.map Refused
                Decode.field
                    "confined"
                    (Decode.object (fun get ->
                        Confined (get.Required.Field "id" Decode.int, get.Required.Field "argv" (Decode.list Decode.string))))
                Decode.field
                    "unconfined"
                    (Decode.object (fun get ->
                        Unconfined (get.Required.Field "id" Decode.int, get.Required.Field "reason" Decode.string)))
            ]

        /// A line the host was sent. `None` for anything else: the session writes nothing
        /// else to it, so a line that is not a request is a fault the host reports and skips.
        let parseRequest (line: string) : Request option = Decode.fromString decodeRequest line |> Result.toOption

        /// A line the host printed. `None` for anything else — srt's own debug output, a
        /// warning from Node — which is a line for a person and is passed on as one.
        let parseReply (line: string) : Reply option = Decode.fromString decodeReply line |> Result.toOption

    /// Complete lines out of a stream of text chunks: each whole line to `onLine`, the
    /// unfinished tail kept for the next chunk.
    let private lines (onLine: string -> unit) : string -> unit =
        let mutable buffer = ""
        fun chunk ->
            buffer <- buffer + chunk
            let parts = buffer.Split '\n'
            buffer <- parts.[parts.Length - 1]
            for line in parts.[0 .. parts.Length - 2] do
                if line.Trim().Length > 0 then onLine line

    /// The host side: THIS process holds one sandbox's manager. `SandboxHost.fs` is the
    /// entry that runs it.
    module Host =

        /// Start srt's manager on exactly this sandbox's config. Nothing else will ever run
        /// under it, so the config it is initialized with is the whole of its network policy
        /// — the allowlist, the sockets and the interception are this sandbox's and no
        /// sibling's — and the filesystem profile rides each wrap as before.
        let private start (config: SrtConfig) : Async<Result<SandboxManager * SrtConfig, string>> =
            async {
                let! exports = Interop.awaitPromise (Fable.SandboxRuntime.load ())
                let srt = exports.SandboxManager
                if not (srt.isSupportedPlatform ()) then
                    return Error "this platform has no srt sandbox"
                else
                    let attempt (_: unit) =
                        async {
                            try
                                do! Interop.awaitPromise (srt.initialize (toJs config))
                                return Ok ()
                            with ex ->
                                return Error (startFailure Fs.executable config, ex)
                        }
                    // The schedule decides how many times and how long apart; what a
                    // settled failure MEANS is still this module's own answer.
                    match! Resilience.Policy.guard (startPolicy Resilience.Policy.sleep) attempt () with
                    // The bridge sockets are the manager's, settled once it is up: fold them
                    // into the config every wrap here uses.
                    | Ok () -> return Ok (srt, withBridgeSockets srt config)
                    // The provider's own error, unwrapped: a host missing a tool is told
                    // which one by srt, and a sentence written here would only paraphrase.
                    | Error (HostCannotConfine, ex) -> return Error ex.Message
                    | Error (NothingSettled, ex) -> return Error (probeDidNotRun config startAttempts ex.Message)
            }

        let private say (reply: HostWire.Reply) : unit = printfn "%s" (HostWire.reply reply)

        /// Serve wraps for one sandbox until the session closes stdin — by `Close`, or by
        /// dying, which closes it all the same (the kernel does, even on SIGKILL). Then the
        /// manager is reset, which takes srt's bridges and proxies down with it, and the
        /// process ends: a host never outlives the sandbox it confines.
        let serve () : unit =
            let mutable manager : Async<Result<SandboxManager * SrtConfig, string>> option = None
            let finish () =
                async {
                    match manager with
                    | None -> ()
                    | Some started ->
                        match! started with
                        | Ok (srt, _) -> try do! Interop.awaitPromise (srt.reset ()) with _ -> ()
                        | Error _ -> ()
                    Interop.exit 0
                }
                |> Async.StartImmediate
            let handle (request: HostWire.Request) =
                match request, manager with
                | HostWire.Start config, None ->
                    let started = start config |> Async.StartAsPromise
                    manager <- Some (Interop.awaitPromise started)
                    async {
                        match! Interop.awaitPromise started with
                        | Ok (srt, _) ->
                            // Read after `initialize` resolved, which is when the proxy
                            // listens. Every sandbox is told. Only a sandbox whose profile
                            // is written here (`SeatbeltSandbox`) uses the answer.
                            let proxy =
                                match srt.getProxyPort (), srt.getProxyAuthToken () with
                                | Some port, Some token -> Some { SeatbeltProxy.Port = port; SeatbeltProxy.Token = token }
                                | _ -> None
                            say (HostWire.Ready proxy)
                        | Error reason -> say (HostWire.Refused reason)
                    }
                    |> Async.StartImmediate
                | HostWire.Start _, Some _ -> eprintfn "srt host: a second start was ignored. This host confines one sandbox."
                | HostWire.Wrap (id, _, _), None -> say (HostWire.Unconfined (id, "the srt host has not been started"))
                | HostWire.Wrap (id, command, cwd), Some started ->
                    async {
                        match! started with
                        | Error reason -> say (HostWire.Unconfined (id, reason))
                        | Ok (srt, config) ->
                            try
                                let! wrapped = Interop.awaitPromise (wrapArgv srt command (toJs config) cwd)
                                match List.ofArray wrapped.argv with
                                | [] -> say (HostWire.Unconfined (id, "srt returned an empty argv"))
                                | argv -> say (HostWire.Confined (id, argv))
                            with ex ->
                                say (HostWire.Unconfined (id, ex.Message))
                    }
                    |> Async.StartImmediate
            let stdin = ProcessStreams.stdin ()
            stdin.onEnd finish
            Readables.text
                stdin
                (lines (fun line ->
                    match HostWire.parseRequest line with
                    | Some request -> handle request
                    | None -> eprintfn "srt host: not a request, skipped: %s" line))

    /// One sandbox's srt manager, running in a process of its own (`Host`). What the
    /// session holds of it: a way to confine a command line — which then runs holding only
    /// its own three descriptors (`holdingOnlyItsOwn`) — and a way to let it go.
    type private Confiner =
        { Wrap : string -> string option -> Async<Result<string list, string>>
          /// Where the host's manager filters egress, as the host said when it was ready.
          Proxy : SeatbeltProxy option
          /// End the host's input. It resets its manager and exits.
          Close : unit -> unit }

    /// Where the host's entry is: beside this module, which a bundle flattens into the
    /// bin's own file — so the packaged host sits beside the packaged session.
    let private hostEntry () : string = FileUrls.toPath (Interop.urlBesideModule "./SandboxHost.js")

    /// Start a host for one sandbox's config, and answer once its manager is up or has
    /// refused. A host that dies afterwards fails every wrap in flight and every one after
    /// it, in words: the sandbox it confined is gone with it, and nothing starts another
    /// behind the session's back.
    let private confine (config: SrtConfig) : Async<Result<Confiner, string>> =
        Async.FromContinuations (fun (cont, _, _) ->
            // stdin is a pipe on purpose: the host exits when it closes, so a host never
            // outlives the session that started it. Its stderr is this process's own.
            let child =
                ChildProcesses.spawn
                    (execPath ())
                    [ hostEntry () ]
                    { Cwd = None
                      Env = ChildEnv.Adding Map.empty
                      Streams = { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Inherit }
                      Detached = false }
            let input = ChildProcessStreams.stdin child
            let mutable nextId = 0
            let pending = Collections.Generic.Dictionary<int, Result<string list, string> -> unit> ()
            let mutable gone : string option = None
            let mutable settled = false
            let settle (result: Result<Confiner, string>) =
                if not settled then
                    settled <- true
                    cont result
            let lost (reason: string) =
                if Option.isNone gone then
                    gone <- Some reason
                    settle (Error reason)
                    let waiting = List.ofSeq pending.Values
                    pending.Clear ()
                    waiting |> List.iter (fun answer -> answer (Error reason))
            let send (request: HostWire.Request) = input.writeText (HostWire.request request + "\n") |> ignore
            let confiner =
                { Wrap =
                    fun command cwd ->
                        Async.FromContinuations (fun (answer, _, _) ->
                            match gone with
                            | Some reason -> answer (Error reason)
                            | None ->
                                nextId <- nextId + 1
                                pending.[nextId] <- answer
                                send (HostWire.Wrap (nextId, holdingOnlyItsOwn (platform ()) command, cwd)))
                  Proxy = None
                  Close = fun () -> if Option.isNone gone then input.finish () }
            let answered (id: int) (result: Result<string list, string>) =
                match pending.TryGetValue id with
                | true, answer ->
                    pending.Remove id |> ignore
                    answer result
                | _ -> ()
            // A write to a host that has already gone is an EPIPE on this stream; the exit
            // below is what reports it, so the stream's own error is only kept from
            // becoming an uncaught one.
            input.onError ignore
            ChildProcessStreams.onError child (fun error ->
                lost (sprintf "the srt host could not start: %s" (StreamError.describe error)))
            ChildProcessStreams.onExit child (fun code ->
                lost (sprintf "the srt host for this sandbox exited (%s)" (code |> Option.map string |> Option.defaultValue "signalled")))
            Readables.text
                (ChildProcessStreams.stdout child)
                (lines (fun line ->
                    match HostWire.parseReply line with
                    | Some (HostWire.Ready proxy) -> settle (Ok { confiner with Proxy = proxy })
                    | Some (HostWire.Refused reason) ->
                        settle (Error reason)
                        input.finish ()
                    | Some (HostWire.Confined (id, argv)) -> answered id (Ok argv)
                    | Some (HostWire.Unconfined (id, reason)) -> answered id (Error reason)
                    | None ->
                        match ChildProcesses.pid child with
                        | Some number -> eprintfn "[srt host %d] %s" number line
                        | None -> eprintfn "[srt host] %s" line))
            send (HostWire.Start config))

    /// One sandbox's filtering proxy, and the way to let it go.
    type Egress =
        { Proxy : SeatbeltProxy
          /// End the host that holds the proxy. Nothing reaches the network through it after.
          Close : unit -> unit }

    /// Start this policy's filtering proxy and nothing else of srt's: a host and its
    /// manager, on the policy's allowlist, wrapping no command.
    ///
    /// For a backend that confines with a profile of its own (`SeatbeltSandbox`) and still
    /// needs egress filtered by host, which a profile cannot do: Seatbelt matches an address
    /// and a port, never a name. The manager is started on the whole config, as `create`
    /// starts it, so the proxy's allowlist is the one a sandbox srt confined would have.
    let egressFor (tools: SrtTools) (policy: SandboxPolicy) : Async<Result<Egress, string>> =
        async {
            match! confine (configFor tools policy) with
            | Error reason -> return Error reason
            | Ok confiner ->
                match confiner.Proxy with
                | Some proxy -> return Ok { Proxy = proxy; Close = confiner.Close }
                | None ->
                    confiner.Close ()
                    return Error "srt's manager started no filtering proxy. A sandbox with no proxy has no egress to filter."
        }

    let create (tools: SrtTools) (host: HostSpec) : CreateSandbox =
        fun policy ->
            async {
                try
                    policy.WorkingDirectory |> Option.iter Fs.ensureDir
                    Fs.ensureDir (SessionLayout.tmpDir ())
                    let config = configFor tools policy
                    match! confine config with
                    | Error reason -> return Error (sprintf "srt sandbox failed: %s" reason)
                    | Ok confiner ->
                        let children = Children.Registry ()
                        // `line` is what srt's shell is to run; `exec` says where and with what.
                        let confinedAs (line: string) (exec: SandboxExec) =
                            async {
                                let env = mergeEnv (environment Map.empty policy) exec.Env
                                let cwd =
                                    SandboxPath.resolvedFrom policy.WorkingDirectory exec.WorkingDirectory
                                    |> Option.toObj
                                let! wrapped = confiner.Wrap line (startIn cwd)
                                return wrapped |> Result.map (fun argv -> argv, cwd, env)
                            }
                        let confined (exec: SandboxExec) =
                            let executable, arguments = entered host exec
                            confinedAs (commandLine executable arguments) exec
                        let spawn (exec: SandboxExec) (onChunk: OutputStream * string -> unit) =
                            async {
                                try
                                    match! confined exec with
                                    | Error reason -> return Error reason
                                    | Ok ([], _, _) -> return Error "srt returned an empty argv"
                                    | Ok (executable :: arguments, cwd, env) ->
                                        return Ok (children.Spawn (executable, arguments, cwd, env) onChunk)
                                with ex -> return Error ex.Message
                            }
                        // srt confines by the argv that it writes. The pipes of the process
                        // are those of the child, so the bytes go through unchanged.
                        let spawnBytes (exec: SandboxExec) (onChunk: OutputStream * byte [] -> unit) =
                            async {
                                try
                                    match! confined exec with
                                    | Error reason -> return Error reason
                                    | Ok ([], _, _) -> return Error "srt returned an empty argv"
                                    | Ok (executable :: arguments, cwd, env) ->
                                        return Ok (children.SpawnBytes (executable, arguments, cwd, env) onChunk)
                                with ex -> return Error ex.Message
                            }
                        return
                            Ok
                                { Ref = "srt"
                                  Spawn = spawn
                                  SpawnBytes = spawnBytes
                                  // srt confines by REWRITING the argv, so a pty costs little
                                  // extra here: wrap as `spawn` does, then open the pty on what
                                  // came back. The confinement is in the argv, not in how the
                                  // process is attached to a terminal.
                                  //
                                  // Except that on Linux the argv starts a new SESSION
                                  // (bubblewrap's `--new-session`), and a shell in a session
                                  // with no controlling terminal has no job control: ^C killed
                                  // the wrapper instead of the job. So there the shell is
                                  // started under `setsid --ctty`, which takes the terminal from
                                  // inside, and the pty is opened for it to take rather than
                                  // given to the wrapper — `Pty.spawnAdopting` and
                                  // `adoptingLine` have the whole of it.
                                  SpawnPty =
                                    if not (Pty.available ()) then None
                                    else
                                        Some (fun exec cols rows onOutput ->
                                            async {
                                                try
                                                    let entry, rest = entered host exec
                                                    let line =
                                                        match tools.Setsid with
                                                        | Some setsid -> adoptingLine setsid entry rest
                                                        | None -> commandLine entry rest
                                                    match! confinedAs line exec with
                                                    | Error reason -> return Error reason
                                                    | Ok ([], _, _) -> return Error "srt returned an empty argv"
                                                    | Ok (executable :: arguments, cwd, env) ->
                                                        match tools.Setsid with
                                                        | Some _ ->
                                                            return Pty.spawnAdopting executable arguments cwd env cols rows onOutput
                                                        | None -> return Pty.spawn executable arguments cwd env cols rows onOutput
                                                with ex -> return Error ex.Message
                                            })
                                  Shell = None
                                  // The job program of this session, which srt lets each
                                  // sandbox read (`SrtTools.Runtime`).
                                  Jobs = Some (JobProgram.runner ())
                                  // The host goes with the sandbox: its manager — the proxies
                                  // and bridges every command here reached the network through
                                  // — confined this sandbox and nothing else.
                                  Dispose =
                                    fun () ->
                                        async {
                                            children.KillAll ()
                                            confiner.Close ()
                                        } }
                with ex -> return Error (sprintf "srt sandbox failed: %s" ex.Message)
            }

    /// Wrap one command under a policy, yielding the argv that runs it confined. The
    /// agent CLI's spawner needs exactly this and nothing else around it: it is handed a
    /// command by the SDK and has to produce a confined process from it.
    ///
    /// Its host starts on the first wrap and is kept for the rest of the session — the
    /// agent sandbox lives as long as the session does. A start that failed is not kept:
    /// the next wrap asks again, which is what a start that settled nothing needs.
    ///
    /// The start directory arrives as an option — a child that starts wherever this process is
    /// is a case, not a path — and `wrapCwd` puts it in srt's own spelling below.
    let wrapperFor
        (tools: SrtTools)
        (policy: SandboxPolicy)
        : string -> string list -> string option -> Async<string list> =
        let config = configFor tools policy
        let started : JS.Promise<Result<Confiner, string>> option ref = ref None
        fun executable arguments directory ->
            async {
                let promise =
                    match started.Value with
                    | Some promise -> promise
                    | None ->
                        let promise = Async.StartAsPromise (confine config)
                        started.Value <- Some promise
                        promise
                match! Interop.awaitPromise promise with
                | Error reason ->
                    started.Value <- None
                    return failwith reason
                | Ok confiner ->
                    match! confiner.Wrap (commandLine executable arguments) (wrapCwd directory) with
                    | Ok [] -> return failwith "srt returned an empty argv"
                    | Ok argv -> return argv
                    | Error reason -> return failwith reason
            }

// --- seatbelt: macOS confinement under a profile written here -----------------------------

/// macOS's Seatbelt under a `SeatbeltProfile`: one `sandbox-exec` for each sandbox, handed
/// the profile. The first process in it is the sandbox's supervisor (`Supervisor.fs`), and
/// the supervisor starts each command as the argv that it is. No wrapper shell, so an argv
/// reaches its program as an argv.
///
/// One `sandbox-exec` and not one for each command, because Seatbelt keeps a signal to the
/// `sandbox-exec` that it came from. A process that made a session of its own once ran on
/// after its sandbox stopped, and nothing outside the sandbox could tell it from a process
/// of the host. The header of `Supervisor.fs` and the decision record of 2026-11-15 in
/// docs/decisions give the measurements.
///
/// What srt still does here is filter egress. A profile can admit a port and cannot admit
/// a host name, so the sandbox's one route out is the loopback port of srt's proxy
/// (`SrtSandbox.egressFor`), and the proxy holds the allowlist.
module SeatbeltSandbox =

    /// Where macOS keeps it. By path, as every tool a session execs is named: a
    /// `sandbox-exec` found on a sandbox's own PATH would be whichever one was put there.
    let private sandboxExec = "/usr/bin/sandbox-exec"

    /// Whether this platform has a Seatbelt at all. Asked before a sandbox is built, so a
    /// host that is not a Mac is refused in words and not by a missing binary.
    let hostedOn (platform: Node.Base.Platform) : Result<unit, string> =
        if platform = Node.Base.Platform.Darwin then Ok ()
        else Error "the seatbelt backend confines with macOS's Seatbelt, and this host is not a Mac. The confining backend here is srt."

    /// `hostedOn`, for the host this process runs on.
    let hostedHere () : Result<unit, string> = hostedOn (platform ())

    /// Where the supervisor's entry is: beside this module, which a bundle flattens into the
    /// bin's own file, so the packaged supervisor sits beside the packaged session.
    let private supervisorEntry () : string = FileUrls.toPath (Interop.urlBesideModule "./SandboxSupervisor.js")

    /// The `package.json` that Node reads before it runs the module at `entry`: the nearest
    /// one in the directories above the entry. `exists` says whether a file is there.
    let manifestAbove (exists: string -> bool) (entry: string) : string option =
        SeatbeltAbove.directories entry
        |> List.map (fun directory -> directory + "/package.json")
        |> List.tryFind exists

    /// What a sandbox reads so that Node can run the supervisor in it, beside
    /// `SrtTools.Runtime`.
    ///
    /// The supervisor is the one program of this package that runs INSIDE a sandbox. Node
    /// reads two things for it: the tree that holds the entry, by the rule for srt's own
    /// files (`SrtSandbox.installPrefix`), and the manifest of its package.
    /// Measured: without the manifest, Node does not start the entry, and says
    /// `Cannot read package config`. In a checkout of this repository the modules that the
    /// session depends on are in the Nix store, so nothing else makes the tree readable.
    let supervisorReads (ambient: Map<string, string>) (exists: string -> bool) (entry: string) : string list =
        SrtSandbox.runtimeReadPaths (platform ()) [ entry ] ambient @ Option.toList (manifestAbove exists entry)

    /// What a sandbox under `profile` is started as: `sandbox-exec`, the profile, and the
    /// supervisor as `runtime` runs it.
    ///
    /// The profile is an ARGUMENT, never a file. A file would have to live somewhere, the
    /// only places a session writes are places its sandboxes write too, and a profile a
    /// confined process can edit confines the next sandbox to whatever that process chose.
    let argvFor (profile: string) (runtime: string) (entry: string) : string * string list =
        sandboxExec, [ "-p"; profile; runtime; entry ]

    /// A spawn's environment: the policy's, then the request's, then the proxy's, so that
    /// nothing a repo or a command sets can point a client past the filter. git is told to
    /// present the proxy's credential with its first request, which is what srt's own
    /// wrapper tells it (`http.proxyAuthMethod=basic`).
    let environmentFor (proxy: SeatbeltProxy) (policy: SandboxPolicy) (exec: SandboxExec) : Map<string, string> =
        mergeEnv (mergeEnv (environment Map.empty policy) exec.Env) (SeatbeltProxy.environment proxy)
        |> withGitConfig [ "http.proxyAuthMethod", "basic" ]

    /// The request that starts `exec` as command `id` of a sandbox.
    ///
    /// Work stands behind the entrypoint its sandbox declared (`entered`), inside the
    /// profile like everything else that the supervisor starts. The environment is the
    /// whole of what the command gets, and it goes to that command only: a loan that a
    /// block holds is in the request of that block, and in no other.
    ///
    /// That keeps a loan out of the environment of each other command. It does not keep it
    /// from a command that asks the kernel: one `sandbox-exec` holds each command of the
    /// sandbox, and a profile lets a process read the environment of the processes of its
    /// own sandbox. docs/GAPS.md names that limit.
    let requestFor
        (proxy: SeatbeltProxy)
        (policy: SandboxPolicy)
        (host: HostSpec)
        (id: int)
        (exec: SandboxExec)
        : Supervisor.Wire.Request =
        let executable, arguments = entered host exec
        Supervisor.Wire.Run (
            id,
            executable,
            arguments,
            SandboxPath.resolvedFrom policy.WorkingDirectory exec.WorkingDirectory,
            environmentFor proxy policy exec
        )

    /// `requestFor`, for a command whose streams carry bytes: the same process, as a
    /// `RunBytes`.
    let bytesRequestFor
        (proxy: SeatbeltProxy)
        (policy: SandboxPolicy)
        (host: HostSpec)
        (id: int)
        (exec: SandboxExec)
        : Supervisor.Wire.Request =
        match requestFor proxy policy host id exec with
        | Supervisor.Wire.Run (id, executable, arguments, directory, environment) ->
            Supervisor.Wire.RunBytes (id, executable, arguments, directory, environment)
        | other -> other

    /// One sandbox's supervisor, as the session holds it.
    type private Supervised =
        { /// Start a command. The first argument makes the request from the id that the
          /// command gets.
          Run : (int -> Supervisor.Wire.Request) -> (OutputStream * string -> unit) -> Result<SandboxProcessHandle, string>
          /// Start a command whose streams carry bytes. The request is a `RunBytes`.
          RunBytes : (int -> Supervisor.Wire.Request) -> (OutputStream * byte [] -> unit) -> Result<SandboxByteHandle, string>
          /// Close the supervisor's input, which is the stop, and wait until it has gone.
          Stop : unit -> Async<unit> }

    /// How long a start waits for the supervisor to say that it is ready, in milliseconds.
    /// Measured: a supervisor is ready in about 60 ms.
    let private startPatienceMs : int = 30_000

    /// Whether `work` ended in `ms` milliseconds.
    let private within (ms: int) (work: Async<unit>) : Async<bool> =
        Async.FromContinuations (fun (cont, _, _) ->
            let mutable answered = false
            let answer (inTime: bool) =
                if not answered then
                    answered <- true
                    cont inTime
            let timer = JS.setTimeout (fun () -> answer false) ms
            async {
                do! work
                JS.clearTimeout timer
                answer true
            }
            |> Async.StartImmediate)

    /// How the supervisor's process ended, for a refusal or for the failure of a command.
    /// The registry of children answers -1 for a child that a signal ended.
    let private endOf (run: SandboxRun) : string =
        match run with
        | SandboxExited -1 -> "was ended by a signal"
        | SandboxExited code -> sprintf "ended with code %d" code
        | SandboxSignalled signal -> sprintf "was ended by %s" signal
        | SandboxRunFailed failure -> sprintf "did not start: %s" failure
        | SandboxKilledForMemory kill -> sprintf "was %s" (MemoryKill.described kill)

    /// What a supervisor that was ready left behind when it ended: nothing when its stop
    /// ended each process of the sandbox, and the reason when processes can still run.
    ///
    /// A supervisor ends by itself only after a stop, and its code says how that stop ended
    /// (`Supervisor.ExitCode`). Each other end came from outside its control: a command that
    /// signalled it, or the system when memory was short. Such a supervisor made no stop.
    let leftBehind (run: SandboxRun) : string option =
        match run with
        | SandboxExited code when code = Supervisor.ExitCode.ended -> None
        | SandboxExited code when code = Supervisor.ExitCode.left ->
            Some "its stop gave up while some processes still took the ending signal"
        | SandboxExited code when code = Supervisor.ExitCode.unproven ->
            Some "its stop made no pass, because nothing proved that a profile confined the supervisor"
        | SandboxExited _
        | SandboxSignalled _
        | SandboxRunFailed _
        | SandboxKilledForMemory _ -> Some (sprintf "it %s, which is no end of its own, so it made no stop" (endOf run))

    /// Why a sandbox whose supervisor ended by itself or from outside answers each command
    /// with a failure, in words. The session did not stop the sandbox.
    let afterReady (run: SandboxRun) : string =
        match leftBehind run with
        | None ->
            "the supervisor of this sandbox failed. It ended each process of the sandbox, and left. Stop the sandbox and start it again"
        | Some why ->
            sprintf
                "the supervisor of this sandbox has gone: %s. Processes of the sandbox can still run, and the session cannot end them. Stop the sandbox and start it again"
                why

    /// The line that carries `request` to a supervisor, or the refusal of a request that is
    /// longer than a supervisor reads (`Supervisor.Wire.lineLimit`). A supervisor drops such
    /// a line, and the command would get no answer.
    let lineFor (request: Supervisor.Wire.Request) : Result<string, string> =
        let line = Supervisor.Wire.request request
        if line.Length > Supervisor.Wire.lineLimit then
            Error (
                sprintf
                    "the command is %d characters as a request, with its arguments and its environment. A supervisor reads a request of %d characters at most"
                    line.Length
                    Supervisor.Wire.lineLimit)
        else
            Ok line

    /// Start the supervisor of one sandbox under `profile`, and answer when it is ready, or
    /// when it refuses.
    ///
    /// A supervisor that ends afterwards fails each command in flight and each one after
    /// it, in words: the sandbox that it held has gone with it, and nothing starts another
    /// behind the session's back. The words say whether processes of the sandbox can still
    /// run (`leftBehind`): a supervisor that something ended from outside made no stop.
    let private supervise
        (children: Children.Registry)
        (profile: string)
        (entry: string)
        (directory: string)
        : Async<Result<Supervised, string>> =
        Async.FromContinuations (fun (cont, _, _) ->
            let commands = Collections.Generic.Dictionary<int, (OutputStream * string -> unit) * OneShot<SandboxRun>> ()
            // The readers of the commands that carry bytes. Such a command is also in
            // `commands`, which holds its end, with a reader of text that gets nothing.
            let byteReaders = Collections.Generic.Dictionary<int, OutputStream * byte [] -> unit> ()
            let mutable nextId = 0
            let mutable gone : string option = None
            let mutable stopping = false
            let mutable settled = false
            // The supervisor said that it is ready, so it can have commands.
            let mutable ready = false
            // Why processes of the sandbox can still run, after a supervisor that was ready
            // ended and its stop did not end each one (`leftBehind`).
            let mutable remains : string option = None
            // The session gave up on a supervisor that did not leave, and ends it.
            let mutable gaveUp = false
            let mutable supervisor : SandboxProcessHandle option = None
            // What `sandbox-exec` or the supervisor said before the supervisor was ready.
            // `sandbox-exec` reports here a profile that Seatbelt cannot read.
            let mutable complaints = ""
            let mutable patience : int option = None
            let settle (result: Result<Supervised, string>) =
                if not settled then
                    settled <- true
                    patience |> Option.iter JS.clearTimeout
                    cont result
            let finish (id: int) (run: SandboxRun) =
                match commands.TryGetValue id with
                | true, (_, ended) ->
                    commands.Remove id |> ignore
                    byteReaders.Remove id |> ignore
                    ended.Settle run
                | _ -> ()
            // Nothing goes to the supervisor after its input closed: Node ends a process for
            // a write to a stream that it ended.
            let write (line: string) =
                match supervisor, gone with
                | Some handle, None when not stopping -> handle.WriteStdin (line + "\n")
                | _ -> ()
            let send (request: Supervisor.Wire.Request) = write (Supervisor.Wire.request request)
            // Give a command its id, keep its reader of text and its end, and send its
            // request. The answer is the id and the end.
            let admit
                (toRequest: int -> Supervisor.Wire.Request)
                (onChunk: OutputStream * string -> unit)
                : Result<int * OneShot<SandboxRun>, string> =
                match gone with
                | _ when stopping -> Error "this sandbox stops, and starts no command"
                | Some reason -> Error reason
                | None ->
                    let id = nextId + 1
                    match lineFor (toRequest id) with
                    | Error refusal -> Error refusal
                    | Ok line ->
                        nextId <- id
                        let ended = OneShot<SandboxRun> ()
                        commands.[id] <- (onChunk, ended)
                        write line
                        Ok (id, ended)
            let supervised : Supervised =
                { Run =
                    fun toRequest onChunk ->
                        admit toRequest onChunk
                        |> Result.map (fun (id, ended) ->
                            { // A large input goes as requests of a bounded size, so
                              // no line of the wire is as long as the input.
                              WriteStdin = fun text -> Supervisor.Wire.inputs id text |> List.iter send
                              CloseStdin = fun () -> send (Supervisor.Wire.EndInput id)
                              Kill = fun () -> send (Supervisor.Wire.Cancel id)
                              Exited = ended.Await })
                  RunBytes =
                    fun toRequest onChunk ->
                        match admit toRequest ignore with
                        | Error refusal -> Error refusal
                        | Ok (id, ended) ->
                            // The supervisor says nothing about a command before it reads
                            // the request, and it reads no request in this turn. So the
                            // reader is here before the first output.
                            byteReaders.[id] <- onChunk
                            Ok
                                { WriteBytes = fun bytes -> Supervisor.Wire.inputsOfBytes id bytes |> List.iter send
                                  CloseInput = fun () -> send (Supervisor.Wire.EndInput id)
                                  Kill = fun () -> send (Supervisor.Wire.Cancel id)
                                  Exited = ended.Await }
                  Stop =
                    fun () ->
                        async {
                            match supervisor, gone with
                            | Some handle, None ->
                                stopping <- true
                                handle.CloseStdin ()
                                // The supervisor says how long its stop can take. A shorter
                                // wait would end it in the middle of its stop, and its
                                // processes would stay.
                                let! left =
                                    within
                                        Supervisor.longestStopMs
                                        (async {
                                            let! _ = handle.Exited
                                            return ()
                                        })
                                if not left then
                                    gaveUp <- true
                                    eprintfn
                                        "seatbelt sandbox: the supervisor did not leave in %d ms after its input closed. The session ends it, and processes of the sandbox can still run"
                                        Supervisor.longestStopMs
                            | _ ->
                                // The supervisor ended before this stop, so this stop ends
                                // no process.
                                stopping <- true
                                remains
                                |> Option.iter (fun why ->
                                    eprintfn
                                        "seatbelt sandbox: this stop ended no process, because the supervisor of this sandbox had gone: %s. Processes of the sandbox can still run"
                                        why)
                        } }
            let onEvent (line: string) =
                match Supervisor.Wire.parseEvent line with
                | Some Supervisor.Wire.Ready ->
                    ready <- true
                    settle (Ok supervised)
                | Some (Supervisor.Wire.Refused reason) ->
                    settle (Error (sprintf "the supervisor of this sandbox refused to start. It said: %s" reason))
                | Some (Supervisor.Wire.Output (id, stream, text)) ->
                    match commands.TryGetValue id with
                    | true, (onChunk, _) ->
                        match stream with
                        | Supervisor.Wire.Out -> onChunk (Stdout, text)
                        | Supervisor.Wire.Err -> onChunk (Stderr, text)
                    | _ -> ()
                | Some (Supervisor.Wire.OutputBytes (id, stream, base64)) ->
                    match byteReaders.TryGetValue id with
                    | true, onChunk ->
                        // A line that is not base64 is not an output of this protocol.
                        let bytes = try Some (Convert.FromBase64String base64) with _ -> None
                        match bytes, stream with
                        | Some bytes, Supervisor.Wire.Out -> onChunk (Stdout, bytes)
                        | Some bytes, Supervisor.Wire.Err -> onChunk (Stderr, bytes)
                        | None, _ -> ()
                    | _ -> ()
                // -1, "the OS gave us none", for a command a signal took: what the registry
                // of children answered when each command was a child of this process.
                | Some (Supervisor.Wire.Ended (id, code)) -> finish id (SandboxExited (code |> Option.defaultValue -1))
                | Some (Supervisor.Wire.NotStarted (id, reason)) -> finish id (SandboxRunFailed reason)
                | Some (Supervisor.Wire.Stopped []) -> ()
                | Some (Supervisor.Wire.Stopped left) ->
                    eprintfn
                        "seatbelt sandbox: when its stop gave up, %d processes still took the ending signal (pids %s)"
                        (List.length left)
                        (left |> List.map string |> String.concat ", ")
                | Some (Supervisor.Wire.NotStopped reason) -> eprintfn "seatbelt sandbox: the stop ended no process. %s" reason
                | None -> eprintfn "[sandbox supervisor] %s" line
            let read =
                Supervisor.Wire.lines
                    onEvent
                    (fun () ->
                        eprintfn
                            "seatbelt sandbox: the supervisor wrote a line of more than %d characters, which is no event. The session dropped it"
                            Supervisor.Wire.lineLimit)
            let executable, arguments = argvFor profile Node.Api.``process``.execPath entry
            let spawned =
                children.Spawn
                    (executable, arguments, directory, Map.empty)
                    (fun (stream, text) ->
                        match stream with
                        | Stdout -> read text
                        | Stderr ->
                            if settled then eprintf "%s" text
                            else complaints <- complaints + text)
            supervisor <- Some spawned
            // A supervisor that says nothing is a sandbox that does not start, in words.
            patience <-
                Some (
                    JS.setTimeout
                        (fun () ->
                            if not settled then
                                settle (Error (sprintf "the supervisor of this sandbox was not ready in %d ms" startPatienceMs))
                                spawned.Kill ())
                        startPatienceMs
                )
            async {
                let! run = spawned.Exited
                let reason =
                    if ready then
                        afterReady run
                    elif complaints.Trim () = "" then
                        sprintf "the supervisor of this sandbox %s before it was ready" (endOf run)
                    else
                        sprintf "the supervisor of this sandbox %s before it was ready. It said: %s" (endOf run) (complaints.Trim ())
                gone <- Some reason
                // A supervisor that was ready can have commands, so how it ended says whether
                // their processes can still run. The session says so where it happens. A
                // supervisor that refused, or that was not ready in time, started none.
                if ready then
                    remains <- leftBehind run
                    match stopping, remains with
                    | false, _ -> eprintfn "seatbelt sandbox: %s" reason
                    | true, Some why when not gaveUp ->
                        eprintfn
                            "seatbelt sandbox: the stop of this sandbox is not complete. Its supervisor has gone: %s. Processes of the sandbox can still run"
                            why
                    | true, _ -> ()
                let waiting = List.ofSeq commands.Values
                commands.Clear ()
                // A command that still ran when the sandbox stopped ends as one that a signal
                // took. A supervisor that ended by itself fails each command in words.
                waiting |> List.iter (fun (_, ended) -> ended.Settle (if stopping then SandboxExited -1 else SandboxRunFailed reason))
                settle (Error reason)
            }
            |> Async.StartImmediate
            send (Supervisor.Wire.Hello (int Node.Api.``process``.pid, int (Node.Api.``process``.getuid ()))))

    /// No terminal yet (`SpawnPty = None`), and that is a statement about what has been
    /// built, not about Seatbelt. A shell with job control opens `/dev/tty`, which the
    /// kernel judges as the terminal's own device, so the profile has to name that device.
    /// Naming `/dev/ttys*` (srt's `allowPty`) admits every terminal the user has open along
    /// with this one. Naming the one needs the pty opened before the profile is written.
    /// Until that is done a terminal here runs each block as its own command.
    ///
    /// `own` is the directory from which down each directory is Yession's own. The
    /// sandbox lists the directories above its trees, and `SeatbeltAbove` says which
    /// trees count and which directories it may list. The check runs before the proxy
    /// starts, so a sandbox that the layout refuses starts nothing.
    let create (tools: SrtTools) (host: HostSpec) (own: string option) : CreateSandbox =
        fun policy ->
            async {
                try
                    policy.WorkingDirectory |> Option.iter Fs.ensureDir
                    Fs.ensureDir (SessionLayout.tmpDir ())
                    // The path the kernel will check. Seatbelt matches a file's own
                    // path, never a spelling that reaches it through a symlink, and
                    // srt resolved a policy's paths for the profile it wrote. A path
                    // that is not there yet stays as it was written: a cache
                    // directory a tool has yet to make is ordinary.
                    let real (path: string) = Fs.canonical path |> Option.defaultValue path
                    let above =
                        SeatbeltAbove.listed
                            (own |> Option.map real)
                            Fs.everyAccountLists
                            (policy.WorkingDirectory |> Option.map real)
                            (policy.ReadPaths @ policy.WritePaths @ [ SessionLayout.tmpDir () ] |> List.map real)
                    match above with
                    | Error refusal -> return Error (sprintf "seatbelt sandbox failed: %s" refusal)
                    | Ok above ->
                    match! SrtSandbox.egressFor tools policy with
                    | Error reason -> return Error (sprintf "seatbelt sandbox failed: %s" reason)
                    | Ok egress ->
                        let entry = supervisorEntry ()
                        let onThisHost =
                            { RuntimePaths =
                                tools.Runtime
                                @ supervisorReads (ambientEnv ()) Fs.exists entry
                                @ supervisorReads (ambientEnv ()) Fs.exists (JobProgram.entry ())
                                |> List.distinct
                                |> List.map real
                              Tmp = real (SessionLayout.tmpDir ())
                              ProxyPort = Some egress.Proxy.Port
                              Above = above }
                        let asTheKernelSeesIt =
                            { policy with
                                ReadPaths = policy.ReadPaths |> List.map real
                                WritePaths = policy.WritePaths |> List.map real
                                Sockets = policy.Sockets |> List.map real }
                        match SeatbeltProfile.forPolicy onThisHost asTheKernelSeesIt with
                        | Error refusal ->
                            egress.Close ()
                            return Error (sprintf "seatbelt sandbox failed: %s" refusal)
                        | Ok profile ->
                            // Rendered once: the policy is fixed for the sandbox's life, and
                            // this text confines the one `sandbox-exec` of the sandbox.
                            let text = SeatbeltProfile.render profile
                            let children = Children.Registry ()
                            // The supervisor starts in the temporary directory, which each
                            // sandbox reads. A command names its own directory.
                            match! supervise children text entry onThisHost.Tmp with
                            | Error reason ->
                                children.KillAll ()
                                egress.Close ()
                                return Error (sprintf "seatbelt sandbox failed: %s" reason)
                            | Ok supervised ->
                                let spawn (exec: SandboxExec) (onChunk: OutputStream * string -> unit) =
                                    async {
                                        try
                                            return supervised.Run (fun id -> requestFor egress.Proxy policy host id exec) onChunk
                                        with ex -> return Error ex.Message
                                    }
                                // The supervisor holds the pipes of the command, and one line
                                // of JSON carries each message. So base64 carries the bytes
                                // on that wire (`Supervisor.Wire.RunBytes`).
                                let spawnBytes (exec: SandboxExec) (onChunk: OutputStream * byte [] -> unit) =
                                    async {
                                        try
                                            return supervised.RunBytes (fun id -> bytesRequestFor egress.Proxy policy host id exec) onChunk
                                        with ex -> return Error ex.Message
                                    }
                                return
                                    Ok
                                        { Ref = "seatbelt"
                                          Spawn = spawn
                                          SpawnBytes = spawnBytes
                                          SpawnPty = None
                                          Shell = None
                                          // The job program of this session, which the
                                          // profile lets each sandbox read and run
                                          // (`SeatbeltHost.RuntimePaths`).
                                          Jobs = Some (JobProgram.runner ())
                                          // The stop is the end of the supervisor's input: the
                                          // supervisor ends each process of the sandbox, and
                                          // leaves. The registry then holds a supervisor only if
                                          // it did not leave in time. The proxy goes with the
                                          // sandbox, as srt's host does with the sandbox it
                                          // confined.
                                          Dispose =
                                            fun () ->
                                                async {
                                                    do! supervised.Stop ()
                                                    children.KillAll ()
                                                    egress.Close ()
                                                } }
                with ex -> return Error (sprintf "seatbelt sandbox failed: %s" ex.Message)
            }

// --- The AgentSandbox: where the agent CLI process runs ----------------------------------

/// Extra names the agent CLI may inherit beyond the host baseline: outbound-proxy
/// configuration, without which a proxied deployment's CLI cannot reach the API.
let agentPassthroughNames : string list =
    [ "HTTP_PROXY"; "HTTPS_PROXY"; "NO_PROXY"; "http_proxy"; "https_proxy"; "no_proxy"
      "NODE_EXTRA_CA_CERTS"; "SSL_CERT_FILE" ]

/// The agent CLI's confinement (PR 2 of the sandboxing plan): the SDK stays in-process;
/// the CLI it spawns goes through the `spawnClaudeCodeProcess` seam with a policy env.
/// Host tier here; the srt wrap arrives with the srt backend.
module AgentSandbox =

    open Yession.Domain.Agent

    /// The spawned CLI's WHOLE environment: the host baseline + proxy passthrough, a
    /// per-session scratch HOME (the CLI writes `~/.claude` state there), and exactly
    /// one credential — the turn's resolved credential displaces both ambient
    /// credential variables by construction (the allowlist never admits them), and the
    /// documented ambient last resort passes exactly those two through.
    let envFor (ambient: Map<string, string>) (home: string) (credential: (string * string) option) : Map<string, string> =
        let baseline =
            ambient
            |> Map.filter (fun name _ ->
                List.contains name hostBaselineNames || List.contains name agentPassthroughNames)
        let credentials =
            match credential with
            | Some (name, value) -> Map.ofList [ name, value ]
            | None ->
                [ "ANTHROPIC_API_KEY"; "CLAUDE_CODE_OAUTH_TOKEN" ]
                |> List.choose (fun name -> ambient |> Map.tryFind name |> Option.map (fun value -> name, value))
                |> Map.ofList
        mergeEnv baseline (Map.add "HOME" home credentials)

    /// The agent's own sandbox policy: it reads and writes its scratch HOME and nothing
    /// else of the operator's, and reaches only the hosts the operator's profile allows
    /// (`AgentProfile.Network`). `WorkingDirectory` is left to the SDK, which asks for the
    /// scratch HOME (`Agent.optionsFor`).
    let policyFor (network: AgentHost list) (home: string) (env: Map<string, string>) : SandboxPolicy =
        { ReadPaths = [ home ]
          WritePaths = [ home ]
          AllowedDomains = Some (network |> List.map AgentHost.value)
          // The agent CLI talks to no local daemon. A socket nobody named is unreachable,
          // which is what this says.
          Sockets = []
          Binds = []
          Volumes = []
          SeatbeltRules = []
          Devices = []
          LinuxCapabilities = []
          Realisation = []
          Env = env
          WorkingDirectory = None
          Filesystem = Confined
          Derived = Map.empty }

    /// Where a spawn request says to start the child: `None` for a request that named no
    /// directory. Both spawners read the request here and hand this on as it is — each
    /// consumer's own spelling of absence (`spawn`'s `undefined`, srt's falsy `cwd`) is
    /// produced at that consumer's boundary, by whatever knows what it means there.
    ///
    /// The SDK spells "none" both ways — an absent field and the empty string — and the
    /// difference is not cosmetic: `spawn` handed `cwd: ''` fails with ENOENT rather than
    /// inheriting this process's directory.
    let startDirectory (options: Sdk.SpawnOptions) : string option =
        match options.cwd with
        | None
        | Some "" -> None
        | Some directory -> Some directory

    /// Take the child's whole process GROUP down, and tell Node the child was asked to die.
    ///
    /// Both signals are sent, and neither is a fallback for the other — they answer different
    /// halves of one request. The GROUP is what `detached: true` bought and what the agent CLI
    /// needs: it spawns children of its own, and a signal to the leader alone leaves them
    /// running. `child.kill` is the only thing that sets Node's `killed`, which is what the SDK
    /// reads to know a kill has been ASKED for — the group signal never touches it, so a
    /// host-backend child torn down by the group alone answered `false` while it was dying, and
    /// the srt stand-in answered `true` for the same event.
    ///
    /// Every failure is swallowed on purpose — this is asked while something is being torn
    /// down, and a process that is already gone is the answer that was wanted.
    ///
    /// A child that did not start gets neither signal, and Node's `killed` stays `false` for
    /// it. It has no group and no process, and Node's own `kill` of it can reach the process
    /// group of this session (`ChildProcesses.signalGroup`, `signal`).
    let private killTree (child: ChildProcess) (signal: string) : unit =
        ChildProcesses.signalGroup child signal |> ignore
        try ChildProcesses.signal child signal |> ignore with _ -> ()

    // The SDK's `spawnClaudeCodeProcess` seam. The env arriving in `options.env` IS the
    // policy env (it flows from the query's `env` option), so the spawner passes it
    // verbatim — which is what `spawnWithEnv` is for. `detached: true` makes the CLI a
    // process-group leader, and the kill on `options.signal` takes the whole tree — that
    // signal is the SDK's FORWARDED one, firing only after its stdin-EOF + grace window, so
    // the force-kill never pre-empts the CLI's graceful shutdown.

    /// The host-backend agent spawner, handed to the SDK as `spawnClaudeCodeProcess`.
    let hostClaudeSpawner () : Sdk.Spawner =
        Sdk.Spawner (fun options ->
            let child =
                spawnWithEnv options.command (List.ofArray options.args) options.env (startDirectory options) Pipe true

            let abort () = killTree child "SIGKILL"

            match options.signal with
            | Some signal -> if signal.aborted then abort () else signal.onAbort abort
            | None -> ()

            Sdk.SpawnedProcess.ofChild child)

    // The srt spawner has one problem the host spawner does not: the SDK's seam is
    // SYNCHRONOUS (`options => process`) and srt's wrap is asynchronous (it resolves the
    // profile and waits on the proxy). So the process the SDK gets back is a stand-in
    // whose streams are already live — writes queue in `stdin`, reads wait on `stdout` —
    // and the real child is joined to them the moment the wrap resolves. Nothing here
    // decides anything: it buffers, pipes, forwards the two events the interface has, and
    // remembers a kill that arrived before there was anything to kill.

    /// What the stand-in remembers while srt is still wrapping, and answers about the child
    /// once there is one.
    ///
    /// Its whole business with the child is KILLING it, which is why a kill is all it holds
    /// of one. A kill that arrives before the wrap resolves has nothing to send a signal to,
    /// and dropping it would leave a process running that the SDK believes it has already
    /// stopped — so the signal is remembered here, and delivered the moment there is
    /// something to deliver it to.
    type Standin () =
        let mutable kill : (string -> unit) option = None
        let mutable killed = false
        let mutable pending : string option = None
        let mutable exited : int option = None

        /// Whether `Kill` has been CALLED. Node's own meaning of `child.killed`: true from
        /// the moment the SDK asks, not from the moment anything dies.
        member _.Killed = killed

        /// The code the child ended with, `None` until it has — and for a child a signal
        /// ended, which Node reports without a code.
        member _.ExitCode = exited

        member _.Exited (code: int option) = exited <- code

        /// The child has arrived. Joining and flushing are ONE verb because a caller that
        /// could do the first without the second is the caller that loses a kill.
        member _.Joined (killWith: string -> unit) =
            kill <- Some killWith
            pending |> Option.iter killWith
            pending <- None

        /// `kill(signal)`, as Node's `ChildProcess` answers it: `true` for "the signal was
        /// sent", and `SIGTERM` when the caller named none, which is Node's own default and
        /// what the SDK relies on for a graceful stop.
        member _.Kill (signal: string) : bool =
            let chosen = if isNullOrUndefined signal || signal = "" then "SIGTERM" else signal
            killed <- true

            match kill with
            | Some killWith -> killWith chosen
            | None -> pending <- Some chosen

            true

    /// The srt-backend agent spawner: the same seam, with the CLI coming up inside the
    /// sandbox `wrap` describes.
    let srtClaudeSpawner (wrap: string -> string list -> string option -> Async<string list>) : Sdk.Spawner =
        Sdk.Spawner (fun options ->
            let relay = createRelay ()
            let stdin = Node.Api.stream.PassThrough.Create<string> ()
            let stdout = Node.Api.stream.PassThrough.Create<string> ()
            let stderr = Node.Api.stream.PassThrough.Create<string> ()
            let standin = Standin ()

            let join (executable: string) (arguments: string list) =
                let child =
                    spawnWithEnv executable arguments options.env (startDirectory options) Pipe true

                stdin.pipe child.stdin |> ignore
                child.stdout.pipe stdout |> ignore
                child.stderr.pipe stderr |> ignore

                // Relayed as the values Node handed over, not as F# rebuilt them: the SDK's
                // own listener compares the code against `null`.
                child.on (
                    "exit",
                    (fun (code: int option) (signal: string option) ->
                        standin.Exited code
                        relay.exited (code, signal)))
                |> ignore

                ChildProcessStreams.onError child (fun error -> relay.failed error)
                standin.Joined (killTree child)

            async {
                try
                    match! wrap options.command (List.ofArray options.args) (startDirectory options) with
                    | executable :: arguments -> join executable arguments
                    // Unreachable: `wrapperFor` refuses an empty argv before it returns
                    // one. Said rather than assumed, because the alternative is a
                    // stand-in nothing ever joins and a turn that hangs instead of
                    // reporting.
                    | [] -> failwith "srt returned an empty argv"
                with error ->
                    relay.failed (StreamError.ofThrown error)
            }
            |> Async.StartImmediate

            let proxy =
                Sdk.SpawnedProcess.standingIn
                    stdin
                    stdout
                    stderr
                    (fun () -> standin.Killed)
                    (fun () -> standin.ExitCode)
                    standin.Kill
                    relay

            match options.signal with
            | Some signal ->
                let abort () = proxy.kill "SIGKILL" |> ignore
                if signal.aborted then abort () else signal.onAbort abort
            | None -> ()

            proxy)

    /// The spawner for the configured agent backend. Docker and seatbelt are not one:
    /// `parseAgent` refused each at boot.
    let claudeSpawnerFor
        (backend: SandboxBackend)
        (network: AgentHost list)
        (ambient: Map<string, string>)
        (home: string)
        (env: Map<string, string>)
        : Sdk.Spawner =
        match backend with
        | SrtBackend ->
            // The tools parse fail-closed, and SessionMain has already had this value
            // accepted at boot — a bad one cannot first appear here, mid-turn.
            match SrtSandbox.toolsFrom ambient with
            | Error reason -> failwithf "agent sandbox: %s" reason
            | Ok tools ->
                let policy = policyFor network home env
                srtClaudeSpawner (SrtSandbox.wrapperFor tools policy)
        | HostBackend
        | SeatbeltBackend
        | DockerBackend -> hostClaudeSpawner ()

    /// Everything the SDK needs to run one turn's CLI: the environment to give it, the
    /// scratch HOME it starts in, and the spawner that puts it behind the seam.
    ///
    /// One verb, because those two are one decision seen twice. The map the SDK is handed
    /// and the map the sandbox POLICY confines have to be the SAME map — a caller that
    /// built one and passed the other would run the CLI with a credential its own policy
    /// never admitted. The scratch HOME belongs to the same decision: the policy names it,
    /// so a caller that skipped creating it would confine the CLI to a directory that is
    /// not there.
    ///
    /// The backend arrives as a VALUE, settled once at session boot, and is deliberately
    /// NOT read from the environment here. It used to be, and that second reader carried a
    /// second default that disagreed with the first: a deployment setting nothing ran the
    /// CLI unconfined while its own session had already accepted, and validated the tools
    /// for, srt. `YES008` is what keeps it to one reader.
    let prepare
        (backend: SandboxBackend)
        (network: AgentHost list)
        (dataDir: string)
        (credential: (string * string) option)
        : {| Env : Map<string, string>; Home : string; Spawner : Sdk.Spawner |} =
        let home = SessionLayout.agentHome dataDir
        Fs.ensureDir home
        let ambient = ambientEnv ()
        let env = envFor ambient home credential
        {| Env = env; Home = home; Spawner = claudeSpawnerFor backend network ambient home env |}

// --- Backend selection --------------------------------------------------------------------

/// The session's `CreateSandbox` for its configured backend. `Error` fails the session
/// at boot — fail closed, never a silent fallback to a weaker backend.
///
/// `own` is the directory from which down each directory is Yession's own: the Manager's
/// data directory. Only the seatbelt backend reads it (`SeatbeltAbove`). `None` is a
/// caller that has no such directory.
let forBackend
    (own: string option)
    (backend: SandboxBackend)
    (network: DockerSandbox.Network)
    (name: string)
    (spec: EnvironmentSpec)
    : Result<CreateSandbox, string> =
    let ambient = ambientEnv ()
    // The tools are srt's record, read the same way: what stays readable on this host, and
    // where the package is whose proxy this backend starts.
    let seatbelt (host: HostSpec) =
        SeatbeltSandbox.hostedHere ()
        |> Result.bind (fun () -> SrtSandbox.toolsFrom ambient)
        |> Result.map (fun tools -> SeatbeltSandbox.create tools host own)
    match backend, spec.Runtime with
    // The one question the union cannot settle: whether this BACKEND hosts containers. The
    // backend is the operator's and the spec is partly the repo's, so they are authored by
    // different people and meet only here. Refused rather than ignored — a sandbox that
    // silently did not run what it was asked to run is worse than one that says so.
    | (HostBackend | SrtBackend | SeatbeltBackend), Container container ->
        Error (
            sprintf
                "this session's work sandbox is %s. It runs no container.%s A container needs the docker backend."
                (SandboxBackend.describe backend)
                (match container.Command with
                 | Some command -> sprintf " It thus has nothing to run '%s' as." command
                 | None -> ""))
    | HostBackend, Confinement -> Ok (HostSandbox.create HostSpec.none)
    | HostBackend, OnHost host -> Ok (HostSandbox.create host)
    // Docker always IS a container; a spec that asked for nothing in particular gets the
    // defaults rather than a second, container-less docker path.
    | DockerBackend, Container container -> Ok (DockerSandbox.create network name spec container)
    | DockerBackend, Confinement -> Ok (DockerSandbox.create network name spec ContainerSpec.defaults)
    // The same question the other way round: a body that is the host's own userland, under
    // a backend that only runs containers. Only a session sandbox can get here, on a
    // session whose operator chose docker for its own.
    | DockerBackend, OnHost _ ->
        Error "this session's work sandbox is docker. It runs a container, and this sandbox declares the host's own userland (`host:`). A host sandbox needs the srt, seatbelt or host backend."
    | SrtBackend, Confinement ->
        SrtSandbox.toolsFrom ambient |> Result.map (fun tools -> SrtSandbox.create tools HostSpec.none)
    | SrtBackend, OnHost host ->
        SrtSandbox.toolsFrom ambient |> Result.map (fun tools -> SrtSandbox.create tools host)
    | SeatbeltBackend, Confinement -> seatbelt HostSpec.none
    | SeatbeltBackend, OnHost host -> seatbelt host
