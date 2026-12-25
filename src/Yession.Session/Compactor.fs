namespace Yession.Session

open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Chat

/// The compaction of the conversation, RUN: ask the policy, ask a model for the account, and
/// record what came of it. What a compaction is, and every rule about one, is `Compaction` in
/// the Domain. This is the part that waits for a model and writes to the log.
[<RequireQualifiedAccess>]
module Compactor =

    /// Compact the conversation now, if the policy asks for it and something can write the
    /// account. Answers when it is done, which is at once when the policy asks for nothing.
    ///
    /// `envelopes` is the log as the caller just read it. The caller holds it already, and a
    /// second read of a whole log for one decision is a read that nobody needs.
    ///
    /// The start goes on the record before the model is asked, so the conversation shows that
    /// the session is at work while the model writes. Exactly one of the two endings follows
    /// it: a writer that throws is a failure like one that answers with a reason, because a
    /// start with no ending is a note that runs for ever.
    ///
    /// `None` for the writer is a session where nothing can summarize, and then nothing
    /// happens: no start, no failure. The conversation is sent whole, as it was before there
    /// was compaction.
    ///
    /// Nobody asks for a compaction. The policy is the only thing that starts one, so each
    /// way that none happens is silent: there is nobody to tell.
    ///
    /// `now` is the time that the policy is asked at. After compactions that failed, the
    /// policy asks for none until its wait has passed (`Compaction.waits`), and then nothing
    /// happens here.
    ///
    /// `chosen` is the model that the session picked for its next turn: the budget is for
    /// the window that turn will have.
    let compact
        (policy: CompactionPolicy)
        (log: EventLog<SessionEvent>)
        (mintMessageId: unit -> MessageId)
        (now: System.DateTimeOffset)
        (chosen: ModelId option)
        (summarize: Summarize option)
        (envelopes: EventEnvelope<SessionEvent> list)
        : Async<unit> =
        async {
            match summarize with
            | None -> ()
            | Some write ->
                let events = envelopes |> List.map (fun envelope -> envelope.Event)
                let state = Compaction.ofEnvelopes envelopes
                let projection, _ = ConversationProjection.applyEvents None envelopes ConversationProjection.empty
                let people = Attribution.ofEvents events
                match Compaction.plan policy people now chosen state projection.Items with
                | None -> ()
                | Some planned ->
                    let messageId = mintMessageId ()
                    let! _ =
                        log.Append
                            ActorRef.Session
                            (ConversationCompactionStarted
                                { MessageId = messageId; Through = planned.Through; CausedBy = None })
                    // What was run in the stretch that the account covers: lost to every
                    // later turn unless the account holds it.
                    let commands =
                        Yession.Domain.Terminals.Digest.ranBetween
                            (AgentReading.label people)
                            (state.Earlier |> Option.map (fun earlier -> earlier.Through))
                            planned.Through
                            envelopes
                    let! written = write (Compaction.ask people state.Earlier planned.Covers commands) |> Async.Catch
                    let answer =
                        match written with
                        | Choice1Of2 answer -> answer
                        | Choice2Of2 error -> Error error.Message
                    let! _ =
                        log.Append ActorRef.Session (Compaction.settle people messageId planned projection.Items answer)
                    ()
        }

    /// At boot: end the compaction that the process before this one started and did not end.
    /// That process is gone and its request with it, so the note it opened would run for ever,
    /// and no later compaction may cut past an item that is still under way.
    let endAbandoned (log: EventLog<SessionEvent>) : Async<unit> =
        async {
            let! page = log.Read None System.Int32.MaxValue
            let state = Compaction.ofEnvelopes page.Events
            match state.Running with
            | Some messageId ->
                let! _ =
                    log.Append
                        ActorRef.Session
                        (ConversationCompactionFailed
                            { MessageId = messageId
                              Reason = "the session was restarted while a model wrote the summary" })
                ()
            | None -> ()
        }

    /// The compaction of ONE session: at most one account is written at a time, whichever
    /// occasion started it.
    ///
    /// Two things ask. A turn that is about to start asks, and waits, because the turn must
    /// be sent the account. And the end of a turn asks, and does not wait: the conversation
    /// has just grown, and the session is usually idle then, so the account is ready before
    /// the next person speaks and no turn waits for it.
    type Compactor =
        { /// Compact before a turn reads the conversation, on this writer, and answer when
          /// that is done. That is only if the conversation is too long. `envelopes` is the
          /// log as the caller just read it.
          ///
          /// When an account is being written already, this waits for that one first. Then it
          /// reads the log again and asks the policy again: the log that the caller read is
          /// older than that account, and a plan made from it would cover the same items a
          /// second time. An account that was written leaves nothing to do. One that failed
          /// is tried again here, on this writer, because the turn is about to start and its
          /// own credential can work where the other one did not. That is one more try and
          /// no more: after two failures in a row the policy waits
          /// (`CompactionPolicy.RetryAfter`), and the turn is sent the conversation as it
          /// stands.
          Compact : Summarize option -> EventEnvelope<SessionEvent> list -> Async<unit>
          /// A turn took the slot, or left it. When it left, compact the conversation if it
          /// is too long, on the session's own writer, and do not wait.
          TurnChanged : bool -> unit
          /// Whether an account is being written now. A session with one in flight is in
          /// use, with nobody connected and no turn running.
          Running : unit -> bool }

    /// `background` is the writer for a compaction that nobody waits for, read each time
    /// one starts: a credential that arrives during the session then starts to work with no
    /// relaunch, as for a turn.
    ///
    /// `now` is the clock that the policy's wait after a failure is measured on. It is the
    /// clock of the log, because the wait runs from the time on a failure's record.
    ///
    /// `chosen` is the model that the session has picked, read each time for the reason that
    /// a turn reads it each time: a person can change it between two turns.
    let create
        (policy: CompactionPolicy)
        (log: EventLog<SessionEvent>)
        (mintMessageId: unit -> MessageId)
        (now: unit -> System.DateTimeOffset)
        (chosen: unit -> ModelId option)
        (background: unit -> Summarize option)
        : Compactor =
        let mutable running = false
        let mutable waiting : (unit -> unit) list = []
        let finish () =
            running <- false
            let resumed = waiting
            waiting <- []
            resumed |> List.iter (fun resume -> resume ())
        /// One compaction, with the flag held for as long as it runs. The flag is taken
        /// before the first wait, so two callers cannot both find it free.
        let run
            (summarize: Summarize option)
            (read: Async<EventEnvelope<SessionEvent> list>)
            : Async<unit> =
            async {
                running <- true
                try
                    let! envelopes = read
                    do! compact policy log mintMessageId (now ()) (chosen ()) summarize envelopes
                finally
                    finish ()
            }
        let wholeLog =
            async {
                let! page = log.Read None System.Int32.MaxValue
                return page.Events
            }
        let rec whenFree
            (summarize: Summarize option)
            (read: Async<EventEnvelope<SessionEvent> list>)
            : Async<unit> =
            async {
                if running then
                    do! Async.FromContinuations (fun (resume, _, _) -> waiting <- resume :: waiting)
                    return! whenFree summarize wholeLog
                else
                    do! run summarize read
            }
        { Compact = fun summarize envelopes -> whenFree summarize (async { return envelopes })
          TurnChanged =
            fun turnRunning ->
                if not turnRunning && not running then
                    // With no writer there is nothing to start. A run that only read the log
                    // would still hold the flag while it did, and a turn that started then
                    // would wait for nothing.
                    match background () with
                    | None -> ()
                    | Some write ->
                        // A failure here is nobody's to hear: the note on the record says
                        // what happened, and the policy says when to ask again.
                        Async.StartImmediate (run (Some write) wholeLog |> Async.Catch |> Async.Ignore)
          Running = fun () -> running }

