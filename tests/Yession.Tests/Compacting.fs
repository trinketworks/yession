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

/// A policy on the scale of those items, which cuts where the product's does.
let private policy (budget: int) (keep: int) : CompactionPolicy =
    { Budget = budget; Keep = keep; CutsBefore = fun _ item -> ConversationItem.personal item }

let private plan (policy: CompactionPolicy) (state: CompactionState) (items: ConversationItem list) =
    Compaction.plan policy Attribution.empty state items

let private covered (planned: CompactionPlan option) : MessageId list option =
    planned |> Option.map (fun p -> p.Covers |> List.map (fun i -> i.MessageId))

let private ids (ns: int64 list) = ns |> List.map messageId

let private accountThrough (n: int64) : CompactionState =
    { Earlier = Some { Summary = "an account"; Through = offset n }; Running = None }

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
                { Budget = 20; Keep = 16; CutsBefore = fun _ item -> item.MessageId = messageId 4L }
            Expect.equal
                (plan beforeTheSecondAnswer Compaction.none three |> covered)
                (Some (ids [ 1L; 2L; 3L ]))
                "a place that the product's own policy does not allow"

        testCase "a place is told what came before it, newest first" <| fun () ->
            let seen = ref []
            let watching : CompactionPolicy =
                { Budget = 20
                  Keep = 8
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
    ]

let private started (n: int64) (through: int64) =
    ConversationCompactionStarted { MessageId = messageId n; Through = offset through }

let private compacted (n: int64) (through: int64) (summary: string) =
    ConversationCompacted { MessageId = messageId n; Through = offset through; Summary = summary; TokensBefore = 24; TokensAfter = 12 }

let private failed (n: int64) = ConversationCompactionFailed { MessageId = messageId n; Reason = "overloaded" }

let private stateTests =
    testList "Where a compaction stands" [
        testCase "the account in force is the one that the last compaction wrote" <| fun () ->
            let state = Compaction.ofEvents [ compacted 10L 2L "first"; compacted 20L 4L "second" ]
            Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "second") "each account covers the one before it"

        testCase "a compaction that failed leaves the account before it in force" <| fun () ->
            let state = Compaction.ofEvents [ compacted 10L 2L "first"; started 20L 4L; failed 20L ]
            Expect.equal (state.Earlier |> Option.map (fun e -> e.Summary)) (Some "first") "nothing took its place"

        testCase "a compaction that started and did not end is running" <| fun () ->
            Expect.equal (Compaction.ofEvents [ started 10L 2L ]).Running (Some (messageId 10L)) "the note that it opened"

        testCase "a compaction that ended is not running" <| fun () ->
            Expect.isNone (Compaction.ofEvents [ started 10L 2L; failed 10L ]).Running "a failure is an ending"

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
            Expect.equal (Compaction.ask Attribution.empty None covers).Kind SummaryKind.Account "not a name"

        testCase "the lines of the ask are the lines a turn reads" <| fun () ->
            Expect.equal
                (Compaction.ask Attribution.empty None covers).Lines
                (AgentReading.lines Attribution.empty covers)
                "the account is of the text that it stands in place of"

        testCase "a later ask starts with the account in force" <| fun () ->
            let earlier = { Summary = "ada asked for the migration"; Through = offset 0L }
            let lines = (Compaction.ask Attribution.empty (Some earlier) covers).Lines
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
        let log = InMemoryEventLog.create sessionId (fun () -> DateTimeOffset.UtcNow)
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
        return envelopes |> List.map (fun e -> e.Event) |> Compaction.ofEvents
    }

let private mint () = MessageId.create "note" |> expect

/// Run one compaction over three exchanges with a budget they exceed, and a model that
/// answers `write`.
let private compactWith (write: Summarize option) =
    async {
        let! log = logOf 3
        let! envelopes = read log
        do! Compactor.compact (policy 20 8) log mint write envelopes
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
                do! Compactor.compact (policy 24 8) log mint (Some write) envelopes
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
        return Compactor.create (policy 20 8) log mint (fun () -> background), log
    }

/// Start a turn's own compaction and say whether it has answered.
let private beforeTurn (compactor: Compactor.Compactor) (log: EventLog<SessionEvent>) (write: Summarize) =
    async {
        let! envelopes = read log
        let answered = ref false
        Async.StartImmediate (
            async {
                do! compactor.BeforeTurn (Some write) envelopes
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

        testCase "a turn with no account is told nothing about one" <| fun () ->
            Expect.isFalse ((turnOf (AgentConversation.ofItems [ asked ])).Contains Prompting.earlierNote) "there is no summary to explain"
    ]

let tests =
    testList "Conversation compaction" [
        planTests
        stateTests
        shapedTests
        askTests
        foldTests
        compactorTests
        sessionTests
        promptTests
    ]
