module Yession.Host.PrWatches

// Watching a pull request, with nothing in it that names a forge. The Domain says what a
// pull request IS (`PrFacts.fs`) and what its movement MEANS (`PrWatches.fs`); this says
// how a session keeps looking: the cadence, the ETag bookkeeping, the in-flight guard, the
// verbs that start and stop a watch, and the query all of it reads back through.
//
// The whole provider surface is six functions — `FetchPr`, one look; `OpenPr`, one
// pull request opened; `ReadyPr`, a draft of one undrafted; `DraftPr`, one drafted again;
// `MergePr`, one merged or set to merge; `UnmergePr`, that taken back — plus a `provider` label the error copy is
// written around, because "github rejected this credential" is a sentence a person has to
// read and "the provider rejected this credential" is not. A second forge is a second
// `fetchOver`, `openOver`, `readyOver`, `draftOver`, `mergeOver`, `unmergeOver` and hook filter
// (`GitHubPrs.fs` is the first), and nothing in this file changes to admit it.
//
// Polling, not webhooks, and that is a decision rather than a stopgap: a repo webhook
// needs admin on every repo somebody wants watched, and inbound delivery needs a
// deployment the provider can reach — which the loopback default is not. A settled watch
// costs two conditional GETs that both answer 304, which is free (GitHub does not count
// one against the rate limit), plus, while it is open, one GraphQL query for its way in,
// which is not — and it works in every deployment shape there is. `FetchPr`
// is where a future push transport plugs in without anything downstream noticing.

open System
open Yession.Domain
open Yession.Domain.Prs
open Yession.Domain.Tools
open Yession.Domain.Standings

/// The ETags a watch carries between polls, one per endpoint. The checks ETag is
/// implicitly per head commit: its URL names the sha, so a push moves the URL and the
/// stale ETag simply never matches.
type PrEtags = { Pr : string; Checks : string }

module PrEtags =
    let none : PrEtags = { Pr = ""; Checks = "" }

/// Why a call to the provider produced nothing, folded to what a caller acts on. Shared by
/// the look and by opening one: a dead credential, an invisible repo, a spent budget and a
/// network that is not there are the same four facts whichever endpoint met them, and two
/// classifications of them would be two vocabularies for one dead credential.
type PrFetchFailure =
    /// The credential is dead: the one failure that is news to the broker.
    | PrUnauthorized
    /// Gone, or a credential that cannot see it — a provider cannot tell those apart,
    /// which is why this is one case and the message says so.
    | PrNotFound
    /// Rate limited BY THE PROVIDER, with the epoch second it says the window resets at,
    /// when it said one, and what it said — status, what is left, a secondary limit — so a
    /// refusal kept in the log says which limit it was, not only that there was one.
    ///
    /// `int64`, like `WatchEntry.DueAtEpoch` beside it and unlike what this used to be: an
    /// `int` cannot hold a unix second past January 2038, so the header carrying one parsed
    /// as nothing and the hold fell back to a fixed window — a rate-limit reading that
    /// stops being read, silently, on a date already inside some certificates' lifetimes.
    | PrRateLimited of resetEpoch: int64 option * said: string
    /// Held back by THIS SESSION, until the epoch second the window turns: its reading of
    /// the credential's budget is down to what is kept for a person. Nothing was asked, so
    /// it is not `PrRateLimited` — reported as one, a local hold read as the provider's.
    | PrHeld of untilEpoch: int64
    /// Seen and refused: the credential works, and is not allowed to do this — a scope it
    /// lacks, an App not granted the repo. No wait changes it, which is why it is not
    /// `PrRateLimited`, and no sign-in fixes it the way a dead one's does.
    | PrForbidden
    /// The provider answered, and this session could not read what it said — a 2xx whose
    /// body did not decode, or an identifier in it this session cannot hold. Not
    /// `PrUnreachable`: the request went and the reply came back, so "could not be reached"
    /// sends a person to look at their network for a fault that is in the payload.
    | PrUnreadable of string
    | PrUnreachable of string

type PrFetchOutcome =
    | PrChanged of PrSnapshot * PrEtags
    /// Nothing the look read has moved — nothing to fold, nothing to say.
    | PrUnchanged
    | PrFetchFailed of PrFetchFailure

/// THE SEAM: one look at one pull request, with whatever credential the caller resolved
/// and whatever it last knew — the ETags to ask conditionally with, and the snapshot they
/// were taken alongside. Both, because the two halves of a look move independently: the
/// snapshot is what fills in the half that answered 304.
///
/// The poller, the watch verb and every test hold this signature, so replacing polling
/// with a pushed stream later replaces an implementation rather than a design.
type FetchPr = string option -> PrRef -> PrEtags -> PrSnapshot option -> Async<PrFetchOutcome>

/// What came of asking the provider to open one.
type PrOpenOutcome =
    /// It exists now, under the number the provider gave it.
    | PrOpened of PrRef
    /// One was already open from this head onto this base, so nothing was created — the
    /// `add_repo` rule, and what makes this verb safe to call twice: a repeated ask is a
    /// question, and the number is the answer to it.
    | PrAlreadyOpen of PrRef
    /// The provider read the draft and would not open it — no commits between the branches,
    /// a head branch it cannot find. It carries what the provider SAID, because that sentence
    /// is the diagnosis and nothing this side could reconstruct it.
    | PrOpenRefused of string
    | PrOpenFailed of PrFetchFailure

/// THE SEAM for opening one, beside `FetchPr` and for the same reason: the credential the
/// caller resolved, the draft, one answer, and no forge named anywhere above it.
type OpenPr = string option -> PrDraft -> Async<PrOpenOutcome>

/// What came of asking the provider to merge one. ONE verb, three ways it can go, because
/// "merge this" is one intent whose mechanism the provider decides: a pull request whose
/// checks are still running is ARMED to merge when they pass; one already mergeable goes
/// straight in, or into the merge queue where the base branch has one.
type PrMergeOutcome =
    /// Auto merge is armed: the provider merges it when its checks pass and nothing else
    /// stands in the way. What a watch reports as `armed`.
    | PrMergeArmed of PrRef
    /// Mergeable now and the base branch has a merge queue, so it went into the queue.
    | PrMergeQueued of PrRef
    /// Mergeable now on a branch with no queue, so it is merged.
    | PrMergedNow of PrRef
    /// Nothing was done because nothing needed doing: auto merge was already armed, or it
    /// already sits in the queue, or it is already merged — the `add_repo` rule, so a
    /// repeated ask is a question and its answer is the state.
    | PrMergeUnneeded of PrRef * already: string
    /// It is a draft, and a draft does not merge. Its own case rather than the provider's
    /// refusal passed through, because the provider's sentence ("Pull request is in draft")
    /// names the state and not the way out — and the way out is a tool the agent HAS. Read
    /// as prose, it sent an agent to ask a person for a click seven times over three hours.
    | PrMergeIsDraft of PrRef
    /// The provider read the request and would not do it — the branch does not allow auto
    /// merge, the pull request is closed, a review is required. What it SAID, because
    /// that sentence is the diagnosis.
    | PrMergeRefused of string
    | PrMergeFailed of PrFetchFailure

/// THE SEAM for merging one, beside `OpenPr`: the credential the caller resolved, the pull
/// request, one answer.
type MergePr = string option -> PrRef -> PrMergeMethod -> Async<PrMergeOutcome>

/// What came of taking one back off its way in — `PrMergeOutcome` undone. A watch on it
/// then reports `stalled`, which is the same fact whoever caused it: on its way in, and no
/// longer.
type PrUnmergeOutcome =
    /// Auto merge was armed and is not now.
    | PrMergeDisarmed of PrRef
    /// It sat in the merge queue and does not now.
    | PrMergeDequeued of PrRef
    /// Nothing was on its way in to take back — never armed, or already merged.
    | PrUnmergeUnneeded of PrRef * already: string
    | PrUnmergeRefused of string
    | PrUnmergeFailed of PrFetchFailure

/// THE SEAM for taking one back, beside `MergePr`.
type UnmergePr = string option -> PrRef -> Async<PrUnmergeOutcome>

/// What came of marking a draft ready for review — `OpenPr`'s draft flag undone.
type PrReadyOutcome =
    | PrMarkedReady of PrRef
    /// Nothing was done: it was never a draft, or it has merged. The `add_repo` rule.
    | PrReadyUnneeded of PrRef * already: string
    | PrReadyRefused of string
    | PrReadyFailed of PrFetchFailure

/// THE SEAM for undrafting one, beside `MergePr`: what a draft needs before it can merge.
type ReadyPr = string option -> PrRef -> Async<PrReadyOutcome>

/// What came of turning one back into a draft — `PrReadyOutcome` the other way.
type PrDraftOutcome =
    | PrMarkedDraft of PrRef
    /// Nothing was done: it is a draft already, or it has merged. The `add_repo` rule.
    | PrDraftUnneeded of PrRef * already: string
    /// It is on its way in — auto merge armed, or in the merge queue — and it is left
    /// there. Drafting one would take it off its way in as a side effect nobody asked for
    /// by name; taking it back is `UnmergePr`'s act, and a separate one on the timeline.
    | PrDraftOnItsWayIn of PrRef * how: string
    | PrDraftRefused of string
    | PrDraftFailed of PrFetchFailure

/// THE SEAM for drafting one again, beside `ReadyPr`.
type DraftPr = string option -> PrRef -> Async<PrDraftOutcome>

/// One pull request as a listing found it — any of a repo's, watched or not. The provider's
/// own vocabulary (GitHub's `mergeStateStatus`, its queue) is already reduced to the facts
/// here, so the sentence below is written once for every forge.
type PrListed =
    { Pr : PrRef
      Title : string
      /// Whose it is, by the provider's handle; `None` for an account that no longer exists.
      Author : string option
      Head : string
      Base : string
      State : PrState
      Draft : bool
      Checks : ChecksRollup
      /// The same three-valued fact `PrSnapshot.Mergeable` is: `None` is not computed yet.
      Mergeable : bool option
      /// On its way in without anybody further, and how — "in the merge queue", "armed to
      /// merge when its checks pass" — or `None`.
      OnItsWayIn : string option }

/// THE SEAM for listing a repo's pull requests: the credential, the repo, which ones.
type ListPrs = string option -> RepoRef -> PrQuery -> Async<Result<PrListed list, PrFetchFailure>>

/// A listing as the agent reads it: a line saying what was asked and how much came back,
/// then one line per pull request. Pure, and here rather than in the verb, so the sentence
/// is testable without a provider.
let renderListing (repo: RepoRef) (query: PrQuery) (rows: PrListed list) : string =
    let which =
        match PrQuery.state query with
        | PrListState.Open -> "open "
        | PrListState.Closed -> "closed "
        | PrListState.Merged -> "merged "
        | PrListState.All -> ""
    let from = PrQuery.head query |> Option.map (sprintf " from %s") |> Option.defaultValue ""
    let line (row: PrListed) =
        let facts =
            [ yield PrState.describe row.State
              if row.Draft then yield "draft"
              if row.State = PrOpen then
                  yield ChecksRollup.describe row.Checks
                  if row.Mergeable = Some false then yield "conflicted"
                  match row.OnItsWayIn with
                  | Some how -> yield how
                  | None -> () ]
        sprintf
            "%s %s (%s -> %s%s): %s"
            (PrRef.render row.Pr)
            row.Title
            row.Head
            row.Base
            (row.Author |> Option.map (sprintf ", by %s") |> Option.defaultValue "")
            (String.concat ", " facts)
    match rows with
    | [] -> sprintf "no %spull requests on %s%s" which (RepoRef.value repo) from
    | rows ->
        let count = List.length rows
        let header =
            sprintf
                "%d %spull request%s on %s%s, most recently updated first%s"
                count
                which
                (if count = 1 then "" else "s")
                (RepoRef.value repo)
                from
                // A full page may not be all of them, and a reader that assumes it is has
                // been told less than it thinks. Said, with the two ways to see the rest.
                (if count = PrQuery.limit query then ". There are possibly more. To see them, narrow with head or raise limit" else "")
        String.concat "\n" (header :: List.map line rows)

// --- the poller --------------------------------------------------------------------------

/// One watched pull request as the `pull_requests` query reports it.
type PrWatchRow =
    { Pr : PrRef
      Watcher : Principal
      Snapshot : PrSnapshot option
      /// The durable baseline. Carried because `stalled` is a fact about HISTORY — a
      /// snapshot alone can only say whether a pull request is on its way in right now, never
      /// whether it used to be.
      Known : PrKnown
      /// When it last became what it is — see `PrWatch.Since`.
      Since : DateTimeOffset
      /// Has a delivery ever reached this watch?
      Pushed : bool
      /// `None` while the last look worked; the reason otherwise, so a query reader
      /// learns what is wrong rather than seeing a row that silently stopped moving.
      Health : string option }

/// How often a session re-asks the provider about a pull request it watches — and it
/// depends on what the last look found, because the two waits are not the same wait.
///
/// A watch whose checks are PENDING is the one somebody is sitting in front of: a suite is
/// in flight and about to say something, and fifteen seconds is the difference between
/// noticing and having moved on. Everything else — settled green, settled red, merged,
/// closed, or a look that failed — waits the full minute, which is what the original sixty
/// was chosen against: CI finishing, or a merge landing, and nobody acts on either sooner.
///
/// The ledger. A settled watch is two conditional requests that both answer 304, and GitHub
/// does not count a 304 against the primary rate limit — so that much is free at any
/// interval. An OPEN one also asks GraphQL where it is on its way in (auto merge and the
/// merge queue have no REST), which has no conditional form: one point a look, sixty an
/// hour at the settled cadence, out of a separate five thousand. A pending watch spends more: its checks
/// endpoint really is moving, so it spends four polls a minute out of five thousand an
/// hour. That puts the practical ceiling around ten pull requests with live suites at once
/// per credential, and it is the reason a pushed transport is worth having rather than
/// simply lowering this number again.
let PendingIntervalMs = 15000
let SettledIntervalMs = 60000

/// The driver's tick: the shorter of the two, so a watch is polled within one tick of
/// falling due at either cadence. WHICH watches are due is decided per entry — a tick is
/// an opportunity to poll, not a poll.
///
/// No jitter, and one tick's watches are polled in sequence rather than at once. A single
/// session watching a handful of pull requests is not a thundering herd, and a slow
/// request delaying the next watch is the backpressure worth having — the same argument
/// `McpClient.PollInterval` makes.
let TickInterval = System.TimeSpan.FromMilliseconds (float PendingIntervalMs)

/// Every pull request this session watches, and what it last learned about them.
///
/// Qualified for `Watches.Watchers`' reason: the engine's face and this one carry the
/// same four labels, and a bare construction would pick between them by declaration
/// order.
[<RequireQualifiedAccess>]
type PrWatchers =
    { /// Reconcile against the projection — at boot, and after every watch or unwatch.
      /// An unchanged entry keeps its ETags and its last snapshot (the `McpConnections`
      /// rule), so reconciling costs nothing and re-watching does not re-fetch.
      Apply : PrWatch list -> unit
      /// One tick over every watch. `true` when anything the query shows moved, so a
      /// caller knows to invalidate and nothing redraws on a quiet tick.
      ///
      /// Transitions are appended HERE rather than handed back, because a driver that
      /// could forget to append them is a driver that eventually does — and the baseline
      /// this compares against is only durable if what advanced it was recorded.
      Poll : unit -> Async<bool>
      /// Look at every watch on this repo NOW, whatever its cadence said — what a pushed
      /// delivery does. It never overrides the PROVIDER's hold: a provider naming the moment
      /// it will answer again is not something a push knows better than.
      ///
      /// A delivery is a poke rather than a payload: it says look, not what to think. So
      /// the ETags, the baseline, the transition detection and the wake stay the one path
      /// they were, and a delivery that never arrives costs an interval rather than a fact.
      Poke : RepoRef -> Async<bool>
      Rows : unit -> PrWatchRow list }

module PrWatchers =

    /// A session watching nothing, and the composition default. Not an error state: a
    /// session with no watches is the ordinary session.
    let none : PrWatchers =
        { Apply = fun _ -> ()
          Poll = fun () -> async { return false }
          Poke = fun _ -> async { return false }
          Rows = fun () -> [] }

/// Build the poller.
///
/// `record` is how a transition becomes durable, and `readability` how a watch that stops
/// (or starts again) being readable does; `resolveToken` answers with the
/// credential of whoever's watch this is (the per-operation rule every other GitHub verb
/// follows); `onUnauthorized` is the broker's rejection path, so a dead credential is
/// reported by whoever spent it.
let create
    (provider: string)
    (now: unit -> DateTimeOffset)
    (fetch: FetchPr)
    (resolveToken: CredentialFor -> Async<string option>)
    (onUnauthorized: CredentialFor -> Async<unit>)
    (record: Principal -> PrRef -> PrSnapshot -> PrTransition list -> Async<unit>)
    (readability: Principal -> PrRef -> string option -> Async<unit>)
    : PrWatchers =

    /// What a failed look says, and whether the provider said when to come back. The
    /// provider naming a reset beats any backoff invented here; a rate limit that named none
    /// waits a window's worth. The rest set no hold: the next look is the ordinary cadence's,
    /// and a reply this session cannot read is the provider working and us not understanding
    /// it, which no wait fixes.
    let refusal (nowEpoch: int64) (failure: PrFetchFailure) : Watches.Refusal =
        // When a hold ends, said to the minute: the same within a window, so a refusal that
        // repeats each look is one sentence, and one durable change, rather than one a look.
        let until (epoch: int64 option) =
            match epoch with
            | Some at ->
                let utc = DateTimeOffset.FromUnixTimeSeconds at
                sprintf " until %02d:%02dZ" utc.Hour utc.Minute
            | None -> " for the window to reset"
        let health =
            match failure with
            | PrUnauthorized -> sprintf "%s rejected this credential" provider
            | PrNotFound ->
                sprintf "%s cannot see this pull request. It may be gone, or the credential cannot reach it" provider
            | PrRateLimited (reset, said) -> sprintf "rate limited by %s (%s). The session waits%s" provider said (until reset)
            | PrHeld at -> sprintf "held back by this session. Its reading of the %s budget is down to what is kept for people. The session waits%s" provider (until (Some at))
            | PrForbidden -> sprintf "%s does not let this credential read this pull request" provider
            | PrUnreadable reason -> sprintf "%s answered with something this session could not read: %s" provider reason
            | PrUnreachable reason -> reason
        { Health = health
          HoldUntilEpoch =
            match failure with
            | PrRateLimited (reset, _) -> Some (defaultArg reset (nowEpoch + 900L))
            | PrHeld at -> Some at
            | PrUnauthorized | PrNotFound | PrForbidden | PrUnreadable _ | PrUnreachable _ -> None
          CredentialRejected = (failure = PrUnauthorized) }

    /// A pull request as a kind of watch: GitHub's look, the transitions its facts define,
    /// and the two cadences above.
    let kind : Watches.Kind<PrRef, PrSnapshot, PrKnown, PrEtags, PrTransition> =
        { Look =
            fun token pr etags last nowEpoch ->
                async {
                    match! fetch token pr etags last with
                    | PrChanged (snapshot, etags) -> return Watches.Read (snapshot, etags)
                    | PrUnchanged -> return Watches.Unmoved
                    | PrFetchFailed failure -> return Watches.Refused (refusal nowEpoch failure)
                }
          Detect = PrTransitions.detect
          Advance = PrTransitions.advance
          // A watch whose checks are pending is the one somebody is waiting on; everything
          // else — settled, merged, closed, or a look that failed — waits the full minute, so
          // a watch that cannot be read does not hammer at the fast cadence.
          DueIn =
            fun reading ->
                match reading |> Option.map (fun s -> s.Checks) with
                | Some ChecksPending -> int64 PendingIntervalMs / 1000L
                | _ -> int64 SettledIntervalMs / 1000L
          NoCursor = PrEtags.none
          Readability = readability
          Record = record }

    let watchers = Watches.create now resolveToken onUnauthorized kind

    { Apply =
        fun watches ->
            watchers.Apply (watches |> List.map (fun w -> { Watches.Watch.Key = w.Pr; Watches.Watch.Watcher = w.Watcher; Watches.Watch.Known = w.Known; Watches.Watch.Since = w.Since }))
      Poll = watchers.Poll
      Poke = fun repo -> watchers.Poke (fun pr -> pr.Repo = repo)
      Rows =
        fun () ->
            watchers.Rows ()
            |> List.map (fun row ->
                { Pr = row.Key
                  Watcher = row.Watcher
                  Snapshot = row.Snapshot
                  Known = row.Known
                  Since = row.Since
                  Pushed = row.Pushed
                  Health = row.Health }) }

// --- the watch verbs ----------------------------------------------------------------------

/// This session's pull request verbs. All three are ACTS: they change what the session does
/// from now on, or what exists at the provider; they are attributed, and they read back in
/// the timeline — so they go through the same gate every other repo verb does, and the
/// session's own log is where a watch lives rather than any config file.
type PrService =
    { /// Begin watching. Validates by LOOKING once with the caller's credential, which is
      /// also where the baseline comes from: a watch whose provider cannot be read is a
      /// watch that would never say anything, and refusing now beats a silent row.
      ///
      /// Takes the whole `Authority` because a watch needs both halves of it — who asked,
      /// for the note, and whose credential, for every poll and the wake a change causes —
      /// and the second half is what this verb REFUSES without: an act on the deployment's
      /// own credential (a file's boot fold) can be many things, but it cannot be a watch,
      /// because there would be nobody to keep looking as and nobody to wake.
      Watch : Authority -> PrRef -> Async<Result<string, string>>
      Unwatch : ActorRef -> PrRef -> Async<Result<string, string>>
      /// Open one, on the credential of whoever's turn it is, and record that it was opened
      /// (`PrCreated`) under whoever asked — the whole `Authority` for that reason, as
      /// `Watch` takes it. One that already exists records nothing: nothing was opened.
      ///
      /// Nothing is watched as a result. Watching is a decision about what this session will
      /// keep saying, and the number this hands back is what `Watch` takes.
      Create : Authority -> PrDraft -> Async<Result<string, string>>
      /// Merge one, on the credential of whoever's turn it is: armed to merge when its checks
      /// pass, queued, or merged now — whichever the provider says applies. Records no event
      /// of its own, for `Create`'s reason: the act line the gate writes says who asked, and
      /// what it changed lives at the provider — where a WATCH reads it back, which is why
      /// this takes the whole `Authority` and begins one: a merge nobody is watching lands
      /// (or is ejected from the queue) with nothing on the timeline to say so.
      Merge : Authority -> PrRef -> PrMergeMethod -> Async<Result<string, string>>
      /// Take one back off its way in: auto merge disarmed, or the queue entry pulled. The
      /// undoing of `Merge`, on the credential of whoever's turn it is. Changes nothing
      /// about the watch — a watch that saw it armed will say `stalled`, which is true.
      Unmerge : CredentialFor -> PrRef -> Async<Result<string, string>>
      /// Mark a draft ready for review, on the credential of whoever's turn it is. Changes
      /// nothing about a watch: being a draft is not one of the things a watch reports.
      Ready : CredentialFor -> PrRef -> Async<Result<string, string>>
      /// Turn one back into a draft — `Ready` the other way, on the same terms.
      Draft : CredentialFor -> PrRef -> Async<Result<string, string>>
      /// Any of a repo's pull requests, as they stand now. A read: records nothing, and
      /// watches nothing.
      List : CredentialFor -> RepoRef -> PrQuery -> Async<Result<string, string>> }

/// Build the watch verbs over the session's log and the poller they reconcile into.
///
/// `refold` re-reads the log and hands the watches over, so the projection is the single
/// source of what is watched — the verbs never mutate the poller's list directly, and a
/// restart rebuilding from the same log lands in the same place.
let service
    (provider: string)
    (append: ActorRef -> SessionEvent -> Async<unit>)
    (watchesNow: unit -> Async<PrWatch list>)
    (fetch: FetchPr)
    (openPr: OpenPr)
    (mergePr: MergePr)
    (unmergePr: UnmergePr)
    (readyPr: ReadyPr)
    (draftPr: DraftPr)
    (listPrs: ListPrs)
    (resolveToken: CredentialFor -> Async<string option>)
    (refold: PrWatch list -> unit)
    : PrService =

    let mintId () =
        MessageId.create (string (System.Guid.NewGuid ()))

    /// What a verb somebody is waiting on says when the provider would not answer. ONE
    /// renderer for all of them: a dead credential is a dead credential whichever endpoint met
    /// it, and a second sentence for the same fact reads as a second fault.
    let cannotReach (what: string) (failure: PrFetchFailure) : string =
        match failure with
        // The 404 that means "gone" and the one that means "your credential cannot reach it"
        // are the same answer from a provider, so the sentence names both rather than guessing.
        | PrNotFound ->
            sprintf
                "%s cannot see %s. Check it. Also check whether the connected %s credential can reach that repo"
                provider
                what
                provider
        // "Sign in", not "sign in again": a credential somebody connects is spent ahead of
        // an ambient GITHUB_TOKEN, so signing in is the fix whichever of the two was refused.
        | PrUnauthorized -> sprintf "%s rejected the credential. Sign in to %s on the settings panel" provider provider
        | PrRateLimited _
        | PrHeld _ -> sprintf "rate limited by %s. Try again shortly" provider
        | PrForbidden -> sprintf "%s does not let this credential do that to %s" provider what
        | PrUnreadable reason ->
            sprintf "%s answered with something this session could not read: %s" provider reason
        | PrUnreachable reason -> reason

    let describe (pr: PrRef) (snapshot: PrSnapshot) =
        sprintf
            "%s watched (%s, %s%s)"
            (PrRef.render pr)
            (PrState.describe snapshot.State)
            (ChecksRollup.describe snapshot.Checks)
            (PrSnapshot.conflictClause snapshot.State snapshot.Mergeable)

    /// The look a watch begins from: whose watch it would be, and what the provider says
    /// the pull request stands at now. Records nothing.
    let look (authority: Authority) (pr: PrRef) : Async<Result<PrSnapshot, string>> =
        async {
            // Whose watch this would be is the event's own rule (`PrWatched.watcherOf`),
            // asked here before the look because the look is made on that credential —
            // and a refusal is said now, before a request is spent on it.
            match PrWatched.watcherOf pr authority with
            | Error reason -> return Error reason
            | Ok watcher ->
                let! token = resolveToken (CredentialFor.Person watcher)
                let! outcome = fetch token pr PrEtags.none None
                match outcome with
                | PrFetchFailed failure -> return Error (cannotReach (PrRef.render pr) failure)
                // Unreachable in practice (nothing has an ETag yet), but total: a
                // provider that answers 304 to a first look has told us nothing to
                // start a baseline from.
                | PrUnchanged -> return Error (sprintf "%s answered nothing about that pull request" provider)
                | PrChanged (snapshot, _) -> return Ok snapshot
        }

    /// Begin a watch from a baseline already looked at. The baseline is what every later
    /// look is compared against, so a change since it is a transition the poller reports.
    let watchFrom (authority: Authority) (pr: PrRef) (snapshot: PrSnapshot) : Async<Result<unit, string>> =
        async {
            match mintId () |> Result.bind (fun id -> PrWatched.create id authority pr snapshot) with
            | Error e -> return Error e
            | Ok watched ->
                do! append (PrWatched.actor watched) (SessionEvent.PrWatched watched)
                let! watches = watchesNow ()
                refold watches
                return Ok ()
        }

    let isWatched (pr: PrRef) : Async<PrWatch option> =
        async {
            let! watches = watchesNow ()
            return watches |> List.tryFind (fun w -> w.Pr = pr)
        }

    let watch (authority: Authority) (pr: PrRef) : Async<Result<string, string>> =
        async {
            match! isWatched pr with
            // Already watched: a repeated ask is a question, not an act (the
            // `add_repo` rule). Answer what is known and record nothing.
            | Some existing ->
                return
                    Ok (
                        sprintf
                            "%s already watched (%s, %s%s)"
                            (PrRef.render pr)
                            (PrState.describe existing.Known.State)
                            (ChecksRollup.describe existing.Known.Checks)
                            (PrSnapshot.conflictClause existing.Known.State existing.Known.Mergeable))
            | None ->
                match! look authority pr with
                | Error reason -> return Error reason
                | Ok snapshot ->
                    match! watchFrom authority pr snapshot with
                    | Error e -> return Error e
                    | Ok () -> return Ok (describe pr snapshot)
        }

    { Watch = watch
      Unwatch =
        fun actor pr ->
            async {
                let! watches = watchesNow ()
                if watches |> List.exists (fun w -> w.Pr = pr) |> not then
                    return Error (sprintf "%s not watched" (PrRef.render pr))
                else
                    match mintId () with
                    | Error e -> return Error e
                    | Ok messageId ->
                        do! append actor (SessionEvent.PrUnwatched { MessageId = messageId; Pr = pr; Actor = actor })
                        let! watches = watchesNow ()
                        refold watches
                        return Ok (sprintf "%s unwatched" (PrRef.render pr))
            }
      Create =
        fun authority draft ->
            async {
                let! token = resolveToken (Authority.credential authority)
                match! openPr token draft with
                | PrOpened pr ->
                    let actor = Authority.author authority
                    match mintId () with
                    | Error e -> return Error e
                    | Ok messageId ->
                        do!
                            append
                                actor
                                (SessionEvent.PrCreated
                                    { MessageId = messageId
                                      Pr = pr
                                      Title = draft.Title
                                      Head = draft.Head
                                      Base = draft.Base
                                      Draft = draft.Draft
                                      Actor = actor })
                        return
                            Ok (
                                sprintf
                                    "opened %s: \"%s\", %s into %s"
                                    (PrRef.render pr)
                                    draft.Title
                                    draft.Head
                                    draft.Base)
                // Nothing was created, and the answer is the number of the one that already
                // exists — which is the point of asking again rather than an apology for it.
                | PrAlreadyOpen pr ->
                    return
                        Ok (
                            sprintf
                                "%s is already open from %s into %s. Nothing was created"
                                (PrRef.render pr)
                                draft.Head
                                draft.Base)
                // What the provider said, passed through: "No commits between master and
                // topic" is the whole diagnosis, and nothing on this side could invent it.
                | PrOpenRefused said -> return Error (sprintf "%s would not open it: %s" provider said)
                | PrOpenFailed failure -> return Error (cannotReach (RepoRef.value draft.Repo) failure)
            }
      Merge =
        fun authority pr method ->
            async {
                let! token = resolveToken (Authority.credential authority)
                // What the merge did, and then the watch that will say how it ends. The
                // watch is not the act — a merge that landed and a watch that could not
                // begin is still a merge that landed, so its failure is said beside the
                // outcome rather than in place of it.
                let watched (said: string) =
                    async {
                        match! watch authority pr with
                        | Ok watching -> return Ok (sprintf "%s. %s" said watching)
                        | Error reason -> return Ok (sprintf "%s. The session could not watch it: %s" said reason)
                    }
                // A merge that lands at once leaves nothing after it for a watch to see, so a
                // watch begun afterwards would start from "merged" and never say so. The look
                // is taken BEFORE the merge instead, and a merge done at once begins the
                // watch from it: the poller's next look then sees the merge and reports it as
                // the transition it is — the same news, by the same road, as a merge that
                // waited on its checks. Not taken for a pull request already watched, whose
                // watch has its own baseline and will see the merge anyway.
                let! before =
                    async {
                        match! isWatched pr with
                        | Some _ -> return None
                        | None ->
                            let! looked = look authority pr
                            return Result.toOption looked
                    }
                match! mergePr token pr method with
                | PrMergeArmed pr -> return! watched (sprintf "%s will merge when its checks pass" (PrRef.render pr))
                | PrMergeQueued pr -> return! watched (sprintf "%s is in the merge queue" (PrRef.render pr))
                | PrMergedNow pr ->
                    let said = sprintf "%s merged" (PrRef.render pr)
                    match before with
                    | None -> return Ok said
                    | Some snapshot ->
                        match! watchFrom authority pr snapshot with
                        | Ok () -> return Ok said
                        | Error reason -> return Ok (sprintf "%s. The session could not watch it: %s" said reason)
                // Nothing was done, and the answer says what already stands — which is the
                // point of asking again rather than an apology for it.
                | PrMergeUnneeded (pr, already) ->
                    return Ok (sprintf "%s is already %s. Nothing was changed" (PrRef.render pr) already)
                // The way out, named: the tool that undrafts it is in the same hands as this
                // one, so nobody has to be asked for a click.
                | PrMergeIsDraft pr ->
                    return
                        Error (
                            sprintf
                                "%s is a draft. A draft does not merge. Mark it ready for review with ready_pr. Then merge it"
                                (PrRef.render pr))
                | PrMergeRefused said -> return Error (sprintf "%s would not merge it: %s" provider said)
                | PrMergeFailed failure -> return Error (cannotReach (PrRef.render pr) failure)
            }
      Unmerge =
        fun credential pr ->
            async {
                let! token = resolveToken credential
                match! unmergePr token pr with
                | PrMergeDisarmed pr -> return Ok (sprintf "%s will no longer merge on its own" (PrRef.render pr))
                | PrMergeDequeued pr -> return Ok (sprintf "%s is out of the merge queue" (PrRef.render pr))
                | PrUnmergeUnneeded (pr, already) ->
                    return Ok (sprintf "%s is %s. Nothing was changed" (PrRef.render pr) already)
                | PrUnmergeRefused said -> return Error (sprintf "%s would not take it back: %s" provider said)
                | PrUnmergeFailed failure -> return Error (cannotReach (PrRef.render pr) failure)
            }
      Ready =
        fun credential pr ->
            async {
                let! token = resolveToken credential
                match! readyPr token pr with
                | PrMarkedReady pr -> return Ok (sprintf "%s is ready for review" (PrRef.render pr))
                | PrReadyUnneeded (pr, already) ->
                    return Ok (sprintf "%s is already %s. Nothing was changed" (PrRef.render pr) already)
                | PrReadyRefused said -> return Error (sprintf "%s would not mark it ready: %s" provider said)
                | PrReadyFailed failure -> return Error (cannotReach (PrRef.render pr) failure)
            }
      Draft =
        fun credential pr ->
            async {
                let! token = resolveToken credential
                match! draftPr token pr with
                | PrMarkedDraft pr -> return Ok (sprintf "%s is a draft" (PrRef.render pr))
                | PrDraftUnneeded (pr, already) ->
                    return Ok (sprintf "%s is already %s. Nothing was changed" (PrRef.render pr) already)
                // The way out, named, as a draft `Merge` refuses names ready_pr.
                | PrDraftOnItsWayIn (pr, how) ->
                    return
                        Error (
                            sprintf
                                "%s is %s, and it stays there. If it should not land, call unmerge_pr on it first"
                                (PrRef.render pr)
                                how)
                | PrDraftRefused said -> return Error (sprintf "%s would not make it a draft: %s" provider said)
                | PrDraftFailed failure -> return Error (cannotReach (PrRef.render pr) failure)
            }
      List =
        fun credential repo query ->
            async {
                let! token = resolveToken credential
                match! listPrs token repo query with
                | Ok rows -> return Ok (renderListing repo query rows)
                | Error failure -> return Error (cannotReach (RepoRef.value repo) failure)
            } }

// --- the query -----------------------------------------------------------------------------
// A QUERY, so registering it IS the UI change (the `mcp_servers` argument): the settings
// surface maps over whatever the session declared, and the registry generates the agent's
// read-only tool from the same declaration. No panel, no route.

let queryName : QueryName =
    match QueryName.create PrStatus.Columns.query with
    | Ok name -> name
    | Error e -> failwithf "pull requests query name: %s" e

let private queryDef : QueryDef =
    { Name = queryName
      Title = "Pull requests"
      Description =
        "The pull requests that this session watches. Each row gives the last thing that \
         happened to it (open, checking, armed, queued, stalled, conflicted, changes requested, \
         behind, review required, merged or closed). It also gives how the pull request \
         is on its way in, the rollup of its checks, and whose credential the session \
         reads it with. `checking` means its checks still run and it is not on its way in. \
         `armed` means auto merge is armed and waits on what the base \
         branch requires. `queued` means it is in the merge queue. `stalled` means it was \
         armed or queued, and then neither while it is still open: disarmed, or ejected \
         from the queue without a merge. `behind` means the base branch requires the head \
         to be up to date with it, and the head is not. To fix that, update the branch. \
         `review required` means it waits on an approving review. The timeline announces \
         each transition when it happens. This query gives the current state."
      Shape =
        Rows
            [ QueryColumn.create PrStatus.Columns.pr "pull request"
              QueryColumn.create "title" "title"
              QueryColumn.create PrStatus.Columns.state "state"
              QueryColumn.create "route" "way in"
              QueryColumn.create "checks" "checks"
              QueryColumn.create "watcher" "watched by"
              QueryColumn.create PrStatus.Columns.status "status"
              QueryColumn.create "since" "since" ]
      Legend = [] }

/// When a watch last became what it is, as a stamp the reader subtracts from.
///
/// Absolute and complete, the `createdView` rule: a relative time ("4 minutes ago") is
/// right when it is rendered and quietly wrong from the next second onwards, and these
/// surfaces redraw when something MOVES rather than on a clock. Which also means this
/// needs no clock of its own — nothing here has to know what today is.
let private sinceView (at: DateTimeOffset) : string =
    let utc = at.ToUniversalTime ()
    sprintf "%04d-%02d-%02d %02d:%02dZ" utc.Year utc.Month utc.Day utc.Hour utc.Minute

/// Where this watch stands, in the one word every surface says it with. `None` until the
/// first look: watched-but-not-yet-read is not a state, and guessing one would be a claim
/// nobody made.
let word (row: PrWatchRow) : string option =
    // State from the look just taken; the way in from the BASELINE, because stalled is a
    // fact about history and a snapshot can only say what is true right now.
    row.Snapshot
    |> Option.map (fun snapshot ->
        PrStatus.word row.Known.Mergeable row.Known.WayIn snapshot.Checks snapshot.Review snapshot.Behind snapshot.State)

/// Where this session's pull requests stand, as the one standing the roster reads — the
/// only place the mapping from rows to words lives on this side.
///
/// A watch that cannot be READ outranks whatever it last said: a dead credential means
/// nobody is driving this one, which is worse news than any state it is stuck in. Which of
/// those words wins, and whether there is anything to say at all, is `PrStatus.summary`.
let summaryOf (rows: PrWatchRow list) : Standing option =
    rows
    |> List.choose (fun row -> PrStatus.standing (PrStatus.label row.Pr) (word row) (Option.isNone row.Health))
    |> PrStatus.summary

/// Register the watched pull requests as a query. A GETTER for the `mcp_servers` reason:
/// the query surface is composed before the Host is started, and the Host is what builds
/// the poller.
let query (current: unit -> PrWatchers) : Queries.QueryRegistration =
    { Def = queryDef
      Read =
        fun () ->
            async {
                return
                    Ok (RowsOf (
                        (current ()).Rows ()
                        |> List.map (fun row ->
                            [ PrStatus.Columns.pr, CellText (PrRef.render row.Pr)
                              "title",
                              (match row.Snapshot with
                               | Some s when s.Title <> "" -> CellText s.Title
                               | _ -> CellAbsent)
                              // Toned, because a table of watches is SCANNED rather than
                              // read: the one a person is looking for is the red suite, and
                              // it should not take reading six rows to find it. The word is
                              // still the word — the tone only says how loudly.
                              PrStatus.Columns.state,
                              (match word row with
                               | Some said -> CellStatus (said, PrStatus.tone said)
                               // Watched, but not yet looked at — which is a different
                               // thing from a state, and says so rather than guessing one.
                               | None -> CellAbsent)
                              // The forge's own account of the way in — which queue, what
                              // position, what it is waiting on — beside the one word the
                              // state column reduces it to.
                              "route",
                              (match row.Snapshot |> Option.bind (fun s -> s.Route) with
                               | Some route -> CellText (PrRoute.describe route)
                               | None -> CellAbsent)
                              "checks",
                              (match row.Snapshot with
                               | Some s ->
                                   CellStatus (
                                       ChecksRollup.describe s.Checks,
                                       match s.Checks with
                                       | ChecksGreen -> ToneOk
                                       | ChecksRed -> ToneBad
                                       | ChecksPending -> ToneBusy
                                       // No checks is not a verdict about anything.
                                       | ChecksNone -> ToneMuted)
                               | None -> CellAbsent)
                              "watcher", CellText (Principal.token row.Watcher)
                              PrStatus.Columns.status,
                              (match row.Health, row.Pushed with
                               // A watch that has stopped moving, and why. The one cell in
                               // the row that is a problem rather than a state.
                               | Some health, _ -> CellStatus (health, ToneBad)
                               // The difference between a hook that is wired up and one
                               // that is not, which is otherwise only visible as latency.
                               | None, true -> CellStatus ("ok (push)", ToneOk)
                               | None, false -> CellStatus ("ok", ToneMuted))
                              // How long it has been THAT, which is what separates a
                              // suite still working from one that died — and the reader,
                              // human or agent, is who does the subtracting.
                              "since", CellText (sinceView row.Since) ])))
            } }
