namespace Yession.Domain.Chat

open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Prs

// When the session compacts its conversation: the compaction's POLICY, and only that.
// `Compaction` is the mechanism it is handed to (what an account covers, what a turn is sent,
// what a model is asked), and none of that is decided here. A different answer to when the
// session compacts, or where, is an edit to this file and to nothing else.

/// The compaction policy that this product runs.
///
/// It has the shape of `AutoChapters`, and it shares nothing with it. Both read what became of
/// a pull request today, each with its own rule for it. Where a chapter opens is
/// a question about a person who reads the conversation. When to compact is a question about
/// what a turn is sent. The two can change apart.
module AutoCompaction =

    /// What an estimated token (`TokenEstimate`) is in tokens as the provider counts them.
    /// Measured on the long sessions of one machine: the text of a session is paths, code and
    /// markdown, and it costs about 1.7 times what four characters to a token says.
    let private perEstimate = 1.7

    /// An amount as the provider counts it, in the estimate that the session measures in.
    let private estimated (tokens: float) : int = int (tokens / perEstimate)

    /// The smallest window of the models that a turn can run on. It stands for a window that
    /// no turn has reported yet: a budget that is too small costs one early compaction, and
    /// one that is too large costs a turn that does not fit.
    let [<Literal>] private SmallestWindow = 200000

    /// How much of the window the conversation may take. The other half is for the system
    /// prompt, the tools and the work of the turn itself: a long turn reads and writes some
    /// hundred thousand tokens of its own.
    let [<Literal>] private Share = 0.5

    /// A budget that follows the window, so that a model with a large window is not made to
    /// work from an account of a conversation that it could have been sent whole.
    let private budget (window: int option) : int =
        estimated (Share * float (window |> Option.defaultValue SmallestWindow))

    /// The most that one account is asked to cover. The account is written by a model with a
    /// window of its own, and what it reads must fit there: 0.6 of the smallest window. The
    /// rest of that window is for the commands of the stretch, which are read with it and are
    /// not in this measure, and for the account itself. The rest of a longer conversation
    /// waits for the compaction after.
    let private reads : int = estimated (0.6 * float SmallestWindow)

    /// The wait after compactions that failed one after another.
    ///
    /// After one failure there is no wait. The next occasion tries again, and it can be on
    /// a different credential: the session's own writer failed, and the turn that starts
    /// next has its own.
    ///
    /// After two in a row, the cause is not one request. The wait is 5 minutes, and each
    /// failure after that doubles it, to 4 hours at most. A turn that starts in the wait is
    /// sent the conversation as it stands, which is what a failed compaction leaves it with,
    /// and it does not wait for a model first. With no wait, a session whose provider refused
    /// every account asked for one at each start and each end of a turn: ten failures on the
    /// record in 25 minutes.
    let private retryAfter (failures: int) : System.TimeSpan =
        if failures < 2 then System.TimeSpan.Zero
        else System.TimeSpan.FromMinutes (min 240.0 (5.0 * (2.0 ** float (failures - 2))))

    /// The least that a seal covers. On two long sessions of one machine, replayed by size, a
    /// seal at every point wrote from 3 to 10 times as many accounts as this does, and it took
    /// about 2,000 tokens off what the median turn was sent.
    let [<Literal>] private SealsOver = 8000

    /// What an act says of a pull request that matters here.
    [<RequireQualifiedAccess>]
    type private Step =
        | Opened of PrRef
        /// The session will hear what comes of it, and it is open.
        | Followed of PrRef
        /// It landed, or somebody closed it.
        | Settled of PrRef
        /// The session stopped watching it and will not hear what comes of it.
        | Dropped of PrRef

    let rec private stepOf (act: Act) : Step option =
        match act with
        | Act.Noticed (_, inner) -> stepOf inner
        | Act.PrCreated p -> Some (Step.Opened p.Pr)
        | Act.PrWatched p when (PrWatched.initial p).State = PrOpen -> Some (Step.Followed (PrWatched.pr p))
        | Act.PrUnwatched p -> Some (Step.Dropped p.Pr)
        | Act.PrTransitioned p ->
            match p.Transition with
            | PrTransition.Merged
            | PrTransition.Closed -> Some (Step.Settled p.Pr)
            | PrTransition.Reopened -> Some (Step.Followed p.Pr)
            | _ -> None
        | _ -> None

    let private actOf (item: ConversationItem) : Act option =
        match item.Content with
        | ItemContent.Act act -> Some act
        | ItemContent.Message _
        | ItemContent.Stopped _ -> None

    /// The work of a pull request ends twice.
    ///
    /// First when the session OPENS it with no other in flight. The work that led to it is done
    /// and is described, and what comes next is a wait: for the checks, for a review, for the
    /// merge. That seal is provisional, because the wait can end in more work.
    ///
    /// Then when it is merged or closed, and no other is in flight. Nothing will change it now,
    /// so that seal is final, and it tells the work as it came out.
    ///
    /// With two in flight, the session works on both by turns. The work between two openings
    /// is then a part of each, and an account of it would close neither. So there is no seal
    /// point while more than one is in flight, an opening beside another is not one, and what
    /// was made side by side is sealed when the last of them has settled.
    ///
    /// In flight is a pull request that this session opened, that is open, and that the
    /// session watches. One that nobody watches has no end in the log, so to count it would
    /// be to seal nothing for the rest of the session. And one that somebody else opened is
    /// not work that this conversation holds.
    let private sealPoints (items: ConversationItem list) : SealPoint list =
        let _, inFlight, points =
            items
            |> List.fold
                (fun (own, inFlight, points) item ->
                    let alone (others: Set<PrRef>) (kind: SealKind) =
                        if Set.isEmpty others then { SealPoint.At = item.MessageId; SealPoint.Kind = kind } :: points
                        else points
                    match actOf item |> Option.bind stepOf with
                    | Some (Step.Opened pr) -> Set.add pr own, inFlight, alone inFlight SealKind.Provisional
                    | Some (Step.Followed pr) when Set.contains pr own -> own, Set.add pr inFlight, points
                    | Some (Step.Settled pr) when Set.contains pr own ->
                        let others = Set.remove pr inFlight
                        own, others, alone others SealKind.Final
                    | Some (Step.Dropped pr) -> own, Set.remove pr inFlight, points
                    | Some (Step.Followed _)
                    | Some (Step.Settled _)
                    | None -> own, inFlight, points)
                (Set.empty, Set.empty, [])
        if Set.count inFlight > 1 then [] else List.rev points

    /// A cut falls before something that a PERSON said. What a turn is sent then starts with
    /// a person's words and holds each exchange whole: the request, the work and the answer.
    let policy : CompactionPolicy =
        { CompactionPolicy.Budget = budget
          CompactionPolicy.Keep = 10000
          CompactionPolicy.Reads = reads
          CompactionPolicy.CutsBefore = fun _ item -> ConversationItem.personal item
          CompactionPolicy.SealPoints = sealPoints
          CompactionPolicy.SealsOver = SealsOver
          CompactionPolicy.RetryAfter = retryAfter }
