module Yession.Host.GitHubPrs

// Everything GitHub-specific about a session's pull requests, and nothing else — the
// `GitHubConnection.fs` precedent, for the same reason: the Manager brokers the credential
// and never learns which service it brokered, so a REST endpoint has no business above
// this file. What is left here is the endpoints and their JSON — the two a look reads
// (`fetchOver`, the whole of the `FetchPr` seam this side owns), the two that open one
// (`openOver`: the list that keeps a repeated ask a question, then the create), the query
// and three mutations that merge one (`mergeOver`), the two that take it back
// (`unmergeOver`), the one that undrafts it (`readyOver`), the one that drafts it again
// (`draftOver`) and the query that lists a repo's (`listOver`) — and the field paths a
// delivery names its repo, pull request and head commit at. The cadence, the ETag bookkeeping, the verbs and
// the query are provider-neutral and live in `PrWatches.fs`; a second forge is a second copy
// of this file, not a second poller.

open System
open Fable.Core
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Hooks
open Yession.Domain.Prs
open Yession.Host.PrWatches

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

/// What the neutral watcher calls this provider when it has to say so in a sentence a
/// person reads — "github rejected this credential". Lower case, because it appears
/// mid-sentence far more often than it starts one.
let provider = "github"

// --- the provider's JSON, decoded ------------------------------------------------------

/// Everything the pull request resource itself contributes to a snapshot — which is all
/// of it but the checks rollup, whose endpoint is the other half of a look.
type PrFields =
    { State : PrState
      Title : string
      HeadSha : string
      Mergeable : bool option
      Draft : bool
      /// When GitHub says it merged and closed — its own clock, dating what a look finds.
      MergedAt : DateTimeOffset option
      ClosedAt : DateTimeOffset option }

/// What `GET /repos/{o}/{r}/pulls/{n}` says, reduced to what a snapshot carries.
///
/// `merged` rather than `state` decides a merge: GitHub reports a merged pull request as
/// `state: "closed"` with `merged: true`, so reading state alone would file every merge
/// as a close — which is the one distinction the whole feature exists to draw.
let prDecoder : Decoder<PrFields> =
    Decode.object (fun get ->
        let merged = get.Optional.Field "merged" Decode.bool |> Option.defaultValue false
        let state = get.Required.Field "state" Decode.string
        { State =
            if merged then PrMerged
            elif state = "closed" then PrClosed
            else PrOpen
          Title = get.Required.Field "title" Decode.string
          HeadSha = get.Required.At [ "head"; "sha" ] Decode.string
          // Null until GitHub has computed it, which it does lazily. Carried for display
          // and never for a transition — see `PrSnapshot.Mergeable`.
          Mergeable = get.Optional.Field "mergeable" (Decode.option Decode.bool) |> Option.flatten
          Draft = get.Optional.Field "draft" Decode.bool |> Option.defaultValue false
          MergedAt = get.Optional.Field "merged_at" (Decode.option Codec.timestamp.Decode) |> Option.flatten
          ClosedAt = get.Optional.Field "closed_at" (Decode.option Codec.timestamp.Decode) |> Option.flatten })

/// The same resource, read for where the pull request comes FROM: `head.repo.full_name`
/// rather than the repository the link named, because a pull request from a fork has its
/// branch in the fork, and checking out the base repository at that branch name finds
/// nothing. `head.repo` is null when the fork has since been deleted — GitHub keeps the
/// pull request and loses its source — which is a head nobody can check out.
let pullHeadDecoder : Decoder<Yession.Domain.Repos.PullHead> =
    Decode.at [ "head"; "repo"; "full_name" ] Decode.string
    |> Decode.andThen (fun name ->
        match RepoRef.create name with
        | Error e -> Decode.fail (sprintf "github named a repository this session cannot: %s" e)
        | Ok repo ->
            Decode.at [ "head"; "ref" ] Decode.string
            |> Decode.map (fun branch -> { Yession.Domain.Repos.PullHead.Repo = repo; Yession.Domain.Repos.PullHead.Branch = branch }))

/// `GET /repos/{o}/{r}/commits/{sha}/check-runs` — each run's status and conclusion.
let checkRunsDecoder : Decoder<(string * string option) list> =
    Decode.field
        "check_runs"
        (Decode.list (
            Decode.object (fun get ->
                get.Required.Field "status" Decode.string,
                get.Optional.Field "conclusion" (Decode.option Decode.string) |> Option.flatten)))

/// When a commit's checks last reached a verdict: the latest `completed_at`, once every run
/// has one. `None` while any is still running, or for a commit with no runs at all — there
/// is no verdict to date. Read beside `checkRunsDecoder` rather than folded into it, because
/// the rollup is a verdict and this only ever dates one.
let checksSettledDecoder : Decoder<DateTimeOffset option> =
    Decode.field
        "check_runs"
        (Decode.list (Decode.object (fun get -> get.Optional.Field "completed_at" (Decode.option Codec.timestamp.Decode) |> Option.flatten)))
    |> Decode.map (fun completions ->
        if List.isEmpty completions || completions |> List.exists Option.isNone then None
        else completions |> List.choose id |> List.max |> Some)

/// Fold every check run on a commit into the one word a watcher acts on.
///
/// Pending wins over red, deliberately: a suite still running may yet turn the answer
/// around, and announcing red while jobs are in flight is how a watcher learns to
/// distrust the announcement. `skipped` and `neutral` count as green — they are how a
/// conditional job reports "not my turn", and a PR whose docs job skipped is not a PR
/// with a problem.
let rollupOf (runs: (string * string option) list) : ChecksRollup =
    let failed =
        [ "failure"; "timed_out"; "cancelled"; "action_required"; "startup_failure"; "stale" ]
    if List.isEmpty runs then ChecksNone
    elif runs |> List.exists (fun (status, _) -> status <> "completed") then ChecksPending
    elif runs |> List.exists (fun (_, conclusion) -> conclusion |> Option.exists (fun c -> List.contains c failed)) then
        ChecksRed
    else ChecksGreen

// --- the two conditional GETs -----------------------------------------------------------

type private FetchReply =
    { Reachable : bool
      Status : int
      Etag : string
      Reset : string
      /// `x-ratelimit-remaining` and `x-ratelimit-resource`, read from EVERY reply — a
      /// conditional request answering 304 costs nothing and still carries the counter, so a
      /// cadence that spends nothing keeps the reading current.
      Remaining : string
      Resource : string
      Body : string }

/// How every request in this file presents itself to GitHub: the versioned accept header, a
/// user agent (GitHub refuses requests without one), and a bearer token when there is one.
///
/// `GitHubRepos.fs` carries its own copy of these three, deliberately: each of these files
/// is the whole of one endpoint family and owns what it knows about the provider outright,
/// so a second forge is a second copy of a file rather than a shared GitHub layer that
/// neither of them owns.
let sentHeaders (token: string) : (string * string) list =
    [ yield "accept", "application/vnd.github+json"
      yield "user-agent", "yession"
      yield "x-github-api-version", "2022-11-28"
      if not (String.IsNullOrEmpty token) then yield "authorization", "Bearer " + token ]

/// What a look adds to those: the caller's ETag, so an unchanged resource costs a 304
/// rather than a body. Nothing is sent when there is no ETag to send — a first look has
/// none, and `if-none-match: ` would be a condition on the empty string.
let conditionalHeaders (token: string) (etag: string) : (string * string) list =
    [ yield! sentHeaders token
      if not (String.IsNullOrEmpty etag) then yield "if-none-match", etag ]

/// The reply as this file reads one, whichever request made it: the status, the four
/// headers a look acts on, and the body.
let private replyOf (attempt: Http.Attempt<string>) (etagOf: Fetch.Types.Response -> string) : FetchReply =
    match attempt with
    | Http.Answered (response, body) ->
        { Reachable = true
          Status = response.Status
          Etag = etagOf response
          Reset = Http.headerOf "x-ratelimit-reset" response
          Remaining = Http.headerOf "x-ratelimit-remaining" response
          Resource = Http.headerOf "x-ratelimit-resource" response
          Body = body }
    | Http.Unreachable reason ->
        { Reachable = false; Status = 0; Etag = ""; Reset = ""; Remaining = ""; Resource = ""; Body = reason }

/// One conditional GET.
let private getConditional (url: string) (token: string) (etag: string) : Async<FetchReply> =
    async {
        let! attempt = Http.text url [ Http.headers (conditionalHeaders token etag) ]
        return replyOf attempt (Http.headerOf "etag")
    }

/// What a reply said about the budget behind this credential.
///
/// Gated on `x-ratelimit-resource`: GitHub prices several buckets separately (`core`,
/// `search`, `graphql` and more), and only `core` governs the pull request and check-run
/// endpoints this file asks. A reply about another bucket is not news about this one, and
/// folding it in would be a ledger describing a budget nobody here spends.
///
/// Both numbers or neither, which is what `Allowance` requires: a remaining with no window
/// to wait for is a hold nobody can end.
let private allowanceIn (reply: FetchReply) : Resilience.Allowance =
    if not reply.Reachable || reply.Resource <> "core" then Resilience.Unknown
    else
        match Int32.TryParse reply.Remaining, Int64.TryParse reply.Reset with
        | (true, remaining), (true, resetEpoch) ->
            Resilience.Seen (remaining, DateTimeOffset.FromUnixTimeSeconds resetEpoch)
        | _ -> Resilience.Unknown

/// What a status GitHub answered with means, and the one number that comes with it —
/// `x-ratelimit-reset`, which is the only thing a caller can do something with. The one
/// reading of a GitHub status in this host: `GitHubRepos.failureAt` is this, projected.
///
/// A 403 is "too many" only when GitHub says so — a spent budget (`x-ratelimit-remaining:
/// 0`) or a secondary limit, whose message names it. Every other 403 is "not allowed", and
/// reporting that as a rate limit told a person to wait for a window that would change
/// nothing, while a watch held off for fifteen minutes at a time.
let failureAt (status: int) (reset: string) (remaining: string) (body: string) : PrFetchFailure =
    if status = 401 then PrUnauthorized
    elif status = 404 then PrNotFound
    elif status = 403 && remaining <> "0" && not (body.Contains "rate limit") then PrForbidden
    elif status = 403 || status = 429 then
        // `Int64`, as `allowanceIn` above already reads the same header: a unix second is
        // past `Int32.MaxValue` from January 2038, and an `Int32.TryParse` of one answers
        // `false` — so the window the provider named was dropped and the caller fell back
        // to a fixed wait, with nothing anywhere saying the reading had stopped working.
        let said =
            [ string status
              (if body.Contains "secondary rate limit" then "a secondary limit" else "")
              (if remaining <> "" then sprintf "%s left" remaining else "") ]
            |> List.filter (fun part -> part <> "")
            |> String.concat ", "
        PrRateLimited ((match Int64.TryParse reset with | true, epoch -> Some epoch | _ -> None), said)
    else PrUnreachable (sprintf "github answered %d" status)

/// A reply that never arrived carries why in place of a body; everything else is a status.
let private failureOf (reply: FetchReply) : PrFetchFailure =
    if not reply.Reachable then PrUnreachable reply.Body
    else failureAt reply.Status reply.Reset reply.Remaining reply.Body

/// What a look may spend, and where what it learns is kept.
///
/// Both are functions rather than a ledger, because the ledger is one cell shared by
/// several callers with different rights: the poller asks as `Background` and a verb a
/// person is waiting on asks as `Foreground`, over the same reading. Partially applying the
/// class at the composition root is what lets a look hold no notion of either.
///
/// Both take the bearer the request goes out with (null or empty for none), because a
/// budget is a credential's: a reply teaches the ledger of the credential that sent it,
/// and a look is held only by its own.
type Spending =
    { /// May a look on this credential go now, or is its budget down to what is held back?
      Permit : string -> Resilience.Permit
      /// What a reply to this credential said, folded into its ledger.
      Learned : string -> Resilience.Allowance -> unit }

/// What background work leaves behind for everything else.
///
/// A GitHub budget belongs to a USER — 5,000 requests an hour, pooled across every app
/// acting on their behalf and every session holding their credential — so the poller and
/// the person draw on one number, and the poller draws on it every few seconds while nobody
/// watches. 250 is five percent of the hour, which is a hundred-odd looks: enough for the
/// verbs somebody is waiting on to keep working through a window the watches have spent,
/// and small enough that the watches get essentially all of it when nobody is asking.
let budget : Resilience.Limits = { Reserve = 250 }

module Spending =

    /// Never refuses and remembers nothing. What a suite takes, and the only honest shape
    /// for a caller with no ledger behind it.
    let unmetered : Spending = { Permit = (fun _ -> Resilience.Go); Learned = fun _ _ -> () }

    /// One class of spend against a ledger per credential. This is the partial application
    /// the design rests on: the LEDGERS are made once at the composition root and the CLASS
    /// is fixed here, so what reaches a look is two functions and no state it could get wrong.
    let over (ledgers: Resilience.Ledgers) (now: unit -> DateTimeOffset) (spend: Resilience.Spend) : Spending =
        let ledgerOf (bearer: string) = Resilience.Ledgers.forCredential ledgers (if isNull bearer then "" else bearer)
        { Permit = fun bearer -> Resilience.Ledger.permit (ledgerOf bearer) (now ()) budget spend
          Learned = fun bearer reading -> Resilience.Ledger.observed (ledgerOf bearer) reading }

// --- asking GraphQL ----------------------------------------------------------------------
// Where GitHub keeps what REST does not have: auto merge and the merge queue, which a look
// reads and a merge acts on.

/// What a GraphQL request sends: the REST headers with the merge-info preview in place of
/// the versioned `accept`, which is what makes `mergeStateStatus` readable.
let private graphqlHeaders (token: string) : (string * string) list =
    sentHeaders token
    |> List.map (fun (name, value) ->
        if name = "accept" then name, "application/vnd.github.merge-info-preview+json" else name, value)

/// One GraphQL error as GitHub reports it: a `type` (`NOT_FOUND`, `UNPROCESSABLE`, …) when it
/// has one, and the sentence.
type private GraphqlError = { Type : string option; Message : string }

let private graphqlErrors : Decoder<GraphqlError list> =
    Decode.field
        "errors"
        (Decode.list (
            Decode.object (fun get ->
                { Type = get.Optional.Field "type" Decode.string
                  Message = get.Required.Field "message" Decode.string })))

/// How a GraphQL request came to nothing: the provider read it and declined, in its words,
/// or the same four facts a REST failure carries. Its own shape rather than either verb's
/// outcome, because both the merge and its undoing ask the same way and each says no in its
/// own vocabulary.
type private GraphqlRefusal =
    | Declined of string
    | Failed of PrFetchFailure

/// `POST /graphql` with one document and its variables, and the `data` read by `decoder`.
///
/// A GraphQL reply is 200 whether or not it did anything, and says no in `errors` — so the
/// classification a REST status carries is read off the body here. A `NOT_FOUND` is the same
/// fact a REST 404 is (gone, or a credential that cannot see it); every other error is the
/// provider having READ the request and declined, which is an answer in its own words.
let private askGraphql
    (root: string)
    (spending: Spending)
    (token: string)
    (document: string)
    (variables: (string * JsonValue) list)
    (decoder: Decoder<'a>)
    : Async<Result<'a, GraphqlRefusal>> =
    async {
        let payload =
            Encode.object [ "query", Encode.string document; "variables", Encode.object variables ]
            |> Encode.toString 0
        let! attempt =
            Http.text
                (root + "/graphql")
                [ Fetch.Types.RequestProperties.Method Fetch.Types.HttpMethod.POST
                  Http.headers (("content-type", "application/json") :: graphqlHeaders token)
                  Fetch.Types.RequestProperties.Body (U3.Case3 payload) ]
        let reply = replyOf attempt (fun _ -> "")
        spending.Learned token (allowanceIn reply)
        if not (reply.Reachable && reply.Status >= 200 && reply.Status < 300) then
            return Error (Failed (failureOf reply))
        else
            match Decode.fromString graphqlErrors reply.Body with
            | Ok errors when not (List.isEmpty errors) ->
                if errors |> List.exists (fun e -> e.Type = Some "NOT_FOUND") then
                    return Error (Failed PrNotFound)
                else
                    return Error (Declined (errors |> List.map (fun e -> e.Message) |> String.concat "; "))
            | _ ->
                match Decode.fromString (Decode.field "data" decoder) reply.Body with
                | Ok value -> return Ok value
                | Error e -> return Error (Failed (PrUnreadable (sprintf "unrecognised graphql reply: %s" e)))
    }

/// What a look asks GraphQL about an open pull request, because REST does not have it:
///
/// - `mergeQueueEntry` and `autoMergeRequest` — how it is on its way in. REST's
///   `auto_merge` looks like the second and is not enough on its own, because GitHub CLEARS
///   it as the pull request enters the queue — so a watch reading only that saw every armed
///   pull request that went on into the queue as having stopped, and said "stalled" about
///   the way in working.
/// - `reviewDecision` — what review has decided, null when nothing is asked of it.
/// - `mergeStateStatus` — read for `BEHIND` alone: the rest of it is the checks, the
///   draft and the conflict the look already reads, in another shape.
let private lookQuery =
    "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){pullRequest(number:$number){autoMergeRequest{enabledAt} mergeQueueEntry{position state} reviewDecision mergeStateStatus}}}"

/// What the GraphQL half of a look answered. Qualified, because its labels are the
/// snapshot's own and a bare construction would build whichever was declared last.
[<RequireQualifiedAccess>]
type private Readiness =
    { Route : PrRoute option
      Review : PrReview option
      /// `Some` when GitHub has computed it, `None` while it answers `UNKNOWN`.
      Behind : bool option }

let private queueStateDecoder : Decoder<GitHubQueueState> =
    Decode.string
    |> Decode.andThen (function
        | "QUEUED" -> Decode.succeed GitHubQueueState.Queued
        | "AWAITING_CHECKS" -> Decode.succeed GitHubQueueState.AwaitingChecks
        | "MERGEABLE" -> Decode.succeed GitHubQueueState.Mergeable
        | "UNMERGEABLE" -> Decode.succeed GitHubQueueState.Unmergeable
        | "LOCKED" -> Decode.succeed GitHubQueueState.Locked
        | other -> Decode.fail (sprintf "unknown merge queue entry state %s" other))

let private reviewDecoder : Decoder<PrReview> =
    Decode.string
    |> Decode.andThen (function
        | "APPROVED" -> Decode.succeed PrReview.Approved
        | "CHANGES_REQUESTED" -> Decode.succeed PrReview.ChangesRequested
        | "REVIEW_REQUIRED" -> Decode.succeed PrReview.Required
        | other -> Decode.fail (sprintf "unknown review decision %s" other))

/// `data.repository.pullRequest`, read to its readiness. The queue entry wins over the
/// arming when both are present, because it is the further step — GitHub clears the arming
/// as it enqueues, and a reply caught between the two is still a pull request in the queue.
let private readinessDecoder : Decoder<Readiness> =
    Decode.at
        [ "repository"; "pullRequest" ]
        (Decode.object (fun get ->
            let route =
                match get.Optional.Field "mergeQueueEntry" (Decode.object (fun entry ->
                          entry.Required.Field "position" Decode.int, entry.Required.Field "state" queueStateDecoder)) with
                | Some (position, state) -> Some (PrRoute.GitHubMergeQueue (position, state))
                | None ->
                    if get.Optional.Field "autoMergeRequest" Decode.value |> Option.exists (fun v -> not (Decode.Helpers.isNullValue v))
                    then Some PrRoute.GitHubAutoMerge
                    else None
            { Readiness.Route = route
              Readiness.Review = get.Optional.Field "reviewDecision" reviewDecoder
              Readiness.Behind =
                match get.Optional.Field "mergeStateStatus" Decode.string with
                | None
                | Some "UNKNOWN" -> None
                | Some status -> Some (status = "BEHIND") }))

/// The fetch as it is composed against a real API base. The base is a PARAMETER for the
/// reason `GitHubConnection.refusedAt` takes one: a suite needs somewhere to point it
/// that is not the live provider.
let fetchOver (apiBase: string) (spending: Spending) : FetchPr =
    fun token pr etags last ->
        async {
            match spending.Permit (Option.toObj token) with
            // Held back rather than refused, and reported as the hold it is: the watcher's
            // answer to both is the same — wait for the window the provider named — and the
            // poller already schedules around exactly this value. The difference is that
            // this one costs no request to discover.
            | Resilience.Hold until ->
                return PrFetchFailed (PrHeld (until.ToUnixTimeSeconds ()))
            | Resilience.Go ->
                let bearer = Option.toObj token
                let repo = RepoRef.value pr.Repo
                let succeeded (reply: FetchReply) = reply.Reachable && reply.Status >= 200 && reply.Status < 300
                let notModified (reply: FetchReply) = reply.Reachable && reply.Status = 304
                let prUrl = sprintf "%s/repos/%s/pulls/%d" (apiBase.TrimEnd '/') repo pr.Number
                let! prReply = getConditional prUrl bearer etags.Pr
                spending.Learned bearer (allowanceIn prReply)
                // The pull request's own fields, decoded when it answered with a body and
                // carried over from the last look when it answered 304.
                //
                // BOTH halves are always asked, and that is the point. The check runs on a
                // commit go queued -> in_progress -> completed without the pull request
                // resource moving at all, so returning early on its 304 is how a watch sits
                // on `pending` for the whole life of a build that has already gone green.
                // Asking twice is free in the only currency that binds: GitHub does not count
                // a 304 against the primary rate limit.
                let fields =
                    if notModified prReply then
                        // Nothing to carry means nothing to say. Unreachable in practice — an
                        // ETag only exists because a body came back once — but total here
                        // rather than a guess.
                        Ok (
                            last
                            |> Option.map (fun s ->
                                { State = s.State
                                  Title = s.Title
                                  HeadSha = s.HeadSha
                                  Mergeable = s.Mergeable
                                  Draft = s.Draft
                                  MergedAt = s.Times.MergedAt
                                  ClosedAt = s.Times.ClosedAt }))
                    elif succeeded prReply then
                        Decode.fromString prDecoder prReply.Body
                        |> Result.map Some
                        |> Result.mapError (sprintf "unrecognised pull request reply: %s")
                    else Ok None
                match fields with
                | Error e -> return PrFetchFailed (PrUnreadable e)
                | Ok None when not (notModified prReply) -> return PrFetchFailed (failureOf prReply)
                | Ok None -> return PrUnchanged
                | Ok (Some fields) ->
                    let checksUrl =
                        sprintf
                            "%s/repos/%s/commits/%s/check-runs?per_page=100"
                            (apiBase.TrimEnd '/')
                            repo
                            fields.HeadSha
                    let! checksReply = getConditional checksUrl bearer etags.Checks
                    spending.Learned bearer (allowanceIn checksReply)
                    // The third half, and the one that is not free: GraphQL has no
                    // conditional request, so each look at an OPEN pull request spends a
                    // point of the separate GraphQL budget. Only an open one is asked — a
                    // merged pull request went through its route and a closed one is on none,
                    // and neither is waiting on a review or an update.
                    //
                    // What it cannot read it keeps from the last look, the checks rule: the
                    // pull request's own state is already in hand, and one missed reading
                    // must not announce a stall nobody saw. `Behind` keeps it too while
                    // GitHub is still computing it, the `Mergeable` rule.
                    let lastOpen = last |> Option.filter (fun s -> s.State = PrOpen)
                    let kept =
                        { Readiness.Route = lastOpen |> Option.bind (fun s -> s.Route)
                          Readiness.Review = lastOpen |> Option.bind (fun s -> s.Review)
                          Readiness.Behind = lastOpen |> Option.map (fun s -> s.Behind) }
                    let! readiness =
                        match fields.State with
                        | PrOpen ->
                            async {
                                let variables =
                                    [ "owner", Encode.string (RepoRef.owner pr.Repo)
                                      "name", Encode.string (RepoRef.repo pr.Repo)
                                      "number", Encode.int pr.Number ]
                                match! askGraphql (apiBase.TrimEnd '/') spending bearer lookQuery variables readinessDecoder with
                                | Ok read -> return { read with Behind = read.Behind |> Option.orElse kept.Behind }
                                | Error _ -> return kept
                            }
                        | PrMerged
                        | PrClosed -> async.Return { Readiness.Route = None; Readiness.Review = None; Readiness.Behind = None }
                    let behind = readiness.Behind |> Option.defaultValue false
                    let readinessUnmoved =
                        last
                        |> Option.exists (fun s -> s.Route = readiness.Route && s.Review = readiness.Review && s.Behind = behind)
                    if notModified prReply && notModified checksReply && readinessUnmoved then
                        // All three unchanged: there is nothing to fold and nothing to say.
                        return PrUnchanged
                    else
                        // A checks endpoint that says nothing readable does not fail the whole
                        // look — the pull request's own state is the more important half and
                        // is already in hand. On the SAME head sha the last rollup still
                        // stands (a 304 can only mean that, because the checks URL is keyed by
                        // the sha); on a new one it does not, and pending is the honest answer
                        // for a commit whose runs have not been read. Never `ChecksNone`,
                        // which would claim there are none.
                        let unread =
                            match last with
                            | Some s when s.HeadSha = fields.HeadSha -> s.Checks
                            | _ -> ChecksPending
                        let checks =
                            if succeeded checksReply then
                                match Decode.fromString checkRunsDecoder checksReply.Body with
                                | Ok runs -> rollupOf runs
                                | Error _ -> unread
                            else unread
                        let snapshot =
                            { State = fields.State
                              Title = fields.Title
                              HeadSha = fields.HeadSha
                              Checks = checks
                              Route = readiness.Route
                              Mergeable = fields.Mergeable
                              Review = readiness.Review
                              Behind = behind
                              Draft = fields.Draft
                              Times =
                                { MergedAt = fields.MergedAt
                                  ClosedAt = fields.ClosedAt
                                  // The checks rule again: what this look could not read, it
                                  // keeps from the last one on the same head.
                                  ChecksSettledAt =
                                    if succeeded checksReply then
                                        match Decode.fromString checksSettledDecoder checksReply.Body with
                                        | Ok settled -> settled
                                        | Error _ -> None
                                    else
                                        match last with
                                        | Some s when s.HeadSha = fields.HeadSha -> s.Times.ChecksSettledAt
                                        | _ -> None } }
                        // An ETag is replaced only by a half that actually answered with one.
                        // A 304 carries back the ETag we sent, so keeping the old one says the
                        // same thing without depending on the provider echoing it.
                        let nextEtags =
                            { Pr = (if succeeded prReply then prReply.Etag else etags.Pr)
                              Checks = (if succeeded checksReply then checksReply.Etag else etags.Checks) }
                        return PrChanged (snapshot, nextEtags)
        }

// --- opening one -------------------------------------------------------------------------

/// `POST /repos/{o}/{r}/pulls`, with the headers a look sends plus a body. Its own verb
/// rather than a mode flag on the one above: the method, the body and the absent conditional
/// header are all of what the two requests differ by, and a flag would hide that in a branch.
///
/// No ETag comes back from it — a create has nothing to be conditional about — which is why
/// the reply's is read as "" rather than off the response.
let private postJson (url: string) (token: string) (payload: string) : Async<FetchReply> =
    async {
        let! attempt =
            Http.text
                url
                [ Fetch.Types.RequestProperties.Method Fetch.Types.HttpMethod.POST
                  Http.headers (("content-type", "application/json") :: sentHeaders token)
                  Fetch.Types.RequestProperties.Body (U3.Case3 payload) ]
        return replyOf attempt (fun _ -> "")
    }

// A value on its way into a query string goes through `Http.urlPart`. Branch names carry
// `/` and, on a fork's head, `:`.

/// How GitHub names the branch a pull request comes FROM: `owner:branch`, which is what the
/// list endpoint requires and what the create endpoint accepts. A head a caller already
/// qualified passes through untouched — that spelling is the provider's own, and qualifying
/// it twice would name an owner called `owner:branch`.
let headRef (draft: PrDraft) : string =
    if draft.Head.Contains ":" then draft.Head
    else sprintf "%s:%s" (RepoRef.owner draft.Repo) draft.Head

/// The draft as `POST /pulls` takes it. `draft` is sent whichever way it was answered — a
/// field GitHub defaults for us is a decision taken at the provider, and this verb has been
/// given the answer — while a description nobody wrote is a field that is not there, rather
/// than an empty one that reads as a description of nothing.
let createBody (draft: PrDraft) : string =
    Encode.object
        [ yield "title", Encode.string draft.Title
          yield "head", Encode.string (headRef draft)
          yield "base", Encode.string draft.Base
          match draft.Body with
          | Some said -> yield "body", Encode.string said
          | None -> ()
          yield "draft", Encode.bool draft.Draft ]
    |> Encode.toString 0

/// The number the create endpoint answers with — the whole of what this side needs from a
/// pull request it just made, because every other fact about one is what a look reports.
let private numberDecoder : Decoder<int> = Decode.field "number" Decode.int

/// `GET /pulls?state=open&head=…&base=…` — the numbers already open from that head onto that
/// base. At most one can be, but a list is what the endpoint returns and reading the first is
/// honest about that.
let private openNumbersDecoder : Decoder<int list> = Decode.list numberDecoder

/// What GitHub says when it has READ the draft and will not open it (422). The specific
/// reason lives in `errors[].message` — "No commits between master and topic" — and the
/// envelope's own `message` is "Validation Failed", which says nothing; so the errors win and
/// the envelope is the fallback. `None` when a reply says nothing readable at all, which is a
/// different answer from one that gave a reason and is reported as one.
let refusalOf : Decoder<string option> =
    Decode.object (fun get ->
        let envelope = get.Optional.Field "message" Decode.string
        let said =
            get.Optional.Field
                "errors"
                (Decode.list (Decode.object (fun each -> each.Optional.Field "message" Decode.string)))
            |> Option.defaultValue []
            |> List.choose id
            |> List.filter (fun m -> m <> "")
        if List.isEmpty said then envelope else Some (String.concat "; " said))

/// Opening one, composed against a real API base like the look above.
///
/// It ASKS FIRST, and that is the whole reason this is two requests. GitHub answers a second
/// pull request from the same head onto the same base with a 422 whose TEXT is the only thing
/// separating it from "no commits between them" — and a verb whose meaning turns on matching
/// somebody else's prose is a verb that breaks when they reword it. One cheap GET makes the
/// repeated ask a question with an answer (the number) instead of a refusal a caller parses.
let openOver (apiBase: string) (spending: Spending) : OpenPr =
    fun token draft ->
        async {
            match spending.Permit (Option.toObj token) with
            | Resilience.Hold until ->
                return PrOpenFailed (PrHeld (until.ToUnixTimeSeconds ()))
            | Resilience.Go ->
                let bearer = Option.toObj token
                let repo = RepoRef.value draft.Repo
                let root = apiBase.TrimEnd '/'
                let succeeded (reply: FetchReply) = reply.Reachable && reply.Status >= 200 && reply.Status < 300
                let listUrl =
                    sprintf
                        "%s/repos/%s/pulls?state=open&head=%s&base=%s"
                        root
                        repo
                        (Http.urlPart (headRef draft))
                        (Http.urlPart draft.Base)
                let! listing = getConditional listUrl bearer ""
                spending.Learned bearer (allowanceIn listing)
                if not (succeeded listing) then return PrOpenFailed (failureOf listing)
                else
                    match Decode.fromString openNumbersDecoder listing.Body with
                    | Error e -> return PrOpenFailed (PrUnreadable (sprintf "unrecognised pull request list: %s" e))
                    | Ok (number :: _) ->
                        match PrRef.create draft.Repo number with
                        | Ok pr -> return PrAlreadyOpen pr
                        | Error e -> return PrOpenFailed (PrUnreadable e)
                    | Ok [] ->
                        let! created =
                            postJson (sprintf "%s/repos/%s/pulls" root repo) bearer (createBody draft)
                        spending.Learned bearer (allowanceIn created)
                        // A refusal is not a failure: GitHub read the draft and said no, which
                        // is an answer somebody can act on. Every other non-2xx is the same
                        // four facts a look classifies.
                        if created.Reachable && created.Status = 422 then
                            match Decode.fromString refusalOf created.Body with
                            | Ok (Some said) -> return PrOpenRefused said
                            | _ -> return PrOpenRefused "it would not say why"
                        elif not (succeeded created) then return PrOpenFailed (failureOf created)
                        else
                            match Decode.fromString numberDecoder created.Body with
                            | Error e ->
                                return PrOpenFailed (PrUnreadable (sprintf "unrecognised pull request reply: %s" e))
                            | Ok number ->
                                match PrRef.create draft.Repo number with
                                | Ok pr -> return PrOpened pr
                                | Error e -> return PrOpenFailed (PrUnreadable e)
        }

// --- merging one -------------------------------------------------------------------------
// GraphQL, because that is where GitHub keeps this: auto merge and the merge queue have no
// REST, and a merge that goes through the queue is a mutation on the pull request's node id.
// One query says where the pull request stands, then one of three mutations does what that
// standing calls for — which is the shape `gh pr merge` has, and for the same reason: "merge
// this" is one intent, and which mechanism carries it out is the provider's fact, not the
// caller's choice.

/// Where a pull request stands, as far as merging it is concerned.
type private MergeStanding =
    { /// The node id every mutation names it by.
      Id : string
      Merged : bool
      Closed : bool
      IsDraft : bool
      /// `mergeStateStatus`: `CLEAN`, `BLOCKED`, `UNSTABLE`, … — whether it could go in now.
      MergeState : string
      /// The base branch has a merge queue, so "now" means "into the queue".
      QueueEnabled : bool
      AutoMergeArmed : bool
      InQueue : bool }

let private standingQuery =
    "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){pullRequest(number:$number){id state merged isDraft mergeStateStatus isMergeQueueEnabled autoMergeRequest{mergeMethod} mergeQueueEntry{id}}}}"

/// `data.repository.pullRequest`, null when the number names nothing this credential can see —
/// which GitHub also reports as a `NOT_FOUND` error, read first by `askGraphql`.
let private standingDecoder : Decoder<MergeStanding option> =
    Decode.at
        [ "repository"; "pullRequest" ]
        (Decode.option (
            Decode.object (fun get ->
                { Id = get.Required.Field "id" Decode.string
                  Merged = get.Required.Field "merged" Decode.bool
                  Closed = get.Required.Field "state" Decode.string = "CLOSED"
                  IsDraft = get.Required.Field "isDraft" Decode.bool
                  MergeState = get.Required.Field "mergeStateStatus" Decode.string
                  QueueEnabled = get.Required.Field "isMergeQueueEnabled" Decode.bool
                  AutoMergeArmed = get.Optional.Field "autoMergeRequest" Decode.value |> Option.exists (fun v -> not (Decode.Helpers.isNullValue v))
                  InQueue = get.Optional.Field "mergeQueueEntry" Decode.value |> Option.exists (fun v -> not (Decode.Helpers.isNullValue v)) })))

/// One pull request's standing, asked with `ask`: the query, and a null answer read as the
/// not-found it is.
let private standingOf
    (ask: string -> (string * JsonValue) list -> Decoder<MergeStanding option> -> Async<Result<MergeStanding option, GraphqlRefusal>>)
    (pr: PrRef)
    : Async<Result<MergeStanding, GraphqlRefusal>> =
    async {
        match!
            ask
                standingQuery
                [ "owner", Encode.string (RepoRef.owner pr.Repo)
                  "name", Encode.string (RepoRef.repo pr.Repo)
                  "number", Encode.int pr.Number ]
                standingDecoder
        with
        | Error refusal -> return Error refusal
        | Ok None -> return Error (Failed PrNotFound)
        | Ok (Some standing) -> return Ok standing
    }

/// A mutation's reply carries nothing this side reads but the absence of errors.
let private done' : Decoder<unit> = Decode.value |> Decode.map ignore

/// Could it go in right now? The three statuses `gh pr merge` treats as mergeable: clean,
/// clean but for hooks that have yet to run, and mergeable with a non-required status failing.
/// Everything else — `BLOCKED` by a review or a running check, `BEHIND`, `DIRTY`, `DRAFT`,
/// `UNKNOWN` while GitHub is still computing — is a pull request to ARM rather than merge.
let private mergeableNow (status: string) : bool =
    status = "CLEAN" || status = "HAS_HOOKS" || status = "UNSTABLE"

/// The enum GitHub's mutations take.
let private methodName (method: PrMergeMethod) : string =
    match method with
    | Squash -> "SQUASH"
    | MergeCommit -> "MERGE"
    | Rebase -> "REBASE"

let private enableAutoMerge =
    "mutation($id:ID!,$method:PullRequestMergeMethod!){enablePullRequestAutoMerge(input:{pullRequestId:$id,mergeMethod:$method}){clientMutationId}}"

let private enqueue = "mutation($id:ID!){enqueuePullRequest(input:{pullRequestId:$id}){clientMutationId}}"

let private mergeNow =
    "mutation($id:ID!,$method:PullRequestMergeMethod!){mergePullRequest(input:{pullRequestId:$id,mergeMethod:$method}){clientMutationId}}"

/// Merging one, composed against a real API base like the two above.
///
/// It ASKS FIRST, for `openOver`'s reason: GitHub answers a mutation on a pull request that
/// is already armed, already queued, or already merged with a 200 carrying an error whose
/// TEXT is the only thing that separates it from a real refusal — and a verb whose meaning
/// turns on somebody else's prose breaks when they reword it. One query makes a repeated ask
/// a question with the standing for an answer, and it is also what says WHICH mutation the
/// intent calls for.
let mergeOver (apiBase: string) (spending: Spending) : MergePr =
    fun token pr method ->
        async {
            match spending.Permit (Option.toObj token) with
            | Resilience.Hold until -> return PrMergeFailed (PrHeld (until.ToUnixTimeSeconds ()))
            | Resilience.Go ->
                let bearer = Option.toObj token
                let root = apiBase.TrimEnd '/'
                let ask (document: string) (variables: (string * JsonValue) list) (decoder: Decoder<'a>) =
                    askGraphql root spending bearer document variables decoder
                let refused (refusal: GraphqlRefusal) =
                    match refusal with
                    | Declined said -> PrMergeRefused said
                    | Failed failure -> PrMergeFailed failure
                match! standingOf ask pr with
                | Error refusal -> return refused refusal
                | Ok standing ->
                    let withId = [ "id", Encode.string standing.Id ]
                    let withMethod = ("method", Encode.string (methodName method)) :: withId
                    let after (outcome: PrMergeOutcome) (mutated: Result<unit, GraphqlRefusal>) =
                        match mutated with
                        | Ok () -> outcome
                        | Error refusal -> refused refusal
                    if standing.Merged then return PrMergeUnneeded (pr, "merged")
                    // Closed is GitHub's own state, read a moment ago; asking it to merge one
                    // would cost a request to be told the same thing in its words.
                    elif standing.Closed then return PrMergeRefused "it is closed. Reopen it first"
                    // Asked before any mutation, like closed: every route below refuses a
                    // draft, and GitHub's sentence for it names the state, not the way out.
                    elif standing.IsDraft then return PrMergeIsDraft pr
                    elif standing.InQueue then return PrMergeUnneeded (pr, "in the merge queue")
                    elif standing.AutoMergeArmed then return PrMergeUnneeded (pr, "armed to merge when its checks pass")
                    elif mergeableNow standing.MergeState && standing.QueueEnabled then
                        let! mutated = ask enqueue withId done'
                        return after (PrMergeQueued pr) mutated
                    elif mergeableNow standing.MergeState then
                        let! mutated = ask mergeNow withMethod done'
                        return after (PrMergedNow pr) mutated
                    else
                        let! mutated = ask enableAutoMerge withMethod done'
                        return after (PrMergeArmed pr) mutated
        }

let private disableAutoMerge =
    "mutation($id:ID!){disablePullRequestAutoMerge(input:{pullRequestId:$id}){clientMutationId}}"

let private dequeue = "mutation($id:ID!){dequeuePullRequest(input:{pullRequestId:$id}){clientMutationId}}"

/// Taking one back off its way in — the undoing of `mergeOver`, and it asks first for the
/// same reason: the standing says whether there is auto merge to disarm, a queue entry to
/// pull, or nothing to do. One in the queue AND armed (auto merge that has since enqueued)
/// is dequeued; GitHub drops the arming with the entry.
let unmergeOver (apiBase: string) (spending: Spending) : UnmergePr =
    fun token pr ->
        async {
            match spending.Permit (Option.toObj token) with
            | Resilience.Hold until -> return PrUnmergeFailed (PrHeld (until.ToUnixTimeSeconds ()))
            | Resilience.Go ->
                let bearer = Option.toObj token
                let root = apiBase.TrimEnd '/'
                let ask (document: string) (variables: (string * JsonValue) list) (decoder: Decoder<'a>) =
                    askGraphql root spending bearer document variables decoder
                let refused (refusal: GraphqlRefusal) =
                    match refusal with
                    | Declined said -> PrUnmergeRefused said
                    | Failed failure -> PrUnmergeFailed failure
                match! standingOf ask pr with
                | Error refusal -> return refused refusal
                | Ok standing ->
                    let withId = [ "id", Encode.string standing.Id ]
                    let after (outcome: PrUnmergeOutcome) (mutated: Result<unit, GraphqlRefusal>) =
                        match mutated with
                        | Ok () -> outcome
                        | Error refusal -> refused refusal
                    // Merged is past undoing, and it is not a refusal: nothing was asked of
                    // GitHub, and the answer is the state.
                    if standing.Merged then return PrUnmergeUnneeded (pr, "merged")
                    elif standing.InQueue then
                        let! mutated = ask dequeue withId done'
                        return after (PrMergeDequeued pr) mutated
                    elif standing.AutoMergeArmed then
                        let! mutated = ask disableAutoMerge withId done'
                        return after (PrMergeDisarmed pr) mutated
                    else return PrUnmergeUnneeded (pr, "not on its way in")
        }

let private listQuery =
    "query($owner:String!,$name:String!,$states:[PullRequestState!],$head:String,$first:Int!){repository(owner:$owner,name:$name){pullRequests(states:$states,headRefName:$head,first:$first,orderBy:{field:UPDATED_AT,direction:DESC}){nodes{number title isDraft state merged headRefName baseRefName author{login} mergeStateStatus autoMergeRequest{mergeMethod} mergeQueueEntry{id} commits(last:1){nodes{commit{statusCheckRollup{state}}}}}}}}"

/// The rollup GitHub states for a head commit, in this side's words. `null` — no checks
/// reported at all — is `ChecksNone`, as `rollupOf` has it for the REST look; `EXPECTED` is
/// a required check that has not started, which is pending, not absent.
let private rollupNamed (state: string option) : ChecksRollup =
    match state with
    | None -> ChecksNone
    | Some "SUCCESS" -> ChecksGreen
    | Some ("FAILURE" | "ERROR") -> ChecksRed
    | Some _ -> ChecksPending

/// One `pullRequests` node, `None` for a number `PrRef.create` refuses.
let private listedDecoder (repo: RepoRef) : Decoder<PrListed option> =
    Decode.object (fun get ->
        let number = get.Required.Field "number" Decode.int
        let merged = get.Required.Field "merged" Decode.bool
        let mergeState = get.Required.Field "mergeStateStatus" Decode.string
        let present (field: string) =
            get.Optional.Field field Decode.value |> Option.exists (fun v -> not (Decode.Helpers.isNullValue v))
        let rollup =
            get.Optional.At [ "commits"; "nodes" ] (Decode.list (Decode.at [ "commit"; "statusCheckRollup" ] (Decode.option (Decode.field "state" Decode.string))))
            |> Option.bind List.tryLast
            |> Option.flatten
        match PrRef.create repo number with
        | Error _ -> None
        | Ok pr ->
            Some
                { Pr = pr
                  Title = get.Required.Field "title" Decode.string
                  Author = get.Optional.At [ "author"; "login" ] Decode.string
                  Head = get.Required.Field "headRefName" Decode.string
                  Base = get.Required.Field "baseRefName" Decode.string
                  State =
                    if merged then PrMerged
                    elif get.Required.Field "state" Decode.string = "CLOSED" then PrClosed
                    else PrOpen
                  Draft = get.Required.Field "isDraft" Decode.bool
                  Checks = rollupNamed rollup
                  // `mergeableNow`'s three are mergeable; `DIRTY` is the computed conflict;
                  // everything else (`BLOCKED`, `BEHIND`, `UNKNOWN`, `DRAFT`) says nothing
                  // about whether the two branches merge, so it is not computed here.
                  Mergeable =
                    if mergeableNow mergeState then Some true
                    elif mergeState = "DIRTY" then Some false
                    else None
                  OnItsWayIn =
                    if present "mergeQueueEntry" then Some "in the merge queue"
                    elif present "autoMergeRequest" then Some "armed to merge when its checks pass"
                    else None })

/// Listing a repo's pull requests, composed against a real API base like the verbs above.
let listOver (apiBase: string) (spending: Spending) : ListPrs =
    fun token repo query ->
        async {
            match spending.Permit (Option.toObj token) with
            | Resilience.Hold until -> return Error (PrHeld (until.ToUnixTimeSeconds ()))
            | Resilience.Go ->
                let states =
                    match PrQuery.state query with
                    | PrListState.Open -> Encode.list [ Encode.string "OPEN" ]
                    | PrListState.Closed -> Encode.list [ Encode.string "CLOSED" ]
                    | PrListState.Merged -> Encode.list [ Encode.string "MERGED" ]
                    // No filter is GitHub's "all of them".
                    | PrListState.All -> Encode.nil
                let variables =
                    [ "owner", Encode.string (RepoRef.owner repo)
                      "name", Encode.string (RepoRef.repo repo)
                      "states", states
                      "head", (PrQuery.head query |> Option.map Encode.string |> Option.defaultValue Encode.nil)
                      "first", Encode.int (PrQuery.limit query) ]
                let decoder =
                    Decode.at
                        [ "repository"; "pullRequests"; "nodes" ]
                        (Decode.list (listedDecoder repo) |> Decode.map (List.choose id))
                match! askGraphql (apiBase.TrimEnd '/') spending (Option.toObj token) listQuery variables decoder with
                | Ok rows -> return Ok rows
                | Error (Failed failure) -> return Error failure
                // A query GitHub read and declined is a failure to read, said in its words.
                | Error (Declined said) -> return Error (PrUnreadable said)
        }

let private convertToDraft =
    "mutation($id:ID!){convertPullRequestToDraft(input:{pullRequestId:$id}){clientMutationId}}"

/// Drafting one again — `readyOver` the other way, asking first for the same reason. One on
/// its way in is left there: see `PrDraftOnItsWayIn`.
let draftOver (apiBase: string) (spending: Spending) : DraftPr =
    fun token pr ->
        async {
            match spending.Permit (Option.toObj token) with
            | Resilience.Hold until -> return PrDraftFailed (PrHeld (until.ToUnixTimeSeconds ()))
            | Resilience.Go ->
                let bearer = Option.toObj token
                let root = apiBase.TrimEnd '/'
                let ask (document: string) (variables: (string * JsonValue) list) (decoder: Decoder<'a>) =
                    askGraphql root spending bearer document variables decoder
                let refused (refusal: GraphqlRefusal) =
                    match refusal with
                    | Declined said -> PrDraftRefused said
                    | Failed failure -> PrDraftFailed failure
                match! standingOf ask pr with
                | Error refusal -> return refused refusal
                | Ok standing ->
                    if standing.Merged then return PrDraftUnneeded (pr, "merged")
                    elif standing.Closed then return PrDraftRefused "it is closed. Reopen it first"
                    elif standing.IsDraft then return PrDraftUnneeded (pr, "a draft")
                    elif standing.InQueue then return PrDraftOnItsWayIn (pr, "in the merge queue")
                    elif standing.AutoMergeArmed then return PrDraftOnItsWayIn (pr, "armed to merge when its checks pass")
                    else
                        match! ask convertToDraft [ "id", Encode.string standing.Id ] done' with
                        | Ok () -> return PrMarkedDraft pr
                        | Error refusal -> return refused refusal
        }

let private markReady =
    "mutation($id:ID!){markPullRequestReadyForReview(input:{pullRequestId:$id}){clientMutationId}}"

/// Undrafting one — `openOver`'s draft flag undone, and it asks first for `mergeOver`'s
/// reason: the standing says whether there is a draft to undraft at all.
let readyOver (apiBase: string) (spending: Spending) : ReadyPr =
    fun token pr ->
        async {
            match spending.Permit (Option.toObj token) with
            | Resilience.Hold until -> return PrReadyFailed (PrHeld (until.ToUnixTimeSeconds ()))
            | Resilience.Go ->
                let bearer = Option.toObj token
                let root = apiBase.TrimEnd '/'
                let ask (document: string) (variables: (string * JsonValue) list) (decoder: Decoder<'a>) =
                    askGraphql root spending bearer document variables decoder
                let refused (refusal: GraphqlRefusal) =
                    match refusal with
                    | Declined said -> PrReadyRefused said
                    | Failed failure -> PrReadyFailed failure
                match! standingOf ask pr with
                | Error refusal -> return refused refusal
                | Ok standing ->
                    if standing.Merged then return PrReadyUnneeded (pr, "merged")
                    elif standing.Closed then return PrReadyRefused "it is closed. Reopen it first"
                    elif not standing.IsDraft then return PrReadyUnneeded (pr, "ready for review")
                    else
                        match! ask markReady [ "id", Encode.string standing.Id ] done' with
                        | Ok () -> return PrMarkedReady pr
                        | Error refusal -> return refused refusal
        }

// --- the hook subscription -------------------------------------------------------------------
// Push, where the deployment can take it. A delivery does not tell this session anything —
// it tells it to LOOK, and the poll above is still what produces every fact. So this is an
// accelerator with no second code path behind it: where hooks are configured a transition
// lands in seconds, and where they are not the interval above is unchanged.

/// Where a delivery carries the repository it concerns.
///
/// One of the three provider-shaped strings this feature puts in front of the Manager, with
/// the two the doorbells add below — and they go there as DATA, inside a filter the Manager
/// stores and compares without ever knowing what it means. That is the whole trade: the
/// Manager relays, this file knows.
let repoPath : FieldPath =
    match FieldPath.create "body.repository.full_name" with
    | Ok path -> path
    | Error e -> failwithf "github repo path: %s" e

/// What this session asks to be forwarded: deliveries naming this repo. Per REPO and not
/// per pull request, because that is what a delivery names — the poke is repo-wide and the
/// poller decides which of its watches moved.
let filterFor (repo: RepoRef) : DeliveryFilter = { Where = [ repoPath, RepoRef.value repo ] }

/// The hook subscriptions this session holds, one per watched repo.
type PrHooks =
    { /// Reconcile against the repos currently watched — at boot, and after every watch or
      /// unwatch. The same shape as `PrWatchers.Apply`, for the same reason: the log's
      /// watches are the one source of what is subscribed, so the two cannot drift.
      Apply : RepoRef list -> unit
      /// Which repo a delivery concerns, from the subscription it names.
      ///
      /// Read from THIS session's own records, never from the delivery. That is what makes
      /// "a delivery is a poke" true rather than aspirational: the body is never parsed, so
      /// there is nothing in it to be wrong about or to lie with.
      RepoOf : string -> RepoRef option }

module PrHooks =

    /// A session that subscribes to nothing — the composition default, and what a session
    /// with no control channel gets. Not an error state: polling is the mechanism.
    let none : PrHooks =
        { Apply = fun _ -> ()
          RepoOf = fun _ -> None }

/// The subscriptions held for a set of keys, reconciled against the set wanted now: what
/// `hooks` and `wakes` both are, over different keys. `Apply` subscribes each key that is
/// new and drops each that went; the answer to `KeyOf` is read from what this holds.
///
/// Every failure is logged and dropped, deliberately: a subscription that could not be made
/// costs latency and nothing else, because the poll still runs. Failing the watch over it
/// would make an optional accelerator a required dependency.
type private Held<'Key> =
    { Apply : 'Key list -> unit
      KeyOf : string -> 'Key option }

let private held
    (describe: 'Key -> string)
    (subscribe: 'Key -> Async<Result<string, string>>)
    (unsubscribe: string -> Async<Result<bool, string>>)
    : Held<'Key> =

    // `None` is claimed-but-not-yet-acknowledged: the slot is taken synchronously so a
    // second reconcile arriving before the Manager answers cannot subscribe twice.
    let mutable held : ('Key * string option) list = []

    { Apply =
        fun keys ->
            let wanted = List.distinct keys
            for key in wanted do
                if held |> List.exists (fun (k, _) -> k = key) |> not then
                    held <- held @ [ key, None ]
                    Async.StartImmediate (
                        async {
                            match! subscribe key with
                            | Ok id ->
                                held <- held |> List.map (fun (k, current) -> if k = key then k, Some id else k, current)
                            | Error e ->
                                eprintfn "hook subscription for %s failed. The session polls instead. Reason: %s" (describe key) e
                                held <- held |> List.filter (fun (k, _) -> k <> key)
                        })
            for key, id in held |> List.filter (fun (k, _) -> not (List.contains k wanted)) do
                held <- held |> List.filter (fun (k, _) -> k <> key)
                match id with
                | Some subscriptionId ->
                    Async.StartImmediate (
                        async {
                            match! unsubscribe subscriptionId with
                            | Ok _ -> ()
                            | Error e -> eprintfn "dropping hook subscription for %s failed: %s" (describe key) e
                        })
                // Dropped before the Manager answered: the id to drop does not exist yet,
                // so the subscription outlives what wanted it. A launch's ordinary
                // subscription goes when the launch ends. A doorbell goes when the next
                // launch is up, which replaces them all. Rare, and bounded by that.
                | None -> ()
      KeyOf =
        fun id ->
            held
            |> List.tryPick (fun (key, current) -> if current = Some id then Some key else None) }

/// Build the reconciler over the Manager's hook control leg.
let hooks
    (subscribe: DeliveryFilter -> Async<Result<string, string>>)
    (unsubscribe: string -> Async<Result<bool, string>>)
    : PrHooks =
    let repos = held RepoRef.value (filterFor >> subscribe) unsubscribe
    { Apply = repos.Apply
      RepoOf = repos.KeyOf }

// --- the doorbells -----------------------------------------------------------------------------
// What starts this session while it is stopped, where the deployment takes hooks: a doorbell
// the Manager keeps after this launch ends (`HookWake`). A ring carries nothing, and the
// session's first look after it starts is the catch-up, so a doorbell only has to be narrow
// enough that it rings for this session's own pull requests, and wide enough that it rings
// for every change a watch announces.

let private pathOf (raw: string) : FieldPath =
    match FieldPath.create raw with
    | Ok path -> path
    | Error e -> failwithf "github path %s: %s" raw e

/// Where a `pull_request`, `pull_request_review` or `pull_request_review_comment` delivery
/// carries the number. These carry every change but the checks: a merge, a close, a reopen,
/// a push, auto merge armed or disarmed, the queue taking or ejecting it, a draft flipped,
/// and a review.
let prNumberPath : FieldPath = pathOf "body.pull_request.number"

/// Where a `check_suite` delivery names the commit it ran on. It names the pull request only
/// in an array, which a path cannot index, so the head commit is what a doorbell matches.
let checkSuiteHeadPath : FieldPath = pathOf "body.check_suite.head_sha"

/// The doorbells one watched pull request asks for: its number, and while it is open and
/// has been looked at, the head commit its checks run on. A push moves the head, rings the
/// number's doorbell, and the next look declares the new head.
let wakeFiltersFor (row: PrWatchRow) : DeliveryFilter list =
    let repo = repoPath, RepoRef.value row.Pr.Repo
    [ yield { Where = [ repo; prNumberPath, string row.Pr.Number ] }
      match row.Snapshot with
      | Some snapshot when snapshot.State = PrOpen -> yield { Where = [ repo; checkSuiteHeadPath, snapshot.HeadSha ] }
      | Some _
      | None -> () ]

/// The doorbells this session holds, one for each filter and person.
type PrWakes =
    { /// Reconcile against the watches as the poller has them now: at boot, after every
      /// watch or unwatch, and after every look, which is when a head commit moves.
      Apply : PrWatchRow list -> unit }

module PrWakes =

    /// A session that leaves no doorbell: one with no control channel.
    let none : PrWakes = { Apply = ignore }

/// Build the doorbells over the Manager's hook control leg. A doorbell runs for the person
/// whose watch it is, and a watch by a peer who is nobody's account leaves none: no grant of
/// theirs could cover the session.
let wakes
    (subscribe: DeliveryFilter -> UserId -> Async<Result<string, string>>)
    (unsubscribe: string -> Async<Result<bool, string>>)
    : PrWakes =
    let bells =
        held
            (fun (filter: DeliveryFilter, person) ->
                sprintf
                    "%s, for %s"
                    (filter.Where |> List.map (fun (path, value) -> sprintf "%s=%s" (FieldPath.render path) value) |> String.concat " ")
                    (UserId.value person))
            (fun (filter, person) -> subscribe filter person)
            unsubscribe
    { Apply =
        fun rows ->
            rows
            |> List.collect (fun row ->
                match row.Watcher with
                | Principal.User person -> wakeFiltersFor row |> List.map (fun filter -> filter, person)
                | Principal.Peer _ -> [])
            |> bells.Apply }

// --- the agent tools: list_prs, create_pr, ready_pr, draft_pr, merge_pr, unmerge_pr, watch_pr,
// unwatch_pr
//
// The GitHub-flavoured entries `AgentTools.fs`'s registry used to declare directly,
// moved here for the reason this file's own header states: everything GitHub-specific
// about a session's pull requests belongs in exactly one place, and "auto merge armed" and
// "what a merge queue ejecting an entry looks like" are GitHub-specific sentences. The
// `pull_requests` query just above (`PrWatches.fs`) is the precedent this follows for a
// QUERY — declared by the file that knows the provider, merged in by a registry that does
// not. This is the same move for three COMMANDS: contributed through
// `AgentCapabilities.Repos.ProviderTools`, which `AgentTools.fs` merges into `yession`'s
// tool list without knowing this file, or GitHub, exists. Wire names do not move — still
// `mcp__yession__create_pr` and so on, because `yession` is the tool's namespace regardless
// of who wrote its prose. A GitLab adapter contributes its own list the same way, through
// the same field, and never touches this one.

open Yession.Domain.Agent
open Yession.Domain.Tools
open Yession.Session

/// A body that always answers, the way every tool in `AgentTools.fs` does: `Error` is
/// reserved for the call never happening (arguments that could not be read), not for a call
/// that ran and went badly.
let private ok (body: Async<string>) : Async<Result<ToolAnswer, string>> =
    async {
        let! text = body
        return Ok (ToolAnswer.text text)
    }

let private withRepo (raw: string) (inner: RepoRef -> Async<string>) : Async<string> =
    async {
        match RepoRef.create raw with
        | Error e -> return sprintf "not a repo name: %s" e
        | Ok repo -> return! inner repo
    }

let private watchPr (capabilities: AgentCapabilities) (raw: string) (number: int) : Async<string> =
    withRepo raw (fun repo ->
        async {
            match! capabilities.Repos.WatchPr repo number with
            | Ok outcome -> return AgentTools.renderCommandOutcome outcome
            | Error e -> return sprintf "could not watch that pull request: %s" e
        })

let private unwatchPr (capabilities: AgentCapabilities) (raw: string) (number: int) : Async<string> =
    withRepo raw (fun repo ->
        async {
            match! capabilities.Repos.UnwatchPr repo number with
            | Ok outcome -> return AgentTools.renderCommandOutcome outcome
            | Error e -> return sprintf "could not stop watching that pull request: %s" e
        })

let private createPr
    (capabilities: AgentCapabilities)
    (raw: string)
    (head: string)
    (onto: string)
    (title: string)
    (body: string option)
    (draft: bool)
    : Async<string> =
    withRepo raw (fun repo ->
        async {
            match PrDraft.create repo head onto title body draft with
            // A draft the domain refused never reaches the gate: nothing was proposed,
            // nobody was asked, and the sentence names the argument to fix.
            | Error e -> return e
            | Ok drafted ->
                match! capabilities.Repos.CreatePr drafted with
                | Ok outcome -> return AgentTools.renderCommandOutcome outcome
                | Error e -> return sprintf "could not open the pull request: %s" e
        })

let private mergePr (capabilities: AgentCapabilities) (raw: string) (number: int) (method: string) : Async<string> =
    withRepo raw (fun repo ->
        async {
            match PrMergeMethod.create method with
            // A method the domain refuses never reaches the gate, like a draft it refuses.
            | Error e -> return e
            | Ok method ->
                match! capabilities.Repos.MergePr repo number method with
                | Ok outcome -> return AgentTools.renderCommandOutcome outcome
                | Error e -> return sprintf "could not merge the pull request: %s" e
        })

let private readyPr (capabilities: AgentCapabilities) (raw: string) (number: int) : Async<string> =
    withRepo raw (fun repo ->
        async {
            match! capabilities.Repos.ReadyPr repo number with
            | Ok outcome -> return AgentTools.renderCommandOutcome outcome
            | Error e -> return sprintf "could not mark the pull request ready: %s" e
        })

let private draftPr (capabilities: AgentCapabilities) (raw: string) (number: int) : Async<string> =
    withRepo raw (fun repo ->
        async {
            match! capabilities.Repos.DraftPr repo number with
            | Ok outcome -> return AgentTools.renderCommandOutcome outcome
            | Error e -> return sprintf "could not make the pull request a draft: %s" e
        })

let private listPrs (capabilities: AgentCapabilities) (raw: string) (query: PrQuery) : Async<string> =
    withRepo raw (fun repo ->
        async {
            match! capabilities.Repos.ListPrs repo query with
            | Ok listing -> return listing
            | Error e -> return sprintf "could not list the pull requests: %s" e
        })

let private unmergePr (capabilities: AgentCapabilities) (raw: string) (number: int) : Async<string> =
    withRepo raw (fun repo ->
        async {
            match! capabilities.Repos.UnmergePr repo number with
            | Ok outcome -> return AgentTools.renderCommandOutcome outcome
            | Error e -> return sprintf "could not take the pull request back: %s" e
        })

/// `watch_pr`/`unwatch_pr`'s pair, and every other verb's that takes one pull request:
/// which repo, and which pull request on it.
let private repoNumber : ToolArgs<string * int> =
    toolArgs {
        let! repo = ToolArgs.text "repo" "owner/name"
        and! number = ToolArgs.integer "number" "the pull request number"
        return repo, number
    }

/// The tools, built from a turn's capabilities exactly the way `AgentTools.fs`'s
/// `verbs` builds every other one — descriptor paired with body, so a tool cannot be
/// declared without being callable. Merged into the `yession` registry through
/// `AgentCapabilities.Repos.ProviderTools`.
let providerTools (capabilities: AgentCapabilities) : (ToolDescriptor * (string -> Async<Result<ToolAnswer, string>>)) list =
    let tool = AgentTools.tool
    [ tool
          "list_prs"
          "List the pull requests of a repository on GitHub as they are now. The list has all of them, whoever opened them, watched or not. For each one, it gives the number, title, branches and author. For an open one, it also says whether it is a draft, and it gives its checks. It also says whether an open one conflicts, and whether it is on its way in (armed to merge, or in the merge queue). The most recently updated come first. This tool only looks. It changes nothing and says nothing later. To be told when one changes, use watch_pr. The pull_requests query gives the ones that this session already watches. This tool reads with the GitHub credential of the person whose turn this is. A \"cannot see it\" on a repo that exists means that their credential cannot reach it."
          (toolArgs {
              let! repo = ToolArgs.text "repo" "owner/name"
              and! state = ToolArgs.textOption "state" "\"open\" (the default), \"closed\", \"merged\" or \"all\""
              and! head = ToolArgs.textOption "head" "only those from this branch, e.g. \"claude/fix-the-thing\""
              and! limit = ToolArgs.integerOption "limit" "how many, from 1 to 50. The default is 20"
              // Read into a `PrQuery` by the domain, which is where a state word or a limit
              // is refused.
              return PrQuery.create state head limit |> Result.map (fun query -> repo, query)
           })
          (AgentTools.whenValid (fun (repo, query) -> ok (listPrs capabilities repo query)))
      tool
          AgentTools.ToolName.CreatePr
          "Open a pull request on GitHub from a branch that is already pushed. The commits must be on GitHub first. Push them from a terminal with execute_command. This tool opens the pull request and does nothing else. It answers with the number as `owner/repo#n`. watch_pr takes the number in this form. This session says nothing more about a pull request that nobody watches. If one is already open from the same branch onto the same base, this tool changes nothing and reports that one. So it is safe to call it twice. It spends the GitHub credential of the person whose turn this is. A \"cannot see it\" on a repo that exists means that their credential cannot reach that repo. Say so, and do not retry. Everyone in the session sees the pull request open in the timeline. When GitHub will not open it, GitHub says why in its own words, and that sentence comes back. Examples: no commits between the two branches, or a head branch that GitHub cannot find."
          (toolArgs {
              let! repo = ToolArgs.text "repo" "owner/name"
              // The two branches are read as they were written and turned into a draft by
              // the domain, which is where the refusals live (`PrDraft.create`).
              and! head =
                  ToolArgs.text
                      "head"
                      "the branch that has the work, e.g. \"claude/fix-the-thing\". For a branch on a fork, use \"owner:branch\""
              and! onto = ToolArgs.text "base" "the branch it is for, e.g. \"master\". It has no default. Always name it"
              and! title = ToolArgs.text "title" "the pull request title, e.g. \"fix: a closed terminal ends its block\""
              and! body = ToolArgs.textOption "body" "the description, in markdown. Omit it for no description"
              and! draft =
                  ToolArgs.flag
                      "draft"
                      "true to open it as a draft. A draft is on the record, but it explicitly does not ask for review yet. A draft cannot merge. When it is ready, ready_pr undrafts it"
              return repo, head, onto, title, body, draft
           })
          (fun (repo, head, onto, title, body, draft) -> ok (createPr capabilities repo head onto title body draft))
      tool
          "ready_pr"
          "Mark a draft pull request on GitHub ready for review. This undoes the draft flag of create_pr. A draft needs this before merge_pr can take it. draft_pr does the opposite. If the pull request is not a draft, or has merged, the answer says so and nothing changes. So it is safe to call it twice. It spends the GitHub credential of the person whose turn this is. Everyone in the session sees the act in the timeline. When GitHub will not do it, GitHub says why in its own words, and that sentence comes back."
          repoNumber
          (fun (repo, number) -> ok (readyPr capabilities repo number))
      tool
          "draft_pr"
          "Change an open pull request on GitHub back into a draft. This is the opposite of ready_pr. The pull request stays on the record, but it no longer asks for review. Do not use this to hold a merge. A pull request does not merge if nobody calls merge_pr on it. If it is on its way in (auto merge armed, or in the merge queue), it stays there, and the answer says so. To stop it first, call unmerge_pr. If it is already a draft, or has merged, the answer says so and nothing changes. So it is safe to call it twice. It spends the GitHub credential of the person whose turn this is. Everyone in the session sees the act in the timeline. When GitHub will not do it, GitHub says why in its own words, and that sentence comes back."
          repoNumber
          (fun (repo, number) -> ok (draftPr capabilities repo number))
      tool
          AgentTools.ToolName.MergePr
          "Merge a pull request on GitHub by the route that its state allows. If its checks are still running, it is set to merge automatically when they pass. This is auto merge, and watch_pr then reports it as armed. If it is mergeable now and the base branch has a merge queue, it goes into the queue. That is reported as queued. An armed one is also reported as queued after its checks pass and GitHub enqueues it. If it is mergeable now and there is no queue, it merges at once. The answer says which route happened. The session then starts to watch it (as watch_pr would), so the timeline says when it lands. The timeline also says when a merge queue ejects it, which reads as stalled. If it is already armed, queued or merged, the answer says so and nothing changes. So it is safe to call it twice. A draft does not merge. Undraft it with ready_pr first. It spends the GitHub credential of the person whose turn this is. What lands on the base branch is theirs. Everyone in the session sees the act in the timeline. When GitHub will not do it, GitHub says why in its own words, and that sentence comes back. Examples: auto merge is not allowed on the repository, a review is still required, or the method is not allowed."
          (toolArgs {
              let! repo, number = repoNumber
              // `squash` unless said otherwise, for `PrMergeMethod.create`'s reason.
              and! method =
                  ToolArgs.textOption
                      "method"
                      "how the commits land. Give \"squash\" (the default), \"merge\" (a merge commit) or \"rebase\""
              return repo, number, method |> Option.defaultValue "squash"
           })
          (fun (repo, number, method) -> ok (mergePr capabilities repo number method))
      tool
          "unmerge_pr"
          "Stop a pull request on GitHub on its way in. If auto merge is armed, this tool disarms it. If the pull request is in the merge queue, this tool removes it from the queue. This tool undoes merge_pr. It is the only undo, because a merged pull request stays merged. If the pull request already merged, or was never on its way in, the answer says so and nothing changes. A watch on it then reports stalled, which is its true state. It spends the GitHub credential of the person whose turn this is. Everyone in the session sees the act in the timeline."
          repoNumber
          (fun (repo, number) -> ok (unmergePr capabilities repo number))
      tool
          AgentTools.ToolName.WatchPr
          "Watch a pull request on GitHub. The session polls it. The timeline announces when it merges, closes or reopens, and when its checks pass or fail. The timeline also announces when auto merge is armed (armed) and when it enters the merge queue (queued). It also announces when the pull request is on neither while it is still open (stalled). Stalled means disarmed, or ejected from the queue without a merge. Nothing else reports a stall. The pull_requests query gives the current state of every watched pull request. This tool reads it with the credential of the person whose turn this is. A \"cannot see it\" on a pull request that exists means that their GitHub credential cannot reach that repo. If the pull request is already watched, the answer gives its state and nothing changes."
          repoNumber
          (fun (repo, number) -> ok (watchPr capabilities repo number))
      tool
          "unwatch_pr"
          "Stop watching a pull request. The session stops polling it and says nothing more about it. Everyone sees the stop in the timeline."
          repoNumber
          (fun (repo, number) -> ok (unwatchPr capabilities repo number)) ]
