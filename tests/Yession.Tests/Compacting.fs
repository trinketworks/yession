module Yession.Tests.Compacting

// Compaction of the conversation: the account that stands in place of its older part.
//
// What a compaction IS belongs to the Domain (`Compaction`) and is pure, so most cases here
// write a conversation down and ask a question of it. The last group runs one against a log
// in memory, with a model that a case writes: what is on the record after it is the contract.

open System
open Fable.Pyxpecto
open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Chat
open Yession.Domain.Terminals
open Yession.Session

let private expect =
    function
    | Ok v -> v
    | Error e -> failwith e

let private sessionId = SessionId.create "compacting" |> expect
let private ada = PeerId.create "ada" |> expect
let private offset (n: int64) = EventOffset.create n |> expect
let private messageId (n: int64) = MessageId.create (sprintf "m-%d" n) |> expect

let private item (n: int64) (author: ActorRef) (body: string) : ConversationItem =
    { MessageId = messageId n
      Author = author
      Content = ItemContent.Message body
      Status = Complete
      Offset = offset n
      Woke = None
      CausedBy = None }

/// Something a person said and something the agent said, each of which costs a turn four
/// tokens: sixteen characters with the name and the line break. So a case counts items.
let private person (n: int64) = item n (PeerRef ada) (String.replicate 10 "p")
let private agent (n: int64) = item n ActorRef.Agent (String.replicate 8 "a")

/// Three exchanges, a person and then the agent, at offsets 1 to 6: 24 tokens.
let private three = [ person 1L; agent 2L; person 3L; agent 4L; person 5L; agent 6L ]

/// A policy on the scale of those items, which cuts where the product's does. It waits for
/// nothing after a failure, unless a case gives it a wait.
let private policy (budget: int) (keep: int) : CompactionPolicy =
    { Budget = budget
      Keep = keep
      CutsBefore = fun _ item -> ConversationItem.personal item
      RetryAfter = fun _ -> TimeSpan.Zero }

/// The time of every case: when its log is written, and when its policy is asked, unless a
/// case moves one of them.
let private noon = DateTimeOffset (2026, 1, 1, 12, 0, 0, TimeSpan.Zero)

let private plan (policy: CompactionPolicy) (state: CompactionState) (items: ConversationItem list) =
    Compaction.plan policy Attribution.empty noon state items

/// A policy that waits ten minutes after a failure, however many there were.
let private tenMinutes (budget: int) (keep: int) : CompactionPolicy =
    { policy budget keep with RetryAfter = fun _ -> TimeSpan.FromMinutes 10.0 }

/// Where a session stands whose last compaction failed, this many minutes before noon.
let private failedBefore (minutes: float) : CompactionState =
    { Compaction.none with Failing = Some { Count = 1; LastAt = noon.AddMinutes -minutes } }

let private covered (planned: CompactionPlan option) : MessageId list option =
    planned |> Option.map (fun p -> p.Covers |> List.map (fun i -> i.MessageId))

let private ids (ns: int64 list) = ns |> List.map messageId

let private accountThrough (n: int64) : CompactionState =
    { Earlier = Some { Summary = "an account"; Through = offset n }; Running = None; Failing = None }

let private planTests =
    testList "Which compaction a policy asks for" [
        testCase "a conversation inside its budget is not compacted" <| fun () ->
            Expect.isNone (plan (policy 24 8) Compaction.none three) "24 tokens against a budget of 24"

        testCase "a conversation over its budget is compacted" <| fun () ->
            Expect.isSome (plan (policy 23 8) Compaction.none three) "24 tokens against a budget of 23"

        testCase "the cut is the earliest place that leaves no more than the policy keeps" <| fun () ->
            Expect.equal
                (plan (policy 20 16) Compaction.none three |> covered)
                (Some (ids [ 1L; 2L ]))
                "two exchanges are 16 tokens, so only the first is covered"

        testCase "where every place leaves more than the policy keeps, the latest place is the cut" <| fun () ->
            Expect.equal
                (plan (policy 20 2) Compaction.none three |> covered)
                (Some (ids [ 1L; 2L; 3L; 4L ]))
                "the last exchange stays whole"

        testCase "the account ends at the last item that it covers" <| fun () ->
            Expect.equal
                (plan (policy 20 16) Compaction.none three |> Option.map (fun p -> p.Through))
                (Some (offset 2L))
                "the place in the log of the agent's first answer"

        testCase "one long exchange is not cut in the middle" <| fun () ->
            let exchange = person 1L :: [ for n in 2L .. 8L -> agent n ]
            Expect.isNone (plan (policy 20 8) Compaction.none exchange) "the only place a person spoke is the start"

        testCase "a cut never passes an item that is still under way" <| fun () ->
            let streaming = { agent 2L with Status = ConversationItemStatus.Streaming }
            let conversation = [ person 1L; streaming ] @ [ person 3L; agent 4L; person 5L; agent 6L; person 7L; agent 8L ]
            Expect.isNone (plan (policy 20 8) Compaction.none conversation) "its words are not final, so no account can cover it"

        testCase "the policy says where a cut may fall" <| fun () ->
            let beforeTheSecondAnswer : CompactionPolicy =
                { policy 20 16 with CutsBefore = fun _ item -> item.MessageId = messageId 4L }
            Expect.equal
                (plan beforeTheSecondAnswer Compaction.none three |> covered)
                (Some (ids [ 1L; 2L; 3L ]))
                "a place that the product's own policy does not allow"

        testCase "a place is told what came before it, newest first" <| fun () ->
            let seen = ref []
            let watching : CompactionPolicy =
                { policy 20 8 with
                    CutsBefore =
                        fun before item ->
                            if item.MessageId = messageId 3L then seen.Value <- before |> List.map (fun i -> i.MessageId)
                            false }
            plan watching Compaction.none three |> ignore
            Expect.equal seen.Value (ids [ 2L; 1L ]) "the shape a chapter policy reads"

        testCase "a later compaction covers only what came after the account in force" <| fun () ->
            let longer = three @ [ person 7L; agent 8L; person 9L; agent 10L ]
            Expect.equal
                (plan (policy 20 8) (accountThrough 2L) longer |> covered)
                (Some (ids [ 3L; 4L; 5L; 6L; 7L; 8L ]))
                "the first exchange is in the account already"

        testCase "no compaction is asked for while one is running" <| fun () ->
            let running = { Compaction.none with Running = Some (messageId 99L) }
            Expect.isNone (plan (policy 20 8) running three) "two accounts at one time would cover the same items"

        testCase "a plan says what the conversation costs as it stands" <| fun () ->
            Expect.equal
                (plan (policy 20 8) Compaction.none three |> Option.map (fun p -> p.TokensBefore))
                (Some 24)
                "six items of four tokens"

        // A session whose provider refused every account asked for one at each start and each
        // end of a turn: ten failures on the record in 25 minutes, and a turn waited for each.
        testCase "no compaction is asked for while the wait after a failure runs" <| fun () ->
            Expect.isNone (plan (tenMinutes 20 8) (failedBefore 9.0) three) "nine minutes of the ten have passed"

        testCase "a compaction is asked for again when the wait after a failure is over" <| fun () ->
            Expect.isSome (plan (tenMinutes 20 8) (failedBefore 10.0) three) "the ten minutes have passed"

        testCase "the policy is asked how long to wait for the failures there were" <| fun () ->
            let seen = ref []
            let watching : CompactionPolicy =
                { policy 20 8 with
                    RetryAfter =
                        fun failures ->
                            seen.Value <- failures :: seen.Value
                            TimeSpan.Zero }
            plan watching { Compaction.none with Failing = Some { Count = 3; LastAt = noon } } three |> ignore
            Expect.equal seen.Value [ 3 ] "three failed one after another"
    ]

let private waitTests =
    let wait = CompactionPolicy.standard.RetryAfter
    testList "How long the product waits after a failure" [
        // The next occasion can be on another credential: the session's own writer failed,
        // and the turn that starts next has its own.
        testCase "after one failure the product tries again with no wait" <| fun () ->
            Expect.equal (wait 1) TimeSpan.Zero "one more try, at the next occasion"

        testCase "after two failures in a row the product waits" <| fun () ->
            Expect.isTrue (wait 2 > TimeSpan.Zero) "the cause is not one request"

        testCase "the product waits longer after more failures" <| fun () ->
            Expect.isTrue (wait 4 > wait 3) "each failure says more about the cause"

        testCase "the product's wait has an end, however many failures there were" <| fun () ->
            Expect.isTrue (wait 1000 <= TimeSpan.FromHours 4.0) "a session that failed for a day still tries again"
    ]

/// What a person sent to ask for a compaction, as an item of the conversation and as the
/// message that the log holds.
let private asking (n: int64) (body: string) : ConversationItem = item n (PeerRef ada) body

let private sentBy (n: int64) (body: string) : MessageSent =
    { MessageId = messageId n; QueueId = None; Author = Principal.Peer ada; Body = body }

let private requestTests =
    testList "A person asks for a compaction" [
        testCase "the command alone asks for one" <| fun () ->
            Expect.equal (CompactionRequest.ofBody "/compact") (Some { Wanted = None }) "nothing said about what to keep"

        testCase "words after the command say what the account must keep" <| fun () ->
            Expect.equal
                (CompactionRequest.ofBody "/compact keep the SQL and the failed attempts")
                (Some { Wanted = Some "keep the SQL and the failed attempts" })
                "the person's own words"

        testCase "space around the command does not matter" <| fun () ->
            Expect.equal (CompactionRequest.ofBody "  /compact\n") (Some { Wanted = None }) "a person typed it"

        testCase "a word that only starts with the command is not the command" <| fun () ->
            Expect.isNone (CompactionRequest.ofBody "/compaction is slow") "that is a sentence"

        testCase "the command inside a sentence asks for nothing" <| fun () ->
            Expect.isNone (CompactionRequest.ofBody "should I run /compact now?") "a question about it is not a request"

        testCase "the newest request in a batch is the one that counts" <| fun () ->
            let later = sentBy 2L "/compact keep the plan"
            Expect.equal
                (CompactionRequest.newest [ sentBy 1L "/compact"; later; sentBy 3L "thanks" ] |> Option.map fst)
                (Some later)
                "the person changed what they asked for"

        testCase "a request starts no turn" <| fun () ->
            Expect.isNone (TurnPolicy.addressed Attribution.empty [ sentBy 1L "/compact" ]) "it was said to the session, not to the agent"

        testCase "a message beside a request still starts its turn" <| fun () ->
            let question = sentBy 2L "and then run the tests"
            Expect.equal
                (TurnPolicy.addressed Attribution.empty [ sentBy 1L "/compact"; question ])
                (Some question)
                "the request does not take the turn away from it"

        testCase "a turn is not told a request" <| fun () ->
            Expect.isFalse (AgentReading.reads (asking 7L "/compact keep the SQL")) "the agent can do nothing with it"

        testCase "a compaction that a person asked for does not wait for the budget" <| fun () ->
            Expect.isSome
                (Compaction.asked (policy 1000 8) Attribution.empty Compaction.none (three @ [ asking 7L "/compact" ]))
                "the person said now"

        testCase "a compaction that a person asked for covers everything before the message that asked" <| fun () ->
            Expect.equal
                (Compaction.asked (policy 1000 8) Attribution.empty Compaction.none (three @ [ asking 7L "/compact" ]) |> covered)
                (Some (ids [ 1L; 2L; 3L; 4L; 5L; 6L ]))
                "nothing is kept back that an account may cover"

        testCase "a person who asks is not made to wait after a failure" <| fun () ->
            let failing = { Compaction.none with Failing = Some { Count = 5; LastAt = noon } }
            Expect.isSome
                (Compaction.asked (tenMinutes 1000 8) Attribution.empty failing (three @ [ asking 7L "/compact" ]))
                "the person said now"

        testCase "a request with nothing before it has nothing to compact" <| fun () ->
            Expect.isNone
                (Compaction.asked (policy 1000 8) Attribution.empty Compaction.none [ asking 1L "/compact" ])
                "there is no earlier conversation"

        testCase "the ask carries what the person wants kept" <| fun () ->
            Expect.equal
                (Compaction.ask Attribution.empty None [ person 1L ] [] (Some "keep the SQL")).Wanted
                (Some "keep the SQL")
                "apart from the task and from the lines"
    ]

let private started (n: int64) (through: int64) =
    ConversationCompactionStarted { MessageId = messageId n; Through = offset through; CausedBy = None }

let private compacted (n: int64) (through: int64) (summary: string) =
    ConversationCompacted { MessageId = messageId n; Through = offset through; Summary = summary; TokensBefore = 24; TokensAfter = 12 }

let private failed (n: int64) = ConversationCompactionFailed { MessageId = messageId n; Reason = "overloaded" }

/// An event on the record, at a place and a time.
let private recorded (n: int64) (at: DateTimeOffset) (event: SessionEvent) : EventEnvelope<SessionEvent> =
    { EventId = EventId.fresh ()
      SessionId = sessionId
      Offset = offset n
      Actor = ActorRef.Session
      Timestamp = at
      Event = event }

/// Where a session stands after these events, recorded one minute apart from noon.
let private after (events: SessionEvent list) : CompactionState =
    events |> List.mapi (fun i event -> recorded (int64 i) (noon.AddMinutes (float i)) event) |> Compaction.ofEnvelopes

let private stateTests =
    testList "Where a compaction stands" [
        testCase "the account in force is the one that the last compaction wrote" <| fun () ->
            let state = after [ compacted 10L 2L "first"; compacted 20L 4L "second" ]
            Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "second") "each account covers the one before it"

        testCase "a compaction that failed leaves the account before it in force" <| fun () ->
            let state = after [ compacted 10L 2L "first"; started 20L 4L; failed 20L ]
            Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "first") "nothing took its place"

        testCase "a compaction that started and did not end is running" <| fun () ->
            Expect.equal (after [ started 10L 2L ]).Running (Some (messageId 10L)) "the note that it opened"

        testCase "a compaction that ended is not running" <| fun () ->
            Expect.isNone (after [ started 10L 2L; failed 10L ]).Running "a failure is an ending"

        testCase "a compaction that failed is counted" <| fun () ->
            Expect.equal
                ((after [ started 10L 2L; failed 10L ]).Failing |> Option.map (fun f -> f.Count))
                (Some 1)
                "one failure since the last account"

        testCase "compactions that fail one after another add up" <| fun () ->
            Expect.equal
                ((after [ started 10L 2L; failed 10L; started 20L 2L; failed 20L ]).Failing |> Option.map (fun f -> f.Count))
                (Some 2)
                "two with no account between them"

        testCase "an account that is written ends the count of failures" <| fun () ->
            Expect.isNone
                (after [ started 10L 2L; failed 10L; started 20L 2L; compacted 20L 2L "an account" ]).Failing
                "the writer works again"

        testCase "the wait after failures runs from when the last one failed" <| fun () ->
            // `after` records each event one minute after the one before it.
            Expect.equal
                ((after [ started 10L 2L; failed 10L; started 20L 2L; failed 20L ]).Failing |> Option.map (fun f -> f.LastAt))
                (Some (noon.AddMinutes 3.0))
                "the time on the record of the fourth event"

        // A person's request that the session refused is on the record as a failure with no
        // start. No model was asked, so it says nothing about whether one would answer.
        testCase "a request that the session refused is not counted as a failed compaction" <| fun () ->
            Expect.isNone (after [ failed 30L ]).Failing "nothing was tried"

        testCase "a request that the session refused does not end the compaction that is running" <| fun () ->
            Expect.equal (after [ started 10L 2L; failed 30L ]).Running (Some (messageId 10L)) "that one is still being written"

        testCase "a turn is sent the items after the account" <| fun () ->
            Expect.equal
                ((Compaction.sent (accountThrough 2L) three).Recent |> List.map (fun i -> i.MessageId))
                (ids [ 3L; 4L; 5L; 6L ])
                "the first exchange is told as the account"

        testCase "with no account, a turn is sent every item" <| fun () ->
            Expect.equal (Compaction.sent Compaction.none three) (AgentConversation.ofItems three) "the whole conversation"

        testCase "an account costs a turn its own text" <| fun () ->
            let sent = Compaction.sent (accountThrough 2L) three
            Expect.equal
                (AgentConversation.tokens Attribution.empty sent)
                (TokenEstimate.ofText "an account" + 16)
                "the account, and four items of four tokens"
    ]

let private shapedTests =
    testList "An answer, made into an account" [
        testCase "the account is what stands between the tags" <| fun () ->
            Expect.equal (Compaction.shaped "Here it is.\n<summary>\n1. Requests: none\n</summary>\n") (Some "1. Requests: none") "the words inside"

        testCase "an answer with no tags is the account" <| fun () ->
            Expect.equal (Compaction.shaped "  1. Requests: none  ") (Some "1. Requests: none") "the model left the tags out and still answered"

        testCase "an answer cut off before its closing tag is no account" <| fun () ->
            Expect.isNone (Compaction.shaped "<summary>1. Requests: ada asked for") "the latest work is the part that is missing"

        testCase "an answer that says nothing is no account" <| fun () ->
            Expect.isNone (Compaction.shaped "<summary>  </summary>") "there is nothing to send a turn"
    ]

let private askTests =
    let covers = [ person 1L; agent 2L ]
    testList "What a model is asked for an account" [
        testCase "the ask is for an account" <| fun () ->
            Expect.equal (Compaction.ask Attribution.empty None covers [] None).Kind SummaryKind.Account "not a name"

        testCase "the lines of the ask are the lines a turn reads" <| fun () ->
            Expect.equal
                (Compaction.ask Attribution.empty None covers [] None).Lines
                (AgentReading.lines Attribution.empty covers)
                "the account is of the text that it stands in place of"

        testCase "a later ask starts with the account in force" <| fun () ->
            let earlier = { Summary = "ada asked for the migration"; Through = offset 0L }
            let lines = (Compaction.ask Attribution.empty (Some earlier) covers [] None).Lines
            Expect.stringContains (List.head lines) "ada asked for the migration" "the new account must carry it on"

        testCase "the note of a compaction is not read by a turn" <| fun () ->
            let note =
                { person 9L with
                    Author = ActorRef.Session
                    Content =
                        ItemContent.Act (
                            Act.ConversationCompacted
                                { MessageId = messageId 9L; Through = offset 2L; Summary = "an account"; TokensBefore = 24; TokensAfter = 12 }
                        ) }
            Expect.isFalse (AgentReading.reads note) "the turn is told the account itself"
    ]

let private foldTests =
    let envelope (n: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = sessionId
          Offset = offset n
          Actor = ActorRef.Session
          Timestamp = DateTimeOffset.UtcNow
          Event = event }
    let notes (events: SessionEvent list) =
        let projection, _ =
            ConversationProjection.applyEvents None (events |> List.mapi (fun i e -> envelope (int64 i) e)) ConversationProjection.empty
        projection.Items |> List.map (fun i -> i.Status)
    testList "A compaction, in the conversation" [
        testCase "a compaction that started is a note under way" <| fun () ->
            Expect.equal (notes [ started 10L 2L ]) [ ConversationItemStatus.Running ] "a model is writing the account"

        testCase "a compaction that finished settles its own note" <| fun () ->
            Expect.equal (notes [ started 10L 2L; compacted 10L 2L "an account" ]) [ ConversationItemStatus.Complete ] "one note, not two"

        testCase "a compaction that failed settles its own note as a failure" <| fun () ->
            Expect.equal (notes [ started 10L 2L; failed 10L ]) [ ConversationItemStatus.Failed ] "one note, and it failed"
    ]

/// A log in memory that holds `exchanges` of a person and the agent, as the session records
/// them, and its events.
let private logOf (exchanges: int) =
    async {
        let log = InMemoryEventLog.create sessionId (fun () -> noon)
        for n in 1 .. exchanges do
            let asked = MessageId.create (sprintf "asked-%d" n) |> expect
            let answer = MessageId.create (sprintf "answer-%d" n) |> expect
            let turn = AgentTurnId.create (sprintf "turn-%d" n) |> expect
            for event in
                [ MessageSent { MessageId = asked; QueueId = None; Author = Principal.Peer ada; Body = String.replicate 10 "p" }
                  AgentTurnStarted { AgentTurnId = turn; Cause = TurnCause.TriggeredBy asked }
                  AgentMessageStarted { AgentTurnId = turn; MessageId = answer; Antecedent = None }
                  AgentMessageCompleted { AgentTurnId = turn; MessageId = answer; Body = String.replicate 8 "a" } ] do
                let! _ = log.Append ActorRef.Session event
                ()
        return log
    }

let private read (log: EventLog<SessionEvent>) =
    async {
        let! page = log.Read None Int32.MaxValue
        return page.Events
    }

let private stateOf (log: EventLog<SessionEvent>) =
    async {
        let! envelopes = read log
        return Compaction.ofEnvelopes envelopes
    }

let private mint () = MessageId.create "note" |> expect

/// Run one compaction over three exchanges with a budget they exceed, and a model that
/// answers `write`.
let private compactWith (write: Summarize option) =
    async {
        let! log = logOf 3
        let! envelopes = read log
        do! Compactor.compact (policy 20 8) log mint noon None write envelopes
        return log
    }

let private compactorTests =
    testList "A compaction, run" [
        testCaseAsync "the account that the model wrote is in force after it" <|
            async {
                let! log = compactWith (Some (fun _ -> async { return Ok "<summary>ada asked twice</summary>" }))
                let! state = stateOf log
                Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "ada asked twice") "what later turns are sent"
            }

        testCaseAsync "the model is asked about the lines that the account will cover" <|
            async {
                let asked = ResizeArray<SummaryAsk> ()
                let! _ =
                    compactWith (
                        Some (fun ask ->
                            async {
                                asked.Add ask
                                return Ok "an account"
                            })
                    )
                Expect.equal (asked |> Seq.map (fun a -> List.length a.Lines) |> List.ofSeq) [ 4 ] "one ask, for the two exchanges before the last"
            }

        testCaseAsync "a model that fails leaves the reason on the record" <|
            async {
                let! log = compactWith (Some (fun _ -> async { return Error "overloaded" }))
                let! envelopes = read log
                Expect.equal
                    (envelopes |> List.choose (fun e -> match e.Event with ConversationCompactionFailed f -> Some f.Reason | _ -> None))
                    [ "overloaded" ]
                    "why there is no account"
            }

        testCaseAsync "a model that throws still ends the compaction" <|
            async {
                let! log = compactWith (Some (fun _ -> async { return failwith "socket hang up" }))
                let! state = stateOf log
                Expect.isNone state.Running "a start with no ending would run for ever"
            }

        testCaseAsync "a compaction that failed leaves the conversation whole" <|
            async {
                let! log = compactWith (Some (fun _ -> async { return Error "overloaded" }))
                let! state = stateOf log
                Expect.isNone state.Earlier "turns are sent what they were sent before"
            }

        testCaseAsync "a conversation inside its budget asks no model" <|
            async {
                let asks = ref 0
                let! log = logOf 3
                let! envelopes = read log
                let write : Summarize =
                    fun _ ->
                        async {
                            asks.Value <- asks.Value + 1
                            return Ok "an account"
                        }
                do! Compactor.compact (policy 24 8) log mint noon None (Some write) envelopes
                Expect.equal asks.Value 0 "nothing is too long"
            }

        testCaseAsync "with nothing to write an account, nothing is recorded" <|
            async {
                let! before = logOf 3
                let! expected = read before
                let! log = compactWith None
                let! envelopes = read log
                Expect.equal (List.length envelopes) (List.length expected) "no start and no failure"
            }

        testCaseAsync "a compaction that a stopped session left running is ended at boot" <|
            async {
                let! log = logOf 1
                let! _ = log.Append ActorRef.Session (started 10L 2L)
                do! Compactor.endAbandoned log
                let! state = stateOf log
                Expect.isNone state.Running "nothing is writing it any more"
            }

        testCaseAsync "a boot with no compaction running records nothing" <|
            async {
                let! log = logOf 1
                let! before = read log
                do! Compactor.endAbandoned log
                let! after = read log
                Expect.equal (List.length after) (List.length before) "there was nothing to end"
            }
    ]

/// A model that does not answer until the case opens the gate, and then answers `answer`.
let private gated (answer: Result<string, string>) : Summarize * (unit -> unit) =
    let opened = ref false
    let held : (unit -> unit) option ref = ref None
    let write : Summarize =
        fun _ ->
            Async.FromContinuations (fun (resume, _, _) ->
                if opened.Value then resume answer else held.Value <- Some (fun () -> resume answer))
    let openGate () =
        opened.Value <- true
        let resume = held.Value
        held.Value <- None
        resume |> Option.iter (fun go -> go ())
    write, openGate

let private answering (account: string) : Summarize = fun _ -> async { return Ok account }

/// A session's compactor over three exchanges that exceed its budget, with `background` as
/// the writer nobody waits for.
let private compactorOver (background: Summarize option) =
    async {
        let! log = logOf 3
        return Compactor.create (policy 20 8) log mint (fun () -> noon) (fun () -> background), log
    }

/// A session's compactor over three exchanges that exceed its budget, whose writer fails
/// each time it is asked and whose policy waits ten minutes after a failure. With it: its
/// log, that writer, how many times the writer was asked, and the time that the policy is
/// asked at.
let private waitingCompactor () =
    async {
        let! log = logOf 3
        let asks = ref 0
        let time = ref noon
        let write : Summarize =
            fun _ ->
                async {
                    asks.Value <- asks.Value + 1
                    return Error "the provider refused"
                }
        return Compactor.create (tenMinutes 20 8) log mint (fun () -> time.Value) (fun () -> Some write), log, write, asks, time
    }

/// Start a turn's own compaction and say whether it has answered.
let private beforeTurn (compactor: Compactor.Compactor) (log: EventLog<SessionEvent>) (write: Summarize) =
    async {
        let! envelopes = read log
        let answered = ref false
        Async.StartImmediate (
            async {
                do! compactor.Compact (CompactionOccasion.BeforeTurn (Principal.Peer ada)) (Some write) envelopes
                answered.Value <- true
            }
        )
        return fun () -> answered.Value
    }

let private startsOf (log: EventLog<SessionEvent>) =
    async {
        let! envelopes = read log
        return envelopes |> List.filter (fun e -> match e.Event with ConversationCompactionStarted _ -> true | _ -> false) |> List.length
    }

let private sessionTests =
    testList "One session's compactions" [
        testCaseAsync "when a turn ends over the budget, the session writes the account with nobody asking" <|
            async {
                let! compactor, log = compactorOver (Some (answering "written while idle"))
                compactor.TurnChanged false
                let! state = stateOf log
                Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "written while idle") "ready before the next person speaks"
            }

        testCaseAsync "a turn that takes the slot starts no compaction" <|
            async {
                let! compactor, log = compactorOver (Some (answering "an account"))
                compactor.TurnChanged true
                let! starts = startsOf log
                Expect.equal starts 0 "the turn has the conversation it was sent"
            }

        testCaseAsync "with no writer of its own, the end of a turn starts nothing" <|
            async {
                let! compactor, _ = compactorOver None
                compactor.TurnChanged false
                Expect.isFalse (compactor.Running ()) "a turn that starts now must not wait for nothing"
            }

        testCaseAsync "a session is in use while an account is being written" <|
            async {
                let write, _ = gated (Ok "an account")
                let! compactor, _ = compactorOver (Some write)
                compactor.TurnChanged false
                Expect.isTrue (compactor.Running ()) "nobody is connected and no turn runs, and it is still at work"
            }

        testCaseAsync "a session is no longer in use for it when the account is written" <|
            async {
                let write, openGate = gated (Ok "an account")
                let! compactor, _ = compactorOver (Some write)
                compactor.TurnChanged false
                openGate ()
                Expect.isFalse (compactor.Running ()) "the work is done"
            }

        testCaseAsync "a turn that starts while an account is being written waits for it" <|
            async {
                let write, _ = gated (Ok "an account")
                let! compactor, log = compactorOver (Some write)
                compactor.TurnChanged false
                let! answered = beforeTurn compactor log (answering "the turn's own")
                Expect.isFalse (answered ()) "the turn must be sent that account"
            }

        testCaseAsync "a turn that waited goes on when the account is written" <|
            async {
                let write, openGate = gated (Ok "an account")
                let! compactor, log = compactorOver (Some write)
                compactor.TurnChanged false
                let! answered = beforeTurn compactor log (answering "the turn's own")
                openGate ()
                Expect.isTrue (answered ()) "nothing holds it now"
            }

        testCaseAsync "the turn that waited does not have the account written a second time" <|
            async {
                let write, openGate = gated (Ok "an account")
                let! compactor, log = compactorOver (Some write)
                compactor.TurnChanged false
                let! _ = beforeTurn compactor log (answering "the turn's own")
                openGate ()
                let! starts = startsOf log
                Expect.equal starts 1 "one account covers those items"
            }

        testCaseAsync "a turn that waited for a compaction that failed tries on its own writer" <|
            async {
                let write, openGate = gated (Error "the creator's sign-in has ended")
                let! compactor, log = compactorOver (Some write)
                compactor.TurnChanged false
                let! _ = beforeTurn compactor log (answering "the turn's own")
                openGate ()
                let! state = stateOf log
                Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "the turn's own") "its credential can work where the other did not"
            }

        testCaseAsync "a session that waits after a failure asks no model when a turn ends" <|
            async {
                let! compactor, _, _, asks, _ = waitingCompactor ()
                compactor.TurnChanged false
                compactor.TurnChanged false
                Expect.equal asks.Value 1 "the second end of a turn is inside the wait"
            }

        testCaseAsync "a session asks a model again when its wait after a failure is over" <|
            async {
                let! compactor, _, _, asks, time = waitingCompactor ()
                compactor.TurnChanged false
                time.Value <- noon.AddMinutes 10.0
                compactor.TurnChanged false
                Expect.equal asks.Value 2 "ten minutes after the failure"
            }

        testCaseAsync "a turn that starts while the session waits after a failure asks no model" <|
            async {
                let! compactor, log, write, asks, _ = waitingCompactor ()
                compactor.TurnChanged false
                let! envelopes = read log
                do! compactor.Compact (CompactionOccasion.BeforeTurn (Principal.Peer ada)) (Some write) envelopes
                Expect.equal asks.Value 1 "the turn is sent the conversation as it stands"
            }
    ]

/// Three exchanges and then ada's request, on a log, and the message that asked.
let private logWithRequest (body: string) =
    async {
        let! log = logOf 3
        let request = { MessageId = MessageId.create "request" |> expect; QueueId = None; Author = Principal.Peer ada; Body = body }
        let! _ = log.Append ActorRef.Session (MessageSent request)
        return log, request
    }

let private askedTests =
    /// Run the compaction that `body` asks for, under a budget the conversation is inside.
    let askedWith (body: string) (write: Summarize option) =
        async {
            let! log, request = logWithRequest body
            let! envelopes = read log
            let wanted = CompactionRequest.ofBody body |> Option.defaultValue { Wanted = None }
            do! Compactor.compact (policy 1000 8) log mint noon (Some (request, wanted)) write envelopes
            return log, request
        }
    let reasons (log: EventLog<SessionEvent>) =
        async {
            let! envelopes = read log
            return envelopes |> List.choose (fun e -> match e.Event with ConversationCompactionFailed f -> Some f.Reason | _ -> None)
        }
    testList "A compaction that a person asked for, run" [
        testCaseAsync "it is written although the conversation is inside its budget" <|
            async {
                let! log, _ = askedWith "/compact" (Some (answering "asked for"))
                let! state = stateOf log
                Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "asked for") "the person said now"
            }

        testCaseAsync "its note names the message that asked" <|
            async {
                let! log, request = askedWith "/compact" (Some (answering "asked for"))
                let! envelopes = read log
                Expect.equal
                    (envelopes |> List.choose (fun e -> match e.Event with ConversationCompactionStarted s -> Some s.CausedBy | _ -> None))
                    [ Some (Cause.Item request.MessageId) ]
                    "a reader can see why the session did it"
            }

        testCaseAsync "the model is told what the person wants kept" <|
            async {
                let asks = ResizeArray<SummaryAsk> ()
                let write : Summarize =
                    fun ask ->
                        async {
                            asks.Add ask
                            return Ok "an account"
                        }
                let! _ = askedWith "/compact keep the SQL" (Some write)
                Expect.equal (asks |> Seq.map (fun a -> a.Wanted) |> List.ofSeq) [ Some "keep the SQL" ] "their words reach the ask"
            }

        testCaseAsync "with nothing to write it, the person is told so on the record" <|
            async {
                let! log, _ = askedWith "/compact" None
                let! said = reasons log
                Expect.equal (List.length said) 1 "a request that nothing answers looks like a fault"
            }

        testCaseAsync "with nothing before the request, the person is told so on the record" <|
            async {
                let log = InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
                let request = { MessageId = MessageId.create "request" |> expect; QueueId = None; Author = Principal.Peer ada; Body = "/compact" }
                let! _ = log.Append ActorRef.Session (MessageSent request)
                let! envelopes = read log
                do! Compactor.compact (policy 1000 8) log mint noon (Some (request, { Wanted = None })) (Some (answering "an account")) envelopes
                let! said = reasons log
                Expect.equal said [ "there is nothing before this message to summarise" ] "why nothing happened"
            }
    ]

/// The record that the agent reads when an account does not have a detail
/// (`ConversationRecord`). A conversation is written down and a question asked of it.
let private recordTests =
    let said (n: int64) (author: ActorRef) (body: string) = item n author body
    let conversation =
        [ said 3L (PeerRef ada) "Run the migration on staging."
          said 8L ActorRef.Agent "Done. The migration ran in 4 seconds."
          said 12L (PeerRef ada) "Now write the rollback." ]
    let read (query: ConversationQuery) = ConversationRecord.read Attribution.empty conversation query
    let everything = ConversationQuery.Items (None, None)
    let searching (words: string) = ConversationQuery.Items (Some words, None)
    /// Six items of ten thousand characters, so that one answer cannot hold them all.
    let long = [ for n in 1L .. 6L -> said n (PeerRef ada) (String.replicate 10000 "x") ]
    testList "The record of the conversation" [
        testCase "an item is answered word for word" <| fun () ->
            Expect.stringContains (read everything) "ada: Run the migration on staging." "the line that a turn would read"

        testCase "items are answered oldest first" <| fun () ->
            let answer = read everything
            Expect.isTrue (answer.IndexOf "Run the migration" < answer.IndexOf "Now write the rollback") "the order that it was said in"

        testCase "each item is told with its place in the record" <| fun () ->
            Expect.stringContains (read everything) "#8 agent: Done." "the number that the next question can name"

        testCase "a search answers only the items that hold the words" <| fun () ->
            Expect.isFalse ((read (searching "rollback")).Contains "#3 ") "the first message does not hold them"

        testCase "a search does not mind the case of the words" <| fun () ->
            Expect.stringContains (read (searching "MIGRATION RAN")) "#8 agent" "a person is not spelling an identifier"

        testCase "a search that finds nothing says so" <| fun () ->
            Expect.equal
                (read (searching "kubernetes"))
                "No item of the conversation holds \"kubernetes\"."
                "the agent must not read silence as an answer"

        testCase "a question about the items before a place answers none at or after it" <| fun () ->
            Expect.isFalse ((read (ConversationQuery.Items (None, Some 8L))).Contains "#8 ") "only what came before"

        testCase "an answer that cannot hold every item says where to go on" <| fun () ->
            Expect.stringContains
                (ConversationRecord.read Attribution.empty long everything)
                "ask again with before = 5"
                "two items of ten thousand characters fit, and the older of them is the fifth"

        testCase "an answer that cannot hold every item holds the newest" <| fun () ->
            Expect.stringContains (ConversationRecord.read Attribution.empty long everything) "#6 ada" "the end of the conversation first"

        testCase "the record holds nothing that a turn is never told" <| fun () ->
            let stopped = { said 9L ActorRef.Agent "" with Content = ItemContent.Stopped (TurnStop.Interrupted ada) }
            Expect.isFalse
                ((ConversationRecord.read Attribution.empty (conversation @ [ stopped ]) everything).Contains "#9 ")
                "it is the conversation in full, not a second view of it"

        testCase "one item that is longer than a whole answer is cut, and says how to read all of it" <| fun () ->
            let huge = [ said 7L (PeerRef ada) (String.replicate 30000 "x") ]
            Expect.stringContains
                (ConversationRecord.read Attribution.empty huge everything)
                "ask with item = 7"
                "the agent knows that the answer is not the whole item"

        testCase "one item is answered whole by its place" <| fun () ->
            Expect.equal
                (read (ConversationQuery.Item (8L, 1)))
                "Item #8, whole:\nagent: Done. The migration ran in 4 seconds."
                "that item and no other"

        testCase "an item that the conversation does not hold is said to be missing" <| fun () ->
            Expect.equal (read (ConversationQuery.Item (9L, 1))) "The conversation has no item #9." "the agent named a place that holds nothing"

        testCase "a long item is answered in parts, and each part says where the next is" <| fun () ->
            let huge = [ said 7L (PeerRef ada) (String.replicate 30000 "x") ]
            Expect.stringContains
                (ConversationRecord.read Attribution.empty huge (ConversationQuery.Item (7L, 1)))
                "part 1 of 2. To read the next part, ask again with part = 2."
                "thirty thousand characters are two answers"

        testCase "the parts of a long item hold all of it between them" <| fun () ->
            let body = String.replicate 15000 "a" + String.replicate 15000 "b"
            let huge = [ said 7L (PeerRef ada) body ]
            let textOf (part: int) =
                let answer = ConversationRecord.read Attribution.empty huge (ConversationQuery.Item (7L, part))
                answer.Substring (answer.IndexOf "\n" + 1)
            Expect.equal (textOf 1 + textOf 2) ("ada: " + body) "nothing is lost where one part ends"

        testCase "a part that a long item does not have is said to be missing" <| fun () ->
            let huge = [ said 7L (PeerRef ada) (String.replicate 30000 "x") ]
            Expect.equal
                (ConversationRecord.read Attribution.empty huge (ConversationQuery.Item (7L, 3)))
                "Item #7 has 2 parts. There is no part 3."
                "the agent knows where the item ends"
    ]

/// One item too long to send whole at every turn (`AgentReading.line`).
let private longItemTests =
    let long = item 42L (PeerRef ada) ("START " + String.replicate 20000 "x" + " END")
    let sent = AgentReading.line Attribution.empty long
    testList "An item too long to send whole" [
        testCase "an item of ordinary length is sent whole" <| fun () ->
            Expect.equal (AgentReading.line Attribution.empty (person 1L)) (AgentReading.whole Attribution.empty (person 1L)) "nothing is left out"

        testCase "a long item is sent with its start" <| fun () ->
            Expect.isTrue (sent.StartsWith "ada: START ") "what the item is"

        testCase "a long item is sent with its end" <| fun () ->
            Expect.isTrue (sent.EndsWith " END") "where the item came to"

        testCase "a long item says how to read the whole of it" <| fun () ->
            Expect.stringContains sent (sprintf "use %s with item = 42" Yession.Domain.Tools.SessionTool.ReadConversation) "the tool and the place"

        testCase "a long item costs a turn no more than a short one may" <| fun () ->
            Expect.isTrue
                (AgentReading.tokens Attribution.empty [ long ] < TokenEstimate.ofLength (AgentReading.ItemChars + 400))
                "the cap, and the mark that says what was left out"

        testCase "the record still answers a long item whole" <| fun () ->
            Expect.stringContains
                (ConversationRecord.read Attribution.empty [ long ] (ConversationQuery.Item (42L, 1)))
                (String.replicate 20000 "x")
                "what a turn is sent is cut, and what the log holds is not"
    ]

/// A terminal the agent opened, and one command in it: started, and then ended with `code`.
let private terminal = TerminalId.create "term-a" |> expect

let private terminalOpened =
    SessionEvent.TerminalOpened
        { TerminalId = terminal; OpenedBy = ActorRef.Agent; Title = TerminalTitle.fromProse "work"; Sandbox = None; Renewable = false }

let private commandStarted (block: string) (command: string) =
    SessionEvent.TerminalBlockStarted
        { TerminalId = terminal
          BlockId = BlockId.create block |> expect
          QueueId = None
          Authority = Authority.agentFor (Principal.Peer ada)
          Command = command
          FromSeq = 0
          Description = None
          Background = false
          ToolUseId = None }

let private commandEnded (block: string) (code: int) =
    SessionEvent.TerminalBlockCompleted
        { TerminalId = terminal
          BlockId = BlockId.create block |> expect
          Result = (if code = 0 then CommandSucceeded code else CommandFailed code)
          ToSeq = 4 }

let private at (n: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
    { EventId = EventId.fresh ()
      SessionId = sessionId
      Offset = offset n
      Actor = ActorRef.Session
      Timestamp = DateTimeOffset.UtcNow
      Event = event }

let private appendAll (log: EventLog<SessionEvent>) (events: SessionEvent list) : Async<unit> =
    async {
        for event in events do
            let! _ = log.Append ActorRef.Session event
            ()
    }

let private ignoreLog (_: EventLog<SessionEvent>) : Async<unit> = async { return () }

let private exchange (n: int) : SessionEvent list =
    let asked = MessageId.create (sprintf "asked-%d" n) |> expect
    let answer = MessageId.create (sprintf "answer-%d" n) |> expect
    let turn = AgentTurnId.create (sprintf "turn-%d" n) |> expect
    [ MessageSent { MessageId = asked; QueueId = None; Author = Principal.Peer ada; Body = String.replicate 10 "p" }
      AgentTurnStarted { AgentTurnId = turn; Cause = TurnCause.TriggeredBy asked }
      AgentMessageStarted { AgentTurnId = turn; MessageId = answer; Antecedent = None }
      AgentMessageCompleted { AgentTurnId = turn; MessageId = answer; Body = String.replicate 8 "a" } ]

/// Compact three exchanges over their budget, and answer the lines that the model was asked
/// about. `during` writes to the log after the first exchange, inside the stretch that the
/// account covers. `afterwards` writes after the last, outside it.
let private askedLinesWith (during: EventLog<SessionEvent> -> Async<unit>) (afterwards: EventLog<SessionEvent> -> Async<unit>) =
    async {
        let log = InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
        do! appendAll log (exchange 1)
        do! during log
        do! appendAll log (exchange 2 @ exchange 3)
        do! afterwards log
        let asks = ResizeArray<SummaryAsk> ()
        let write : Summarize =
            fun ask ->
                async {
                    asks.Add ask
                    return Ok "an account"
                }
        let! envelopes = read log
        do! Compactor.compact (policy 20 8) log mint noon None (Some write) envelopes
        return asks |> Seq.collect (fun ask -> ask.Lines) |> List.ofSeq
    }

/// What an account is told of the commands that were run in the stretch it covers. A turn is
/// told only the commands of the turn before it, so the account is where the rest survive.
let private commandTests =
    let name (_: ActorRef) = "agent"
    let log =
        [ at 0L terminalOpened
          at 1L (commandStarted "b1" "npm test")
          at 2L (commandEnded "b1" 1)
          at 5L (commandStarted "b2" "npm run lint")
          at 9L (commandEnded "b2" 0) ]
    testList "The commands that an account is told" [
        testCase "a command of the stretch is one line that says how it ended" <| fun () ->
            Expect.equal
                (Digest.ranBetween name None (offset 3L) log |> List.map snd)
                [ "[work] agent ran: npm test (exit 1)" ]
                "what was run, by whom, and the result"

        testCase "a command is told with the place where it started" <| fun () ->
            Expect.equal (Digest.ranBetween name None (offset 3L) log |> List.map fst) [ offset 1L ] "so that it stands where it happened"

        testCase "a command that started before the stretch is not in it" <| fun () ->
            Expect.equal
                (Digest.ranBetween name (Some (offset 3L)) (offset 9L) log |> List.map fst)
                [ offset 5L ]
                "the account before this one covers it"

        testCase "a command that ended after the stretch still says how it ended" <| fun () ->
            Expect.equal
                (Digest.ranBetween name (Some (offset 3L)) (offset 6L) log |> List.map snd)
                [ "[work] agent ran: npm run lint (exit 0)" ]
                "the log knows, and the account should"

        testCase "a very long command is told by its start" <| fun () ->
            let script = [ at 0L terminalOpened; at 1L (commandStarted "b1" (String.replicate 5000 "x")) ]
            let told = Digest.ranBetween name None (offset 1L) script |> List.map snd |> String.concat ""
            Expect.isTrue (told.Length < 400) "which command it was, not the whole script"

        testCase "the ask holds each command among the lines, where it happened" <| fun () ->
            let covers = [ person 1L; agent 4L ]
            let lines = (Compaction.ask Attribution.empty None covers [ offset 2L, "[work] agent ran: npm test (exit 1)" ] None).Lines
            Expect.equal
                lines
                [ AgentReading.line Attribution.empty (person 1L)
                  "[work] agent ran: npm test (exit 1)"
                  AgentReading.line Attribution.empty (agent 4L) ]
                "after the request and before the answer"

        testCaseAsync "a compaction tells the model the commands of the stretch it covers" <|
            async {
                let! lines = askedLinesWith (fun log -> appendAll log [ terminalOpened; commandStarted "b1" "npm test"; commandEnded "b1" 0 ]) ignoreLog
                Expect.isTrue (lines |> List.contains "[work] agent ran: npm test (exit 0)") "the result that a later turn is never told"
            }

        testCaseAsync "a compaction does not tell the model a command from after that stretch" <|
            async {
                let! lines = askedLinesWith ignoreLog (fun log -> appendAll log [ terminalOpened; commandStarted "late" "npm publish" ])
                Expect.isFalse (lines |> List.exists (fun line -> line.Contains "npm publish")) "a later account covers it"
            }
    ]

let private promptTests =
    let asked = person 5L
    let turnOf (conversation: AgentConversation) =
        (Prompting.forTurn AgentProfile.defaults Yession.Domain.Tools.ToolRegistry.empty
            { SessionId = sessionId
              Conversation = conversation
              TurnActor = Principal.Peer ada
              Occasion = Occasion.Asked asked
              Terminals = []
              Repos = []
              Model = None
              Now = DateTimeOffset.UtcNow
              History = SessionHistory.none
              People = Attribution.empty
              OwnConnections = []
              Planning = false }).Turn
    let withAccount = turnOf { Earlier = Some { Summary = "ada asked for the migration"; Through = offset 4L }; Recent = [ asked ] }
    testList "What a turn is told of a compacted conversation" [
        testCase "a turn is told the account" <| fun () ->
            Expect.stringContains withAccount "ada asked for the migration" "in place of the lines that it covers"

        testCase "a turn is told that the account is a record and not a request" <| fun () ->
            Expect.stringContains withAccount Prompting.earlierNote "an agent that reads a request in it would do the work again"

        testCase "the account comes before the lines after it" <| fun () ->
            Expect.isTrue
                (withAccount.IndexOf "ada asked for the migration" < withAccount.IndexOf (AgentReading.line Attribution.empty asked))
                "the order that it happened in"

        testCase "a turn is told how to read what the account stands in place of" <| fun () ->
            Expect.stringContains withAccount AgentTools.ToolName.ReadConversation "the words are still in the record"

        testCase "a turn with no account is told nothing about one" <| fun () ->
            Expect.isFalse ((turnOf (AgentConversation.ofItems [ asked ])).Contains Prompting.earlierNote) "there is no summary to explain"
    ]

let tests =
    testList "Conversation compaction" [
        planTests
        waitTests
        requestTests
        stateTests
        shapedTests
        askTests
        foldTests
        compactorTests
        sessionTests
        askedTests
        recordTests
        longItemTests
        commandTests
        promptTests
    ]
