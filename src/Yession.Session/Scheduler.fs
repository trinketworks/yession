namespace Yession.Session

open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Terminals
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.Domain.Chat
open Yession.Domain.Repos

/// The queue-drain scheduler (Phase 3): the Session is the single consumer of
/// the shared message queue, and the drain here is the linearization point of
/// "accepted by the agent". Extracted from the Host composition root so the property
/// harness (Step 18) drives the exact machinery production runs — no HTTP or WebRTC in
/// the loop.
///
/// Single-consumer is structural rather than cooperative: the Manager launches exactly one
/// process per session (`ProcessManager.launch` refuses an already-running one), so there is
/// no second drain to serialize against and none of what follows — exactly-once, snapshot
/// fidelity, total order — is defended by anything in this file. A topology that ran two
/// processes over one session's stores would break all three without a test going red.
module Scheduler =

    /// The scheduler's record of the running agent turn: identity for interrupt
    /// validation, a generation for slot-release checks, and the abort plumbing.
    type private RunningTurn =
        { Generation : int
          TurnId : AgentTurnId
          mutable Aborted : bool
          mutable AbortCallbacks : (unit -> unit) list }

    type SessionScheduler =
        { /// Re-examine the queue now. Call on every doc update observed while idle
          /// (the while-idle trigger: no lost wakeups) — re-entrant calls are cut by
          /// the single-flight guard.
          Drain : unit -> unit
          /// The interrupt authority for the command handler: valid only for the turn
          /// currently running (the interrupt-vs-completion race is decided here).
          RequestInterrupt : PeerId -> AgentTurnId -> Result<unit, string>
          /// The turn currently running, if any.
          RunningTurn : unit -> AgentTurnId option
          /// Be told each time a turn takes or gives up the slot — each time `RunningTurn`'s
          /// answer moves. A turn gives it up AFTER its last append, so a reader that only
          /// listened to the log would see the turn still running and nothing after to say
          /// it stopped.
          OnTurnChanged : (unit -> unit) -> unit
          /// Re-examine whether the LOG owes the agent a turn nobody asked for (Plan 20,
          /// stage 2) — a background command finished while the agent was not running.
          ///
          /// Called where the answer can change and nowhere else: when a terminal block
          /// completes, once at boot (a completion the previous process never got to act on
          /// is still owed), and at the end of every turn — a completion that lands while the
          /// agent is busy fires this against a taken slot, and would otherwise be a debt
          /// nothing ever collects. Deliberately not on every doc update, which is what a
          /// drain is: the answer lives in the log, a doc update cannot move it, and reading
          /// the whole log on every keystroke somebody types into a draft would be a poll
          /// with a nicer name.
          Wake : unit -> unit
          /// Close the turn a previous process died under (the restart case). A turn is
          /// `AgentTurnStarted` in the log and nothing after it until it ends, and a process
          /// that is killed mid-turn — a deploy, a crash, the machine — appends nothing on the
          /// way out. So the log says a turn is running that no process is running, every
          /// client folds that into a caret that never stops and an interrupt control that
          /// answers "turn already finished", and the person who asked waits on an agent that
          /// is not there. This process knows it is running nothing, and the log's turn is
          /// therefore over: it is ended here, as a failure that names the restart, ANCHORED
          /// WHERE IT STOPPED — the same shape a turn that fails on its own leaves behind.
          ///
          /// That is the first of the three things boot does, in the one order they may
          /// happen, which is why they are one member and not three a caller sequences:
          ///
          /// 1. The dead turn is ended, BEFORE anything drains — a message queued behind it
          ///    would otherwise start a second turn beside one the log still holds open.
          /// 2. What people queued while nothing was running drains next, because a person
          ///    outranks a wake (the rule every turn's end already follows). The other way
          ///    round, a completion owed from before the stop took the slot, and somebody who
          ///    had asked a question waited behind the agent reading its own news.
          /// 3. Then the wake, for what the log still owes. When the drain started a turn the
          ///    slot is taken and this does nothing — that turn's digest carries the news, and
          ///    its end re-reads the log for anything still owed.
          Boot : unit -> Async<unit> }

    /// Create the scheduler for one session. `initialConsumed` seeds the log-anchored
    /// dedup set (every QueueId already named by a `MessageSent` in the durable log —
    /// the restart case); the scheduler maintains it on its own appends thereafter.
    /// `actorFor` resolves a connection to its attribution: the
    /// Manager-verified user behind the peer when one exists, the peer itself otherwise
    /// — drafts and queue entries stay keyed by `PeerId` (connection facts); attribution
    /// is applied here, at the durable-append boundary.
    /// `runAgent` is a THUNK, read at each drain (Plan 08): agent availability is
    /// dynamic — a credential connected mid-session enables turns without a relaunch,
    /// and `None` at drain time means messages append as `MessageSent` with no turn.
    let create
        (sessionId: SessionId)
        (doc: Yjs.Y.Doc)
        (log: EventLog<SessionEvent>)
        (runAgent: unit -> RunAgent option)
        (capabilitiesFor: AgentTurnId -> Principal -> AgentCapabilities)
        // Telemetry sink (Plan 04): passed straight to `AgentTurn.run`. Default `ignore`.
        (emitUsage: AgentTurnId -> AgentUsage -> unit)
        (mintTurnId: unit -> AgentTurnId)
        (mintMessageId: unit -> MessageId)
        // Who a peer IS, for stamping what they said. A `Principal` because every peer is one
        // — attributed to a user or standing as itself — and the turn their message starts
        // runs on that principal's credential.
        (actorFor: PeerId -> Principal)
        // How a block's output is read back for the agent's terminal digest (Plan 13,
        // stage 3a). Injected rather than reached for, so a session with no transcript
        // storage still runs turns — it simply reports blocks with empty output.
        (readTranscript: ReadTranscript)
        // Whether a drained batch starts a turn, and which message it answers. The policy,
        // handed in: this scheduler is the mechanism that appends, asks, and runs.
        (turnPolicy: TurnPolicy)
        // Where attached files wait until their message is sent. The drain holds a message
        // until its files have arrived, and shares them as it sends it.
        (staging: StagedAttachments.Staging)
        // A person's own connections, and whether each works while they are away: read
        // when a turn starts, for the person it runs for, like the model below.
        (ownConnectionsOf: Principal -> Yession.Domain.Access.OwnConnection list)
        // What each checkout holds as skills (`RepoSkills.refresh`). The scheduler asks when
        // a turn is about to start, before it takes the slot, and gives the repos as the log
        // has them. It reads the page for the turn after that, so the page holds each list
        // that the read recorded.
        (readSkills: SessionRepo list -> Async<unit>)
        // Compact the conversation before a turn of this person reads it, if it is too long
        // (`Compactor.compact`). The scheduler asks when a turn is about to start, after the
        // skills and before it takes the slot, and gives the log as it just read it. It reads
        // the page for the turn after that, so the page holds the account that this wrote.
        //
        // A person's request for a compaction comes the same way (`CompactionOccasion.Asked`):
        // the scheduler sends the message like any other, and then asks for the compaction.
        (compact: CompactionOccasion -> EventEnvelope<SessionEvent> list -> Async<unit>)
        (initialConsumed: Set<string>)
        : SessionScheduler =

        // Which model the next turn runs on, read from the doc each time a turn starts —
        // the same register the picker writes, so changing it takes effect on the next turn
        // with nothing to restart. A register that will not decode reads as no choice,
        // which is the provider's default.
        let selectedModel () : ModelId option = (SyncedStateSync.ofDoc doc).Model

        /// The repos of the session, as a page of the log has them.
        let reposOf (envelopes: EventEnvelope<SessionEvent> list) : SessionRepo list =
            (envelopes |> List.fold (fun repos envelope -> ReposProjection.applyEvent repos envelope.Event) ReposProjection.empty).Repos

        let mutable consumed = initialConsumed
        let mutable generation = 0
        let mutable running : RunningTurn option = None
        let mutable turnListeners : (unit -> unit) list = []
        let setRunning (turn: RunningTurn option) =
            running <- turn
            turnListeners |> List.iter (fun listener -> listener ())
        let mutable drainBusy = false

        let signalFor (turn: RunningTurn) : AgentAbortSignal =
            { IsAborted = fun () -> turn.Aborted
              OnAbort =
                fun callback ->
                    if turn.Aborted then callback ()
                    else turn.AbortCallbacks <- callback :: turn.AbortCallbacks }

        // While a turn runs, sends accumulate in the queue (Cursor's default); when
        // idle, the queue drains: durable append first, doc removal second, then ONE
        // coalesced turn for the whole batch. The snapshot/append/removal block never
        // yields to IO (synchronous log append), so the drain is atomic on the process
        // tick. `running` is the turn slot; an interrupt clears it early and starts
        // the next turn immediately, so the interrupted turn's own return must NOT
        // release its successor's slot — the generation check decides. `drainBusy`
        // guards the pre-turn synchronous section.
        let rec drain () =
            if drainBusy || Option.isSome running then () else
            let synced = SyncedStateSync.ofDoc doc
            if Map.isEmpty synced.Queue then () else
                let ready (entry: QueuedMessage) = Attachments.ready staging.Arrived synced.Attachments entry.QueueId
                let plan = QueueDrain.plan consumed ready synced.Queue
                if List.isEmpty plan.Batch then
                    // Everything present is already in the log (a crash between
                    // append and removal): repair the doc, consume nothing twice. Or
                    // the head is waiting on its files, and an upload landing drains
                    // again.
                    SyncedStateSync.removeQueued doc plan.Removals
                else
                    drainBusy <- true
                    Async.StartImmediate (
                        async {
                            // 1. Durable: each consumed entry becomes an immutable
                            //    MessageSent (body snapshotted from this replica,
                            //    QueueId as the exactly-once anchor) BEFORE the doc
                            //    removal — a crash here leaves only a repairable
                            //    leftover, never a lost or doubled message.
                            let mutable sent : MessageSent list = []
                            for entry in plan.Batch do
                                // Its files become artifacts first, so the message can
                                // point at the versions they became.
                                let! files = StagedAttachments.share staging actorFor synced.Attachments entry.QueueId
                                let message =
                                    { MessageId = mintMessageId ()
                                      QueueId = Some entry.QueueId
                                      Author = actorFor entry.Author
                                      Body = Attachments.said (SyncedStateSync.queuedBodyMarkdown doc entry.QueueId) files }
                                let! _ = log.Append (Principal.toActor message.Author) (MessageSent message)
                                consumed <- Set.add (QueueId.value entry.QueueId) consumed
                                sent <- sent @ [ message ]
                            // 2. Visible: one transaction under the process origin;
                            //    the removal relays to every peer like any update.
                            SyncedStateSync.removeQueued doc plan.Removals
                            // 3. Run one coalesced turn, answering the message the turn
                            //    policy picks — or none, when the batch was addressed only to
                            //    other people. Every message above is on the record either way.
                            //    The page is read before the slot is taken (`drainBusy` still
                            //    holds it), because the policy reads who is who off it.
                            // A person's request to the session, first (`CompactionRequest`).
                            // The message is on the record already. The account is written
                            // before the turn question is asked, so a turn that the same
                            // batch starts is sent it, and the page below is read after it.
                            match CompactionRequest.newest sent with
                            | Some (message, request) ->
                                let! asking = log.Read None System.Int32.MaxValue
                                let! _ = compact (CompactionOccasion.Asked (message, request)) asking.Events |> Async.Catch
                                ()
                            | None -> ()
                            let agent = runAgent ()
                            let! page =
                                match agent, sent with
                                | Some _, _ :: _ -> async { let! read = log.Read None System.Int32.MaxValue in return Some read }
                                | _ -> async { return None }
                            let people =
                                page
                                |> Option.map (fun page -> page.Events |> List.map (fun e -> e.Event) |> Attribution.ofEvents)
                            let answering =
                                people |> Option.bind (fun people -> turnPolicy people sent)
                            match agent, page, people, answering with
                            | Some agent, Some page, Some people, Some trigger ->
                                let trigger = AgentTurn.FromMessage trigger
                                // The page above decided that a turn runs. The scheduler
                                // asks for the skills now, and then reads the page for the
                                // turn, so the turn's context has the lists as they are.
                                //
                                // The read comes BEFORE the scheduler takes the slot.
                                // `drainBusy` holds it meanwhile, as for the page read. A
                                // turn that showed as running during the read would have no
                                // `AgentTurnStarted` in the log, and nobody could interrupt
                                // it, because an interrupt names a turn of the log.
                                //
                                // A read that throws must not hold the scheduler here, so
                                // the scheduler drops its failure: the turn runs with the
                                // lists that the log has.
                                let! _ = readSkills (reposOf page.Events) |> Async.Catch
                                // And the account of the older conversation, if this turn
                                // would be sent too much. Before the slot too, and for the
                                // same reason. A failure here must not hold the scheduler
                                // either: the turn is then sent the conversation as it stands.
                                let! _ =
                                    compact (CompactionOccasion.BeforeTurn (AgentTurn.TurnTrigger.actor trigger)) page.Events
                                    |> Async.Catch
                                let! page = log.Read None System.Int32.MaxValue
                                generation <- generation + 1
                                let turn =
                                    { Generation = generation
                                      TurnId = mintTurnId ()
                                      Aborted = false
                                      AbortCallbacks = [] }
                                setRunning (Some turn)
                                drainBusy <- false
                                let projection, _ =
                                    ConversationProjection.applyEvents None page.Events ConversationProjection.empty
                                // The terminal digest comes off the SAME page, so the
                                // conversation and the terminals describe one instant.
                                // This page was read before `AgentTurn.run` appends this
                                // turn's `AgentTurnStarted`, which is what makes the
                                // window "since the previous turn" without a cursor.
                                let events = page.Events |> List.map (fun envelope -> envelope.Event)
                                let terminals =
                                    page.Events
                                    |> List.fold (fun proj e -> Projection.applyEvent proj e.Timestamp e.Event) Projection.empty
                                    |> Digest.build
                                        (fun id fromSeq toSeq -> readTranscript id fromSeq toSeq |> Transcript.printed)
                                        (Digest.window events)
                                let repos =
                                    events |> List.fold ReposProjection.applyEvent ReposProjection.empty
                                do! AgentTurn.run log agent (signalFor turn) capabilitiesFor emitUsage (fun () -> turn.TurnId) mintMessageId sessionId (SessionHistory.ofEnvelopes page.Events) (Compaction.sent (Compaction.ofEnvelopes page.Events) projection.Items) people terminals repos.Repos (selectedModel ()) ownConnectionsOf (Planning.ofEvents events) trigger
                                // Release the slot and re-arm — unless an interrupt
                                // already released it (and possibly started a successor).
                                match running with
                                | Some current when current.Generation = turn.Generation ->
                                    setRunning None
                                    drain ()
                                    // A background block may have finished WHILE this turn
                                    // ran, and the wake it fired found the slot taken. The
                                    // debt is in the log, so re-reading it here is what keeps
                                    // a completion from being lost to bad timing — and it
                                    // costs nothing when none is owed. After `drain`, because
                                    // a person who spoke meanwhile outranks it (and, having
                                    // taken the slot, silences this).
                                    wake ()
                                | _ -> ()
                            | _ ->
                                drainBusy <- false
                                // Re-arm: anything enqueued during the appends drains now.
                                drain ()
                                // A batch the policy held ran no turn, so no turn's end will
                                // re-read the log for a completion that arrived while this
                                // drain held the slot. Same re-read, here.
                                wake ()
                        })

        /// Run the turn the log owes, if it owes one. Same shape as the message path's turn
        /// — one page, read BEFORE this turn's `AgentTurnStarted`, so the digest window is
        /// "since the previous turn" without a cursor — and the same slot, so a wake can
        /// never run beside a turn somebody asked for.
        and wake () =
            if drainBusy || Option.isSome running then () else
            match runAgent () with
            | None -> ()
            | Some agent ->
                drainBusy <- true
                Async.StartImmediate (
                    async {
                        let! page = log.Read None System.Int32.MaxValue
                        let events = page.Events |> List.map (fun envelope -> envelope.Event)
                        match AgentWake.pendingReason events with
                        | None -> drainBusy <- false
                        | Some (reason, turnActor) ->
                            // As on the message path: the skills, the account of the older
                            // conversation and then the page for the turn, before the
                            // scheduler takes the slot.
                            let! _ = readSkills (reposOf page.Events) |> Async.Catch
                            let! _ = compact (CompactionOccasion.BeforeTurn turnActor) page.Events |> Async.Catch
                            let! page = log.Read None System.Int32.MaxValue
                            let events = page.Events |> List.map (fun envelope -> envelope.Event)
                            generation <- generation + 1
                            let turn =
                                { Generation = generation
                                  TurnId = mintTurnId ()
                                  Aborted = false
                                  AbortCallbacks = [] }
                            setRunning (Some turn)
                            drainBusy <- false
                            let projection, _ =
                                ConversationProjection.applyEvents None page.Events ConversationProjection.empty
                            let terminals =
                                page.Events
                                |> List.fold (fun proj e -> Projection.applyEvent proj e.Timestamp e.Event) Projection.empty
                                |> Digest.build
                                    (fun id fromSeq toSeq -> readTranscript id fromSeq toSeq |> Transcript.printed)
                                    (Digest.window events)
                            let repos =
                                events |> List.fold ReposProjection.applyEvent ReposProjection.empty
                            do!
                                AgentTurn.run
                                    log
                                    agent
                                    (signalFor turn)
                                    capabilitiesFor
                                    emitUsage
                                    (fun () -> turn.TurnId)
                                    mintMessageId
                                    sessionId
                                    (SessionHistory.ofEnvelopes page.Events)
                                    (Compaction.sent (Compaction.ofEnvelopes page.Events) projection.Items)
                                    (Attribution.ofEvents events)
                                    terminals
                                    repos.Repos
                                    (selectedModel ())
                                    ownConnectionsOf
                                    (Planning.ofEvents events)
                                    (AgentTurn.FromWake (reason, turnActor))
                            match running with
                            | Some current when current.Generation = turn.Generation ->
                                setRunning None
                                // A person may have said something while the woken turn ran,
                                // and their turn is the one that outranks everything.
                                drain ()
                                // A second background command may have finished while this
                                // woken turn ran. Same re-read as the message path's, and it
                                // terminates: `AgentWake.pending` resets at every
                                // `AgentTurnStarted`, so a wake that consumed the debt leaves
                                // nothing for the next one to find.
                                wake ()
                            | _ -> ()
                    })

        // Terminal event first (durable), then the abort signal, then an immediate
        // drain — queued messages start their turn now. The slot is released BEFORE
        // the callbacks fire: an abort that resumes the turn synchronously must find
        // its generation already retired, or its own completion path would release
        // (and re-drain) a second time.
        let requestInterrupt (peerId: PeerId) (turnId: AgentTurnId) : Result<unit, string> =
            match running with
            | Some turn when turn.TurnId = turnId ->
                turn.Aborted <- true
                let callbacks = turn.AbortCallbacks
                turn.AbortCallbacks <- []
                setRunning None
                Async.StartImmediate (
                    async {
                        let! _ =
                            log.Append
                                (Principal.toActor (actorFor peerId))
                                (AgentTurnInterrupted { AgentTurnId = turnId; RequestedBy = peerId })
                        return ()
                    })
                callbacks |> List.iter (fun callback -> callback ())
                drain ()
                Ok ()
            | _ -> Error "turn already finished"

        /// The turn the log says is running, folded the way the process model folds it — a
        /// started turn is running until its message completes, it is interrupted, or it
        /// fails. Read at boot only: from then on `running` is this process's own record.
        let reconcileAtBoot () : Async<unit> =
            async {
                match running with
                | Some _ -> ()
                | None ->
                    let! page = log.Read None System.Int32.MaxValue
                    let model = ProcessModel.applyEvents page.Events (ProcessModel.initial sessionId)
                    match model.Agent with
                    | AgentRuntimeState.Running turnId ->
                        // The last thing the dead process wrote is when it was last heard
                        // from — as close as the log can say to when it stopped.
                        let lastHeardAt =
                            page.Events |> List.tryLast |> Option.map (fun envelope -> envelope.Timestamp)
                        let! _ =
                            log.Append
                                ActorRef.Session
                                (AgentTurnFailed
                                    { AgentTurnId = turnId
                                      Reason = "the session was restarted while this turn was running"
                                      ProcessEnded = lastHeardAt |> Option.map (fun at -> { LastHeardAt = at }) })
                        ()
                    | AgentRuntimeState.Idle
                    | AgentRuntimeState.Failed _ -> ()
            }

        { Drain = drain
          RequestInterrupt = requestInterrupt
          RunningTurn = fun () -> running |> Option.map (fun t -> t.TurnId)
          OnTurnChanged = fun listener -> turnListeners <- turnListeners @ [ listener ]
          Wake = wake
          Boot =
            fun () ->
                async {
                    do! reconcileAtBoot ()
                    drain ()
                    wake ()
                } }
