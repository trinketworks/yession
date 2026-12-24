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
    let compact
        (policy: CompactionPolicy)
        (log: EventLog<SessionEvent>)
        (mintMessageId: unit -> MessageId)
        (summarize: Summarize option)
        (envelopes: EventEnvelope<SessionEvent> list)
        : Async<unit> =
        async {
            match summarize with
            | None -> ()
            | Some write ->
                let events = envelopes |> List.map (fun envelope -> envelope.Event)
                let projection, _ = ConversationProjection.applyEvents None envelopes ConversationProjection.empty
                let people = Attribution.ofEvents events
                let state = Compaction.ofEvents events
                match Compaction.plan policy people state projection.Items with
                | None -> ()
                | Some planned ->
                    let messageId = mintMessageId ()
                    let! _ =
                        log.Append
                            ActorRef.Session
                            (ConversationCompactionStarted { MessageId = messageId; Through = planned.Through })
                    let! written = write (Compaction.ask people state.Earlier planned.Covers) |> Async.Catch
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
            let state = page.Events |> List.map (fun envelope -> envelope.Event) |> Compaction.ofEvents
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
