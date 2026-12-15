namespace Yession.App

/// A command of ours on its way into a read model that arrives SEPARATELY.
///
/// The settings drawer's panels are CQRS with the seam left implicit. A panel posts a
/// command; the Manager answers "accepted" as soon as it has stored the credential; the
/// status the panel RENDERS arrives later, off a stream that walks back through a decrypt
/// per credential before it says anything. The panel used to take the command's 200 for the
/// answer, probe the query once, and render whatever that probe happened to catch — so
/// which answer it got was a race, and losing it was permanent, because nothing asked
/// again. That is the whole fault, and it is not the transport's to fix: eventual
/// consistency is the design, and a reader that assumes otherwise is the bug.
///
/// So the gap is a STATE. `Awaiting` says a command of ours is on its way into the query
/// and names the fact that will end the wait; everything else on the panel keeps rendering
/// the last thing the query actually said.
///
/// Deliberately not optimistic: nothing here fabricates an answer, so nothing has to be
/// rolled back. A fabricated connection row would have to state a `Kind` and a health only
/// the Manager knows, and then be unwound when the real one disagreed. "What is true, plus
/// what is in flight" is the same immediate feedback with none of the lying.
///
/// The expectation is DATA, and the rule that reads it is a PARAMETER of `observed` rather
/// than a field. A closure in the model would make the model incomparable and a red test
/// unable to print what the panel was waiting for; and a rule that travels beside the state
/// instead of inside the fold is a rule every caller has to remember to apply.
[<RequireQualifiedAccess>]
type Pending<'expect> =
    /// Nothing of ours in flight — the query's answer is the whole truth.
    | Ready
    /// Sent; the command has not answered yet. It carries what the command will wait for,
    /// when it will wait for anything, so the panel can say WHICH row is on its way from the
    /// press and not only from the answer.
    | Sending of expect: 'expect option
    /// Accepted, and the query has not shown it yet. `Since` is when it was accepted, so
    /// the wait can END rather than hang (`waited`). Made only by `accepted`, which reads
    /// what the query has ALREADY said: the status frame and the command's answer travel
    /// separately, and a frame that won that race is not one to wait for again.
    | Awaiting of expect: 'expect * since: int64
    /// Accepted, and the query is late with it. Not a refusal — the write was stored — and
    /// not an ending either: a frame that arrives late still ends the wait (`observed`).
    /// The row it is about says so, in words for a person (`Dom.Text.overdue`).
    | Overdue of expect: 'expect
    /// Refused, by the command itself. Never by the clock: a wait that ran out is `Overdue`.
    | Refused of reason: string

/// How a wait a row can name stands.
[<RequireQualifiedAccess>]
type Waiting =
    /// On its way: sent, or accepted and inside its deadline.
    | Working
    /// Accepted, and the query is late with it (`Pending.Overdue`).
    | Late

module Pending =

    /// How long a wait may stand before it is reported instead of held. Generous next to
    /// what it covers (a status frame is milliseconds behind the command that moved it) and
    /// short next to anybody's patience for a spinner that will never stop.
    [<Literal>]
    let deadlineMillis = 10_000L

    /// The command was accepted. Whether there is anything left to wait for is the query's
    /// to say, and it may have said so already: the frame showing the write can reach this
    /// client BEFORE the answer to the command that made it. Waiting from here for a frame
    /// that has been and gone is the wait nothing ends, so the latest thing the query said
    /// is read first, and the wait starts only when that is not yet the answer.
    let accepted
        (landed: 'expect -> 'fact -> bool)
        (expect: 'expect)
        (at: int64)
        (latest: 'fact option)
        : Pending<'expect> =
        match latest with
        | Some fact when landed expect fact -> Pending.Ready
        | Some _
        | None -> Pending.Awaiting (expect, at)

    /// The query spoke. A wait ends when what it said is what the command was waiting for,
    /// and otherwise STANDS: a status that has not caught up yet is not a status that
    /// refused, and treating the two the same is the fault this type exists to stop. A late
    /// wait ends the same way, because late is all it was.
    let observed (landed: 'expect -> 'fact -> bool) (fact: 'fact) (pending: Pending<'expect>) : Pending<'expect> =
        match pending with
        | Pending.Awaiting (expect, _)
        | Pending.Overdue expect when landed expect fact -> Pending.Ready
        | pending -> pending

    /// The clock moved.
    let waited (now: int64) (pending: Pending<'expect>) : Pending<'expect> =
        match pending with
        | Pending.Awaiting (expect, since) when now - since >= deadlineMillis -> Pending.Overdue expect
        | pending -> pending

    /// When the wait that is still inside its deadline began, if one is: what the clock
    /// that ends it is armed from (`ClientModel.timers`).
    let since (pending: Pending<'expect>) : int64 option =
        match pending with
        | Pending.Awaiting (_, since) -> Some since
        | Pending.Ready
        | Pending.Sending _
        | Pending.Overdue _
        | Pending.Refused _ -> None

    /// Is something of ours in flight? A panel with a command on the way shows it working
    /// rather than offering the controls that would send a second one.
    let inFlight (pending: Pending<'expect>) : bool =
        match pending with
        | Pending.Sending _
        | Pending.Awaiting _ -> true
        | Pending.Ready
        | Pending.Overdue _
        | Pending.Refused _ -> false

    /// Why the last command failed, when one did.
    let refusal (pending: Pending<'expect>) : string option =
        match pending with
        | Pending.Refused reason -> Some reason
        | Pending.Ready
        | Pending.Sending _
        | Pending.Awaiting _
        | Pending.Overdue _ -> None

    /// What the panel is waiting to see, and how that wait stands — the half of `Pending`
    /// a ROW can wear, because it names the row. A command that waits for nothing (a
    /// sign-in begun, an offline choice) has no row to say it on.
    let waitingFor (pending: Pending<'expect>) : ('expect * Waiting) option =
        match pending with
        | Pending.Sending (Some expect)
        | Pending.Awaiting (expect, _) -> Some (expect, Waiting.Working)
        | Pending.Overdue expect -> Some (expect, Waiting.Late)
        | Pending.Sending None
        | Pending.Ready
        | Pending.Refused _ -> None
