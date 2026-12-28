module Yession.Host.ProcessManager

// The Manager as a process supervisor (Phase 4, Step 23): sessions are child OS
// processes, so a crashing session can never take the Manager or its siblings down.
// The durable registry lives behind ManagerStore (Step 22); runtime state (child
// handle, port) is memory-only and reconciled at boot — after a Manager restart every
// session is simply stopped, and RESUME IS JUST LAUNCH: spawning over the same data
// directory replays the event log and doc sidecar (Step 19).
//
// Not a singleton by assumption: everything lives under this instance's data
// directory and session ports default to OS-assigned. Two Managers over the SAME data
// directory are unsupported (documented; a lock arrives with SQLite).

open System
open Fable.NodeExtras
open Yession.Domain
open Yession.Domain.Link
open Yession.Domain.Tools
open Yession.Domain.Standings
open Yession.Domain.Access
open Yession.Manager
open Yession.Oidc

/// A session's runtime status — never persisted.
type SessionStatus =
    | NotRunning
    /// The BUILD is what the launch reported on its readiness line — the only place the
    /// answer exists, and the reason it rides the status rather than the record: a session
    /// runs the image it was spawned from, so a promotion moves what the NEXT launch gets
    /// and nothing about this one. Two rows wearing two builds is what says so out loud.
    /// `None` from a bundle older than the field (see `Spawn.LaunchedSession`).
    | Running of port: int * pid: int * build: string option
    /// A child is spawning and has not printed its readiness line yet. A status rather than
    /// a call somebody is awaiting, because the browser that asked for the launch must not
    /// be held on a navigation for as long as a boot takes: the answer to "open it" goes out
    /// at once, and what the launch is doing is read here afterwards.
    | Launching
    /// The last launch never came up, and why. Kept until the next one starts, for the same
    /// reason as `Launching`: the asker has already been answered, so the refusal has to
    /// outlive the call that met it or nobody ever reads it.
    | LaunchFailed of reason: string
    /// The child exited without the Manager stopping it (crash or self-exit).
    | Exited of code: int option

type SessionView =
    { Record : SessionRecord
      Status : SessionStatus
      /// What the session last said about itself, for a roster reader deciding which of six
      /// sessions wants them. The Manager stores what it was told and never learns what a
      /// standing is about, and it is launch-scoped, so a stopped session never shows a claim
      /// about work it is no longer doing. None when there is nothing to say.
      Activity : Standing option
      /// What the session's work has made and follows, as it last said (`StatusReport`).
      /// Launch-scoped, as the activity is.
      Outputs : Output list
      /// How far the session's task list has got, as it last said, while it has anything to
      /// say (`TaskGauge`). Launch-scoped, as the activity is.
      Tasks : TaskGauge option
      /// What the session last told the hosts of the deployment. The Manager stores the set
      /// and relays it in the registry stream, and does not read the data. Launch-scoped, as
      /// the standings are.
      Announcements : Announcement list }

/// The session registry's wire view: the RUNNING sessions only, each with the
/// port and pid a serving binding needs to reach it. A pure projection of the published views, so
/// `/sessions/stream` and its tests share one definition of what the registry announces — and the
/// Manager publishes the views once, whatever shape a given consumer wants.
let registryFrameOf (views: SessionView list) : ControlWire.SessionRegistryFrame =
    { Sessions =
        views
        |> List.choose (fun view ->
            match view.Status with
            | Running (port, pid, build) ->
                Some
                    { ControlWire.SessionRegistryEntry.Id = view.Record.SessionId
                      Name = view.Record.DisplayName
                      Port = port
                      Pid = pid
                      Build = build
                      Announcements = view.Announcements }
            | NotRunning
            | Launching
            | LaunchFailed _
            | Exited _ -> None) }

type ProcessManager =
    { /// Register a new session (durable): id, display name. Does not launch.
      CreateSession : string -> string -> Result<SessionRecord, string>
      /// Launch (or resume — same thing) a registered session; resolves with its port.
      Launch : SessionId -> Async<Result<int, string>>
      /// Start a launch WITHOUT waiting for it: refused at once if the session may not be
      /// launched (unknown, archived), otherwise the spawn runs behind and its progress is
      /// the session's status — `Launching`, then `Running` or `LaunchFailed`. Already
      /// running or already launching is not a refusal; there is simply nothing to start.
      Start : SessionId -> Result<unit, string>
      /// Stop a running session (SIGTERM, SIGKILL after a grace period), as an operator
      /// does: it also takes the session's doorbells (`HookWake`) away, so no delivery
      /// starts it again until a launch declares new ones.
      Stop : SessionId -> Async<Result<unit, string>>
      /// Archive a session (durable): stop its running child, then mark it. ONE verb,
      /// because an archived session left running is exactly what archiving exists to
      /// prevent. Idempotent, and it deletes nothing — the session's stores stay put.
      Archive : SessionId -> Async<Result<unit, string>>
      /// Unarchive: durable, and the session is launchable again. Not async — an archived
      /// session is by construction not running, so there is nothing to stop first.
      Unarchive : SessionId -> Result<unit, string>
      /// Every registered session with its runtime status.
      Sessions : unit -> SessionView list
      /// Subscribe to session changes: the sink receives every session with its status
      /// immediately, then a fresh full list on every launch, every exit, and every write to
      /// the registry (see `commit` — create, rename, archive, unarchive).
      /// The VIEWS, not a wire frame — `/sessions/stream` projects them to the registry's
      /// Running set (`registryFrameOf`), the management page renders them as its table, and
      /// one publish serves both. Returns an unsubscribe.
      SubscribeSessions : Subscribe<SessionView list>
      /// Set a session's display name (the reported collaborative title); durable, and a
      /// no-op for unknown sessions or unchanged names.
      SetDisplayName : SessionId -> string -> unit
      /// Resolves when the session's running child exits (immediately if none runs).
      WaitForExit : SessionId -> Async<unit>
      TryFind : SessionId -> SessionView option
      /// Push a notification down to a running session (the reverse leg of the control
      /// RPC): fans out over that session's live `/control/notifications` subscriptions.
      /// A no-op for a session that is not running or has no control channel.
      Notify : SessionId -> Sink<SessionNotification>
      /// Users the Manager verified into the session's live launch at ID-token
      /// issuance (Plan 06). Empty for a stopped session or before any login —
      /// bindings die with the launch.
      UsersOf : SessionId -> Set<UserId>
      /// Has the session's live launch had an UNATTRIBUTED login — the strategy naming a
      /// subject with nobody behind it? What makes `LocalScope` readable there. Same
      /// lifetime as UsersOf; false under every attributed strategy.
      LocalOf : SessionId -> bool
      /// The Manager's own HTTP endpoint (control RPC + management UI), when started.
      EndpointPort : int option
      /// How this deployment is reached from outside. The management UI
      /// reads it to render each session's open link, so the address a human clicks and
      /// the redirect URI that session registered come from one declaration.
      Public : PublicAccess
      /// The hook endpoints this deployment serves, with the secrets each accepts. The
      /// management page is where an operator reads them — the Manager generates a
      /// signing secret rather than being told one, so there has to be somewhere to see
      /// it before pasting it into a provider. Empty when none are declared.
      HookEndpoints : WebhookRelay.HookEndpoint list
      /// Stop every running child and the Manager endpoint (Manager shutdown).
      StopAll : unit -> Async<unit> }

/// Where the Manager's one endpoint (control, OIDC provider, management UI) listens.
[<RequireQualifiedAccess>]
type Listener =
    /// A TCP port on loopback; `0` lets the OS choose.
    | Port of int
    /// A unix socket at this path, readable and writable by the owner and the group
    /// (`0660`). Who can open it is the filesystem's answer: the operator's proxy, and
    /// nothing a sandbox or a container holds a path to.
    | Socket of path: string

/// Where the Manager's OIDC issuer is published when it is not the Manager's own origin
/// (`--issuer`, `--issuer-socket`): the issuer's identifier, and the socket of the listener
/// that serves its two public documents. The pair is one value because half of it is
/// always broken: an issuer that nothing serves, or a listener that names nobody's keys.
type PublishedIssuer =
    { Origin : IssuerOrigin
      /// Serves `/.well-known/openid-configuration` and `/jwks`, and 404 for everything
      /// else. A public front such as Tailscale Funnel maps it.
      Socket : string }

type Options =
    { /// This Manager instance's data directory (state file + session stores).
      DataDir : string
      /// The command that runs a session process — the `yession-session` binary in the
      /// product, `node <SessionMain.js>` in development and tests.
      SessionCommand : string
      SessionArgs : string list
      /// How long a child may take to print its readiness line.
      LaunchTimeoutMs : int
      /// SIGTERM → SIGKILL escalation grace.
      StopGraceMs : int
      /// Where the Manager's own endpoint (control + management UI) listens. A management
      /// UI wants a bookmarkable address, so the product default is a fixed port — a
      /// second Manager instance must choose its own (the bind fails loudly on conflict,
      /// never a silent fallback). `Listener.admits` decides which the strategy allows.
      Listen : Listener
      /// How this deployment is reached from outside: the
      /// Manager's public origin — its OIDC issuer and every URL derived from it — and
      /// where each session's port is reachable. `Loopback` is the single-machine
      /// default: the Manager is its own loopback endpoint URL and sessions answer at
      /// their loopback ports.
      Public : PublicAccess
      /// The Manager's own telemetry sink for session-lifecycle signals (launch/exit). The
      /// Manager is a direct OTel emitter; this is its `Log`. Default = ignore. Sessions emit
      /// their own telemetry directly — the Manager does not collect from them; it only passes
      /// the standard `OTEL_*` env through to each child (Spawn merges over `process.env`) and
      /// adapts the child's identity (service.name/instance.id).
      OnEvent : string -> (string * Telemetry.AttributeValue) list -> unit
      /// Where the Manager records how long something took: its emitter's `Time`. Default =
      /// ignore.
      OnTiming : Telemetry.Timing -> TimeSpan -> unit
      /// How the humans at this Manager's endpoint are authenticated: /authorize for
      /// the OIDC bounce, and every management-UI request. None = the
      /// deny-everything strategy — nothing authenticates until the operator chooses
      /// (`Strategy.localhost` for a single-machine deployment, `Strategy.trustedHeaders`
      /// behind an authenticating proxy).
      Strategy : AuthenticationStrategy option
      /// Secrets (Plan 06): how the Manager's secret store is keyed. None = the
      /// feature is off — the secrets routes answer 403 and injection sees only the
      /// process-env fallback (the pre-Plan-06 behaviour).
      Secrets : SecretsBacking option
      /// How long a session may go without being in use before the Manager stops it
      /// (Plan 11). None = never, the default: reaping is an explicit operator choice,
      /// because it trades a launch on the next visit for everything an idle session
      /// holds — and, on a deployment that tracks a fast-moving build, for sessions that
      /// come back on the new one without the Manager having to restart.
      IdleTimeout : TimeSpan option
      /// Time, for what this Manager keeps on it: when a session was created, archived and
      /// last in use, and the reaper's sweep. `Clock.system` in the product; a case that
      /// wants an idle window to have passed turns its own instead of waiting it out.
      Clock : Clock
      /// The hook endpoints this deployment serves, as declared (`--webhook`, once per
      /// endpoint). Empty = none, and the relay is inert: an endpoint is an inbound door,
      /// so it exists only where an operator asked for one by name.
      Webhooks : WebhookRelay.EndpointSpec list
      /// None = the issuer is the Manager's own origin (`PublicAccess`), and the endpoint
      /// serves its documents itself.
      Issuer : PublishedIssuer option }

/// How the secret store is keyed on this host — the RESOLVED outcome, after the host has
/// been probed for a credential manager.
and SecretsBacking =
    /// A usable OS credential manager holds the KEK; the encrypted store lives at
    /// <DataDir>/secrets.json, and its records at <DataDir>/records.json.
    | DurableSecrets of KeyStore.KeyStore
    /// The store runs in memory under a per-boot random key and dies with the Manager.
    /// Never a plaintext key file. Carries WHY, because the two ways here deserve
    /// different boot records: one is a deliberate posture, the other a degraded host.
    | EphemeralSecrets of reason: EphemeralReason

/// Why a store is in memory.
and EphemeralReason =
    /// `--secrets ephemeral`.
    | OperatorChose
    /// No usable OS credential manager on this host, and no `--secrets durable` demanding
    /// one — the KEK has nowhere to live, so persistence is refused rather than degraded.
    | NoCredentialManager

/// What the OPERATOR asked for (`--secrets`), before the host is probed. A separate type
/// from `SecretsBacking` because it has a case that outcome deliberately cannot represent:
/// "I made no choice, use whatever this host can do".
and SecretsMode =
    /// No `--secrets`: durable where a credential manager answers, in-memory (loudly)
    /// where none does.
    | AutoSecrets
    /// Persistence is REQUIRED. A host with no usable credential manager refuses the boot
    /// rather than silently running a store that dies — asking for a capability this box
    /// cannot host is an error, not a downgrade.
    | RequireDurable
    /// In-memory only, even where a credential manager is available. The posture for a
    /// deployment whose credentials should not outlive the Manager — see
    /// `docs/deployment/authorizing.md` on `--auth localhost`.
    | ForceEphemeral

module Options =
    let defaults (dataDir: string) (sessionCommand: string) (sessionArgs: string list) : Options =
        { DataDir = dataDir
          SessionCommand = sessionCommand
          SessionArgs = sessionArgs
          LaunchTimeoutMs = 15000
          StopGraceMs = 3000
          Listen = Listener.Port 0
          Public = Loopback
          OnEvent = (fun _ _ -> ())
          OnTiming = (fun _ _ -> ())
          Strategy = None
          Secrets = None
          IdleTimeout = None
          Clock = Clock.system
          Webhooks = []
          Issuer = None }

module ManagerPort =

    /// The port the management UI answers on, when the operator did not choose one. Fixed
    /// rather than OS-assigned because the UI wants a bookmarkable address; a second Manager
    /// on one host chooses its own, and a clash fails loudly at `listen`.
    [<Literal>]
    let Default = 8321

    /// Resolve a `--port` argument. None is the default; anything that is not a port number
    /// is an error the boot must fail loudly on — the same rule, and the same shape, as
    /// `SecretsMode.ofName`.
    ///
    /// `0` is a port number here, and deliberately: it asks the OS for a free one, which is
    /// what every smoke boot and test host wants. Refusing it would be refusing the only
    /// case where an unpredictable address is the point. What is refused is a value that is
    /// not a number at all — that reaches `listen` as NaN, which BINDS, on a random port,
    /// and reports itself as a Manager answering somewhere nobody was told about.
    let ofName (name: string option) : Result<int, string> =
        match name with
        | None -> Ok Default
        | Some given ->
            match System.Int32.TryParse (given.Trim ()) with
            | true, port when port >= 0 && port < 65536 -> Ok port
            | _ -> Error (sprintf "'%s' is not a port number (0-65535, where 0 lets the OS choose)" given)

module Listener =

    /// The listener a command line asks for — `port` and `socket` as given, `None` where
    /// not — or why it cannot be believed beside the strategy's door and the deployment's
    /// addressing. Every refusal is a boot that never listens, which is the point: a Manager
    /// that listens where its strategy's verdict is false authenticates whoever dials it.
    let admits (door: Door) (port: int option) (socket: string option) (access: PublicAccess) : Result<Listener, string> =
        match port, socket with
        | Some _, Some _ -> Error "--port and --socket name two doors for one endpoint. Give one."
        | _, Some path ->
            match door, access with
            | Door.LoopbackPort, _ ->
                Error
                    "--auth localhost reads the peer address of a TCP connection. A unix socket has no peer address. Use --port, or --auth trusted-headers behind a proxy."
            | _, Loopback ->
                Error
                    "--socket needs YESSION_MANAGER_URL and YESSION_SESSION_URL. A browser cannot dial a unix socket. It reaches this Manager only through the proxy's origin."
            | _ -> Ok (Listener.Socket path)
        | given, None ->
            match door with
            | Door.ProxyOnly ->
                Error
                    "--auth trusted-headers believes the x-yession-user header. That header is true only if nothing but the proxy could send it. Every process on this host can dial a TCP port. A container whose network reaches the host loopback can dial it too. Give --socket <path>, and point the proxy at it."
            | Door.Any
            | Door.LoopbackPort -> Ok (Listener.Port (defaultArg given ManagerPort.Default))

    /// How `--check` prints it.
    let describe (listener: Listener) : string =
        match listener with
        | Listener.Port port -> sprintf "port %d" port
        | Listener.Socket path -> sprintf "socket %s" path

module SecretsMode =

    /// Resolve a `--secrets` argument. None (no argument) is `AutoSecrets`; an unknown
    /// name is an error the boot must fail loudly on, never a silent default — the same
    /// rule, and the same shape, as `Strategy.ofName`.
    ///
    /// There is deliberately no `auto` spelling: absence already says "I made no choice",
    /// and a word for it would let an operator believe they had chosen a posture when
    /// they had inherited the host's accident.
    let ofName (name: string option) : Result<SecretsMode, string> =
        match name with
        | None -> Ok AutoSecrets
        | Some "durable" -> Ok RequireDurable
        | Some "ephemeral" -> Ok ForceEphemeral
        | Some other -> Error (sprintf "unknown secrets mode '%s' (expected durable or ephemeral)" other)

    /// How an operator spells this mode back, or `None` for the one that has no spelling.
    ///
    /// The encode side of `ofName`, and it earns its place the way `IdleWindow.describe`
    /// does: `--check` prints the resolved configuration, and what it prints must be what an
    /// operator could type back — so `ofName (describe m) = Ok m` wherever `describe` answers.
    /// `AutoSecrets` answers `None` because there is deliberately no `auto` spelling: absence
    /// already says "I made no choice", and only absence produces it. A report that has to
    /// say what this host will actually do has both outcomes to name and no single word for
    /// them, which is the caller's sentence to write rather than this one's.
    let describe (mode: SecretsMode) : string option =
        match mode with
        | AutoSecrets -> None
        | RequireDurable -> Some "durable"
        | ForceEphemeral -> Some "ephemeral"

    /// Is the credential-manager probe worth running for this mode? Only whether to spend
    /// the probe — `forMode` still decides the outcome, and answers the same thing for
    /// `ForceEphemeral` with or without a key store, so the two cannot disagree.
    ///
    /// Worth asking because the probe is not free: reaching for the platform credential
    /// store can be slow, and on a desktop it can prompt. An operator who asked for an
    /// in-memory store has already said not to use one.
    let needsCredentialManager (mode: SecretsMode) : bool =
        match mode with
        | AutoSecrets | RequireDurable -> true
        | ForceEphemeral -> false

module SecretsBacking =

    /// What a mode resolves to on a host that offered `keyStore` (None = no usable
    /// credential manager). Pure — the probe happens at the boundary and its result is
    /// passed in — so the whole matrix is testable without a keyring.
    let forMode (mode: SecretsMode) (keyStore: KeyStore.KeyStore option) : Result<SecretsBacking, string> =
        match mode, keyStore with
        | ForceEphemeral, _ -> Ok (EphemeralSecrets OperatorChose)
        | (AutoSecrets | RequireDurable), Some store -> Ok (DurableSecrets store)
        | AutoSecrets, None -> Ok (EphemeralSecrets NoCredentialManager)
        | RequireDurable, None ->
            Error
                "--secrets durable is set, but no OS credential manager answered on this host. \
                 The secrets KEK has nowhere to live. Make a credential manager available \
                 (unlock the keychain, or start a Secret Service daemon), or name your own \
                 with --keystore exec:<helper>. Or pass --secrets ephemeral to accept a store \
                 that dies with this Manager."

/// How often to look for sessions to reap, derived from the window rather than configured
/// separately: a quarter of it, so the worst-case overshoot is a quarter of a window and
/// there is no second setting to hold a contradictory value. Clamped so a very short window
/// cannot spin and a very long one still checks within the minute.
let private sweepIntervalMsFor (timeout: TimeSpan) : int =
    int (max 5000.0 (min 60000.0 (timeout.TotalMilliseconds / 4.0)))

/// The secrets handlers (Plan 06): the ONLY place a verified Subject is built, so
/// the route arms stay policy-free. Every deny is logged (subject/action/scope — never
/// values); every permitted call goes straight to the store. `resolve` reads the calling
/// session's own scope only (`SecretStore.SecretResolution.compose`), and its observer
/// audits every resolution. Module-level so the authorization matrix is testable over
/// a bare control server.
let secretsApiFor
    (audit: SecretStore.Audit.Sink)
    (resolve: SecretStore.ResolveSecret)
    (store: SecretStore.Partition<SecretId, SecretMetadata>)
    : Control.SecretsApi =
    let authorize (caller: Control.ControlCaller) (action: SecretAction) (resource: Resource) =
        let access = SecretAccess (action, resource)
        let request =
            { Subject = Control.ControlCaller.subject caller
              Access = access }
        match Policy.authorize request with
        | Permit -> Ok ()
        | Deny reason ->
            audit (SecretStore.Audit.authzDeny caller.SessionId access reason)
            Error (Control.SecretsDenied reason)
    { Control.SecretsApi.Set =
        fun caller request ->
            async {
                let id : SecretId = { Scope = request.Scope; Name = request.Name }
                match authorize caller SetSecret (SecretResource id) with
                | Error e -> return Error e
                | Ok () ->
                    match! store.Set id request.Value with
                    | Ok metadata ->
                        audit (SecretStore.Audit.secretSet caller.SessionId id true)
                        return Ok metadata
                    | Error e ->
                        audit (SecretStore.Audit.secretSet caller.SessionId id false)
                        return Error (Control.SecretsFailed e)
            }
      List =
        fun caller request ->
            async {
                match authorize caller ListSecrets (SecretCollection request.Scope) with
                | Error e -> return Error e
                | Ok () ->
                    let listed = store.List request.Scope
                    audit (SecretStore.Audit.secretList caller.SessionId request.Scope listed.Length)
                    return Ok listed
            }
      Delete =
        fun caller request ->
            async {
                let id : SecretId = { Scope = request.Scope; Name = request.Name }
                match authorize caller DeleteSecret (SecretResource id) with
                | Error e -> return Error e
                | Ok () ->
                    match! store.Delete id with
                    | Ok existed ->
                        audit (SecretStore.Audit.secretDelete caller.SessionId id true)
                        return Ok existed
                    | Error e ->
                        audit (SecretStore.Audit.secretDelete caller.SessionId id false)
                        return Error (Control.SecretsFailed e)
            }
      Resolve =
        fun caller request ->
            async {
                match! resolve caller.SessionId request.Name with
                | Ok value -> return Ok value
                | Error e -> return Error (Control.SecretsDenied e)
            } }

/// The records handlers: same discipline as `secretsApiFor` — the verified Subject is built
/// here and nowhere else, every deny and every write audited, every permitted call delegated
/// to the store's records partition. Module-level so the authorization matrix is testable
/// over a bare control server.
let recordsApiFor (audit: SecretStore.Audit.Sink) (store: SecretStore.RecordStore) : Control.RecordsApi =
    let authorize (caller: Control.ControlCaller) (action: RecordAction) (target: RecordId) =
        let access = RecordAccess (action, target)
        let request =
            { Subject = Control.ControlCaller.subject caller
              Access = access }
        match Policy.authorize request with
        | Permit -> Ok ()
        | Deny reason ->
            audit (SecretStore.Audit.authzDeny caller.SessionId access reason)
            Error (Control.SecretsDenied reason)
    { Control.RecordsApi.Read =
        fun caller request ->
            async {
                match authorize caller ReadRecord request.Target with
                | Error e -> return Error e
                | Ok () ->
                    match! store.Read request.Target with
                    | Ok record -> return Ok record
                    | Error e -> return Error (Control.SecretsFailed e)
            }
      Control.RecordsApi.Write =
        fun caller request ->
            async {
                match authorize caller WriteRecord request.Target with
                | Error e -> return Error e
                | Ok () ->
                    match! store.Write request.Target request.Expected request.Value with
                    | Ok outcome ->
                        let said =
                            match outcome with
                            | RecordWrite.Written _ -> "written"
                            | RecordWrite.Stale _ -> "stale"
                        audit (SecretStore.Audit.recordWrite caller.SessionId request.Target said)
                        return Ok outcome
                    | Error e ->
                        audit (SecretStore.Audit.recordWrite caller.SessionId request.Target "failed")
                        return Error (Control.SecretsFailed e)
            } }

/// The connection-broker handlers (Plan 08): same discipline as `secretsApiFor` — the
/// verified Subject is built here and nowhere else, every deny audited, every
/// permitted call delegated to the broker. `Status` needs no policy check: its targets
/// are DERIVED from the caller's own bound scopes, so it can only ever list what the
/// caller could read. Module-level so the authorization matrix is testable over a bare
/// control server.
let connectionsApiFor
    (audit: SecretStore.Audit.Sink)
    (store: SecretStore.Partition<ConnectionId, ConnectionMetadata>)
    (offline: SecretStore.OfflineGrants)
    (mcpServers: SecretStore.McpServers)
    // A grant changes what launches may read, and a declared server what their frames say,
    // so every launch's status frame is sent again.
    (statusChanged: unit -> unit)
    (broker: Broker.BrokerService)
    : Control.ConnectionsApi =
    let authorize (caller: Control.ControlCaller) (action: ConnectionAction) (target: ConnectionId) =
        let access = ConnectionAccess (action, target)
        let request =
            { Subject = Control.ControlCaller.subject caller
              Access = access }
        match Policy.authorize request with
        | Permit -> Ok ()
        | Deny reason ->
            audit (SecretStore.Audit.authzDeny caller.SessionId access reason)
            Error (Control.SecretsDenied reason)
    let run (outcome: Async<Result<'a, string>>) : Async<Result<'a, Control.SecretsError>> =
        async {
            match! outcome with
            | Ok value -> return Ok value
            | Error e -> return Error (Control.SecretsFailed e)
        }
    { Control.ConnectionsApi.Begin =
        fun caller request ->
            async {
                match authorize caller ConnectCredential request.Target with
                | Error e -> return Error e
                | Ok () -> return! run (broker.Begin request)
            }
      Complete =
        fun caller request ->
            async {
                match authorize caller ConnectCredential request.Target with
                | Error e -> return Error e
                | Ok () -> return! run (broker.Complete request.Target request.Code)
            }
      Put =
        fun caller request ->
            async {
                match authorize caller ConnectCredential request.Target with
                | Error e -> return Error e
                | Ok () -> return! run (broker.Put request.Target request.Value)
            }
      // The same action as `Put`, deliberately: the caller is connecting a credential to a
      // scope it owns, and whether that credential can later refresh itself is a fact about
      // the credential rather than a second thing to be permitted.
      PutGrant =
        fun caller request ->
            async {
                match authorize caller ConnectCredential request.Target with
                | Error e -> return Error e
                | Ok () -> return! run (broker.PutGrant request)
            }
      Disconnect =
        fun caller request ->
            async {
                match authorize caller DisconnectCredential request.Target with
                | Error e -> return Error e
                | Ok () ->
                    let! outcome = run (broker.Disconnect request.Target)
                    return outcome |> Result.map (fun existed -> { ControlWire.ConnectionDisconnectResponse.Disconnected = existed })
            }
      // The same action as `Resolve`, and for the same kind of reason `PutGrant` shares
      // `Connect`: the only caller who can have been refused by a provider is one that was
      // entitled to spend the credential in the first place. A separate action would add a
      // policy row without adding a distinction — every rule in this family permits exactly
      // where the caller IS the target scope's owner.
      Reject =
        fun caller request ->
            async {
                match authorize caller ResolveCredential request.Target with
                | Error e -> return Error e
                | Ok () ->
                    let! outcome = run (broker.Reject request.Target request.Reason)
                    return outcome |> Result.map (fun recorded -> { ControlWire.ConnectionRejectResponse.Recorded = recorded })
            }
      // A person's own choice about their own credential, so it is permitted where changing the
      // credential is: their sign-in to the calling launch. An offline grant never reaches
      // here — it lets a launch use a connection, not decide about it.
      SetOffline =
        fun caller request ->
            async {
                match authorize caller ConnectCredential request.Target with
                | Error e -> return Error e
                | Ok () ->
                    match request.Target.Scope with
                    | SessionScope _
                    | LocalScope ->
                        return
                            Error (
                                Control.SecretsDenied
                                    "only a connection signed in for a person can be used while they are away. This one belongs to a session or to the deployment."
                            )
                    | UserScope _ ->
                        let current =
                            offline.All ()
                            |> List.tryPick (fun (id, grant) -> if id = request.Target then Some grant else None)
                        match current with
                        | None -> return Error (Control.SecretsFailed "no credential connected")
                        | Some current ->
                            let next = OfflineGrant.choose caller.SessionId request.Choice current
                            match! offline.Set request.Target next with
                            | Error e -> return Error (Control.SecretsFailed e)
                            | Ok false -> return Error (Control.SecretsFailed "no credential connected")
                            | Ok true ->
                                let said =
                                    match next with
                                    | None -> "off"
                                    | Some (OfflineGrant.Sessions _) -> "sessions"
                                    | Some OfflineGrant.AllMySessions -> "all"
                                audit (SecretStore.Audit.connectionOffline caller.SessionId request.Target said)
                                statusChanged ()
                                return Ok ()
            }
      // Permitted where connecting the server's credential is: declaring a server in a scope
      // is connecting something there. Whether a person may name this url (`McpPeoplePolicy`)
      // and whether the name is free are the session's to ask before it declares, with the
      // profile it read and the servers it has; every turn asks the policy again, and every
      // dial (`McpDial`). This stores what a caller entitled to the scope said.
      PutMcpServer =
        fun caller request ->
            async {
                let id = McpConnection.id request.Server
                match authorize caller ConnectCredential id with
                | Error e -> return Error e
                // Asked here as well as by the session: a declaration is stored unencrypted, and
                // this is the store.
                | Ok () when McpEndpoint.hasUserinfo request.Server.Endpoint.Url ->
                    return Error (Control.SecretsDenied (McpUrlRefusal.describe McpUrlRefusal.HoldsCredentials))
                | Ok () ->
                    match! mcpServers.Put request.Server with
                    | Error e -> return Error (Control.SecretsFailed e)
                    | Ok () ->
                        audit (SecretStore.Audit.mcpServerDeclared caller.SessionId id)
                        statusChanged ()
                        return Ok ()
            }
      // A person's own choice about their own open servers, permitted where changing their
      // credentials is (`OpenServersAwayAccess`). Read and chosen as a credential's grant is
      // (`OfflineGrant.choose`), so "this session" adds this one to those named so far.
      SetMcpOpenAway =
        fun caller request ->
            async {
                let access = OpenServersAwayAccess request.Owner
                match Policy.authorize { Subject = Control.ControlCaller.subject caller; Access = access } with
                | Deny reason ->
                    audit (SecretStore.Audit.authzDeny caller.SessionId access reason)
                    return Error (Control.SecretsDenied reason)
                | Permit ->
                    let current =
                        mcpServers.Away ()
                        |> List.tryFind (fun away -> away.Owner = request.Owner)
                        |> Option.map (fun away -> away.Grant)
                    let next = OfflineGrant.choose caller.SessionId request.Choice current
                    match! mcpServers.SetAway request.Owner next with
                    | Error e -> return Error (Control.SecretsFailed e)
                    | Ok () ->
                        let said =
                            match next with
                            | None -> "off"
                            | Some (OfflineGrant.Sessions _) -> "sessions"
                            | Some OfflineGrant.AllMySessions -> "all"
                        audit (SecretStore.Audit.openServersAway caller.SessionId request.Owner said)
                        statusChanged ()
                        return Ok ()
            }
      Resolve =
        fun caller request ->
            async {
                match authorize caller ResolveCredential request.Target with
                | Error e -> return Error e
                | Ok () ->
                    let! outcome = run (broker.Resolve request.Target)
                    match outcome with
                    | Error e -> return Error e
                    | Ok (kind, value) ->
                        return
                            Ok
                                { ControlWire.ConnectionResolveResponse.Kind = kind
                                  ControlWire.ConnectionResolveResponse.Value = value }
            }
      Status =
        fun caller ->
            // Every connection in the caller's own readable scopes (its session, its
            // bound users, and — where the deployment attributes nobody — its own). The
            // partition holds connection credentials alone, so no generic secret is listed.
            //
            // This list is also what lets a session name `LocalScope` on every turn
            // without knowing the auth strategy: an attributed launch never sees one here,
            // so the session's candidate filter drops it before anything is resolved.
            //
            // Plus each connection bound here on its owner's offline grant, by itself: the
            // grant is for that connection, not for everything its owner holds.
            let scopes = SecretStore.SecretResolution.scopesFor caller.SessionId caller.Users caller.Local
            let readable = scopes |> List.collect (fun scope -> store.List scope |> List.map (fun m -> m.Id))
            let offlineOnly = caller.Offline |> Set.toList |> List.filter (fun id -> not (List.contains id readable))
            // The servers declared in the same scopes, and each one whose credential is bound
            // here on its owner's offline grant: the same set a turn could spend a credential
            // of, so a frame never names a server the launch cannot use.
            //
            // And the open servers of each person NOT signed in here whose one grant for their
            // open servers covers this session (`OpenServersAway`): an open server has no
            // credential to be bound by, so without this a person's open servers would stop
            // with them. Only servers with nothing stored under their id: one that holds a
            // credential comes on that credential's own grant, or not at all.
            let away = mcpServers.Away ()
            let credentialed (id: ConnectionId) =
                id.Scope |> store.List |> List.exists (fun metadata -> metadata.Id = id)
            let servers =
                (scopes |> List.collect mcpServers.List)
                @ (offlineOnly
                   |> List.map (fun id -> id.Scope)
                   |> List.distinct
                   |> List.collect mcpServers.List
                   |> List.filter (fun server -> List.contains (McpConnection.id server) offlineOnly))
            let openAway =
                OpenServersAway.serversHere caller.SessionId caller.Members caller.Users away mcpServers.List credentialed
                |> List.filter (fun server -> not (List.contains server servers))
            async {
                let! statuses = broker.StatusOf (OfflineGrant.here caller.SessionId caller.Members) (readable @ offlineOnly)
                return
                    { Connections = statuses
                      McpServers = servers @ openAway
                      OpenAway = OpenServersAway.choices caller.SessionId caller.Members caller.Users away }
            } }

/// The connections a launch of `sessionId` may resolve on their owners' offline grants: the
/// stored grants read against the session's stored members. What `resolveCaller` puts on
/// every verified caller; module-level so a bare control server computes it the same way.
let offlineGrantedTo (grants: SecretStore.OfflineGrants) (sessionId: SessionId) (members: Set<UserId>) : Set<ConnectionId> =
    OfflineGrant.grantedHere sessionId members (grants.All ())

/// The page at the one PUBLIC broker route (Plan 08): where a provider's redirect lands. Not
/// under /control — a browser arrives here, and the single-use `state` (minted only for a
/// target the policy permitted at begin) is the whole authorization. A tiny self-contained
/// page; the session's panel picks the outcome up via its status stream, so this tab only
/// needs to say "done".
///
/// `title` and `detail` are TEXT: `detail` is whatever the provider's redirect carried
/// (`error_description`), which is the provider's to say and not this page's to trust.
let private connectionsCallbackPage (title: string) (detail: string) : string =
    sprintf
        """<!doctype html>
<html lang="en"><head><meta charset="utf-8"><title>%s</title>
<style>body{font-family:system-ui,sans-serif;max-width:32rem;margin:4rem auto;padding:0 1rem}p{color:#444}</style>
</head><body><h1>%s</h1><p>%s</p></body></html>"""
        (Ssr.escapeText title)
        (Ssr.escapeText title)
        (Ssr.escapeText detail)

/// What the callback route sends for one outcome: the page and the headers it travels with, as
/// ONE value, so no caller can send the page without them. The policy is the second guard
/// beside the escaping in the page: the page needs its own inline `<style>` and nothing else,
/// so a value that ever reached it as markup would still be unable to run script, load a
/// resource or open a connection.
///
/// Top level, and the page itself private, so the cheap tier renders exactly what the route
/// sends: it is a document a browser lands on like the others, and the floor (`lang`, a
/// title) is asserted of every one of them in one place.
let connectionsCallbackResponse (title: string) (detail: string) : ResponseHeader list * string =
    [ ResponseHeader.ContentType "text/html; charset=utf-8"
      ResponseHeader.CacheControl "no-store"
      ResponseHeader.ContentSecurityPolicy "default-src 'none'; style-src 'unsafe-inline'" ],
    connectionsCallbackPage title detail

/// Create the Manager. `ui` is the management surface (Step 25): a route handler that
/// closes over the Manager itself, sharing the control endpoint's server. It receives
/// the Manager's per-request authenticator (the configured strategy) so
/// every UI route is gated by the same trust rule as /authorize.
let createWithUi
    (options: Options)
    (ui: (ProcessManager -> (IncomingMessage -> Async<AuthenticationOutcome>) -> IncomingMessage -> ServerResponse -> bool) option)
    : Async<ProcessManager> =
  async {
    let clock () = options.Clock.Now ()
    let statePath = sprintf "%s/manager.json" options.DataDir
    let mutable state = ManagerStore.load statePath

    // Runtime-only: the child handle per running session, and the last observed exit
    // for sessions that died without a Stop.
    let mutable children : Map<string, Spawn.LaunchedSession> = Map.empty
    let mutable lastExit : Map<string, int option> = Map.empty
    // The slot each session's metrics are told apart by (`Telemetry.MetricSlot`), by
    // session. An entry outlives its session's process until the next launch drops it.
    let mutable metricSlots : Map<string, int> = Map.empty
    // Stops in flight: their exits are expected, not crashes.
    let mutable stopping : Set<string> = Set.empty
    // Launches in flight: a session whose child is spawning but has not yet printed its
    // readiness line, and everyone else who asked for it meanwhile. `children` alone cannot
    // refuse a second launch, because it is written only when the spawn RESOLVES — seconds
    // after it began — and two launches that both read it empty both spawn. That happened:
    // a page that asked the Manager to open a session twice, milliseconds apart, got two
    // children for one session; the second `Map.add` kept one and the other ran on unowned
    // — its own port, its own OIDC client registration (last-write-wins by session id), a
    // second writer on the data directory — and a login bounce redeemed its code against
    // whichever registration had won. A second asker is not refused, either: it wanted the
    // session up, and the session is coming up, so it is answered with the same outcome.
    let mutable launching : Map<string, (Result<int, string> -> unit) list> = Map.empty
    // Why each session's last launch failed, until the next one starts (`LaunchFailed`).
    let mutable launchFailures : Map<string, string> = Map.empty

    // What each RUNNING launch has told us about being in use (Plan 11). Runtime-only and
    // keyed like `children`, so it is born at launch and dies at exit — a stopped session
    // has no idle clock, and a relaunch starts a fresh one rather than inheriting the
    // staleness of the launch before it.
    let mutable activity : Map<string, LaunchActivity> = Map.empty
    // What each RUNNING launch last said about itself, for the roster. Runtime-only and
    // launch-scoped like `activity`, and for the same reason: a standing describes work in
    // flight, so a session that has stopped must not go on claiming it.
    let mutable standings : Map<string, StatusReport> = Map.empty
    // What each running session announces, by session id. Launch-scoped like the standings.
    let mutable announcements : Map<string, Announcement list> = Map.empty
    // Reaps in flight, so the exit that follows can say why it happened. Cleared on that
    // exit, and cleared again if the stop fails — a reason must never outlive its attempt
    // and mislabel the next ordinary stop.
    let mutable reaping : Map<string, ReapReason> = Map.empty
    // The reaper's sweep, so `StopAll` can stop it. See where it is set.
    let mutable reapSweep : (unit -> unit) option = None

    // The control endpoint (Step 24): the per-launch secret names WHICH session is
    // calling — supervision reports, secrets custody, connections. A secret dies with
    // its launch.
    let mutable secretSessions : Map<string, SessionId> = Map.empty
    // Users the Manager verified into a LAUNCH (Plan 06): recorded at ID-token issuance,
    // keyed by the per-launch control secret so the binding dies with the launch, exactly
    // like the client registration it derives from. Durable secrets, per-login access.
    let mutable launchUsers : Map<string, Set<UserId>> = Map.empty
    // Launches the Manager granted UNATTRIBUTED access to: an ID token whose strategy
    // named a subject with no user behind it (`--auth localhost`). Keyed and revoked like
    // the one above, and for the same reason — access is per-login, not per-installation.
    // What makes `LocalScope` readable, and empty under every attributed strategy.
    let mutable launchLocal : Set<string> = Set.empty

    // Manager→Session notifications (the reverse leg): live subscriber sinks keyed by the
    // same per-launch secret, so a session's stream dies exactly when its launch does.
    let notifications = NotificationHub.create ()

    let statusOf (record: SessionRecord) : SessionStatus =
        let key = SessionId.value record.SessionId
        match Map.tryFind key children with
        | Some launched -> Running (launched.Port, launched.Child.Pid, launched.Build)
        | None when Map.containsKey key launching -> Launching
        | None ->
            match Map.tryFind key launchFailures, Map.tryFind key lastExit with
            | Some reason, _ -> LaunchFailed reason
            | None, Some code -> Exited code
            | None, None -> NotRunning

    /// One record as the roster sees it. ONE assembler, because a view built in two places
    /// is a view that eventually disagrees with itself — which is how a lookup and a listing
    /// come to show the same session differently.
    let viewOf (record: SessionRecord) : SessionView =
        { Record = record
          Status = statusOf record
          Activity = Map.tryFind (SessionId.value record.SessionId) standings |> Option.bind (fun report -> report.Activity)
          Outputs =
            Map.tryFind (SessionId.value record.SessionId) standings
            |> Option.map (fun report -> report.Outputs)
            |> Option.defaultValue []
          Tasks = Map.tryFind (SessionId.value record.SessionId) standings |> Option.bind (fun report -> report.Tasks)
          Announcements = Map.tryFind (SessionId.value record.SessionId) announcements |> Option.defaultValue [] }

    let viewsNow () : SessionView list = state.Sessions |> List.map viewOf

    // Session changes, published on every launch, exit, and display-name
    // change: the full session list with each status, retained so a new subscriber is current
    // at once. Consumers project it — `/sessions/stream` to the registry's Running set for an
    // operator's serving binding, the management page to its rendered table.
    //
    // Created OVER the registry just loaded, not empty. The retained value is what a
    // subscriber is handed before anything has happened, and after a restart that is the
    // whole of what it gets until the next launch, exit or write — which, over a registry
    // whose default session is archived, is the next time somebody clicks Launch. Created
    // empty, the rows stream handed every page that connected in that window a table
    // saying "no sessions yet" over eighty-six records, and the page swapped its correct
    // server-rendered list for it: a Manager promoted overnight showed zero sessions all
    // morning, and they came back the moment one was launched. The hub's own initial value
    // is the projection, so there is no boot call to forget.
    let sessions = RetainedHub.create (viewsNow ())

    /// Publish the current session list. Call AFTER the runtime bookkeeping a change implies
    /// (`children`, `lastExit`): the value is computed here, so what a subscriber renders is
    /// whatever was true at this instant — announcing an exit before recording its code would
    /// show a crashed session as merely stopped.
    let publishSessions () = sessions.Publish (viewsNow ())

    // The connection-status stream (the second reverse leg, Plan 08): per-launch sinks,
    // dying with the launch like notifications. Each launch receives ITS OWN readable
    // snapshot, so the fan-out below recomputes per subscriber rather than broadcasting
    // one shared list.
    let connectionsHub : NotificationHub.NotificationHub<ConnectionStatusList> = NotificationHub.create ()
    // Re-send every live launch its (recomputed) connection snapshot. Assigned below,
    // once the caller resolution it needs exists; a ref because the broker (created
    // before that) and `recordTokenIssued` both fire it.
    let broadcastConnections : (unit -> unit) ref = ref ignore

    // Push a notification to a session: fan out over every live secret that names it
    // (in practice one — a running session has a single launch). Inert for a session
    // that is not running or whose launch granted no control channel.
    let notify (sessionId: SessionId) (notification: SessionNotification) : unit =
        secretSessions
        |> Map.iter (fun secret sid -> if sid = sessionId then notifications.NotifySecret secret notification)

    /// Take a new registry state: durable, then assigned, then announced on the hub that
    /// projects the registry. THE way to write `state` — a caller that could save without
    /// publishing is not a caller to be trusted with three lines, it is the bug this was.
    /// `createSession` wrote the record and never told the session hub, so the retained
    /// snapshot kept a pre-create list until the next launch, exit or rename: SSR rendered
    /// the new session, then the rows stream handed every page that connected in that window
    /// a list without it and the row disappeared in front of whoever made it.
    let commit (next: ManagerState) : unit =
        ManagerStore.save statePath next
        state <- next
        publishSessions ()

    // Update a session's display name (the reported title). Idempotent: unknown sessions and
    // no-op renames are skipped.
    let setDisplayName (sessionId: SessionId) (displayName: string) : unit =
        match ManagerState.tryFind sessionId state with
        | Some record when record.DisplayName <> displayName ->
            commit (ManagerState.setDisplayName sessionId displayName state)
        | _ -> ()

    // The control channel's activity report (Plan 11): the secret identifies the reporting
    // session, exactly like the name report. `LastBusyAt` moves only while the session says
    // it is BUSY — an idle report is not a denial of service to itself, it is the session
    // starting its own clock — so the field means what it is called.
    let reportActivity (secret: string) (busy: bool) : Async<Result<unit, string>> =
        async {
            match Map.tryFind secret secretSessions with
            | Some sessionId ->
                let key = SessionId.value sessionId
                match Map.tryFind key activity with
                | Some launch ->
                    activity <-
                        Map.add
                            key
                            { launch with
                                LastBusyAt = (if busy then clock () else launch.LastBusyAt)
                                EverReported = true }
                            activity
                    // Said once per launch: from here a reap of this session is `idle`, not
                    // `never-reported`, and nothing else would say the reason has changed.
                    if not launch.EverReported then
                        options.OnEvent "session reporting activity"
                            [ "yession.session.id", Telemetry.AttributeValue.String key ]
                // A report from a launch the Manager is not tracking (its exit raced this
                // request) is not an error worth failing: the launch it described is gone,
                // and there is nothing left to reap.
                | None -> ()
                return Ok ()
            | None -> return Error "invalid control secret"
        }

    // The control channel's status report: the secret identifies the reporting session,
    // exactly like the two above. Published only when the standings CHANGED — a session
    // repeats itself on every poll tick, and a roster that re-rendered every fifteen seconds
    // per session would be a stream of frames saying nothing.
    let reportStatus (secret: string) (said: StatusReport) : Async<Result<unit, string>> =
        async {
            match Map.tryFind secret secretSessions with
            | Some sessionId ->
                let key = SessionId.value sessionId
                let spoken (word: string) = word.Trim () <> ""
                let next =
                    { said with
                        Activity = said.Activity |> Option.filter (fun s -> spoken s.Word)
                        Outputs = said.Outputs |> List.filter (fun o -> spoken o.Word) }
                let held = Map.tryFind key standings |> Option.defaultValue StatusReport.empty
                if held <> next then
                    standings <-
                        if next = StatusReport.empty then Map.remove key standings
                        else Map.add key next standings
                    publishSessions ()
                return Ok ()
            | None -> return Error "invalid control secret"
        }

    // The control channel's announce report: the secret identifies the reporting session, as
    // in the three above. The set replaces the last one whole. A set past the limits is
    // refused in words and the last one stays. Published only when the set changed.
    let reportAnnouncements (secret: string) (said: Announcement list) : Async<Result<unit, string>> =
        async {
            match Map.tryFind secret secretSessions with
            | Some sessionId ->
                match Announcement.check said with
                | Error reason -> return Error (sprintf "the Manager refuses these announcements: %s" reason)
                | Ok next ->
                    let key = SessionId.value sessionId
                    if (Map.tryFind key announcements |> Option.defaultValue []) <> next then
                        announcements <-
                            match next with
                            | [] -> Map.remove key announcements
                            | some -> Map.add key some announcements
                        publishSessions ()
                    return Ok ()
            | None -> return Error "invalid control secret"
        }

    // The control channel's name report: the secret identifies the reporting session; a
    // blank name is ignored (the list keeps the registered name until a real title arrives).
    let reportName (secret: string) (name: string) : Async<Result<unit, string>> =
        async {
            match Map.tryFind secret secretSessions with
            | Some sessionId ->
                let trimmed = name.Trim ()
                if trimmed <> "" then setDisplayName sessionId trimmed
                return Ok ()
            | None -> return Error "invalid control secret"
        }

    // The UI handler closes over the Manager record, which exists only after this
    // function returns — route through a slot the record fills in below. Requests
    // cannot arrive before then in practice; a too-early one gets a 503.
    let mutable self : ProcessManager option = None

    // The Manager's endpoint always runs: beyond environment authority it now carries
    // the OIDC provider every session needs to authorize its users, so there is no
    // endpoint-less mode. The port is only known once the server listens, and the
    // provider reads the issuer lazily, so the mutable slot resolves cleanly.
    let mutable endpointUrl : string option = None
    // Where a session dials this endpoint: the url over a port, the path of a socket.
    let mutable controlEndpoint : ControlEndpoint option = None
    // A socket file outlives a Manager that died without closing it, and `listen` refuses
    // a path that exists. Removed only when nothing answers on it: a second Manager on the
    // same path is refused by the `listen` below rather than handed the first one's door.
    let clearStaleSocket (path: string) : Async<unit> =
        if not (Node.Api.fs.existsSync (Fable.Core.U2.Case1 path)) then async.Zero ()
        else
            Async.FromContinuations (fun (cont, _, _) ->
                let probe = connectPath path
                probe.onceConnect (fun () ->
                    probe.destroy ()
                    cont ())
                probe.onError (fun _ ->
                    (try Node.Api.fs.unlinkSync (Fable.Core.U2.Case1 path) with _ -> ())
                    cont ()))
    // The origin people sign in at, and every URL a browser follows here is derived from.
    let endpointOf () =
        match PublicAccess.managerUrl options.Public with
        | Some url -> url
        | None -> endpointUrl |> Option.defaultWith (fun () -> failwith "the manager endpoint URL is not known until the server is listening")
    // The OIDC issuer's identifier: the published one when there is one, else the endpoint.
    let issuerOf () =
        match options.Issuer with
        | Some published -> IssuerOrigin.value published.Origin
        | None -> endpointOf ()
    // The Manager's audit sink (Plan 06 telemetry): one greppable audit line to stdout for
    // each authority decision. (Session telemetry is emitted directly by each process now —
    // there is no Manager-side collector; forwarding audit to a collector too is a follow-up.)
    let audit : SecretStore.Audit.Sink = SecretStore.Audit.stdout

    // The secret store (Plan 06). A corrupt durable store fails the boot loudly — it
    // must never look empty. A credential manager that cannot give the key yet — a locked
    // keychain, read before anyone has logged in — is waited out instead: exiting would
    // only have the supervisor restart into the same lock every few seconds, and the
    // Manager comes up by itself once the keychain unlocks. The ephemeral mode says
    // so at boot and leaves any durable file from a previous run untouched (unread,
    // never deleted).
    let storeFiles = SecretStore.StoreFiles.inDirectory options.DataDir
    let! secretStore =
        async {
            match options.Secrets with
            | None -> return None
            | Some (DurableSecrets keyStore) ->
                let waitingForKey (e: SecretStore.OpenError) =
                    audit (SecretStore.Audit.storeOpenFailed (SecretStore.OpenError.kind e) (SecretStore.OpenError.describe e))
                    eprintfn
                        "Yession Manager: waiting for the OS credential manager to give the secrets key (retrying every 30 s): %s"
                        (SecretStore.OpenError.describe e)
                match! SecretStore.openStoreWaiting 30_000 waitingForKey (Some storeFiles) keyStore with
                | Ok store ->
                    audit (SecretStore.Audit.storeOpen "durable" keyStore.Name store.KekMinted store.EntriesAtOpen store.RecordsAtOpen)
                    store.RecordsRefused |> Option.iter (fun reason -> audit (SecretStore.Audit.recordsRefused reason))
                    return Some store
                | Error e ->
                    audit (SecretStore.Audit.storeOpenFailed (SecretStore.OpenError.kind e) (SecretStore.OpenError.describe e))
                    return failwithf "secrets store: %s" (SecretStore.OpenError.describe e)
            | Some (EphemeralSecrets reason) ->
                audit (SecretStore.Audit.storeEphemeral (reason = OperatorChose))
                [ storeFiles.Secrets; storeFiles.Records ]
                |> List.filter Fs.exists
                |> List.iter (fun path -> audit (SecretStore.Audit.storeInaccessible path))
                match! SecretStore.openStore None (KeyStore.random ()) with
                | Ok store ->
                    audit (SecretStore.Audit.storeOpen "ephemeral" "in-memory" store.KekMinted store.EntriesAtOpen store.RecordsAtOpen)
                    return Some store
                | Error e -> return failwithf "secrets store (ephemeral): %s" (SecretStore.OpenError.describe e)
        }

    // Doorbells (`HookWake`): the wake ids each live launch declared, so the launch, once it
    // is up, replaces the set its predecessors left on the record.
    let mutable launchWakes : Map<string, Set<string>> = Map.empty
    // Start a session a delivery rang. Assigned once `start` exists below; nothing rings
    // before the server listens.
    let wakeSession : (SessionId -> unit) ref = ref ignore

    // The stopped sessions a verified delivery starts. The rules are `HookWake.ringing`'s;
    // this reads what they need from the registry and the store when the delivery arrives.
    let ring (lookup: Yession.Domain.Hooks.FieldPath -> string option) : unit =
        match secretStore with
        | None -> ()
        | Some store ->
            let candidates =
                state.Sessions
                |> List.filter (fun record ->
                    let key = SessionId.value record.SessionId
                    record.ArchivedAt.IsNone
                    && not (List.isEmpty record.Wakes)
                    && not (Map.containsKey key children)
                    && not (Map.containsKey key launching))
                |> List.map (fun record ->
                    { Session = record.SessionId
                      Wakes = record.Wakes
                      Members = record.Members
                      GrantedOffline =
                        offlineGrantedTo store.Offline record.SessionId record.Members
                        |> Set.toList
                        |> List.choose (fun connection ->
                            match connection.Scope with
                            | UserScope owner -> Some owner
                            | SessionScope _ | LocalScope -> None)
                        |> Set.ofList })
            // A doorbell that can no longer ring fails where nobody looks, so say it here.
            for candidate in candidates do
                for wake, why in HookWake.lapsed lookup candidate do
                    eprintfn
                        "[doorbell] warning: a delivery matched doorbell %s of stopped session %s, but did not start it: %s %s"
                        wake.Id
                        (SessionId.value candidate.Session)
                        (UserId.value wake.As)
                        why
            HookWake.ringing lookup candidates
            |> List.iter (fun sessionId -> wakeSession.Value sessionId)

    // The hook relay: the Manager's own hook endpoints, and the filters sessions declared
    // against them. Composed after the secret store because its signing secrets are derived
    // from the same KEK — which the store has by now either loaded or minted.
    let! hookRelay =
        async {
            match!
                WebhookRelay.compose
                    options.Webhooks
                    (fun () ->
                        match options.Secrets with
                        | Some (DurableSecrets keyStore) -> keyStore.Get ()
                        | _ -> async { return Ok None })
                    notifications.NotifySecret
                    ring
                    Interop.randomSecret
                with
            | Ok relay -> return relay
            | Error e -> return failwithf "webhook endpoints: %s" e
        }

    // A subscription with a wake is a doorbell, kept on the session's record; one without is
    // the relay's, and dies with the launch.
    let subscribeHook (secret: string) (request: ControlWire.SubscribeHookRequest) : Result<string, string> =
        match request.Wake with
        | None -> Ok (hookRelay.Subscribe secret request.Filter)
        | Some person ->
            match Map.tryFind secret secretSessions with
            | None -> Error "invalid control secret"
            | Some sessionId ->
                HookWake.admits request.Filter
                |> Result.map (fun () ->
                    let id = Interop.randomSecret ()
                    ManagerState.addWake sessionId { Id = id; Filter = request.Filter; As = person } state
                    |> Option.iter commit
                    launchWakes <-
                        Map.add secret (Set.add id (Map.tryFind secret launchWakes |> Option.defaultValue Set.empty)) launchWakes
                    id)

    let unsubscribeHook (secret: string) (id: string) : bool =
        hookRelay.Unsubscribe secret id
        || (match Map.tryFind secret secretSessions with
            | Some sessionId ->
                launchWakes <- launchWakes |> Map.change secret (Option.map (Set.remove id))
                match ManagerState.dropWake sessionId id state with
                | Some next ->
                    commit next
                    true
                | None -> false
            | None -> false)

    // Last-seen verified claims per user (memory-only): what the strategy asserted at
    // the most recent token issuance. Display and audit material — never policy input.
    let mutable userClaims : Map<UserId, UserClaims> = Map.empty

    let recordTokenIssued (controlSecret: string) (sessionId: SessionId) (subject: UserId) (claims: UserClaims option) : unit =
        // Guarded by the live secret: a token redeemed in the same instant a launch
        // dies must not resurrect its authority.
        if Map.containsKey controlSecret secretSessions then
            // Durable: whoever signs in to a session once is one of its members for good, which
            // is what an owner's "all my sessions" grant reads (`SessionRecord.Members`).
            match ManagerState.addMember sessionId subject state with
            | Some next -> commit next
            | None -> ()
            let existing = Map.tryFind controlSecret launchUsers |> Option.defaultValue Set.empty
            launchUsers <- Map.add controlSecret (Set.add subject existing) launchUsers
            claims |> Option.iter (fun c -> userClaims <- Map.add subject c userClaims)
            // No claims = the strategy granted ACCESS without naming anyone behind it, so
            // this launch can read the deployment's own credential. Read off the same
            // value `yession_attribution` is derived from, so the two cannot disagree
            // about whether a login was attributed.
            if claims.IsNone then launchLocal <- Set.add controlSecret launchLocal
            audit (SecretStore.Audit.bindingRecorded sessionId subject)
            // A new binding grows the launch's readable connection set — refresh its
            // status stream so a sign-in surfaces already-connected credentials.
            broadcastConnections.Value ()
    // The strategy gates both the OIDC bounce and (below) the management UI. The default
    // is deny-everything: authenticating anyone is an explicit operator choice.
    let strategy = defaultArg options.Strategy Strategy.none
    let! provider = ManagerOidc.create issuerOf endpointOf options.Issuer.IsSome strategy recordTokenIssued

    // What a control secret resolves to: WHICH launch is calling, with its verified
    // user bindings. The secrets/connections handlers apply their own policy.
    //
    // And with the connections it may resolve on their owners' offline grants, computed here
    // from what the Manager stores (the session's members, each connection's grant) on every
    // call, so a grant withdrawn or a member added counts from the next request.
    let resolveCaller (secret: string) : Control.ControlCaller option =
        Map.tryFind secret secretSessions
        |> Option.map (fun sessionId ->
            let members =
                ManagerState.tryFind sessionId state
                |> Option.map (fun record -> record.Members)
                |> Option.defaultValue Set.empty
            { Control.ControlCaller.SessionId = sessionId
              Users = Map.tryFind secret launchUsers |> Option.defaultValue Set.empty
              Local = Set.contains secret launchLocal
              Members = members
              Offline =
                match secretStore with
                | Some store -> offlineGrantedTo store.Offline sessionId members
                | None -> Set.empty })

    // The connection broker (Plan 08): exists exactly when the secret store does, and
    // holds its connection partition alone, so it cannot read or write a generic secret. Standards-only; its one owned constant
    // is the Manager's public callback URL (stable because the Manager port is fixed;
    // session ports are OS-assigned and cannot anchor a provider's redirect URI).
    let broker : Broker.BrokerService option =
        secretStore
        |> Option.map (fun store ->
            Broker.create
                (fun () -> endpointOf () + "/connections/callback")
                store.Connections
                (fun observation ->
                    // Two separate questions, so two separate statements: what this goes
                    // into the audit as, and whether it changes what a session may read.
                    // The second is `Broker.changesReadableStatus` rather than a case list
                    // here — see its comment for why that is not this file's to decide.
                    match observation with
                    | Broker.Connected (id, kind) ->
                        audit (SecretStore.Audit.connectionConnected id (sprintf "%A" kind))
                    | Broker.Disconnected id -> audit (SecretStore.Audit.connectionDisconnected id)
                    | Broker.Resolved (id, kind, refreshed) ->
                        audit (SecretStore.Audit.connectionResolved id (sprintf "%A" kind) refreshed)
                    | Broker.RefreshFailed (id, reason) ->
                        audit (SecretStore.Audit.connectionRefreshFailed id reason)
                    | Broker.Rejected (id, reason) -> audit (SecretStore.Audit.connectionRejected id reason)
                    if Broker.changesReadableStatus observation then broadcastConnections.Value ())
                // The token leg's resilience, composed at the top like every other: real
                // waiting for the deadline, real waiting and real jitter for the backoff.
                (Broker.resilient
                    Resilience.Policy.sleep
                    (Broker.grantPolicy Resilience.Policy.sleep Interop.random))
                // A sign-in to a person's MCP server is for the address it is declared at, read
                // when it begins and again before its grant is stored.
                (fun target -> McpConnection.boundUrl (store.McpServers.List target.Scope) target))

    let connectionsApi : Control.ConnectionsApi option =
        match secretStore, broker with
        | Some store, Some b ->
            Some (connectionsApiFor audit store.Connections store.Offline store.McpServers (fun () -> broadcastConnections.Value ()) b)
        | _ -> None

    broadcastConnections.Value <-
        fun () ->
            match connectionsApi with
            | None -> ()
            | Some api ->
                secretSessions
                |> Map.iter (fun secret _ ->
                    match resolveCaller secret with
                    | None -> ()
                    | Some caller ->
                        Async.StartImmediate (
                            async {
                                let! snapshot = api.Status caller
                                connectionsHub.NotifySecret secret snapshot
                            }))

    // The union of user bindings across a session's live launches (in practice one).
    let usersOf (sessionId: SessionId) : Set<UserId> =
        secretSessions
        |> Map.fold
            (fun acc secret sid ->
                if sid = sessionId then
                    Set.union acc (Map.tryFind secret launchUsers |> Option.defaultValue Set.empty)
                else acc)
            Set.empty

    // Has ANY live launch of this session had an unattributed login? Same fold as the one
    // above, and `any` for the same reason its union is: one launch's access is the
    // session's access.
    let localOf (sessionId: SessionId) : bool =
        secretSessions
        |> Map.exists (fun secret sid -> sid = sessionId && Set.contains secret launchLocal)

    // Records: the store's third family, behind the same verified caller and the same policy.
    let recordsApi : Control.RecordsApi option =
        secretStore |> Option.map (fun store -> recordsApiFor audit store.Records)

    // Session-scoped secret resolution (Plan 06): a `SecretRef` reads the calling
    // session's own scope and nothing else (`SecretStore.SecretResolution`). It serves
    // the `/control/secrets/resolve` route. A Manager with no store has no secrets API,
    // so that route answers 403 "no secrets store configured" and the session's spawn
    // fails naming the secret. Nothing reads the Manager's own environment.
    let secretsApi : Control.SecretsApi option =
        secretStore
        |> Option.map (fun store ->
            secretsApiFor audit (SecretStore.SecretResolution.compose (SecretStore.Audit.injectObserver audit) store.Secrets) store.Secrets)

    // The per-request authenticator the UI routes gate on: the same strategy value that
    // authenticates /authorize, applied to any Manager request.
    let identify (req: IncomingMessage) : Async<AuthenticationOutcome> =
        strategy.Authenticate
            { RemoteAddress = Interop.remoteAddressOf req
              Query = (fun name -> Interop.queryParamOf req.url name)
              Header = fun name -> Interop.headerOf req name }

    // The one PUBLIC broker route (Plan 08): see `connectionsCallbackResponse`.
    let handleConnectionsCallback (req: IncomingMessage) (res: ServerResponse) : bool =
        let path = req.url.Split('?').[0]
        if not (req.``method`` = "GET" && path = "/connections/callback") then false
        else
            let respondHtml (status: int) (title: string) (detail: string) =
                let headers, page = connectionsCallbackResponse title detail
                res.writeHead (status, headers)
                res.``end`` page
            match broker with
            | None -> respondHtml 404 "Not available" "This Manager has no secrets store. Connections are disabled."
            | Some b ->
                match Interop.queryParamOf req.url "error" with
                | Some providerError ->
                    let detail = Interop.queryParamOf req.url "error_description" |> Option.defaultValue providerError
                    respondHtml 400 "Sign-in failed" detail
                | None ->
                    match Interop.queryParamOf req.url "code", Interop.queryParamOf req.url "state" with
                    | Some code, Some state ->
                        Async.StartImmediate (
                            async {
                                match! b.CompleteCallback state code with
                                | Ok _ ->
                                    respondHtml 200 "Connected" "Close this tab and return to your session."
                                | Error e ->
                                    respondHtml 400 "Sign-in failed" e
                            })
                    | _ -> respondHtml 400 "Sign-in failed" "The provider's redirect is missing its code or state."
            true

    let! controlServer =
        async {
            let handler (req: IncomingMessage) (res: ServerResponse) =
                let handled =
                    WebhookRelay.tryHandle hookRelay req res
                    || Control.tryHandle resolveCaller reportName reportActivity reportStatus reportAnnouncements notifications.Register provider.RegisterClient provider.MintWorkload secretsApi connectionsApi recordsApi connectionsHub.Register subscribeHook unsubscribeHook (fun path -> audit (SecretStore.Audit.controlUnauthorized path)) req res
                    || handleConnectionsCallback req res
                    || provider.TryHandle req res
                    || (match ui, self with
                        | Some handle, Some pm -> handle pm identify req res
                        | Some _, None ->
                            res.writeHead (503, [ ResponseHeader.ContentType "text/plain" ])
                            res.``end`` "starting"
                            true
                        | None, _ -> false)
                if not handled then
                    res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                    res.``end`` "not found"
            let server = createServer handler
            match options.Listen with
            | Listener.Port port ->
                let! listening =
                    Async.FromContinuations (fun (cont, _, _) ->
                        server.listen (port, "127.0.0.1", fun () -> cont server) |> ignore)
                endpointUrl <- Some (sprintf "http://127.0.0.1:%d" (serverPort listening))
                controlEndpoint <- endpointUrl |> Option.map ControlEndpoint.Address
                return Some listening
            | Listener.Socket given ->
                let path = Node.Api.path.resolve given
                do! clearStaleSocket path
                let! listening =
                    Async.FromContinuations (fun (cont, fail, _) ->
                        server.onceError (fun error ->
                            fail (exn (sprintf "the Manager cannot listen on %s: %s" path (StreamError.describe error))))
                        // Owner and group, and nobody else: the proxy runs as one or the
                        // other. The socket is made with these bits rather than widened after:
                        // `listen` binds before it returns, so a mask set around the call is
                        // the mode the socket is born with, and no local process sees a wider
                        // one for any length of time. 0o117 leaves rw for owner and group.
                        let previous = ProcessMask.set 0o117
                        try server.listen (path, fun () -> cont server) |> ignore
                        finally ProcessMask.set previous |> ignore)
                controlEndpoint <- Some (ControlEndpoint.Socket path)
                return Some listening
        }
    let controlUrl () = controlEndpoint

    // The issuer's public listener, when the issuer is published apart. Its own server, not a
    // route on the endpoint: a public front maps a whole host and port (Tailscale Funnel has
    // no per-path rule), and the endpoint holds routes that trust a header. Owner and group,
    // like the endpoint's socket: the front that maps it runs as one or the other, or as root.
    let! issuerServer =
        match options.Issuer with
        | None -> async { return None }
        | Some published ->
            async {
                let path = Node.Api.path.resolve published.Socket
                do! clearStaleSocket path
                let server = createServer provider.TryHandlePublic
                let! listening =
                    Async.FromContinuations (fun (cont, fail, _) ->
                        server.onceError (fun error ->
                            fail (exn (sprintf "the Manager cannot publish its issuer on %s: %s" path (StreamError.describe error))))
                        let previous = ProcessMask.set 0o117
                        try server.listen (path, fun () -> cont server) |> ignore
                        finally ProcessMask.set previous |> ignore)
                return Some listening
            }

    let createSession (sessionId: string) (displayName: string) : Result<SessionRecord, string> =
        match SessionId.create sessionId with
        | Error e -> Error e
        | Ok id ->
            let record =
                { SessionId = id
                  DisplayName = if displayName.Trim().Length > 0 then displayName.Trim () else sessionId
                  CreatedAt = clock ()
                  DataDir = sprintf "sessions/%s" (SessionId.value id)
                  ArchivedAt = None
                  Members = Set.empty
                  Wakes = [] }
            match ManagerState.addSession record state with
            | Error e -> Error e
            | Ok next ->
                // `commit` is the whole of it: durable before visible, the new row on the
                // session hub, and — because a brand-new session may already be named by a
                // host-wide declaration (Plan 17), and that hub retains per session — its
                // resolved set seeded rather than left empty until the next declaration.
                commit next
                Ok record

    let launch (sessionId: SessionId) : Async<Result<int, string>> =
        async {
            let key = SessionId.value sessionId
            // `launchable` is the lookup AND the archived refusal (Yession.Manager.State):
            // one verb, so no caller can hold a record without having been told it is
            // archived. Already-running stays HERE, beside `children` — that is runtime
            // state, which the durable registry deliberately holds none of — and it is what
            // makes the session's queue drain a single consumer (`Scheduler.fs`), not only
            // what keeps two children off one data directory.
            match ManagerState.launchable sessionId state with
            | Error reason -> return Error reason
            | Ok _ when Map.containsKey key children -> return Error (sprintf "session %s is already running" key)
            | Ok _ when Map.containsKey key launching ->
                // Join the launch in flight: settled with its port, or its failure, when
                // it is — never a second spawn.
                return!
                    Async.FromContinuations (fun (cont, _, _) ->
                        launching <- Map.add key (cont :: Map.find key launching) launching)
            | Ok record ->
                // Taken HERE, before anything awaits, so the next asker joins above
                // whichever way this spawn turns out; settled on both of its outcomes.
                launching <- Map.add key [] launching
                // A new attempt supersedes the last one's failure, and the roster hears that
                // the session is coming up rather than finding out when it is up.
                launchFailures <- Map.remove key launchFailures
                publishSessions ()
                // Step 24: mint the per-launch secret — every launch gets one; it
                // authenticates OAuth client registration, supervision reports, and the
                // secrets/connections custody calls. The session scope is established
                // HERE, by the Manager.
                let control =
                    match controlUrl () with
                    | Some url ->
                        let secret = Interop.randomSecret ()
                        secretSessions <- Map.add secret record.SessionId secretSessions
                        Some { Endpoint = url; Secret = secret }
                    | None -> None
                // Telemetry: the child is a direct OTel emitter. The Manager does NOT collect;
                // it passes its own OTEL_* environment through (Spawn merges over `process.env`,
                // so OTEL_LOGS_EXPORTER / OTEL_EXPORTER_OTLP_* flow to the child unchanged) and
                // overrides only the child's IDENTITY — service.name=yession-session plus
                // service.instance.id=<sessionId>, merged over any operator OTEL_RESOURCE_ATTRIBUTES
                // so the child never inherits the Manager's own service.name. Its metrics are
                // told apart by the slot given here instead (`Telemetry.MetricSlot`).
                let telemetryIdentityEnv =
                    let sid = SessionId.value record.SessionId
                    let inherited = Telemetry.inheritedResourceAttributes ()
                    // The lowest slot no session that is up, or coming up, holds. This launch
                    // is among those coming up already, so a slot it held before is given up
                    // only if another took it.
                    metricSlots <-
                        metricSlots
                        |> Map.filter (fun held _ ->
                            held <> key && (Map.containsKey held children || Map.containsKey held launching))
                    let slot = Telemetry.MetricSlot.lowestFree (metricSlots |> Map.toSeq |> Seq.map snd |> Set.ofSeq)
                    metricSlots <- Map.add key slot metricSlots
                    let sessionAttrs =
                        sprintf
                            "service.instance.id=%s,service.namespace=yession,yession.session.id=%s,%s=%d"
                            sid
                            sid
                            Telemetry.MetricSlot.attribute
                            slot
                    let resourceAttrs =
                        if inherited.Trim().Length = 0 then sessionAttrs else inherited + "," + sessionAttrs
                    [ "OTEL_SERVICE_NAME", "yession-session"
                      "OTEL_RESOURCE_ATTRIBUTES", resourceAttrs ]
                // ONE variable, minted here and decoded once on the other side. It carries
                // this launch's identity, its data directory, its port and — when there is a
                // Manager to report to — its control secret. `Spawn` merges over
                // `process.env`, so setting the whole envelope explicitly is also what stops
                // an operator's stray value reaching a child: there is nothing left to stray.
                let env =
                    [ Launch.Variable,
                      Launch.encode
                          { Session = record.SessionId
                            DataDir = sprintf "%s/%s" options.DataDir record.DataDir
                            Port = 0
                            Control = control
                            ParentGuard = true
                            ManagerDataDir = Some options.DataDir } ]
                    @ telemetryIdentityEnv
                let revokeSecret () =
                    (match control |> Option.map (fun c -> c.Secret) with
                     | Some secret ->
                         // Audit the binding teardown only when a binding existed (an
                         // ordinary stop of a never-logged-in session is not an event).
                         (match Map.tryFind secret secretSessions with
                          | Some sessionId when Map.containsKey secret launchUsers ->
                              audit (SecretStore.Audit.bindingRevoked sessionId)
                          | _ -> ())
                         secretSessions <- Map.remove secret secretSessions
                         // The launch's notification subscriptions, OAuth client
                         // registration, and user bindings die with its authority.
                         notifications.Drop secret
                         connectionsHub.Drop secret
                         // A subscription is keyed by the launch secret for exactly this
                         // reason: what a dead launch asked to be forwarded goes with it.
                         hookRelay.Drop secret
                         // Its doorbells stay on the record: they are for when it is gone.
                         launchWakes <- Map.remove secret launchWakes
                         provider.RevokeByControlSecret secret
                         launchUsers <- Map.remove secret launchUsers
                         launchLocal <- Set.remove secret launchLocal
                     | None -> ())
                // Plan 11: the idle clock starts BEFORE the spawn, not after it resolves.
                //
                // A session posts its first activity report from inside its own boot, which
                // completes before it prints the readiness line — so that report reaches the
                // Manager while `Spawn.launch` is still pending. Recording the launch after
                // the spawn resolved meant the first report arrived for a launch this map
                // did not know about yet, was dropped, and `EverReported` stayed false: a
                // session that DID report was then reaped as `never-reported`. The reap was
                // right and its reason was a lie, which is worse than no reason at all.
                //
                // Seeding here also keeps `LastBusyAt` honest — a session is in use from the
                // moment it is asked for, not from the moment it finishes booting.
                activity <-
                    Map.add
                        key
                        { SessionId = record.SessionId; LastBusyAt = clock (); EverReported = false }
                        activity
                let diagnosticsDir = sprintf "%s/%s/launch-diagnostics" options.DataDir record.DataDir
                // Timed from the spawn to its answer and nothing wider: what came before is
                // the Manager's own bookkeeping, and a joiner's wait is this same launch.
                let spawnedAt = clock ()
                let! spawned =
                    Spawn.launch options.SessionCommand options.SessionArgs env diagnosticsDir options.LaunchTimeoutMs
                options.OnTiming (Telemetry.Timing.SessionLaunch (Result.isOk spawned)) (clock () - spawnedAt)
                // Everyone who joined, answered AFTER the bookkeeping below: a joiner that
                // asks `TryFind` the moment it resumes must see what the launcher sees.
                let joined = Map.tryFind key launching |> Option.defaultValue []
                launching <- Map.remove key launching
                let settle (outcome: Result<int, string>) = joined |> List.rev |> List.iter (fun answer -> answer outcome)
                match spawned with
                | Error reason ->
                    // Said here as well as to whoever asked: the asker is a browser that shows
                    // a status code, and a failed launch that left nothing in the Manager's own
                    // log could not be told apart from one that was never attempted.
                    options.OnEvent "session launch failed"
                        [ "yession.session.id", Telemetry.AttributeValue.String key
                          "yession.session.launch_error", Telemetry.AttributeValue.String reason ]
                    revokeSecret ()
                    activity <- Map.remove key activity
                    standings <- Map.remove key standings
                    announcements <- Map.remove key announcements
                    launchFailures <- Map.add key reason launchFailures
                    publishSessions ()
                    settle (Error reason)
                    return Error reason
                | Ok launched ->
                    let child, port = launched.Child, launched.Port
                    children <- Map.add key launched children
                    lastExit <- Map.remove key lastExit
                    // Up, so its doorbells replace its predecessors'. Those it declared while
                    // it booted are already on the record, and are what stays.
                    let declared =
                        control
                        |> Option.bind (fun c -> Map.tryFind c.Secret launchWakes)
                        |> Option.defaultValue Set.empty
                    match ManagerState.keepWakes record.SessionId declared state with
                    | Some next -> commit next
                    | None -> publishSessions ()
                    // The Manager emits its own lifecycle telemetry directly (session launched).
                    options.OnEvent "session launched"
                        [ "yession.session.id", Telemetry.AttributeValue.String key
                          "yession.session.port", Telemetry.AttributeValue.Int port ]
                    child.OnExit (fun code ->
                        children <- Map.remove key children
                        activity <- Map.remove key activity
                        // A standing describes work in flight; this launch has none left.
                        standings <- Map.remove key standings
                        // An announcement describes a launch, and this launch ended.
                        announcements <- Map.remove key announcements
                        // The launch's authority dies with it.
                        revokeSecret ()
                        // A stop's exit is the expected outcome, not a crash to report.
                        let stopped = Set.contains key stopping
                        if stopped then stopping <- Set.remove key stopping
                        else lastExit <- Map.add key code lastExit
                        // Published only once the exit is RECORDED: a subscriber renders the
                        // session's status when the frame arrives (the management page's rows
                        // stream does exactly that), so announcing before `lastExit` was set
                        // would show a crashed session as merely stopped until the next change.
                        publishSessions ()
                        // A reap is a stop, but not every stop is a reap — an operator's
                        // click and an elapsed idle window look identical in the exit code,
                        // and only one of them is something to go and look at.
                        let reapReason = Map.tryFind key reaping
                        reaping <- Map.remove key reaping
                        options.OnEvent "session exited"
                            ([ "yession.session.id", Telemetry.AttributeValue.String key
                               "yession.session.exit_code", Telemetry.AttributeValue.Int (defaultArg code -1)
                               "yession.session.stopped", Telemetry.AttributeValue.Bool stopped ]
                             @ (match reapReason with
                                | Some reason ->
                                    [ "yession.session.stop_reason",
                                      Telemetry.AttributeValue.String (ReapReason.describe reason) ]
                                | None -> [])))
                    settle (Ok port)
                    return Ok port
        }

    // The admission is `launch`'s own (`launchable`), asked here only so a refusal can be
    // answered before anything runs; whatever is admitted is handed to `launch` itself,
    // which joins an attempt already in flight rather than spawning beside it.
    let start (sessionId: SessionId) : Result<unit, string> =
        let key = SessionId.value sessionId
        match ManagerState.launchable sessionId state with
        | Error reason -> Error reason
        | Ok _ when Map.containsKey key children -> Ok ()
        | Ok _ ->
            Async.StartImmediate (launch sessionId |> Async.Ignore)
            Ok ()

    let stop (sessionId: SessionId) : Async<Result<unit, string>> =
        async {
            let key = SessionId.value sessionId
            match Map.tryFind key children with
            | None -> return Error (sprintf "session %s is not running" key)
            | Some { Child = child } ->
                stopping <- Set.add key stopping
                return!
                    Async.FromContinuations (fun (cont, _, _) ->
                        child.OnExit (fun _ -> cont (Ok ()))
                        child.Terminate ()
                        Fable.Core.JS.setTimeout
                            (fun () -> if not (child.HasExited ()) then child.Kill ())
                            options.StopGraceMs
                        |> ignore)
        }

    // Archiving: TAKE, then write — the shape `Terminals.Write` established. The take is
    // stopping the running child, and it comes first because a stop that genuinely fails
    // must leave nothing half-done: either the child is gone AND the record says archived,
    // or neither moved and the operator was told why. A session that was not running is not
    // a failed take, it is the ordinary case.
    //
    // One verb rather than two, because an archived session left running is precisely what
    // archiving exists to prevent, and a caller that had to remember to stop first is a
    // caller that forgets.
    let archive (sessionId: SessionId) : Async<Result<unit, string>> =
        async {
            let key = SessionId.value sessionId
            match ManagerState.tryFind sessionId state with
            | None -> return Error (sprintf "unknown session %s" key)
            | Some record when record.ArchivedAt.IsSome -> return Ok ()
            | Some _ ->
                let! stopped =
                    if Map.containsKey key children then stop sessionId else async { return Ok () }
                match stopped with
                | Error reason -> return Error reason
                | Ok () ->
                    match ManagerState.archive sessionId (clock ()) state with
                    | Error reason -> return Error reason
                    | Ok next ->
                        commit (ManagerState.clearWakes sessionId next |> Option.defaultValue next)
                        return Ok ()
        }

    // An operator's stop. Its doorbells go first, so a delivery cannot start what the
    // operator just stopped. The reaper and the Manager's own shutdown stop with `stop`, and
    // keep them: those stops are what a doorbell is for.
    let operatorStop (sessionId: SessionId) : Async<Result<unit, string>> =
        ManagerState.clearWakes sessionId state |> Option.iter commit
        stop sessionId

    wakeSession.Value <-
        fun sessionId ->
            options.OnEvent "session woken by a hook delivery"
                [ "yession.session.id", Telemetry.AttributeValue.String (SessionId.value sessionId) ]
            start sessionId |> ignore

    // Unarchiving. Not async: an archived session is by construction not running, so there
    // is nothing to take before writing.
    let unarchive (sessionId: SessionId) : Result<unit, string> =
        match ManagerState.tryFind sessionId state with
        | None -> Error (sprintf "unknown session %s" (SessionId.value sessionId))
        | Some record when record.ArchivedAt.IsNone -> Ok ()
        | Some _ ->
            match ManagerState.unarchive sessionId state with
            | Error reason -> Error reason
            | Ok next ->
                commit next
                Ok ()

    // The reaper's sweep (Plan 11). Every rule about WHEN a session may be stopped lives in
    // `Reaper.plan`, which is pure and decided without a clock or a process; this is the
    // loop over its answer, and it is deliberately the whole of the impure part.
    match options.IdleTimeout with
    | None -> ()
    | Some timeout ->
        let sweep () =
            // `activity` holds running launches only, so nothing here can name a session
            // that is already stopped. The `stopping` guard covers the narrower race: a
            // stop in flight whose exit has not landed yet must not be asked for twice.
            Reaper.plan (clock ()) timeout (activity |> Map.toList |> List.map snd)
            |> List.iter (fun (sessionId, reason) ->
                let key = SessionId.value sessionId
                if Map.containsKey key children && not (Set.contains key stopping) then
                    reaping <- Map.add key reason reaping
                    Async.StartImmediate (
                        async {
                            match! stop sessionId with
                            | Ok () -> ()
                            | Error e ->
                                // Leave the launch in `activity`: it is still running, still
                                // idle, and the next sweep will try again. Saying so is the
                                // point — a reaper that silently gives up looks exactly like
                                // one that had nothing to do.
                                reaping <- Map.remove key reaping
                                eprintfn "[reaper] could not stop idle session %s: %s" key e
                        }))
        // Kept, not discarded, so `StopAll` can stop it. A sweep that keeps firing after
        // shutdown is a Manager still deciding to stop sessions it no longer supervises,
        // which never shows up in the product, where the Manager runs until the machine
        // stops it, and is wrong for an in-process one. On the clock rather than a timer of
        // its own, so the window a case wants to have passed is one it turns; stopped, the
        // wait in flight runs out and nothing sweeps after it (`Clock.every`).
        reapSweep <- Some (Clock.every options.Clock (TimeSpan.FromMilliseconds (float (sweepIntervalMsFor timeout))) sweep)

    let pm =
        { CreateSession = createSession
          Launch = launch
          Start = start
          Stop = operatorStop
          Archive = archive
          Unarchive = unarchive
          Sessions = viewsNow
          SubscribeSessions = sessions.Register
          SetDisplayName = setDisplayName
          WaitForExit =
            fun sessionId ->
                match Map.tryFind (SessionId.value sessionId) children with
                | None -> async { return () }
                | Some { Child = child } ->
                    Async.FromContinuations (fun (cont, _, _) -> child.OnExit (fun _ -> cont ()))
          TryFind =
            fun sessionId ->
                ManagerState.tryFind sessionId state |> Option.map viewOf
          Notify = notify
          UsersOf = usersOf
          LocalOf = localOf
          EndpointPort =
            match options.Listen with
            | Listener.Port _ -> controlServer |> Option.map serverPort
            | Listener.Socket _ -> None
          Public = options.Public
          HookEndpoints = hookRelay.Endpoints
          StopAll =
            fun () ->
                async {
                    // Before stopping anything: a sweep that fires mid-shutdown would try to
                    // reap sessions this loop is already stopping.
                    reapSweep |> Option.iter (fun stop -> stop ())
                    reapSweep <- None
                    // Launches in flight first, by joining them: one that landed after the
                    // loop below would leave a child nothing stops. `/open` answers before its
                    // launch does, so a launch outliving its asker is the ordinary case.
                    for record in state.Sessions do
                        if Map.containsKey (SessionId.value record.SessionId) launching then
                            let! _ = launch record.SessionId
                            ()
                    for record in state.Sessions do
                        if Map.containsKey (SessionId.value record.SessionId) children then
                            let! _ = stop record.SessionId
                            ()
                    controlServer |> Option.iter (fun s -> s.close ignore)
                    issuerServer |> Option.iter (fun s -> s.close ignore)
                } }
    self <- Some pm
    return pm
  }

/// `createWithUi` without a management surface.
let create (options: Options) : Async<ProcessManager> = createWithUi options None
