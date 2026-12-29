module Yession.Host.Host

// The Session host: owns the event log and accepts WebRTC peer connections,
// running the token-gated peer-session handshake for each. This is the composition root
// for the running process (technical-design.md §1 "Composition at the top", §2.1).

open System
open Yjs
open Fable.NodeExtras
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Link
open Yession.Domain.Terminals
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.Domain.Tools
open Yession.Domain.Standings
open Yession.Session
open Yession.App.Codecs
open Fable.ProseMirror

/// How often a busy session repeats its activity report (Plan 11). Comfortably shorter
/// than any sane idle window, so a Manager reaping on silence needs several missed beats
/// in a row before it acts — one dropped request never costs a session.
let private activityBeat = TimeSpan.FromSeconds 30.0

/// How often the idle-lease sweep runs (Plan 13, stage 3c). Its own beat rather than the
/// activity one, because that beat exists only for a session with a Manager to report to —
/// and a terminal held open in a Manager-less session starves its queue exactly the same.
/// Well under `TerminalLeaseIdle.window`, so the overshoot is bounded by the beat.
let private idleLeaseBeat = TimeSpan.FromSeconds 30.0

/// How often the attachment rules are asked what to delete (`StagedAttachments.sweep`). Well
/// under `Attachments.grace`, so an orphan outlives its grace by at most this.
let private attachmentSweepBeat = TimeSpan.FromMinutes 1.0

type SessionHost =
    { SessionId : SessionId
      /// Mint an unattributed peer token valid for this process — what tests/headless
      /// clients use to join (`PeerHello.Token`) and read `/events`.
      MintPeerToken : unit -> string
      /// Mint a peer token carrying an explicit attribution — what `/me` does for a
      /// browser whose cookie names a Manager-verified user.
      MintPeerTokenAs : PeerAttribution -> string
      Port : int
      /// Hear every request the session's HTTP server is sent, ahead of the server's own
      /// handler and without answering it: where SessionMain attaches the request spans
      /// (`Telemetry.traceRequest`), which are composed a layer above this.
      ObserveRequests : (IncomingMessage -> ServerResponse -> unit) -> unit
      /// The item this process's boot recorded (`SessionStarted` / `SessionResumed`): what
      /// the boot's own work names as its cause.
      Boot : MessageId
      Log : EventLog<SessionEvent>
      /// The session's Yjs document. The Session owns it; peers hold replicas
      /// synced over `State` frames.
      Doc : Y.Doc
      /// The session's `default` WorkSandbox (Step 12): where a terminal that names no sandbox
      /// opens, and one that refuses with the reason when nobody declared it.
      Environment : SessionEnvironment.SessionEnvironment
      /// Every WorkSandbox the session has, by name (Plan 15, stage 2). The commands that
      /// start and stop them are the agent's; this is where they land.
      Sandboxes : WorkSandboxes.WorkSandboxes
      /// The session's terminals (Plan 13) — opening one starts the environment.
      Terminals : SessionTerminals.SessionTerminals
      /// The files inside each sandbox (the file verbs), read here and changed through the
      /// gate.
      Files : SessionFiles.SessionFiles
      /// Tell the command gate how each gated command is actually carried out (Plan 15,
      /// stage 3b). Set once, from SessionMain, where the repo and sandbox services are
      /// composed — the Host owns the gate because it owns the doc and the log, and the
      /// table has to arrive from the layer above it.
      SetCommandDispatch : CommandDispatch -> unit
      /// Tell the peer command surface how a person's answer to a repo's trust card is carried
      /// out. Set once, from SessionMain, for the same reason the dispatch table is: the fold
      /// that knows what a repo asks for is composed a layer above this.
      SetTrustRepo : (Principal -> RepoRef -> ConnectionRoute list -> ConnectionRoute list -> Async<Result<unit, string>>) -> unit
      /// Tell the peer command surface how a person's choice of first repo is carried out
      /// (the launch surface). Set once, from SessionMain, where the repo service is. The
      /// Host runs the work it is handed back in the background and records a failure as
      /// `GatedCommandFailed` — the Host's to do because the log is its, and because a person's
      /// command has no tool result for a failure to come back in.
      SetLaunchRepo : Commands.LaunchRepo -> unit
      /// What to do with a Manager→Session notification. A SETTER for the reason the
      /// command dispatch is one: the subscription is opened here, at start, and what
      /// should happen to a notification is composed later — out of the services the entry
      /// module builds after the Host is up. Until it is set, a notification is logged.
      SetNotificationHandler : NotificationHandler -> unit
      /// Where attached files wait for their message (`StagedAttachments.Staging`). Set once,
      /// from SessionMain, which composes the artifact store a layer above this.
      SetStaging : StagedAttachments.Staging -> unit
      /// Look at the message queue now. For the one thing outside the doc that can make a
      /// waiting message sendable: an attached file arriving.
      Drain : unit -> unit
      /// Ask the scheduler to look for owed work now (Plan 20). Exposed for the one
      /// producer that appends outside every path that already wakes: the pull-request
      /// poller, whose transitions land on a timer rather than behind a block or a turn.
      /// The DEBT is in the log either way — this only decides whether the turn happens
      /// now or at whatever next disturbs the session.
      Wake : unit -> unit
      /// The gate itself, for the one caller that is not a turn: the fold over every
      /// checkout's `yession.yaml` (Plan 27). It goes through the SAME door the agent's
      /// calls do — which is the reason the gate was made a capability rather than a detail
      /// of the MCP adapter, and the reason there is no second path to a sandbox.
      RunGated : RunGatedCommand
      /// Resume a handle `RunGated` yielded with `CommandRunning`. For the one caller that
      /// sequences gated calls and so has to wait each one out: the launch.
      ResumeGated : QueueId -> Async<Result<CommandOutcome, string>>
      /// The agent's terminal capabilities (Plan 13, stage 3b), exposed so a test can drive
      /// the agent's HALF of the approval flow without a model in the loop. Production reaches
      /// them through `AgentCapabilities`, which is built from this same value.
      TerminalCommands : TerminalCommands.TerminalCommands
      /// Resolves when the next peer session ends. Register (call) it *before* triggering
      /// the disconnect you want to observe, then await it — this avoids any reliance on
      /// timing to see the resulting `PeerLeft`.
      WaitForNextSessionEnd : unit -> Async<unit>
      /// Run a peer session over an arbitrary channel — the exact per-peer pump a WebRTC
      /// connection drives. Production wires this to the WebRTC listener (`Signalling`);
      /// tests connect an `InMemoryChannel` pair here to drive the real Host (relay, drain,
      /// scheduler, presence, title report) with no WebRTC, HTTP, or native addon.
      Connect : FrameChannel<string> -> unit
      Stop : unit -> Async<unit> }

/// Where this host says what its agent is doing (`AgentStatus`), and the one input to that
/// it cannot see for itself: whether the credentials it would run on still work, which the
/// connection broker a layer above knows. Read at every look, because a credential goes
/// stale without anything here happening.
type AgentReport =
    { SignInRequired : unit -> bool
      /// What the agent's situation is, and how far its task list has got. One call for both,
      /// because a turn ending moves both at once and the Manager is sent them together. The
      /// situation, not its standing: whether an output is under way is the reporter's to
      /// add, because it holds the pull requests and this host does not.
      Report : AgentSituation -> TaskGauge option -> unit }

/// Start a Session: create the event log and the session's Yjs document, start
/// HTTP bootstrap + signalling, and run a peer session for every connection. Each
/// accepted peer receives the full doc state, then incremental updates are relayed
/// between peers through the doc. The Process is the single consumer of the shared
/// message queue: when the agent is idle it drains the queue into `MessageSent` events
/// and — when `runAgent` is given — starts one coalesced turn per batch (Phase 3).
/// When `makeSandboxes` is given (the session's WorkSandbox registry over the sandbox
/// seam), the session gets named, lazily-started environments (Step 12, named in Plan 15)
/// wired to the log this host creates. When `docStore` is given (Step 19), the persisted doc is
/// replayed at boot — unsent queue entries and drafts survive restarts — and every
/// subsequent update is durably appended. Resolves once the server is listening.
let startFull
    // Time, for everything this host composes (`Clock`): what it is, and every wait — the
    // terminal manager's windows, a command's deadline tick, the two beats below. One
    // clock, handed down, so a composition that turns it by hand turns all of it.
    (clock: Clock)
    // A THUNK, read at every drain (Plan 08): agent availability is dynamic — a
    // credential connected mid-session enables turns without a relaunch.
    (runAgent: unit -> RunAgent option)
    // The same, for the other thing a model is asked to do here: write a few words for a
    // chapter nobody has named (Plan 25). Read at each pass for the same reason — a
    // credential connected mid-session starts naming chapters without a relaunch — and
    // `None` means the guesses stand, which is what a session with no credential has always
    // shown.
    //
    // It takes WHOSE credential rather than answering for itself, because the answer is a
    // fact about this log: the session's creator. That is known here and nowhere above here,
    // so a thunk that decided on its own could only have decided on somebody else's behalf.
    (summarize: CredentialFor -> Summarize option)
    // A person's own connections, and whether each works while they are away
    // (`OwnConnection.ofStatuses`), read when a turn starts for the person it runs for. A
    // host with no Manager has no person's connections to report.
    (ownConnectionsOf: Principal -> Yession.Domain.Access.OwnConnection list)
    // The skills that a checkout holds now (`Repos.ReposService.SkillsOf`), asked when a turn
    // starts. `Error` is "no answer", and the list recorded last stays. A host with no repo
    // service gives that for every repo.
    (skillsOf: RepoRef -> Async<Result<Yession.Domain.Repos.SkillSummary list, string>>)
    (makeSandboxes: (EventLog<SessionEvent> -> Async<WorkSandboxes.WorkSandboxes>) option)
    // Secrets (Plan 06): the Manager-granted, session-scoped secrets surface
    // (write/list/delete — never read). None = turns see the `none` denials.
    (secretsCapabilities: ControlClient.SessionSecretsCapabilities option)
    (baseLog: EventLog<SessionEvent> option)
    (docStore: DocStore.DocStore option)
    // Terminal transcripts (Plan 13). `None` = an in-memory store, so terminals behave
    // identically in a test host and the only thing missing is what outlives the process.
    (transcriptStore: TranscriptStore.TranscriptStore option)
    (reportName: (string -> Async<unit>) option)
    // Plan 11: report whether this session is in use, so the Manager can stop it when it
    // is not. Absent for a session with no Manager — nothing would be listening.
    (reportActivity: (bool -> Async<unit>) option)
    // ...and what its agent is doing, for whoever lists it. Absent for the same reason.
    (reportAgent: AgentReport option)
    // Telemetry sink (Plan 04): the completed-turn usage emitter, threaded to the
    // scheduler. `ignore` in the layered helpers below and whenever telemetry is off.
    (emitUsage: AgentTurnId -> AgentUsage -> unit)
    (subscribeNotifications: Subscribe<SessionNotification> option)
    // The MCP servers this session was given (Plan 17): the operator's, from the resources
    // profile. Composed by the caller: applying them invalidates a QUERY as well as
    // rebuilding a registry, and the query surface is the composition root's.
    // `McpConnections.none` is a session that was given none.
    (mcpConnections: McpClient.McpConnections)
    // Extra HTTP routes on the session's server (Plan 08: the connection surface).
    (extraHttpRoutes: (IncomingMessage -> ServerResponse -> bool) option)
    (sessionId: SessionId)
    (auth: SessionAuth.Auth option)
    // The path this session is served under (`""` at an origin root).
    (mount: string)
    // The Manager's public origin, baked into the shell so a disconnected client knows
    // where to ask for this session back (Plan 11). None for a Manager-less session:
    // there is then nothing to ask.
    (managerOrigin: string option)
    // Whether a session keeps its address across launches (Plan 12); false means the
    // client's local-first promise has to be qualified. Baked into the shell.
    (ephemeralStorage: bool)
    (port: int)
    : Async<SessionHost> =
    async {
        let doc = Y.Doc.Create ()
        // Peer access: every joining peer presents a token THIS process minted (served
        // to authenticated browsers by `/me`, handed to tests via `MintPeerToken`).
        let peerTokens = PeerTokens (Interop.randomSecret)
        let livePeers = PeerSession.LivePeers ()
        // Restart ordering (Step 19): replay the persisted doc FIRST — before any
        // observer registers — then open the log, then the boot drain repairs the
        // crash-between-append-and-removal window via the log-anchored dedup.
        docStore |> Option.iter (fun store -> store.ReplayInto doc)
        // The persistence tap registers before every other observer, so an update is
        // durable before anything acts on it.
        docStore |> Option.iter (fun store -> DocSync.onAnyUpdatePayload doc store.Append)

        // Legacy draft garbage: builds before the slot-follows-body rule (`DraftSlot`) published a
        // draft slot the moment a client mounted its composer, so a replayed doc carries an empty
        // slot for every peer that ever opened the session — each one an empty draft box on
        // everyone's composer. Drop them here: no peer is connected yet, so an empty body cannot be
        // a draft in progress. The removal rides the tap above (durable), and every replica merges
        // the delete on its next state exchange.
        match SyncedStateSync.removeEmptyDrafts doc with
        | [] -> ()
        | dropped ->
            eprintfn "[session %s] dropped %d empty draft slot(s) at boot"
                (SessionId.value sessionId) (List.length dropped)


        // Connected peers' channels, for state relay; keyed per connection.
        let mutable connections : Map<int, FrameChannel<string>> = Map.empty
        let mutable nextConnectionId = 0

        let sendState (channel: FrameChannel<string>) (payload: string) =
            Async.StartImmediate (channel.Send (State (StateSync payload)))

        let broadcastExcept (except: int) (payload: string) =
            connections |> Map.iter (fun id channel -> if id <> except then sendState channel payload)

        // Ephemeral cursor presence: relayed to every OTHER peer, never applied to the doc
        // or the log. A peer disconnecting relays a cleared cursor so its caret vanishes.
        let broadcastPresenceExcept (except: int) (payload: PresencePayload) =
            connections
            |> Map.iter (fun id channel -> if id <> except then Async.StartImmediate (channel.Send (Presence payload)))

        // ...and to EVERY peer, which is what the Session's own caret needs: it is not
        // one of the connections, so there is nobody to leave out.
        let broadcastPresence (payload: PresencePayload) =
            connections |> Map.iter (fun _ channel -> Async.StartImmediate (channel.Send (Presence payload)))

        // Where everybody's caret is, as the last frame each of them sent. Kept because one
        // thing here has to ASK — the namer, which will not start typing into a field somebody
        // is already in (Plan 25). Relaying alone never needed to know.
        let mutable carets : Map<ActorRef, Focus> = Map.empty
        let recordCaret (payload: PresencePayload) =
            match payload.Focus with
            | Some focus -> carets <- Map.add payload.Who focus carets
            | None -> carets <- Map.remove payload.Who carets

        // Every durable fact is advertised: the Host hears every append to the log (below)
        // and broadcasts the new latest offset to all connected peers (clients page the
        // actual events in Step 07).
        let broadcastEventsAvailable (offset: EventOffset) =
            connections
            |> Map.iter (fun _ channel ->
                Async.StartImmediate (channel.Send (EventLog (EventsAvailable offset))))

        // Peer→user attribution, derived from the durable log so it is
        // restart-safe by construction: every `PeerJoined` carrying a Manager-verified
        // user binds that peer, live joins update it as the log tells the Host of them,
        // and a departed peer keeps its last-known binding — a still-queued message from
        // a peer that left drains attributed. The fold and the decision rule live in
        // `Yession.Domain.Attribution`, shared with the client (Fable compiles the same
        // function), so chat authorship and the sidebar cannot again disagree about who
        // somebody is.
        let mutable attribution : Attribution.State = Attribution.empty
        let recordAttribution (event: SessionEvent) : unit =
            attribution <- Attribution.applyEvent attribution event
        let principalFor (peerId: PeerId) : Principal = Attribution.principalFor attribution.PeerUsers peerId
        let actorFor (peerId: PeerId) : ActorRef = Principal.toActor (principalFor peerId)

        // The terminal projection as the Process itself has it, folded forward on every
        // append. The Process is the log's only writer, so this is complete and ordered by
        // construction — and it is what `execute_command`'s wait observes, which is why the
        // wait holds no state of its own.
        let mutable terminalProjection = Projection.empty
        // The entries that are open now (`EntryProjection`): commands that a program on the
        // host runs in a sandbox through the door of the session. Folded as the terminal
        // projection is, and read by the busy check below.
        let mutable entryProjection : EntryProjection = EntryProjection.empty
        // The agent's task list, folded as the two above are, for the gauge the Manager's
        // roster draws.
        let mutable taskList = Yession.Domain.Tasks.TaskList.empty
        /// How far the log has got, kept as it moves. What a reader needs to ask "has
        /// anything been said since I last looked" without reading the log to find out —
        /// which is the difference between a naming pass costing one structural read of the
        /// doc and costing the whole session's events, on every keystroke anybody types.
        let mutable latestOffset : EventOffset option = None
        // Anything that could change a waiting command's outcome: an appended event, a doc
        // update. One signal for both, because a waiter does not care which happened — it
        // re-reads and decides.
        let mutable changeListeners : Map<int, unit -> unit> = Map.empty
        let mutable nextChangeListener = 0
        let subscribeToChanges (listener: unit -> unit) : unit -> unit =
            let id = nextChangeListener
            nextChangeListener <- nextChangeListener + 1
            changeListeners <- Map.add id listener changeListeners
            fun () -> changeListeners <- Map.remove id changeListeners
        let notifyChanged () = changeListeners |> Map.iter (fun _ listener -> listener ())

        let log =
            // Durable storage is injected (file-backed in the product); the in-memory
            // log remains the deterministic default.
            match baseLog with
            | Some injected -> injected
            | None -> InMemoryEventLog.create sessionId clock.Now
        // Heard from the log itself, so an append by anything holding this log — the Host's
        // own services or the composition root's — reaches every peer and every fold here.
        let stopHearingLog =
            log.OnAppended (fun appended ->
                recordAttribution appended.Event
                latestOffset <- Some appended.Offset
                terminalProjection <- Projection.applyEvent terminalProjection appended.Timestamp appended.Event
                entryProjection <- EntryProjection.applyEvent entryProjection appended.Timestamp appended.Event
                taskList <- TaskLog.applyEvent taskList appended.Event
                broadcastEventsAvailable appended.Offset
                notifyChanged ())

        // Seed the scheduler's log-anchored dedup set from the durable log (the
        // restart case): exactly-once is anchored in the log, not the doc.
        let! replayed = log.Read None Int32.MaxValue
        // When the previous process was last heard from, read before this one writes a thing:
        // the gap `SessionResumed` states is from here to boot, and one of this process's own
        // appends landing first would shrink it to nothing.
        let lastHeardAt = replayed.Events |> List.tryLast |> Option.map (fun e -> e.Timestamp)
        latestOffset <- replayed.Events |> List.tryLast |> Option.map (fun e -> e.Offset)
        replayed.Events |> List.iter (fun e -> recordAttribution e.Event)
        let leftBehind =
            Yession.Domain.Chat.ConversationProjection.applyEvents
                None
                replayed.Events
                Yession.Domain.Chat.ConversationProjection.empty
            |> fst
        let initialConsumed =
            replayed.Events |> List.choose (fun e -> QueueDrain.consumedOf e.Event) |> Set.ofList
        // The terminal drain's own exactly-once anchor, and the terminals a previous
        // process left open — both folded from the same durable replay.
        let initialTerminalConsumed =
            replayed.Events |> List.choose (fun e -> TerminalQueueDrain.consumedOf e.Event) |> Set.ofList
        let replayedTerminals =
            replayed.Events
            |> List.fold (fun proj e -> Projection.applyEvent proj e.Timestamp e.Event) Projection.empty
        terminalProjection <- replayedTerminals
        // An entry that the last process left open stays open here until the composition
        // root closes it (`EntryDoor.closeLeftOpen`), which it does before the session is
        // ready.
        entryProjection <-
            replayed.Events
            |> List.fold (fun proj e -> EntryProjection.applyEvent proj e.Timestamp e.Event) EntryProjection.empty
        taskList <- replayed.Events |> List.map (fun e -> e.Event) |> TaskLog.ofEvents
        // Where a shell opened in each sandbox starts (Plan 25), from the same replay — which
        // is what makes a restarted session open its next terminal where the last one started.
        let replayedProfiles =
            replayed.Events
            |> List.fold (fun proj e -> ShellProfileProjection.applyEvent proj e.Event) ShellProfileProjection.empty

        // The session's WorkSandboxes (Plan 15, stage 2): a registry keyed by name, each
        // entry lazily created on first need. A Host composed without sandboxes still answers
        // every question — its default environment records needs as unavailable.
        let! sandboxes =
            match makeSandboxes with
            | Some make -> make log
            | None -> async { return WorkSandboxes.unavailable }
        let environment = sandboxes.EnvironmentFor SandboxRef.defaultRef

        let mintTurnId () =
            match AgentTurnId.create (string (Guid.NewGuid ())) with
            | Ok id -> id
            | Error e -> failwithf "agent turn id invariant violated: %s" e
        let mintMessageId () =
            match MessageId.create (string (Guid.NewGuid ())) with
            | Ok id -> id
            | Error e -> failwithf "message id invariant violated: %s" e
        let mintToolUseId () =
            match ToolUseId.create (string (Guid.NewGuid ())) with
            | Ok id -> id
            | Error e -> failwithf "tool use id invariant violated: %s" e
        // --- Terminals (Plan 13) -----------------------------------------------------
        //
        // A second consumer over a second queue, sharing nothing with the agent scheduler
        // but the doc updates that wake both. That independence is the design: a build
        // running in a terminal must not stop the agent answering, and a long agent turn
        // must not stop someone running `git status`.
        let transcripts = transcriptStore |> Option.defaultWith TranscriptStore.inMemory
        // Assigned once the terminal scheduler exists, below. The terminal manager is built
        // first (the scheduler consumes it), and it needs to wake the drain when a lease ends.
        let mutable reDrainTerminals : unit -> unit = ignore
        // The same shape of forward reference for the wake: the scheduler is built from
        // things the terminal manager is built first for.
        let mutable wakeScheduler : unit -> unit = ignore
        // And for what a terminal's queue holds: the queue is the doc's, and the scheduler is
        // what reads it. Nothing is queued before there is a scheduler to have queued it.
        let mutable queuedOnTerminal : TerminalId -> QueuedAct list = fun _ -> []
        let mintBlockId () =
            match BlockId.create (string (Guid.NewGuid ())) with
            | Ok id -> id
            | Error e -> failwithf "block id invariant violated: %s" e

        // A record is broadcast only AFTER the transcript has it (the store appends before
        // returning the seq), so a dropped frame costs latency and never the record. A peer
        // that misses one re-reads it over HTTP; nothing here is the only copy.
        let broadcastTerminalRecord (terminal: TerminalId) (seq: int) (record: TranscriptRecord) =
            connections
            |> Map.iter (fun _ channel ->
                Async.StartImmediate (channel.Send (Terminal (TerminalRecord (terminal, seq, record)))))

        // A terminal now EXISTS, which a peer that is already connected cannot learn any
        // other way: it was not here to be told at accept, and `Screens.Sync` folds records
        // only into an emulator a snapshot created — so without this every record of a
        // terminal opened mid-session is dropped on arrival.
        //
        // Seq 0, an empty screen, and the size every terminal opens at, because that is the
        // whole truth at open: there is nothing yet to catch up on, nothing has resized it,
        // and a client cannot invent the origin for itself.
        let broadcastTerminalOpened (terminal: TerminalId) =
            connections
            |> Map.iter (fun _ channel ->
                Async.StartImmediate (
                    channel.Send (
                        Terminal (
                            TerminalSnapshot (
                                terminal,
                                { Seq = 0
                                  Cols = Size.default'.Cols
                                  Rows = Size.default'.Rows
                                  Screen = "" })))))

        let terminals =
            SessionTerminals.create
                log
                sandboxes.EnvironmentFor
                principalFor
                sandboxes.Loans
                transcripts.Open
                transcripts.ReadRange
                Emulator.openEmulator
                TerminalShell.posix
                clock
                TerminalId.mint
                mintBlockId
                // Cryptographically random, and not a counter: a guessable nonce is no nonce
                // at all, since the whole point is that output nobody trusted cannot forge a
                // block's outcome.
                Interop.randomSecret
                mintMessageId
                broadcastTerminalRecord
                broadcastTerminalOpened
                // Re-arm the terminal drain when a lease ends (Plan 13, stage 2e). The
                // scheduler is built from `terminals`, so this is the one indirection the
                // cycle needs: a lease that ends inside the manager — the alt-screen flip, a
                // dropped peer — has nothing the scheduler could have observed.
                (fun () -> reDrainTerminals ())
                (fun () -> wakeScheduler ())
                (fun id -> queuedOnTerminal id)
                // How a foreign stream is reached (Plan 16, part D). One implementation, not
                // a configurable one: the wire is part of the seam's contract, so a second
                // way to attach would be a second contract nobody wrote down.
                AttachWs.attach
                // The gate on every block (Plan 23). The bypass until an AI-driven
                // classifier exists; this root supplies it and computes nothing.
                Classifier.approveAll
                (replayedTerminals
                 |> Projection.openTerminals
                 |> List.map (fun t -> t.TerminalId, Projection.runningBlock t |> Option.map (fun b -> b.BlockId)))
                replayedProfiles

        // Files read by asking the sandbox, resolved where a terminal there would resolve
        // them — the shell profile is the terminal manager's, so the lookup is passed down
        // rather than the projection reached up for.
        let files =
            SessionFiles.create
                log
                mintMessageId
                sandboxes.EnvironmentFor
                (fun sandbox ->
                    ShellProfileProjection.workingDirectory sandbox (terminals.Profiles ()) |> Option.map RootPath.value)
                TerminalShell.posix

        // The agent's ONE execution path (Plan 13, stage 3b). It queues a command where
        // people can see it and then WAITS — bounded by the command timeout — so the agent
        // gets its answer back without a turn ever hanging.
        let terminalCommands =
            TerminalCommands.create
                doc
                terminals
                (fun () -> terminalProjection)
                (fun () -> SyncedStateSync.ofDoc doc)
                (fun id fromSeq toSeq -> transcripts.ReadRange id fromSeq toSeq |> Transcript.printed)
                terminals.AgentTerminal
                (fun () ->
                    match QueueId.create (string (Guid.NewGuid ())) with
                    | Ok id -> id
                    | Error e -> failwithf "queue id invariant violated: %s" e)
                clock
                subscribeToChanges

        // How each gated command is actually carried out, by tool name. Assigned once
        // SessionMain has composed the services; empty until then, which is honest — a
        // command proposed before the session is up has nothing to run it.
        let commandDispatch : CommandDispatch ref = ref Map.empty
        // Until SessionMain sets it, nothing can be trusted — which is the honest state for a
        // session whose repos are not composed yet, rather than a silent yes.
        let trustRepoRef
            : (Principal -> RepoRef -> ConnectionRoute list -> ConnectionRoute list -> Async<Result<unit, string>>) ref =
            ref (fun _ _ _ _ -> async { return Error "this session cannot keep anybody's trust yet" })
        let trustRepo person repo shown ticked = trustRepoRef.Value person repo shown ticked
        // Likewise nothing can be launched into until SessionMain says how.
        let launchRepoRef : Commands.LaunchRepo ref =
            ref (fun _ _ _ -> async { return Error "this session cannot add a repo yet" })
        /// Admission answers the peer; the work runs on, and only a failure the log does not
        /// already hold needs saying here — the repo service records the add and its clone's
        /// outcome itself.
        let launchRepo (actor: Principal) (repo: RepoRef) (branch: string option) : Async<Result<unit, string>> =
            async {
                match! launchRepoRef.Value actor repo branch with
                | Error reason -> return Error reason
                | Ok work ->
                    Async.StartImmediate (
                        async {
                            match! work with
                            | Ok () -> ()
                            | Error (failure: Commands.LaunchFailure) when failure.Recorded -> ()
                            | Error (failure: Commands.LaunchFailure) ->
                                let! _ =
                                    log.Append
                                        ActorRef.System
                                        (SessionEvent.GatedCommandFailed
                                            { MessageId = mintMessageId ()
                                              Tool = failure.Tool
                                              Summary = failure.Summary
                                              Author = Principal.toActor actor
                                              Reason = failure.Reason })
                                ()
                        })
                    return Ok ()
            }

        /// A person answered a surface. The answer is read from the doc this process holds, not
        /// from the peer, and recorded under its presser; the record is what owes the agent a
        /// turn (`AgentWake`), so the wake only asks the scheduler to look.
        let pressSurface (by: Principal) (surfaceId: string) (componentId: string) (scope: string) : Async<Result<unit, string>> =
            async {
                let surfaces = (SyncedStateSync.ofDoc doc).Surfaces
                match SurfaceTool.answer surfaces (mintMessageId ()) by surfaceId componentId scope with
                | Error reason -> return Error reason
                | Ok answer ->
                    let! _ = log.Append (Principal.toActor by) (SessionEvent.SurfaceActionTaken answer)
                    wakeScheduler ()
                    return Ok ()
            }

        /// A person took a surface down unanswered. What it was about is read before it goes,
        /// because the record outlives it.
        let dismissSurface (by: Principal) (surfaceId: string) : Async<Result<unit, string>> =
            async {
                let surfaces = (SyncedStateSync.ofDoc doc).Surfaces
                match SurfaceTool.dismissal surfaces (mintMessageId ()) by surfaceId with
                | Error reason -> return Error reason
                | Ok dismissed ->
                    match SyncedStateSync.applySurfaceMessages doc [ A2ui.DeleteSurface surfaceId ] with
                    | Error _ -> return Error (sprintf "there is no surface '%s'" surfaceId)
                    | Ok () ->
                        let! _ = log.Append (Principal.toActor by) (SessionEvent.SurfaceDismissed dismissed)
                        wakeScheduler ()
                        return Ok ()
            }

        /// A person dismissed the agent's ask to use their connection while they are away. The
        /// dismissal owes the agent a turn, as an answer to a surface does.
        let dismissOfflineAsk (by: Principal) (connection: Yession.Domain.Access.ConnectedService) : Async<Result<unit, string>> =
            async {
                match! OfflineAccess.dismiss log mintMessageId by connection with
                | Error reason -> return Error reason
                | Ok () ->
                    wakeScheduler ()
                    return Ok ()
            }

        // The gate for structured commands (Plan 15, stage 3b; Plan 23): every command
        // passes the classifier on its way to the dispatch table, and hands back the same
        // `QueueId` a terminal command does — which is what lets ONE `check_pending` serve
        // both. The classifier is the bypass until an AI-driven one exists (GAPS.md).
        let commandGate =
            CommandGates.create
                Classifier.approveAll
                // A getter: the table is assembled in SessionMain, where the repo and
                // sandbox services are, which is after this Host exists.
                (fun () -> commandDispatch.Value)
                (fun actor event ->
                    async {
                        let! _ = log.Append actor event
                        return ()
                    })
                (fun () ->
                    match QueueId.create (string (Guid.NewGuid ())) with
                    | Ok id -> id
                    | Error e -> failwithf "queue id invariant violated: %s" e)
                mintMessageId
                clock
                subscribeToChanges

        // A handle names a REQUEST without saying which kind it is, so the join lives here
        // and the agent learns one verb. The gate is asked first because it answers from an
        // in-memory table and the terminal side walks the projection.
        let checkPending (handle: QueueId) (until: TerminalWait option) : Async<Result<PendingOutcome, string>> =
            async {
                if commandGate.Knows handle then
                    match! commandGate.Read handle with
                    | Ok outcome -> return Ok (PendingCommand outcome)
                    | Error reason -> return Error reason
                else
                    match! terminalCommands.Read handle until with
                    | Ok outcome -> return Ok (PendingTerminal outcome)
                    | Error reason -> return Error reason
            }
        /// The audit seam (Plan 16, part C), bound to one turn. Every tool call the turn
        /// makes appends here — the session's own verbs today, a proxied provider's
        /// tomorrow — and `set_secret` is the reason it exists: writing a secret was
        /// recorded NOWHERE, so a human could not find out that the agent had done it.
        ///
        /// The id is minted here rather than derived, for the same reason `BlockId` is: a
        /// chip somebody will tap, and eventually link to, must not be identified by a rule
        /// that lives nowhere in the data.
        /// Where each recorded call began, so `Noted` can read the log from exactly there.
        /// Kept rather than searched: the append already answers with the offset, and a scan
        /// for the start event would re-read the whole log once per tool call.
        let toolUseStartedAt = System.Collections.Generic.Dictionary<string, EventOffset> ()

        let toolUseLogFor (turnId: AgentTurnId) : ToolUseLog =
            { Started =
                fun (started: ToolUseBegin) ->
                    async {
                        let id = mintToolUseId ()
                        let! appended =
                            log.Append
                                ActorRef.Agent
                                (SessionEvent.ToolUseStarted
                                    { ToolUseId = id
                                      AgentTurnId = turnId
                                      Namespace = started.Namespace
                                      Name = started.Name
                                      Arguments = started.Arguments })
                        toolUseStartedAt.[ToolUseId.value id] <- appended.Offset
                        return Some id
                    }
              Finished =
                fun id (ended: ToolUseEnd) ->
                    async {
                        let! _ =
                            log.Append
                                ActorRef.Agent
                                (SessionEvent.ToolUseFinished
                                    { ToolUseId = id
                                      Outcome = ended.Outcome
                                      Block = ended.Block
                                      Result = ended.Result
                                      Queueing = ended.Queueing })
                        return ()
                    }
              // Read through the CONVERSATION's own projection rather than by matching event
              // cases here. Two renderings of one note are two things free to disagree, and
              // the whole value of this is that the agent reads the sentence the timeline
              // shows — so what a person saw happen and what the agent was told are the same
              // words by construction.
              Noted =
                fun id ->
                    async {
                        match toolUseStartedAt.TryGetValue (ToolUseId.value id) with
                        | false, _ -> return []
                        | true, from ->
                            let! page = log.Read (Some from) System.Int32.MaxValue
                            // Qualified rather than opened: this file already carries several
                            // records with an `Items`, and an `open` for one read would decide
                            // which of them a label means everywhere below it.
                            let projection : Yession.Domain.Chat.ConversationProjection =
                                Yession.Domain.Chat.ConversationProjection.applyEvents
                                    None
                                    page.Events
                                    Yession.Domain.Chat.ConversationProjection.empty
                                |> fst
                            toolUseStartedAt.Remove (ToolUseId.value id) |> ignore
                            return
                                projection.Items
                                |> List.filter (fun item ->
                                    // Somebody ELSE's act note. The agent's own acts are what
                                    // it just did, and an answer that read them back to it
                                    // would be the call describing itself.
                                    item.Author <> ActorRef.Agent
                                    && (match item.Content with
                                        | Yession.Domain.Chat.ItemContent.Act _ -> true
                                        | Yession.Domain.Chat.ItemContent.Message _
                                        | Yession.Domain.Chat.ItemContent.Stopped _ -> false))
                                |> List.map Yession.Domain.Chat.ConversationItem.said
                    } }

        /// A stream a provider offers becomes a terminal (Plan 19). Session-scoped, because
        /// a provider polled across two turns is offering one stream and not two; the
        /// per-turn ceiling lives inside `Decorate`, which the turn calls.
        ///
        /// Opened as the AGENT, which is the truth: the call that produced the offer was the
        /// agent's, and the terminal it became is attributed to whoever caused it — the same
        /// rule an agent's block already follows.
        let streamAttacher =
            ToolStreams.create
                // The registries as they stand NOW, for a reattach: a person pressing a
                // button an hour later should reach whatever servers this session has, not
                // the snapshot some turn was given.
                (fun () -> mcpConnections.Registries ())
                { Open =
                    fun offer ->
                        let title =
                            match offer.Ticket.Label with
                            | Some label -> TerminalTitle.fromProse label
                            | None -> TerminalTitle.fromProse ""
                        terminals.Open ActorRef.Agent (Attached offer) title
                  IsOpen = terminals.IsOpen }

        let capabilitiesFor (turnId: AgentTurnId) (turnActor: Principal) : AgentCapabilities =
            { Terminals =
                // Bound to THIS turn's actor (Plan 20), which is what a queued command records
                // as the authority it borrows and what a WOKEN turn later resolves its own
                // from. The agent cannot name it: an acting party that could choose whose
                // credential it runs on is not gated by one.
                { Execute = fun request -> terminalCommands.Execute request (Authority.agentFor turnActor)
                  CheckPending = checkPending
                  // The terminal verbs a person already has (Plan 20, stage 3), reaching the
                  // same manager the list's buttons do. One implementation, two surfaces.
                  Open =
                    fun name sandbox ->
                        terminals.OpenAgentTerminal (defaultArg sandbox SandboxRef.defaultRef) name
                  Close =
                    fun id ->
                        async {
                            // A person typing in their own shell is not the agent's to end.
                            // The list gives THEM the same verb over the agent's terminals,
                            // which is the asymmetry worth having: a human can always stop
                            // the machine.
                            if not (terminals.OpenedByAgent id) then
                                return Error "that terminal is not yours. It belongs to someone in this session."
                            else return! terminals.Close id ActorRef.Agent "the agent finished with it"
                        }
                  List =
                    fun () ->
                        async {
                            let busy = terminals.Busy ()
                            return
                                Ok
                                    (Projection.openTerminals terminalProjection
                                     |> List.map (fun view ->
                                         { Terminal = view.TerminalId
                                           Name = TerminalTitle.named view.Sandbox view.Title
                                           Sandbox = view.Sandbox
                                           Mine = terminals.OpenedByAgent view.TerminalId
                                           Busy = Set.contains (TerminalId.value view.TerminalId) busy }))
                        }
                  // The agent's hand in a terminal that has no blocks (Plan 19). It takes the
                  // lease like a peer, so a human watching sees who is typing and can take it
                  // back — which is the whole reason this is a terminal verb rather than a
                  // provider's own write tool.
                  Write =
                    fun id data ->
                        async {
                            match! terminals.Write id ActorRef.Agent data with
                            | Ok () -> return Ok (sprintf "typed into terminal %s; you now hold it" (TerminalId.value id))
                            | Error reason -> return Error reason
                        }
                  // `write_terminal`'s other half, and it lives beside it in the terminal
                  // manager: the rule that admits one admits the other (`BlockAccess`), and
                  // the composition root is not where a bound belongs.
                  Read = fun id from waitFor -> terminals.Tail id ActorRef.Agent from waitFor }
              RunGated = commandGate.Run
              Secrets =
                match secretsCapabilities with
                | Some secrets ->
                    { Set = secrets.SetSecret
                      List = secrets.ListSecrets
                      Delete = secrets.DeleteSecret }
                | None -> AgentCapabilities.none.Secrets
              // The repo verbs (Plan 14) are denials HERE and rebound per turn by
              // SessionMain's dispatching wrapper — the token is the TURN ACTOR's, and only
              // the dispatcher knows who that is. Likewise the query surface (Plan 15) and
              // the sandbox commands (Plan 15, stage 2): the registry is composed in
              // SessionMain, and the credential a forwarding start resolves belongs to the
              // turn actor. A Host started without them declares nothing rather than
              // declaring what it cannot answer.
              Repos = AgentCapabilities.none.Repos
              Queries = AgentCapabilities.none.Queries
              Sandboxes = AgentCapabilities.none.Sandboxes
              // The read is the Host's own; the two changes are denials here and gated
              // calls once `bindFor` knows whose turn it is, like the sandbox commands.
              Files =
                { AgentCapabilities.none.Files with
                    Read = files.Read
                    Search = files.Search
                    Find = files.Find }
              // A denial here and a gated call once `bindFor` knows whose turn it is, like the
              // file changes: sharing puts bytes everyone can see, so it passes the gate.
              Artifacts = AgentCapabilities.none.Artifacts
              // Bound where the log is (`Commands.bindFor`), like the artifacts beside it.
              Tabs = AgentCapabilities.none.Tabs
              Planning = PlanMode.capabilities log
              Tasks = TaskLists.capabilities log
              Conversation = ConversationRecords.capabilities log
              Tools =
                { Record = toolUseLogFor turnId
                  // Snapshotted HERE, which is what makes a turn's tool list stable: a set
                  // change mid-turn lands on the next turn, never underneath the model. Each
                  // is decorated so a stream a provider offers becomes a terminal (Plan 19) —
                  // over the REGISTRY rather than inside the client, so the seam sits where
                  // every call already passes, beside the audit's.
                  Foreign = mcpConnections.Registries () |> List.map streamAttacher.Decorate
                  // The agent's surfaces live in the doc, which is this Host's.
                  Contributed = [ SurfaceTool.tool (SyncedStateSync.applySurfaceMessages doc) ] } }

        // The queue drain and turn scheduler (Phase 3) — the real machinery lives in
        // `Scheduler` (shared with the property harness); the Host wires it to this
        // session's doc, log, environment capabilities, and command surface.
        // Where attached files wait for their message (`StagedAttachments`). Set from
        // SessionMain, which composes the artifact store after this host is up; until then
        // nothing has arrived, and a message with an attachment waits.
        let stagingRef = ref StagedAttachments.none
        let staging : StagedAttachments.Staging =
            { Arrived = fun upload -> stagingRef.Value.Arrived upload
              Share = fun actor name upload -> stagingRef.Value.Share actor name upload
              Listed = fun () -> stagingRef.Value.Listed ()
              Discard = fun upload -> stagingRef.Value.Discard upload }
        // The account of the older conversation, written before a turn that would be sent too
        // much (`Compactor.compact`). On the credential of the person whose turn it is: the
        // account is written for them, it is part of what their turn costs, and that
        // credential is the one a turn is known to have.
        //
        // And after a turn ends, with nobody waiting (`Compactor.TurnChanged`). That one is on
        // the CREATOR's credential, for the reason naming is: nobody asked for it, so the
        // session cannot spend whoever is connected. Whose session it is has a stable answer.
        let compactor =
            Compactor.create
                Yession.Domain.Chat.AutoCompaction.policy
                log
                mintMessageId
                clock.Now
                (fun () -> (SyncedStateSync.ofDoc doc).Model)
                (fun () -> summarize (CredentialFor.ofOption (Attribution.creator attribution)))
        let compactFor (payer: Principal) (envelopes: EventEnvelope<SessionEvent> list) : Async<unit> =
            compactor.Compact (summarize (CredentialFor.Person payer)) envelopes
        let scheduler =
            Scheduler.create sessionId doc log runAgent capabilitiesFor emitUsage mintTurnId mintMessageId principalFor transcripts.ReadRange Yession.Domain.Chat.TurnPolicy.addressed staging ownConnectionsOf (RepoSkills.refresh log mintMessageId skillsOf) compactFor initialConsumed
        let drain () = scheduler.Drain ()
        scheduler.OnTurnChanged (fun () -> compactor.TurnChanged (Option.isSome (scheduler.RunningTurn ())))
        let sweepAttachments () = StagedAttachments.sweep doc staging (clock.Now ())
        // The attachment rules decide what goes; this beat is only how often they are asked.
        let stopAttachmentSweep = Clock.every clock attachmentSweepBeat sweepAttachments
        let requestInterrupt = scheduler.RequestInterrupt
        wakeScheduler <- scheduler.Wake

        // A terminal block finishing is the one thing outside the agent's own turn that can
        // make the log owe it a turn nobody asked for (Plan 20, stage 2). The terminal
        // scheduler is what knows one finished; the wake is what that is worth here.
        let terminalScheduler = TerminalScheduler.create doc terminals scheduler.Wake initialTerminalConsumed
        let drainTerminals () = terminalScheduler.Drain ()
        reDrainTerminals <- drainTerminals
        queuedOnTerminal <- terminalScheduler.Queued
        // The bound on the starvation a live holder can cause (Plan 13, stage 3c). Reclaims
        // only a lease that has gone idle WITH something queued behind it, so a peer nobody is
        // waiting on keeps their terminal for as long as they like.
        // Kept so `Stop` can clear it. Unlike the activity beat this one runs in EVERY
        // session, so a timer left armed past the end of a session is a timer reading a doc
        // and a log that nothing owns any more.
        let stopIdleLeaseBeat = Clock.every clock idleLeaseBeat terminalScheduler.ReclaimIdleLeases

        // Process-originated doc writes (the drain's queue removals) broadcast to every
        // peer; peer payloads are relayed by the receiving connection.
        // Not released: this one belongs to the SESSION, and it outlives every peer in the
        // map it broadcasts to (a client's own per-channel listener is the one that goes,
        // in `Client.connect`).
        DocSync.onLocalUpdate doc (fun payload ->
            connections |> Map.iter (fun _ channel -> sendState channel payload))
        |> ignore

        // Naming the chapters nobody has named (Plan 25). The chapters are in the DOC and the
        // items they are about are in the LOG, so the namer is handed a way to read the
        // conversation rather than reaching for one — and reads it only when there is a
        // chapter it has not asked about, which is once per chapter rather than once per
        // keystroke anybody types.
        // How the session types where people can watch it (Plan 25). Composed here because
        // both halves live here and nowhere lower: a caret is a relative position over the
        // shared type, which only the client's Yjs bindings can make, and a presence frame to
        // every peer, which only the relay can send.
        let typing : Names.Typing =
            // Qualified for the reason the conversation read below is: this file carries
            // several types whose labels would collide if Chat were opened over it.
            let fieldOf (subject: Yession.Domain.Chat.NamingSubject) : FocusField =
                match subject with
                | Yession.Domain.Chat.NamingSubject.Chapter messageId -> ChapterName messageId
                | Yession.Domain.Chat.NamingSubject.Title -> FocusField.Title
            { Occupied =
                fun subject ->
                    let field = fieldOf subject
                    carets |> Map.exists (fun _ focus -> focus.Field = field)
              Append = fun subject expected addition -> SyncedStateSync.appendToName doc subject expected addition
              Caret =
                fun where ->
                    let focus =
                        where
                        |> Option.bind (fun (subject, index) ->
                            SyncedStateSync.nameTextOf doc subject
                            |> Option.map (fun text ->
                                // Collapsed: a writer's caret is a bar, never a selection.
                                let at = Fable.ProseMirror.ProseMirror.relPosFromTypeIndex text index |> Fable.ProseMirror.ProseMirror.encodeRel
                                { Field = fieldOf subject; Pos = { Anchor = at; Head = at } }))
                    broadcastPresence
                        // The agent writes; it never has a pane open, so it views nothing.
                        { Who = ActorRef.Agent
                          DisplayName = Yession.App.Dom.Text.agent
                          Focus = focus
                          Viewing = None } }

        let nameThings =
            Names.create
                clock
                doc
                typing
                (fun () ->
                    async {
                        let! page = log.Read None System.Int32.MaxValue
                        return page.Events
                    })
                (fun () -> latestOffset)
                (fun named ->
                    // The SESSION named it, not the agent taking a turn and not a person.
                    // Deliberately not routed through `Authority`, whose cases are about
                    // ACTS somebody asked for: nobody asked for this, and the one thing
                    // worth recording about whose it is — the credential it spent — the
                    // fact carries itself.
                    log.Append ActorRef.Session (SessionNamed named) |> Async.Ignore)
                (fun () -> Attribution.creator attribution)
                // On the CREATOR's credential. Naming is nobody's turn — no one asked for it
                // and a chapter mark carries no author — so the session cannot spend
                // whichever human happens to be connected without attributing a request to
                // somebody who did not make it. Whose session it is, is a different question
                // with a stable answer, and it is the one this log can answer. An
                // unattributed session has no creator, which `ofOption` reads as the
                // deployment's own credential — the scope `--auth localhost` actually grants.
                (fun () -> summarize (CredentialFor.ofOption (Attribution.creator attribution)))

        // The drain re-arms on every doc update observed while idle, so an enqueue can
        // never be missed (liveness; recursion during a drain's own removal is cut by the
        // single-flight guard). Drafts are ephemeral WIP in the synced state — never
        // durable facts (only their send is) — so a new draft appearing needs no append.
        DocSync.onAnyUpdate doc (fun () -> drain ())
        // A chapter is made by a doc write, so the namer looks on that signal — and its own
        // write comes back through here, which its single-flight guard and its watermark are
        // what make harmless. More being SAID is a log append rather than a doc write, so it
        // looks on that too (`subscribeToChanges`, below), and a credential arriving is
        // neither, which is what `Wake` is for.
        DocSync.onAnyUpdate doc (fun () -> nameThings.Look ())
        subscribeToChanges (fun () -> nameThings.Look ()) |> ignore
        // The terminal queue re-arms on the same signal, for the same liveness reason.
        DocSync.onAnyUpdate doc (fun () -> drainTerminals ())
        // ...and so does a command waiting on that queue: an approval a peer just granted is a
        // doc write, and nothing else would tell the wait about it.
        DocSync.onAnyUpdate doc notifyChanged

        // --- Is this session in use? (Plan 11) ---------------------------------------
        //
        // Three conditions, and the second is the one an outside observer cannot get
        // right: a turn running with nobody watching is a session very much in use, and
        // it can go minutes without appending anything (a long tool call), so any
        // file-mtime proxy would reap it mid-work. The first covers a human reading with
        // the tab open — also silent, also in use. The third closes the window between a
        // message being accepted and the turn for it starting.
        //
        // Drafts and presence are deliberately NOT inputs: they belong to a connected
        // peer, so they are already covered by the first condition.
        let hasQueuedWork () =
            let synced = SyncedStateSync.ofDoc doc
            not (Map.isEmpty synced.Queue) || not (Map.isEmpty synced.Pending)

        let isBusy () =
            not (Map.isEmpty connections)
            || Option.isSome (scheduler.RunningTurn ())
            // An account being written after a turn, with nobody watching. Reaping the
            // session now would end it half-written.
            || compactor.Running ()
            // A command running in a terminal is a session in use even with nobody
            // watching — a long build is exactly the case an outside observer would get
            // wrong, and reaping the session would kill the build.
            || not (Set.isEmpty (terminals.Busy ()))
            // A person who works in a sandbox through the door is not a connected peer and
            // runs no terminal of the session. An open entry is that person, so it keeps the
            // session in use.
            || EntryProjection.anyOpen entryProjection
            || hasQueuedWork ()

        // Transitions go out at once, so idleness starts counting the moment the last peer
        // leaves and a returning one cancels the countdown without waiting for a tick. The
        // repeat is what makes the mechanism robust rather than merely prompt: the Manager
        // reaps on SILENCE, so no single delivery has to succeed. Idle is reported once per
        // transition and then left alone; busy repeats, because busy is the claim that
        // needs renewing.
        let notifyActivity : unit -> unit =
            match reportActivity with
            | None -> ignore
            | Some report ->
                let mutable lastReported : bool option = None
                fun () ->
                    let busy = isBusy ()
                    if busy || lastReported <> Some busy then
                        lastReported <- Some busy
                        Async.StartImmediate (report busy)

        if Option.isSome reportActivity then
            notifyActivity ()
            Clock.every clock activityBeat notifyActivity |> ignore
            DocSync.onAnyUpdate doc notifyActivity

        // What the agent is doing, said only when the answer changed. Looked at on each signal
        // that can move an input: a turn taking or leaving the slot, an append (a command
        // starting or ending), a doc update, and the activity beat (a credential connecting or
        // going stale, which none of those is).
        match reportAgent with
        | Some agent ->
            let mutable lastReported : (AgentSituation * TaskGauge option) option = None
            let look () =
                let turnRunning = Option.isSome (scheduler.RunningTurn ())
                let situation =
                    { TurnRunning = turnRunning
                      BusyTerminals = Projection.awaitedByAgent terminalProjection
                      NoAgent = Option.isNone (runAgent ())
                      SignInRequired = agent.SignInRequired ()
                      Asking = A2ui.Surfaces.asking (SyncedStateSync.ofDoc doc).Surfaces }
                let gauge = TaskGauge.ofList turnRunning taskList
                if lastReported <> Some (situation, gauge) then
                    lastReported <- Some (situation, gauge)
                    agent.Report situation gauge
            look ()
            scheduler.OnTurnChanged look
            subscribeToChanges look |> ignore
            DocSync.onAnyUpdate doc look
            Clock.every clock activityBeat look |> ignore
        | None -> ()

        // Report the collaborative title to the Manager (metadata, not an event) so the
        // session list reflects it. Last-value debounced: only a changed, non-empty title
        // is reported, and Yjs already coalesces keystrokes into transactions. Inert when
        // there is no Manager report hook (a session with no control channel).
        match reportName with
        | Some report ->
            let mutable lastReported = ""
            DocSync.onAnyUpdate doc (fun () ->
                let title = (Ylmish.Text.toString (SyncedStateSync.ofDoc doc).Title).Trim ()
                if title <> "" && title <> lastReported then
                    lastReported <- title
                    Async.StartImmediate (report title))
        | None -> ()

        // Manager→Session notifications (the reverse leg of the control RPC): subscribe
        // when the launch handed us a channel. The DEFAULT handler just logs — dispatching
        // a notification into a durable `SessionEvent` (via `log.Append`), or re-draining,
        // is left to whatever handler a later composition wants. A notification is a signal
        // the session MAY act on, never a fact it is obliged to persist.
        let notificationHandler : NotificationHandler option ref = ref None
        let mutable notifications : Subscription option = None
        match subscribeNotifications with
        | Some subscribe ->
            let handle (notification: SessionNotification) : unit =
                match notificationHandler.Value with
                | Some handle -> handle notification
                | None ->
                    // Before a composition claims them. Naming the subscription is what
                    // makes a filter that matches more than its author expected visible.
                    match notification with
                    | WebhookDelivered (subscription, endpoint, _, _) ->
                        eprintfn
                            "[session %s] hook delivery on %s for subscription %s, unhandled"
                            (SessionId.value sessionId)
                            endpoint
                            subscription
            notifications <- Some (subscribe handle)
        | None -> ()

        // Terminals a previous process left open belong to a sandbox that died with it, so
        // the log is describing something that no longer exists. Close them before anything
        // reads the projection — and before the terminal drain, which must not try to run a
        // command in a terminal that is gone.
        // First, what this boot is — before the reconciles below write what being away cut
        // off, so the timeline reads in the order it happened. Exactly one of the two, decided
        // by the one thing that tells them apart: a log with something in it was left by a
        // previous process, and an empty one is a session beginning.
        let boot = mintMessageId ()
        let! _ =
            log.Append
                ActorRef.Session
                (match lastHeardAt with
                 | Some at -> SessionResumed { MessageId = boot; LastHeardAt = at }
                 | None -> SessionStarted { MessageId = boot })
        do! terminals.ReconcileAtBoot ()
        // What that process was in the middle of and nothing will end now: a sandbox coming up,
        // a clone, an account. From the replay, which holds nothing that THIS process began.
        for actor, ended in Yession.Domain.Chat.ConversationProjection.abandoned leftBehind do
            let! _ = log.Append actor ended
            ()
        // And the turn that process was running, then what people queued, then what the log
        // still owes — in that order, which is the scheduler's to keep (`Scheduler.Boot`).
        // The drain also repairs the crash window (Step 19): a replayed doc may hold entries
        // already consumed but not yet removed, and the log-anchored dedup re-consumes none.
        do! scheduler.Boot ()
        drainTerminals ()

        let mutable endWaiters : (unit -> unit) list = []
        let signalSessionEnded () =
            let waiters = endWaiters
            endWaiters <- []
            waiters |> List.iter (fun w -> w ())

        let onConnection (carrier: FrameChannel<string>) =
            // Supervised from the moment it arrives, before anything else can hold it: a peer
            // whose transport dies silently must reach the cleanup below — releasing its
            // terminal leases and clearing its cursor — rather than holding both for ever.
            // Wrapping here, not deeper, is what makes the relay map and the pump agree about
            // which channel this peer IS.
            //
            // A peer the heartbeat ends is SAID to have been ended, here, because from the far
            // side it is indistinguishable from a network that dropped — and it has a cause
            // the network does not: a page too busy to answer its pings for three seconds is
            // alive, and was dropped anyway (`seq 100000` did it to every browser watching).
            let channel =
                Link.supervise
                    { Link.LinkPolicy.shipped with
                        Observe =
                            function
                            | Link.LinkDied reason -> eprintfn "[session] closed a peer link: %s" reason
                            | Link.LinkProbed _ -> () }
                    carrier
            let connectionId = nextConnectionId
            nextConnectionId <- nextConnectionId + 1
            let handlers : PeerSession.PeerHandlers<string> =
                { OnState =
                    fun payload ->
                        DocSync.applyRemote doc payload
                        broadcastExcept connectionId payload
                  OnCommand =
                    SessionCommands.handle
                        requestInterrupt
                        terminals.Open
                        terminals.Close
                        terminals.Interrupt
                        terminals.Take
                        terminals.Release
                        streamAttacher.Reattach
                        trustRepo
                        launchRepo
                        pressSurface
                        dismissSurface
                        dismissOfflineAsk
                        principalFor
                  OnPresence =
                    fun payload ->
                        recordCaret payload
                        broadcastPresenceExcept connectionId payload
                  // Live-mode traffic (Plan 13, stage 2e). Only the two peer-authored frames
                  // are acted on; a peer replaying a `TerminalRecord` or a `TerminalSnapshot`
                  // at us is asserting a fact about the transcript, which is the Process's
                  // alone to state, and is dropped exactly as a spoofed event page is.
                  OnTerminal =
                    fun peerId frame ->
                        let actor = actorFor peerId
                        match frame with
                        | TerminalInput (terminal, data) ->
                            // Dropped LOUDLY. A peer typing into a terminal it no longer holds
                            // sees nothing happen, and the only place that can be explained is
                            // here — most often a steal the sender has not learned about yet.
                            if not (terminals.Input terminal actor data) then
                                eprintfn
                                    "[session %s] terminal input dropped: %s does not hold %s"
                                    (SessionId.value sessionId)
                                    (PeerId.value peerId)
                                    (TerminalId.value terminal)
                        | TerminalResize (terminal, cols, rows) ->
                            terminals.Resize terminal actor cols rows |> ignore
                        | TerminalRecord _
                        | TerminalTranscriptAvailable _
                        | TerminalSnapshot _ -> ()
                  OnAccepted =
                    fun peerId ch ->
                        async {
                            connections <- Map.add connectionId ch connections
                            // Plan 11: an arriving peer makes this session busy NOW. A
                            // client that reconnects into an idle window must cancel the
                            // countdown without waiting up to a beat for it.
                            notifyActivity ()
                            do! ch.Send (State (StateSync (DocSync.fullState doc)))
                            // What each open terminal LOOKS like, and then how much of it
                            // there is. Both, and in that order, because they compose: the
                            // snapshot is where this client's screen starts, and the length
                            // is what sends it to fetch the lines from there. A hint with no
                            // origin to fold onto is a fetch with nowhere to put what it
                            // gets — which is what this was, because nothing sent the
                            // snapshot at all. `Screens.Sync` only folds records into an
                            // emulator a snapshot created, so every live terminal rendered
                            // an empty screen and a device looked like a panel with nothing
                            // in it.
                            for (terminal, length) in terminals.Lengths () do
                                match! terminals.Snapshot terminal with
                                | Some keyframe ->
                                    do! ch.Send (Terminal (TerminalSnapshot (terminal, keyframe)))
                                | None -> ()
                                do! ch.Send (Terminal (TerminalTranscriptAvailable (terminal, length)))
                            return
                                fun () ->
                                    connections <- Map.remove connectionId connections
                                    // Clear this peer's cursor AND what it was viewing on every
                                    // remaining peer: a departed reader's ring is as stale as its
                                    // caret, and presence has no keepalive to expire either.
                                    let gone =
                                        { Who = ActorRef.PeerRef peerId
                                          DisplayName = ""
                                          Focus = None
                                          Viewing = None }
                                    recordCaret gone
                                    broadcastPresenceExcept connectionId gone
                                    // ...and release every terminal it was holding. A lease
                                    // held by someone who is gone is the one hold nobody
                                    // should have to clear by hand: without this a crashed
                                    // tab leaves the composer reading "nick is using this
                                    // terminal" for ever, with the queue held behind a peer
                                    // who cannot release it.
                                    Async.StartImmediate (terminals.PeerGone peerId)
                                    // ...and the last one leaving starts it, which is the
                                    // whole point: a closed tab should not cost a full beat
                                    // of idle time before it counts.
                                    notifyActivity ()
                        } }
            Async.StartImmediate(
                async {
                    do! PeerSession.run sessionId peerTokens.Validate livePeers log handlers channel
                    signalSessionEnded ()
                })

        // The event read surface: a client sends the offset it has folded
        // through, and this answers with the bounds of what came next — an address whose
        // bytes never change, so the client can keep it, the growing tail included.
        //
        // Both operations are `log.Read`, and the cursor deliberately reads the page it
        // then only reports the bounds of. The alternative is a length the log does not
        // expose, and the read is over an in-memory log: one extra read per NEW range is
        // not worth a second way to ask how long the log is.
        let encodeLines (page: EventPage<SessionEvent>) =
            page.Events |> List.map (Codec.toString Events.sessionEventEnvelope)

        let eventsEndpoint : Signalling.EventsEndpoint =
            { ValidateToken = peerTokens.Validate >> Option.isSome
              BoundsAfter =
                fun after ->
                    async {
                        let! page = log.Read after EventChunk.size
                        // Empty means the caller is current. The bounds come from the
                        // events themselves rather than from arithmetic over the cursor,
                        // so a capped page and a short one are the same code path.
                        match page.Events, page.LastOffset with
                        | first :: _, Some last ->
                            return Some (EventOffset.value first.Offset, EventOffset.value last)
                        | _ -> return None
                    }
              // Arithmetic over the cursor and the head, which is what `EventChunk.ranges`
              // is — and what it could not be until a page was a slice and the log could
              // say where it ends. Naming sixty-four addresses by READING six thousand
              // envelopes to find their edges would be paying for the answer in the
              // currency this exists to save.
              RangesAhead = fun after -> async { let! head = log.Head () in return EventChunk.ranges after head }
              ReadRange =
                fun first last ->
                    async {
                        let! after =
                            if first = 0L then async.Return None
                            else
                                async {
                                    match EventOffset.create (first - 1L) with
                                    | Ok o -> return Some o
                                    | Error e -> return failwithf "range bound invariant violated: %s" e
                                }
                        let wanted = int (last - first + 1L)
                        let! page = log.Read after wanted
                        let lines = encodeLines page
                        // Short means the log has not reached `last` yet. Answering with
                        // what exists would put a partial answer at an address that
                        // promises the whole range, and the client keeps that for ever.
                        return if List.length lines = wanted then Some lines else None
                    } }

        // The transcript read surface (Plan 13, cursored in Plan 22) — the history leg of the
        // terminal feed, on the same immutability argument as the event ranges. Built by the
        // store, because every decision in it is about the store's own state.
        let transcriptEndpoint =
            TranscriptStore.endpoint (peerTokens.Validate >> Option.isSome) transcripts

        let! server, closeConnections = Signalling.start sessionId onConnection (Some eventsEndpoint) (Some transcriptEndpoint) auth extraHttpRoutes peerTokens.Mint mount managerOrigin ephemeralStorage port
        // Port 0 asks the OS for a free port, so any number of instances/sessions
        // coexist; report the port actually bound.
        let port = serverPort server

        let waitForNextSessionEnd () : Async<unit> =
            // Register eagerly at call time so a session that ends before the await still
            // resolves the returned computation.
            let mutable ended = false
            let mutable waiter : (unit -> unit) option = None
            endWaiters <-
                (fun () ->
                    ended <- true
                    match waiter with
                    | Some w -> w ()
                    | None -> ())
                :: endWaiters
            async {
                return!
                    Async.FromContinuations(fun (cont, _, _) ->
                        if ended then cont () else waiter <- Some cont)
            }

        return
            { SessionId = sessionId
              MintPeerToken = fun () -> peerTokens.Mint UnattributedAccess
              MintPeerTokenAs = peerTokens.Mint
              Port = port
              ObserveRequests = fun hear -> server.onRequestFirst (System.Func<_, _, _> hear)
              Boot = boot
              Log = log
              Doc = doc
              Environment = environment
              Sandboxes = sandboxes
              Terminals = terminals
              Files = files
              SetCommandDispatch = fun table -> commandDispatch.Value <- table
              SetTrustRepo = fun trust -> trustRepoRef.Value <- trust
              SetLaunchRepo = fun launch -> launchRepoRef.Value <- launch
              SetNotificationHandler = fun handle -> notificationHandler.Value <- Some handle
              SetStaging =
                fun store ->
                    stagingRef.Value <- store
                    // What a previous process left: entries and files nothing wants now,
                    // and messages whose files arrived before it stopped.
                    sweepAttachments ()
                    drain ()
              Drain = drain
              // Both looks, because both wait on the same thing a caller has: a credential
              // that has just arrived is work for the scheduler AND work for the namer, and
              // a caller that had to know which is a caller that will pick one.
              Wake = fun () -> scheduler.Wake (); nameThings.Look ()
              RunGated = commandGate.Run
              ResumeGated = commandGate.Read
              TerminalCommands = terminalCommands
              WaitForNextSessionEnd = waitForNextSessionEnd
              Connect = onConnection
              Stop =
                fun () ->
                    async {
                        stopIdleLeaseBeat ()
                        stopAttachmentSweep ()
                        // A log can outlive this Host (a test reopens a session over the
                        // same one), and what this Host folds is no longer anybody's.
                        stopHearingLog ()
                        // Before the connections close, because a pass in flight is still
                        // sending carets down them and `closeConnections` waits for each to
                        // report itself closed — a writer that went on writing into a
                        // closing channel is a shutdown that never finishes.
                        nameThings.Stop ()
                        notifications |> Option.iter (fun s -> s.Stop ())
                        // Sandbox lifetime = session lifetime: take the WorkSandbox (and
                        // anything still running in it) down with the session.
                        do! sandboxes.StopAll ()
                        server.close ignore
                        // Drain every accepted peer connection: Stop resolves only once
                        // libdatachannel has reported each one closed, so a caller may
                        // follow with the global native teardown deterministically.
                        do! closeConnections ()
                    } }
    }

/// `startFull` without doc persistence — collaborative state is memory-only. No auth
/// gate on the HTTP surface (peer-token gating still applies at `PeerHello`); callers
/// mint peer tokens from the host handle.
let startWithEnvironment
    (runAgent: RunAgent option)
    (makeSandboxes: (EventLog<SessionEvent> -> Async<WorkSandboxes.WorkSandboxes>) option)
    (baseLog: EventLog<SessionEvent> option)
    (sessionId: SessionId)
    (port: int)
    : Async<SessionHost> =
    // No mount: these helpers serve an unfronted, origin-root session. No transcript store
    // either — terminals fall back to the in-memory one, which is the right default for a
    // host with no data directory.
    startFull Clock.system (fun () -> runAgent) (fun _ -> None) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) makeSandboxes None baseLog None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None sessionId None "" None false port

/// `startWithEnvironment` without an environment — Step 08-era topology.
let startWith (runAgent: RunAgent option) (sessionId: SessionId) (port: int) : Async<SessionHost> =
    startWithEnvironment runAgent None None sessionId port

/// `startWith` without an agent — transport/draft/send scenarios that predate Step 08.
let start (sessionId: SessionId) (port: int) : Async<SessionHost> =
    startWith None sessionId port
