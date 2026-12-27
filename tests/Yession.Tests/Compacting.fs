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
open Yession.Domain.Prs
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
/// nothing after a failure, unless a case gives it a wait, an account may cover anything, and
/// no stretch of the work ends.
let private policy (budget: int) (keep: int) : CompactionPolicy =
    { Budget = fun _ -> budget
      Keep = keep
      Reads = Int32.MaxValue
      CutsBefore = fun _ item -> ConversationItem.personal item
      SealPoints = fun _ -> []
      SealsOver = 0
      RetryAfter = fun _ -> TimeSpan.Zero }

/// The time of every case: when its log is written, and when its policy is asked, unless a
/// case moves one of them.
let private noon = DateTimeOffset (2026, 1, 1, 12, 0, 0, TimeSpan.Zero)

/// What the policy asks for when a turn is about to start.
let private plan (policy: CompactionPolicy) (state: CompactionState) (items: ConversationItem list) =
    Compaction.plan policy Attribution.empty noon None CompactionOccasion.BeforeTurn state items

/// And when one has ended.
let private planAfter (policy: CompactionPolicy) (state: CompactionState) (items: ConversationItem list) =
    Compaction.plan policy Attribution.empty noon None CompactionOccasion.AfterTurn state items

/// A policy that waits ten minutes after a failure, however many there were.
let private tenMinutes (budget: int) (keep: int) : CompactionPolicy =
    { policy budget keep with RetryAfter = fun _ -> TimeSpan.FromMinutes 10.0 }

/// Where a session stands whose last compaction failed, this many minutes before noon.
let private failedBefore (minutes: float) : CompactionState =
    { Compaction.none with Failing = Some { Count = 1; LastAt = noon.AddMinutes -minutes } }

let private covered (planned: CompactionPlan option) : MessageId list option =
    planned |> Option.map (fun p -> p.Covers |> List.map (fun i -> i.MessageId))

let private ids (ns: int64 list) = ns |> List.map messageId

let private sent (state: CompactionState) (items: ConversationItem list) : AgentConversation =
    Compaction.sent Attribution.empty state items

let private accountThrough (n: int64) : CompactionState =
    { Compaction.none with Earlier = [ { Summary = "an account"; After = None; Through = offset n; Kind = SealKind.Final } ] }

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

        testCase "a cut falls before an act that still runs, while a place there is allowed" <| fun () ->
            let running = { agent 4L with Status = ConversationItemStatus.Running }
            let conversation = [ person 1L; agent 2L; person 3L; running; person 5L; agent 6L ]
            Expect.equal
                (plan (policy 16 8) Compaction.none conversation |> covered)
                (Some (ids [ 1L; 2L ]))
                "how the act ends is not known yet"

        testCase "an act that nothing ever ends does not stop the compactions after it" <| fun () ->
            let running = { agent 2L with Status = ConversationItemStatus.Running }
            let conversation = [ person 1L; running; person 3L; agent 4L; person 5L; agent 6L ]
            Expect.equal
                (plan (policy 16 8) Compaction.none conversation |> covered)
                (Some (ids [ 1L; 2L; 3L; 4L ]))
                "no place before it is left, and a conversation that only grows can not be sent"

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

/// These items, as seal points of one kind.
let private pointsAt (kind: SealKind) (ns: int64 list) : SealPoint list =
    ns |> List.map (fun n -> { At = messageId n; Kind = kind })

/// A policy with room for everything, where the work ends at these items and can still change.
let private sealingAt (points: int64 list) : CompactionPolicy =
    { policy 1000 8 with SealPoints = fun _ -> pointsAt SealKind.Provisional points }

/// And one where it ends for good.
let private settlingAt (points: int64 list) : CompactionPolicy =
    { policy 1000 8 with SealPoints = fun _ -> pointsAt SealKind.Final points }

/// Where a session stands with these accounts, each one from the end of the one before it.
let private ledger (accounts: (SealKind * int64) list) : CompactionState =
    let earlier, _ =
        accounts
        |> List.mapFold
            (fun after (kind, through) ->
                let account : EarlierConversation =
                    { Summary = "an account"; After = after; Through = offset through; Kind = kind }
                account, Some account.Through)
            None
    { Compaction.none with Earlier = earlier }

let private sealTests =
    testList "The seal of a stretch of the work" [
        testCase "when a turn ends, the work up to a seal point is covered, however short it is" <| fun () ->
            Expect.equal
                (planAfter (sealingAt [ 4L ]) Compaction.none three |> covered)
                (Some (ids [ 1L; 2L; 3L; 4L ]))
                "the budget is far away, and the point is what asks"

        testCase "a turn that is about to start does not wait for a seal" <| fun () ->
            Expect.isNone (plan (sealingAt [ 4L ]) Compaction.none three) "it can be sent the lines"

        testCase "a seal covers only the work after the last account" <| fun () ->
            Expect.equal
                (planAfter (sealingAt [ 4L ]) (accountThrough 2L) three |> covered)
                (Some (ids [ 3L; 4L ]))
                "the account in force has the rest"

        testCase "a seal leaves the accounts before it as they are" <| fun () ->
            Expect.equal
                (planAfter (sealingAt [ 4L ]) (accountThrough 2L) three |> Option.map (fun p -> p.From, p.After))
                (Some ([], Some (offset 2L)))
                "it is written from none of them, and it starts where they end"

        testCase "the latest seal point is the end of the seal" <| fun () ->
            Expect.equal
                (planAfter (sealingAt [ 2L; 4L ]) Compaction.none three |> covered)
                (Some (ids [ 1L; 2L; 3L; 4L ]))
                "one account of both stretches"

        testCase "a stretch that is too short to seal waits" <| fun () ->
            Expect.isNone (planAfter { sealingAt [ 4L ] with SealsOver = 17 } Compaction.none three) "16 tokens against 17"

        testCase "a seal that would cover more than a model can read ends at an earlier point" <| fun () ->
            Expect.equal
                (planAfter { sealingAt [ 2L; 4L ] with Reads = 10 } Compaction.none three |> covered)
                (Some (ids [ 1L; 2L ]))
                "the next seal goes on from there"

        testCase "a seal point that an account covers is sealed already" <| fun () ->
            Expect.isNone (planAfter (sealingAt [ 2L ]) (accountThrough 2L) three) "nothing has ended since"

        testCase "an act that an account covers does not hold the seals after it, though it still runs" <| fun () ->
            let conversation = [ person 1L; { agent 2L with Status = ConversationItemStatus.Running }; person 3L; agent 4L ]
            Expect.equal
                (planAfter (sealingAt [ 4L ]) (accountThrough 2L) conversation |> covered)
                (Some (ids [ 3L; 4L ]))
                "a cut has passed it already"

        testCase "a seal never passes an item that is still under way" <| fun () ->
            let conversation = [ person 1L; { agent 2L with Status = ConversationItemStatus.Streaming }; person 3L; agent 4L ]
            Expect.isNone (planAfter (sealingAt [ 4L ]) Compaction.none conversation) "its words are not final"

        testCase "a seal says whether the work can still change" <| fun () ->
            Expect.equal
                ([ sealingAt [ 4L ]; settlingAt [ 4L ] ]
                 |> List.map (fun policy -> planAfter policy Compaction.none three |> Option.map (fun p -> p.Kind)))
                [ Some SealKind.Provisional; Some SealKind.Final ]
                "as the point does"

        // A small revision or most of the account: an account written from another cannot tell.
        testCase "a final seal is written again from the words that the provisional ones cover" <| fun () ->
            Expect.equal
                (planAfter (settlingAt [ 6L ]) (ledger [ SealKind.Provisional, 2L; SealKind.Provisional, 4L ]) three |> covered)
                (Some (ids [ 1L; 2L; 3L; 4L; 5L; 6L ]))
                "how the work came out, and not what an account said of it"

        testCase "a final seal goes back to the last account that stands" <| fun () ->
            Expect.equal
                (planAfter (settlingAt [ 6L ]) (ledger [ SealKind.Final, 2L; SealKind.Provisional, 4L ]) three
                 |> Option.map (fun p -> p.After, p.Covers |> List.map (fun i -> i.MessageId)))
                (Some (Some (offset 2L), ids [ 3L; 4L; 5L; 6L ]))
                "settled work is not written again"

        testCase "a final seal that would read too much leaves the oldest provisional account" <| fun () ->
            Expect.equal
                (planAfter
                    { settlingAt [ 6L ] with Reads = 16 }
                    (ledger [ SealKind.Provisional, 2L; SealKind.Provisional, 4L ])
                    three
                 |> covered)
                (Some (ids [ 3L; 4L; 5L; 6L ]))
                "16 tokens can be read, and 24 cannot"

        testCase "settled work is sealed before the work that began after it" <| fun () ->
            let both = { settlingAt [ 4L ] with SealPoints = fun _ -> pointsAt SealKind.Final [ 4L ] @ pointsAt SealKind.Provisional [ 6L ] }
            Expect.equal
                (planAfter both Compaction.none three |> Option.map (fun p -> p.Kind, p.Through))
                (Some (SealKind.Final, offset 4L))
                "the next seal takes the rest"

        testCase "when a turn ends over the budget with nothing to seal, the conversation is cut" <| fun () ->
            Expect.equal
                (planAfter (policy 20 16) Compaction.none three |> covered)
                (Some (ids [ 1L; 2L ]))
                "the same cut that a turn would wait for"
    ]

let private pr (number: int) : PrRef = { Repo = RepoRef.create "octo/hello" |> expect; Number = number }

let private act (n: int64) (act: Act) : ConversationItem = { item n ActorRef.Agent "" with Content = ItemContent.Act act }

let private opened (n: int64) (number: int) =
    act n (
        Act.PrCreated
            { MessageId = messageId n
              Pr = pr number
              Title = "Add a feature"
              Head = "feature"
              Base = "main"
              Draft = false
              Actor = ActorRef.Agent }
    )

let private watched (n: int64) (number: int) =
    PrWatched.create
        (messageId n)
        (Authority.agentFor (Principal.Peer ada))
        (pr number)
        { State = PrOpen
          Title = "Add a feature"
          HeadSha = "abc123"
          Checks = ChecksNone
          Route = None
          Mergeable = None
          Review = None
          Behind = false
          Draft = false
          Times = PrTimes.none }
    |> expect
    |> Act.PrWatched
    |> act n

let private unwatched (n: int64) (number: int) =
    act n (Act.PrUnwatched { MessageId = messageId n; Pr = pr number; Actor = ActorRef.Agent })

let private became (transition: PrTransition) (state: PrState) (n: int64) (number: int) =
    act n (
        Act.PrTransitioned
            { MessageId = messageId n
              Pr = pr number
              Transition = transition
              State = state
              Checks = ChecksNone
              Watcher = Principal.Peer ada
              OccurredAt = None
              Title = None }
    )

let private merged = became PrTransition.Merged PrMerged
let private closed = became PrTransition.Closed PrClosed

/// Where the product seals the work: what became of the pull requests of a session, and the
/// openings and endings that end a stretch.
let private sealPointTests =
    let points = AutoCompaction.policy.SealPoints
    let provisional, final = pointsAt SealKind.Provisional, pointsAt SealKind.Final
    /// The first pull request, opened and watched, and what comes after it.
    let after (items: ConversationItem list) = points ([ opened 1L 1; watched 2L 1 ] @ items)
    testList "Where the product seals the work" [
        testCase "a pull request that is opened with no other in flight is a provisional seal" <| fun () ->
            Expect.equal (points [ person 1L; opened 2L 1; watched 3L 1; agent 4L ]) (provisional [ 2L ]) "what comes next is a wait"

        testCase "a pull request that is merged with no other in flight is a final seal" <| fun () ->
            Expect.equal (after [ merged 3L 1 ]) (provisional [ 1L ] @ final [ 3L ]) "nothing will change it now"

        testCase "a pull request that is closed with no other in flight is a final seal" <| fun () ->
            Expect.equal (after [ closed 3L 1 ]) (provisional [ 1L ] @ final [ 3L ]) "work that was given up is settled too"

        testCase "with two pull requests in flight, nothing is sealed" <| fun () ->
            Expect.isEmpty (after [ opened 3L 2; watched 4L 2 ]) "the session works on both by turns"

        testCase "the first of two pull requests to land seals nothing" <| fun () ->
            Expect.equal (after [ opened 3L 2; watched 4L 2; merged 5L 1 ]) (provisional [ 1L ]) "a part of that work is the other's"

        testCase "the last of two pull requests to settle is a final seal of both" <| fun () ->
            Expect.equal
                (after [ opened 3L 2; watched 4L 2; merged 5L 1; closed 6L 2 ])
                (provisional [ 1L ] @ final [ 6L ])
                "what was made side by side is told together"

        testCase "a pull request that is opened after the one before it landed is a provisional seal" <| fun () ->
            Expect.equal
                (after [ merged 3L 1; opened 4L 2; watched 5L 2 ])
                (provisional [ 1L ] @ final [ 3L ] @ provisional [ 4L ])
                "one after the other"

        testCase "a pull request that the session stopped watching does not hold the one after it" <| fun () ->
            Expect.equal
                (after [ unwatched 3L 1; opened 4L 2; watched 5L 2 ])
                (provisional [ 1L; 4L ])
                "nothing will say what comes of it, so it is not settled either"

        testCase "a pull request that nobody watches does not hold the seals after it" <| fun () ->
            Expect.equal (points [ opened 1L 1; opened 2L 2; watched 3L 2 ]) (provisional [ 1L; 2L ]) "it has no end in the log"

        testCase "a pull request that somebody else opened is not work of this session" <| fun () ->
            Expect.equal
                (points [ watched 1L 7; opened 2L 1; watched 3L 1; merged 4L 7 ])
                (provisional [ 2L ])
                "the session only watches it"
    ]

/// An event on the record, at a place and a time.
let private recorded (n: int64) (at: DateTimeOffset) (event: SessionEvent) : EventEnvelope<SessionEvent> =
    { EventId = EventId.fresh ()
      SessionId = sessionId
      Offset = offset n
      Actor = ActorRef.Session
      Timestamp = at
      Event = event }

/// Where a session stands whose last turn on `chosen` reported this window.
let private reporting (chosen: ModelId option) (tokens: int) : CompactionState =
    { Compaction.none with Windows = Map.ofList [ chosen, tokens ] }

let private windowTests =
    let opus = ModelId.create "opus" |> expect
    /// A policy that compacts these three exchanges only in a window of 100 tokens.
    let bySize : CompactionPolicy =
        { policy 0 8 with
            Budget =
                fun window ->
                    match window with
                    | Some 100 -> 20
                    | Some _
                    | None -> 1000 }
    let planOn (chosen: ModelId option) (state: CompactionState) =
        Compaction.plan bySize Attribution.empty noon chosen CompactionOccasion.BeforeTurn state three
    testList "The window that a budget is for" [
        testCase "the budget is for the window that the last turn on this model reported" <| fun () ->
            Expect.isSome (planOn (Some opus) (reporting (Some opus) 100)) "the next turn has that window"

        // A person picked another model since. Its window is not known, and the last one's
        // says nothing about it.
        testCase "a window that another model reported says nothing about this one" <| fun () ->
            Expect.isNone (planOn None (reporting (Some opus) 100)) "no turn on this choice has reported"

        testCase "the window of a model is read off the record, the latest one" <| fun () ->
            let reported (n: int64) (tokens: int) =
                recorded
                    n
                    noon
                    (AgentWindowReported
                        { AgentTurnId = AgentTurnId.create "turn-1" |> expect; Chosen = Some opus; Model = "claude-opus-5-5"; Tokens = tokens })
            let state = Compaction.ofEnvelopes [ reported 1L 200000; reported 2L 1000000 ]
            Expect.equal (Compaction.windowOf (Some opus) state) (Some 1000000) "a newer runner knew the model"
    ]

let private readsTests =
    /// Five exchanges: 40 tokens, where each account may cover at most `reads`.
    let five = [ for n in 1L .. 10L -> if n % 2L = 1L then person n else agent n ]
    let planReading (reads: int) (state: CompactionState) =
        plan { policy 20 8 with Reads = reads } state five |> covered
    testList "What one account is asked to cover" [
        testCase "a cut that would cover more than a model can read moves back to one that does not" <| fun () ->
            Expect.equal
                (planReading 17 Compaction.none)
                (Some (ids [ 1L; 2L; 3L; 4L ]))
                "two exchanges are 16 tokens, and three are 24"

        testCase "where every place covers more than a model can read, the earliest place is the cut" <| fun () ->
            Expect.equal (planReading 4 Compaction.none) (Some (ids [ 1L; 2L ])) "the smallest thing that can be asked"

        // The account in force is read with the rest, so it takes its part of the room.
        testCase "the account in force counts in what a model reads" <| fun () ->
            let standing =
                { Compaction.none with Earlier = [ { Summary = String.replicate 32 "s"; After = None; Through = offset 2L; Kind = SealKind.Final } ] }
            Expect.equal
                (planReading 17 standing)
                (Some (ids [ 3L; 4L ]))
                "eight tokens of account and one exchange, where two would be 24"
    ]

/// The numbers that this product runs on, as what they have to keep true.
let private productTests =
    let budget = AutoCompaction.policy.Budget
    testList "The product's own budget" [
        testCase "a larger window has a larger budget" <| fun () ->
            Expect.isTrue (budget (Some 1000000) > budget (Some 200000)) "it follows the window"

        testCase "a window that nobody reported has the budget of the smallest one" <| fun () ->
            Expect.equal (budget None) (budget (Some 200000)) "too small costs one early account, too large costs a turn"

        testCase "what one account covers fits the smallest window as the provider counts it" <| fun () ->
            // 1.7 tokens of the provider's to one of the estimate's, on this product's logs.
            Expect.isTrue (float AutoCompaction.policy.Reads * 1.7 < 200000.0) "the model that writes it has a window too"
    ]

let private waitTests =
    let wait = AutoCompaction.policy.RetryAfter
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

let private started (n: int64) (through: int64) =
    ConversationCompactionStarted { MessageId = messageId n; Through = offset through; CausedBy = None }

/// An account of the stretch after `from`, or of the conversation from its start.
let private compactedAs (kind: SealKind) (n: int64) (from: int64 option) (through: int64) (summary: string) =
    ConversationCompacted
        { MessageId = messageId n
          After = from |> Option.map offset
          Through = offset through
          Kind = kind
          Summary = summary
          TokensBefore = 24
          TokensAfter = 12 }

let private compactedFrom = compactedAs SealKind.Final

let private compacted (n: int64) (through: int64) (summary: string) =
    compactedFrom n None through summary

let private failed (n: int64) = ConversationCompactionFailed { MessageId = messageId n; Reason = "overloaded" }

/// Where a session stands after these events, recorded one minute apart from noon.
let private after (events: SessionEvent list) : CompactionState =
    events |> List.mapi (fun i event -> recorded (int64 i) (noon.AddMinutes (float i)) event) |> Compaction.ofEnvelopes

let private stateTests =
    testList "Where a compaction stands" [
        testCase "the account in force is the one that the last compaction wrote" <| fun () ->
            let state = after [ compacted 10L 2L "first"; compacted 20L 4L "second" ]
            Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "second" ] "an account from the start covers the one before it"

        // The ledger: an account of a stretch in the middle stands beside the ones around it.
        testCase "an account of a later stretch leaves the one before it in force" <| fun () ->
            let state = after [ compacted 10L 2L "first"; compactedFrom 20L (Some 2L) 4L "second" ]
            Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "first"; "second" ] "oldest first, and neither is written again"

        testCase "an account takes the place of every account inside its own stretch" <| fun () ->
            let state =
                after
                    [ compacted 10L 2L "first"
                      compactedFrom 20L (Some 2L) 4L "second"
                      compactedFrom 30L (Some 4L) 6L "third"
                      compactedFrom 40L (Some 2L) 6L "second and third" ]
            Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "first"; "second and third" ] "nothing is told twice"

        testCase "a final account takes the place of the provisional ones that it was written again from" <| fun () ->
            let state =
                after
                    [ compacted 10L 2L "first"
                      compactedAs SealKind.Provisional 20L (Some 2L) 4L "opened"
                      compactedFrom 30L (Some 2L) 6L "merged" ]
            Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "first"; "merged" ] "the work as it came out"

        testCase "an account from the start takes the place of all that came before" <| fun () ->
            let state = after [ compacted 10L 2L "first"; compactedFrom 20L (Some 2L) 4L "second"; compacted 30L 6L "all of it" ]
            Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "all of it" ] "one account of the whole"

        testCase "a compaction that failed leaves the account before it in force" <| fun () ->
            let state = after [ compacted 10L 2L "first"; started 20L 4L; failed 20L ]
            Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "first" ] "nothing took its place"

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
                ((sent (accountThrough 2L) three).Recent |> List.map (fun i -> i.MessageId))
                (ids [ 3L; 4L; 5L; 6L ])
                "the first exchange is told as the account"

        testCase "a turn is sent the items that no account covers" <| fun () ->
            let state = after [ compacted 10L 2L "first"; compactedFrom 20L (Some 2L) 4L "second" ]
            Expect.equal
                ((sent state three).Recent |> List.map (fun i -> i.MessageId))
                (ids [ 5L; 6L ])
                "two exchanges are told as accounts"

        testCase "with no account, a turn is sent every item" <| fun () ->
            Expect.equal (sent Compaction.none three) (AgentConversation.ofItems three) "the whole conversation"

        testCase "an account costs a turn its own text, and the words that go with it" <| fun () ->
            Expect.equal
                (AgentConversation.tokens Attribution.empty (sent (accountThrough 2L) three))
                (TokenEstimate.ofText "an account" + 8 + 16)
                "the account, a message and its reply in its stretch, and four items of four tokens"

        testCase "each account in force costs a turn its own text, and the words that go with it" <| fun () ->
            let state = after [ compacted 10L 2L "an account"; compactedFrom 20L (Some 2L) 6L "another account" ]
            Expect.equal
                (AgentConversation.tokens Attribution.empty (sent state three))
                (TokenEstimate.ofText "an account" + 8 + TokenEstimate.ofText "another account" + 16)
                "both are sent, with one message and its reply, and with two"
    ]

/// What people said in the stretch that an account covers: from the log, whatever the account
/// makes of it.
let private wordsTests =
    let words (state: CompactionState) (items: ConversationItem list) =
        (sent state items).Earlier |> List.map (fun part -> part.Words |> List.map (fun i -> i.MessageId))
    let act (n: int64) (act: Act) = { person n with Content = ItemContent.Act act }
    testList "What people said, beside an account" [
        testCase "a turn is sent what a person said in the stretch of an account" <| fun () ->
            Expect.equal (words (accountThrough 4L) three) [ ids [ 1L; 3L ] ] "two messages, and not what the agent answered"

        testCase "the words of a person go with the account that covers them" <| fun () ->
            Expect.equal
                (words (ledger [ SealKind.Final, 2L; SealKind.Final, 4L ]) three)
                [ ids [ 1L ]; ids [ 3L ] ]
                "each one beside what the agent did about it"

        testCase "an answer to a question of the agent is what a person said" <| fun () ->
            let answer : Yession.Domain.Surfaces.SurfaceActionTaken =
                { MessageId = messageId 1L
                  SurfaceId = "merge"
                  Component = "go"
                  Name = "merge"
                  Context = "{}"
                  Responses = [ "Merge it" ]
                  Asked = [ "Merge #373?" ]
                  By = Principal.Peer ada }
            Expect.equal (words (accountThrough 2L) [ act 1L (Act.SurfaceActionTaken answer); agent 2L ]) [ ids [ 1L ] ] "though it is an act and not a message"

        testCase "a dismissal of a question is what a person said" <| fun () ->
            let dismissed : Yession.Domain.Surfaces.SurfaceDismissed =
                { MessageId = messageId 1L; SurfaceId = "merge"; Title = Some "Merge #373?"; Asked = [ "Merge #373?" ]; By = Principal.Peer ada }
            Expect.equal (words (accountThrough 2L) [ act 1L (Act.SurfaceDismissed dismissed); agent 2L ]) [ ids [ 1L ] ] "no is an answer"

        // Ten messages of 2,000 tokens each: pasted logs.
        testCase "where people said more than there is room for, a turn is sent the newest" <| fun () ->
            let pasted = [ for n in 1L .. 10L -> item n (PeerRef ada) (String.replicate (AgentReading.ItemChars - 100) "x") ]
            match (sent (accountThrough 10L) pasted).Earlier with
            | [ part ] ->
                let kept = part.Words |> List.map (fun i -> i.MessageId)
                Expect.equal kept (ids [ 11L - int64 (List.length kept) .. 10L ]) "the last ones, with none missing between them"
                Expect.isTrue (AgentReading.tokens Attribution.empty part.Words <= Compaction.WordsTokens) "inside the room there is"
                Expect.equal (part.WordsLeftOut + List.length kept) 10 "and the others are counted"
            | parts -> failwithf "expected one part, got %d" (List.length parts)
    ]

/// What the agent answered, beside what people said in the stretch of an account.
let private repliesTests =
    let replies (state: CompactionState) (items: ConversationItem list) =
        (sent state items).Earlier |> List.collect (fun part -> part.Replies |> List.map (fun i -> i.MessageId))
    testList "What the agent replied, beside an account" [
        testCase "a turn is sent the last thing that the agent said before each next message" <| fun () ->
            let items = [ person 1L; agent 2L; agent 3L; person 4L; agent 5L; person 6L ]
            Expect.equal (replies (accountThrough 6L) items) (ids [ 3L; 5L ]) "what a turn came to, and not what it said on the way"

        testCase "what the agent said before anybody spoke is no reply" <| fun () ->
            Expect.equal (replies (accountThrough 3L) [ agent 1L; person 2L; agent 3L ]) (ids [ 3L ]) "there was nothing to answer"

        testCase "a reply that no account covers is not sent a second time" <| fun () ->
            Expect.isEmpty (replies (accountThrough 1L) [ person 1L; agent 2L ]) "it is in what comes after the account"

        testCase "what was said reads in the order that it was said" <| fun () ->
            let part = (sent (accountThrough 4L) three).Earlier |> List.head
            Expect.equal
                (EarlierPart.said Attribution.empty part)
                (AgentReading.lines Attribution.empty [ person 1L; agent 2L; person 3L; agent 4L ])
                "each reply under what it answers"

        testCase "where the agent said more than there is room for, a turn is sent its newest replies" <| fun () ->
            let long = [ for n in 1L .. 200L -> if n % 2L = 1L then person n else item n ActorRef.Agent (String.replicate 1100 "y") ]
            let part = (sent (accountThrough 200L) long).Earlier |> List.head
            let kept = part.Replies |> List.map (fun i -> i.MessageId)
            Expect.equal kept (ids [ for n in 101L - int64 (List.length kept) .. 100L -> 2L * n ]) "the last ones, with none missing between them"
            Expect.equal (part.RepliesLeftOut + List.length kept) 100 "and the others are counted"

        testCase "replies take no room from what people said" <| fun () ->
            let long = [ for n in 1L .. 200L -> if n % 2L = 1L then person n else item n ActorRef.Agent (String.replicate 1100 "y") ]
            let part = (sent (accountThrough 200L) long).Earlier |> List.head
            Expect.equal part.WordsLeftOut 0 "a hundred short messages are all there"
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

/// A plan to write an account of these items, from these accounts.
let private planOf (from: EarlierConversation list) (covers: ConversationItem list) : CompactionPlan =
    { After = None; Through = offset 9L; Kind = SealKind.Final; From = from; Covers = covers; TokensBefore = 24 }

let private askTests =
    let covers = [ person 1L; agent 2L ]
    testList "What a model is asked for an account" [
        testCase "the ask is for an account" <| fun () ->
            Expect.equal (Compaction.ask Attribution.empty (planOf [] covers) []).Kind SummaryKind.Account "not a name"

        testCase "the lines of the ask are the lines a turn reads" <| fun () ->
            Expect.equal
                (Compaction.ask Attribution.empty (planOf [] covers) []).Lines
                (AgentReading.lines Attribution.empty covers)
                "the account is of the text that it stands in place of"

        testCase "a later ask starts with the accounts in force, oldest first" <| fun () ->
            let earlier =
                [ { Summary = "ada asked for the migration"; After = None; Through = offset 2L; Kind = SealKind.Final }
                  { Summary = "the migration ran"; After = Some (offset 2L); Through = offset 4L; Kind = SealKind.Final } ]
            let lines = (Compaction.ask Attribution.empty (planOf earlier [ person 5L; agent 6L ]) []).Lines
            Expect.equal
                (lines |> List.take 2 |> List.map (fun line -> line.Contains "ada asked for the migration", line.Contains "the migration ran"))
                [ true, false; false, true ]
                "the new account must carry both on, and the later one is correct"

        testCase "the commands of an ask start after the last account that it is written from" <| fun () ->
            let earlier = [ { Summary = "an account"; After = None; Through = offset 2L; Kind = SealKind.Final } ]
            Expect.equal (Compaction.readsAfter (planOf earlier covers)) (Some (offset 2L)) "the account says how the ones before it ended"

        testCase "the note of a compaction is not read by a turn" <| fun () ->
            let note =
                { person 9L with
                    Author = ActorRef.Session
                    Content =
                        ItemContent.Act (
                            Act.ConversationCompacted
                                { MessageId = messageId 9L; After = None; Through = offset 2L; Kind = SealKind.Final; Summary = "an account"; TokensBefore = 24; TokensAfter = 12 }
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
        do! Compactor.compact (policy 20 8) log mint noon None CompactionOccasion.BeforeTurn write envelopes
        return log
    }

let private compactorTests =
    testList "A compaction, run" [
        testCaseAsync "the account that the model wrote is in force after it" <|
            async {
                let! log = compactWith (Some (fun _ -> async { return Ok "<summary>ada asked twice</summary>" }))
                let! state = stateOf log
                Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "ada asked twice" ] "what later turns are sent"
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
                Expect.isEmpty state.Earlier "turns are sent what they were sent before"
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
                do! Compactor.compact (policy 24 8) log mint noon None CompactionOccasion.BeforeTurn (Some write) envelopes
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
        return Compactor.create (policy 20 8) log mint (fun () -> noon) (fun () -> None) (fun () -> background), log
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
        return Compactor.create (tenMinutes 20 8) log mint (fun () -> time.Value) (fun () -> None) (fun () -> Some write), log, write, asks, time
    }

/// A policy with room for everything, where the work ends at the second answer of `logOf`.
let private sealingTwo : CompactionPolicy =
    { policy 1000 8 with
        SealPoints = fun _ -> [ { At = MessageId.create "answer-2" |> expect; Kind = SealKind.Provisional } ] }

/// Start a turn's own compaction and say whether it has answered.
let private beforeTurn (compactor: Compactor.Compactor) (log: EventLog<SessionEvent>) (write: Summarize) =
    async {
        let! envelopes = read log
        let answered = ref false
        Async.StartImmediate (
            async {
                do! compactor.Compact (Some write) envelopes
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
                Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "written while idle" ] "ready before the next person speaks"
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
                Expect.equal (state.Earlier |> List.map (fun e -> e.Summary)) [ "the turn's own" ] "its credential can work where the other did not"
            }

        testCaseAsync "a turn that starts while a stretch is being sealed does not wait for it" <|
            async {
                let write, _ = gated (Ok "an account")
                let! log = logOf 3
                let compactor =
                    Compactor.create sealingTwo log mint (fun () -> noon) (fun () -> None) (fun () -> Some write)
                compactor.TurnChanged false
                let! answered = beforeTurn compactor log (answering "the turn's own")
                Expect.isTrue (compactor.Running () && answered ()) "the conversation is inside its budget, so it can be sent the lines"
            }

        testCaseAsync "the account of a sealed stretch says where the stretch starts" <|
            async {
                let! log = logOf 3
                let! before = read log
                let start = before |> List.item 3 |> fun envelope -> envelope.Offset
                let! _ =
                    log.Append
                        ActorRef.Session
                        (ConversationCompacted
                            { MessageId = messageId 90L
                              After = None
                              Through = start
                              Kind = SealKind.Final
                              Summary = "the first exchange"
                              TokensBefore = 24
                              TokensAfter = 16 })
                let compactor =
                    Compactor.create sealingTwo log mint (fun () -> noon) (fun () -> None) (fun () -> Some (answering "the second exchange"))
                compactor.TurnChanged false
                let! state = stateOf log
                Expect.equal
                    (state.Earlier |> List.map (fun e -> e.Summary, e.After))
                    [ "the first exchange", None; "the second exchange", Some start ]
                    "both stand, and neither covers the other"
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
                do! compactor.Compact (Some write) envelopes
                Expect.equal asks.Value 1 "the turn is sent the conversation as it stands"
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

        testCase "a reply beside an account is shorter than an item may be" <| fun () ->
            Expect.isTrue
                ((AgentReading.reply Attribution.empty long).Length < AgentReading.ReplyChars + 400)
                "enough to say what a person answered"

        testCase "an item is not cut where the mark would be longer than what it leaves out" <| fun () ->
            let nearly = item 42L (PeerRef ada) (String.replicate AgentReading.ReplyChars "x")
            Expect.equal (AgentReading.reply Attribution.empty nearly) (AgentReading.whole Attribution.empty nearly) "a cut that saves nothing"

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
        do! Compactor.compact (policy 20 8) log mint noon None CompactionOccasion.BeforeTurn (Some write) envelopes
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
            let lines = (Compaction.ask Attribution.empty (planOf [] covers) [ offset 2L, "[work] agent ran: npm test (exit 1)" ]).Lines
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
              Planning = false; Tasks = Yession.Domain.Tasks.TaskList.empty }).Turn
    let first : EarlierConversation = { Summary = "ada asked for the migration"; After = None; Through = offset 2L; Kind = SealKind.Final }
    let second : EarlierConversation = { Summary = "the migration ran"; After = Some (offset 2L); Through = offset 4L; Kind = SealKind.Final }
    let alone (account: EarlierConversation) : EarlierPart =
        { Account = account; Words = []; WordsLeftOut = 0; Replies = []; RepliesLeftOut = 0 }
    let withAccount = turnOf { Earlier = [ alone first ]; Recent = [ asked ] }
    let withTwo = turnOf { Earlier = [ alone first; alone second ]; Recent = [ asked ] }
    let request = item 1L (PeerRef ada) "Run the migration, and never touch db-9."
    let withWords = turnOf { Earlier = [ { alone first with Words = [ request ] } ]; Recent = [ asked ] }
    testList "What a turn is told of a compacted conversation" [
        testCase "a turn is told the account" <| fun () ->
            Expect.stringContains withAccount "ada asked for the migration" "in place of the lines that it covers"

        testCase "a turn is told that the account is a record and not a request" <| fun () ->
            Expect.stringContains withAccount Prompting.earlierNote "an agent that reads a request in it would do the work again"

        // An account can say that a thing is not done, and a message after it that it is.
        testCase "a turn is told that what came after the account is correct where they do not agree" <| fun () ->
            Expect.stringContains withAccount Prompting.laterNote "an agent that goes by the account would do the work again"

        testCase "the account comes before the lines after it" <| fun () ->
            Expect.isTrue
                (withAccount.IndexOf "ada asked for the migration" < withAccount.IndexOf (AgentReading.line Attribution.empty asked))
                "the order that it happened in"

        testCase "a turn is told how to read what the account stands in place of" <| fun () ->
            Expect.stringContains withAccount AgentTools.ToolName.ReadConversation "the words are still in the record"

        testCase "a turn is told every account, in the order that it happened" <| fun () ->
            let first, second = withTwo.IndexOf first.Summary, withTwo.IndexOf second.Summary
            Expect.isTrue (first >= 0 && first < second) "the older one first"

        // One says that a thing is not done, and the next one that it is.
        testCase "a turn with several accounts is told which one is correct where they do not agree" <| fun () ->
            Expect.stringContains withTwo Prompting.partsNote "the later one"

        testCase "a turn with one account is told nothing about parts" <| fun () ->
            Expect.isFalse (withAccount.Contains Prompting.partsNote) "there is one part"

        testCase "a turn is told what a person said, under the account that covers it" <| fun () ->
            let account, words, after =
                withWords.IndexOf first.Summary,
                withWords.IndexOf (AgentReading.line Attribution.empty request),
                withWords.IndexOf (AgentReading.line Attribution.empty asked)
            Expect.isTrue (account >= 0 && account < words && words < after) "the account, the words, and then what came after"

        testCase "a turn is told that the words of people beside an account are not new requests" <| fun () ->
            Expect.stringContains withWords Prompting.wordsNote "an agent that reads them as new would do the work again"

        testCase "a turn is told nothing about the words of people where there are none" <| fun () ->
            Expect.isFalse (withAccount.Contains Prompting.wordsNote) "there is nothing to explain"

        testCase "a turn is told how many of the words are left out, and how to read them" <| fun () ->
            let turn = turnOf { Earlier = [ { alone first with Words = [ request ]; WordsLeftOut = 7 } ]; Recent = [ asked ] }
            Expect.stringContains
                turn
                $"[The oldest 7 of the messages and answers of people in this part are not here. To read them, use {AgentTools.ToolName.ReadConversation}.]"
                "what is missing must not look like what was never said"

        testCase "a turn is told how many of its replies are left out" <| fun () ->
            let turn = turnOf { Earlier = [ { alone first with Words = [ request ]; RepliesLeftOut = 3 } ]; Recent = [ asked ] }
            Expect.stringContains turn "[The oldest 3 of your replies in this part are not here." "or a message looks like one that nobody answered"

        testCase "a turn with no account is told nothing about one" <| fun () ->
            Expect.isFalse ((turnOf (AgentConversation.ofItems [ asked ])).Contains Prompting.earlierNote) "there is no summary to explain"
    ]

let tests =
    testList "Conversation compaction" [
        planTests
        windowTests
        readsTests
        productTests
        sealTests
        sealPointTests
        waitTests
        stateTests
        wordsTests
        repliesTests
        shapedTests
        askTests
        foldTests
        compactorTests
        sessionTests
        recordTests
        longItemTests
        commandTests
        promptTests
    ]
