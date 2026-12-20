module Yession.Tests.Resilience

// The client's two network legs when they fail — the durable history feed (HTTP) and the
// session transport (the data channel) — at the seams where they actually fail.
//
// Integration, not E2E, and deliberately so: the socket is a FUNCTION here, so "the network
// is down" is a value the test chooses rather than a server it has to kill and a race it has
// to win. Everything on either side of that function is production code — the real
// `EventFetch.overHttp` (URL scheme, chunk math, JSONL codec), the real resilience policy
// that ships in the browser, the real read loop (decided by `ClientModel`, carried out by
// `Client.connect`), and the real Session host on the other end of an in-memory channel.
// That combination — durable history over HTTP, collaborative state over the data channel —
// is precisely the one the browser runs, and the one no existing suite covered.
//
// What these pin:
//   * a failed read is REPORTED, not silently turned into an empty final page (which is what
//     made the original bug invisible: the loop read "nothing new yet" and re-requested
//     forever, while drafts, title, and presence kept syncing over the data channel);
//   * retries happen only where retrying can help, on a bounded schedule, in zero real time
//     (the clock is injected, so backoff is asserted rather than slept through);
//   * the client stays fully usable while history is stalled — writing, sending, and
//     collaborating are local-first CRDT operations that never touch the feed;
//   * the feed recovers on its own, resuming from where consumption stopped;
//   * and the session lifecycle keeps the promise the model makes — a dropped session comes
//     back and resumes, a refused one does not, and a transport that never opens settles with
//     a reason instead of leaving the shell on "connecting" forever.

open System
open Fable.Core
open Fable.Pyxpecto
open Yjs
open Ylmish
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Link
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.App
open Yession.Host
open Yession.Tests.Support
open Yession.Peer
open Yession.App.Codecs

// --- Test clock: the whole point of injecting `Sleep` ------------------------------------

/// A sleep that records what it was asked to wait for and returns at once, so a policy's
/// entire backoff sequence is asserted in zero real time.
let private recordingSleep (log: ResizeArray<TimeSpan>) : TimeSpan -> Async<unit> =
    fun delay -> async { log.Add delay }

/// Jitter's entropy, pinned. `0.0` yields the un-spread delay (`d - d·spread·0`), so the
/// schedule under test is exactly the one the combinators describe.
let private noJitter : unit -> float = fun () -> 0.0

let private ms (n: float) = TimeSpan.FromMilliseconds n

// --- Schedules ---------------------------------------------------------------------------

let private scheduleTests =
    testList "Schedules are values" [
        testCase "a constant schedule retries a fixed number of times, then retires" <| fun () ->
            let schedule = Resilience.Schedule.constant (ms 50.0) 3
            Expect.equal
                [ for n in 1 .. 4 -> schedule n ]
                [ Some (ms 50.0); Some (ms 50.0); Some (ms 50.0); None ]
                "three retries at 50ms, then no further attempt"

        testCase "exponential backoff doubles, saturates at the cap, and retires" <| fun () ->
            let schedule = Resilience.Schedule.exponential (ms 100.0) 2.0 (ms 500.0) 6
            Expect.equal
                [ for n in 1 .. 7 -> schedule n |> Option.map (fun d -> d.TotalMilliseconds) ]
                [ Some 100.0; Some 200.0; Some 400.0; Some 500.0; Some 500.0; Some 500.0; None ]
                "100, 200, 400, then pinned to the 500ms ceiling, then retired"

        testCase "jitter spreads delays downward within its fraction and never past it" <| fun () ->
            let inner = Resilience.Schedule.constant (ms 1000.0) 3
            // The extremes of `random`'s range bound the spread; `0.5` means "up to half off".
            let atZero = Resilience.Schedule.jittered 0.5 (fun () -> 0.0) inner
            let atOne = Resilience.Schedule.jittered 0.5 (fun () -> 0.999) inner
            Expect.equal (atZero 1) (Some (ms 1000.0)) "no jitter draw leaves the delay whole"
            Expect.isTrue
                (match atOne 1 with
                 | Some d -> d.TotalMilliseconds >= 500.0 && d.TotalMilliseconds < 501.0
                 | None -> false)
                "a maximal draw takes off (almost) exactly the spread — never more"
            Expect.equal (atZero 4) None "jitter preserves the inner schedule's retirement"
    ]

// --- The interpreter ---------------------------------------------------------------------

/// An operation that fails `failures` times with `fault`, then succeeds. Counts its calls.
let private flaky (calls: int ref) (failures: int) (fault: Client.FeedFault) =
    fun (_: unit) ->
        async {
            calls.Value <- calls.Value + 1
            if calls.Value <= failures then return Error fault else return Ok "served"
        }

let private guardTests =
    testList "Policy.guard" [
        testCaseAsync "a transient fault is retried on the schedule until it succeeds" <|
            async {
                let calls = ref 0
                let delays = ResizeArray<TimeSpan> ()
                let observed = ResizeArray<Resilience.Attempt<Client.FeedFault>> ()
                let policy : Resilience.Policy<Client.FeedFault> =
                    { Schedule = Resilience.Schedule.exponential (ms 250.0) 2.0 (ms 10000.0) 5
                      Classify = Client.FeedFault.verdict
                      Sleep = recordingSleep delays
                      Observe = observed.Add }
                let! result =
                    Resilience.Policy.guard policy (flaky calls 3 (Client.FeedUnreachable "ECONNREFUSED")) ()
                Expect.equal result (Ok "served") "the fourth attempt got through"
                Expect.equal calls.Value 4 "three failures, then one success — no extra attempts"
                Expect.equal
                    [ for d in delays -> d.TotalMilliseconds ]
                    [ 250.0; 500.0; 1000.0 ]
                    "waited the schedule's delays, in order, and only between attempts"
                Expect.equal [ for a in observed -> a.Number ] [ 1; 2; 3 ] "every failed attempt was observed"
                Expect.isTrue
                    (observed |> Seq.forall (fun a -> a.Retrying.IsSome))
                    "each observed failure was still going to be retried"
            }

        testCaseAsync "a fault the policy does not handle fails on the first attempt" <|
            async {
                let calls = ref 0
                let delays = ResizeArray<TimeSpan> ()
                let observed = ResizeArray<Resilience.Attempt<Client.FeedFault>> ()
                let policy : Resilience.Policy<Client.FeedFault> =
                    { Schedule = Resilience.Schedule.constant (ms 10.0) 5
                      Classify = Client.FeedFault.verdict
                      Sleep = recordingSleep delays
                      Observe = observed.Add }
                // 401 is a decision, not a hiccup: retrying it only hammers the session.
                let! result = Resilience.Policy.guard policy (flaky calls 99 (Client.FeedRefused 401)) ()
                Expect.equal result (Error (Client.FeedRefused 401)) "the fault is returned, unchanged"
                Expect.equal calls.Value 1 "an unhandled fault is never retried"
                Expect.equal delays.Count 0 "and never waited on"
                Expect.equal [ for a in observed -> a.Retrying ] [ None ] "observed once, as final"
            }

        testCaseAsync "once the schedule retires, the last error is returned — never a fake success" <|
            async {
                let calls = ref 0
                let policy : Resilience.Policy<Client.FeedFault> =
                    { Schedule = Resilience.Schedule.constant (ms 10.0) 2
                      Classify = Client.FeedFault.verdict
                      Sleep = recordingSleep (ResizeArray ())
                      Observe = ignore }
                let! result = Resilience.Policy.guard policy (flaky calls 99 (Client.FeedUnreachable "offline")) ()
                Expect.equal result (Error (Client.FeedUnreachable "offline")) "the failure survives as a failure"
                Expect.equal calls.Value 3 "one attempt plus the schedule's two retries — bounded"
            }
    ]

/// A fault whose classification is whatever its case says, so a verdict reaches `guard`
/// directly instead of through a transport that has to be talked into producing one. The
/// feed's own faults cannot carry a window — its provider is the session, which names none.
type private Flaky =
    | Congested
    | HeldFor of TimeSpan
    | Refused
    /// What a breaker's refusal reports: the moment it will ask again.
    | Shut of DateTimeOffset

/// An operation that never succeeds. Counts its calls, so a budget can be asserted.
let private alwaysFailing (calls: int ref) (fault: 'fault) : unit -> Async<Result<string, 'fault>> =
    fun (_: unit) ->
        async {
            calls.Value <- calls.Value + 1
            return Error fault
        }

/// A policy over `Flaky` that honours a named window and refuses nothing else.
let private held (delays: ResizeArray<TimeSpan>) (retries: int) : Resilience.Policy<Flaky> =
    { Schedule = Resilience.Schedule.constant (ms 10.0) retries
      Classify =
        function
        | Congested -> Resilience.Retry
        | HeldFor window -> Resilience.RetryAfter window
        | Refused | Shut _ -> Resilience.Fatal
      Sleep = recordingSleep delays
      Observe = ignore }

let private verdictTests =
    testList "A provider that names its own window" [
        testCaseAsync "waits that window instead of the schedule's delay" <|
            async {
                let delays = ResizeArray<TimeSpan> ()
                let! _ = Resilience.Policy.guard (held delays 3) (alwaysFailing (ref 0) (HeldFor (ms 900.0))) ()
                Expect.equal
                    [ for d in delays -> d.TotalMilliseconds ]
                    [ 900.0; 900.0; 900.0 ]
                    "the provider's window replaced the schedule's 10ms, every time"
            }

        testCaseAsync "does not thereby buy itself more attempts than the schedule allows" <|
            async {
                let calls = ref 0
                let! _ = Resilience.Policy.guard (held (ResizeArray ()) 3) (alwaysFailing calls (HeldFor (ms 900.0))) ()
                Expect.equal calls.Value 4 "one attempt plus the schedule's three — the budget is still the schedule's"
            }
    ]

// --- One classification of an HTTP answer --------------------------------------------------

let private httpTests =
    testList "What an HTTP answer says about trying again" [
        testCase "nothing answered at all is the most retryable thing that can happen" <| fun () ->
            // The case a status cannot express, and the one every port here used to flatten
            // into a zero — which then reads as a decision rather than a dropped packet.
            Expect.equal (Resilience.Http.verdict Resilience.Http.Unreached) Resilience.Retry "no answer is not a no"

        testCase "a status says whether asking again can help" <| fun () ->
            let answered status = Resilience.Http.verdict (Resilience.Http.Answered (status, None))
            Expect.equal (answered 500) Resilience.Retry "the other end is in trouble"
            Expect.equal (answered 503) Resilience.Retry "and says so"
            Expect.equal (answered 408) Resilience.Retry "it asked for a moment"
            Expect.equal (answered 429) Resilience.Retry "too many, with no window named"
            Expect.equal (answered 401) Resilience.Fatal "a credential is not fixed by waiting"
            Expect.equal (answered 404) Resilience.Fatal "nor is a thing that is not there"

        testCase "a window the provider named beats any backoff invented here" <| fun () ->
            let window = TimeSpan.FromSeconds 90.0
            let named status = Resilience.Http.verdict (Resilience.Http.Answered (status, Some window))
            Expect.equal (named 429) (Resilience.RetryAfter window) "the RFC's status for it"
            Expect.equal (named 503) (Resilience.RetryAfter window) "and the other one"
            Expect.equal (named 403) (Resilience.RetryAfter window) "which is how github says too many"
            // A `retry-after` beside a decision is a header on a refusal, not a promise to
            // reconsider it — honouring one there would retry an unauthorized call on a timer.
            Expect.equal (named 401) Resilience.Fatal "a window does not resurrect a decision"
    ]

// --- Deadlines ----------------------------------------------------------------------------

/// A computation that never settles — the hang a deadline exists for. Used as the operation
/// (a request that never answers) and as the clock (a limit that never expires).
let private never () : Async<'a> = Async.FromContinuations (fun _ -> ())

/// A sleep that expires the instant it is asked to wait, so a deadline fires with no clock.
let private instant : TimeSpan -> Async<unit> = fun _ -> async { return () }

let private deadlineTests =
    testList "Policy.deadline" [
        testCaseAsync "an operation that answers inside the limit is handed back untouched" <|
            async {
                let bounded : unit -> Async<Result<string, Flaky>> =
                    (fun (_: unit) -> async { return Ok "served" })
                    |> Resilience.Policy.deadline (fun _ -> never ()) (ms 10.0) Congested (fun _ -> Some Refused)
                let! result = bounded ()
                Expect.equal result (Ok "served") "the limit never came due, so it never spoke"
            }

        testCaseAsync "an operation that never answers settles as the timeout fault" <|
            async {
                let bounded : unit -> Async<Result<string, Flaky>> =
                    (fun (_: unit) -> never ())
                    |> Resilience.Policy.deadline instant (ms 10.0) Congested (fun _ -> Some Refused)
                let! result = bounded ()
                Expect.equal result (Error Congested) "a hang is a fault a policy can act on, not a wait forever"
            }

        testCase "an answer that arrives after the deadline is dropped" <| fun () ->
            // The invariant behind the guard: a continuation called twice is a caller
            // resumed twice, and both sides of this race can finish.
            let mutable late : (Result<string, Flaky> -> unit) option = None
            let bounded : unit -> Async<Result<string, Flaky>> =
                (fun (_: unit) -> Async.FromContinuations (fun (ok, _, _) -> late <- Some ok))
                |> Resilience.Policy.deadline instant (ms 10.0) Congested (fun _ -> Some Refused)
            let settled = ResizeArray<Result<string, Flaky>> ()
            Async.StartWithContinuations (bounded (), settled.Add, ignore, ignore)
            Expect.equal (List.ofSeq settled) [ Error Congested ] "the deadline answered first"
            late |> Option.iter (fun answer -> answer (Ok "served"))
            Expect.equal (List.ofSeq settled) [ Error Congested ] "and the late answer reached nobody"

        testCaseAsync "an operation that throws settles as the fault the throw maps to" <|
            async {
                let bounded : unit -> Async<Result<string, Flaky>> =
                    (fun (_: unit) -> async { return failwith "the store is gone" })
                    |> Resilience.Policy.deadline (fun _ -> never ()) (ms 10.0) Congested (fun _ -> Some Refused)
                let! result = bounded ()
                Expect.equal result (Error Refused) "a throw is a fault on the railway, not an exception past it"
            }

        testCaseAsync "an operation that throws what nobody expected raises it" <|
            async {
                // A throw nobody foresaw is a defect: settled as a fault, it would be retried
                // or gone without, and never seen.
                let bounded : unit -> Async<Result<string, Flaky>> =
                    (fun (_: unit) -> async { return failwith "a defect" })
                    |> Resilience.Policy.deadline (fun _ -> never ()) (ms 10.0) Congested (fun _ -> None)
                let! result = bounded () |> Async.Catch
                Expect.isTrue
                    (match result with Choice2Of2 error -> error.Message = "a defect" | Choice1Of2 _ -> false)
                    "the throw reached the caller as itself"
            }

        testCaseAsync "under a guard, a throw is ruled on like any other fault" <|
            async {
                // The case the decorator exists for: a throw used to skip the policy and
                // leave through the caller's exception path, so a retry nobody refused
                // was never made.
                let calls = ref 0
                let delays = ResizeArray<TimeSpan> ()
                let throwingOnce (_: unit) : Async<Result<string, Flaky>> =
                    async {
                        calls.Value <- calls.Value + 1
                        if calls.Value = 1 then return failwith "dropped" else return Ok "served"
                    }
                let guarded =
                    throwingOnce
                    |> Resilience.Policy.deadline instant (ms 10.0) Congested (fun _ -> Some Congested)
                    |> Resilience.Policy.guard (held delays 3)
                let! result = guarded ()
                Expect.equal result (Ok "served") "the throw was retried"
            }

        testCaseAsync "under a guard, the limit is spent per attempt rather than per operation" <|
            async {
                // Two attempts hang, the third answers. Composed as documented — deadline
                // inside, guard outside — each hang costs one attempt and none of the others.
                let calls = ref 0
                let delays = ResizeArray<TimeSpan> ()
                let hangingTwice (_: unit) : Async<Result<string, Flaky>> =
                    async {
                        calls.Value <- calls.Value + 1
                        if calls.Value <= 2 then return! never () else return Ok "served"
                    }
                let guarded =
                    hangingTwice
                    |> Resilience.Policy.deadline instant (ms 10.0) Congested (fun _ -> Some Refused)
                    |> Resilience.Policy.guard (held delays 3)
                let! result = guarded ()
                Expect.equal result (Ok "served") "the attempt that answered is the one that counted"
                Expect.equal calls.Value 3 "each hang ended its own attempt, and only its own"
                Expect.equal delays.Count 2 "one wait per timed-out attempt"
            }
    ]

// --- What a provider says is left ----------------------------------------------------------

let private atMinute (n: float) = DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero) |> fun t -> t.AddMinutes n
let private noon = atMinute 0.0
let private reserving (n: int) : Resilience.Limits = { Reserve = n }

let private quotaTests =
    testList "A budget read from the provider" [
        testCase "nothing read yet allows the very call that would tell us" <| fun () ->
            for spend in [ Resilience.Background; Resilience.Foreground ] do
                Expect.equal
                    (Resilience.Quota.decide noon (reserving 100) spend Resilience.Unknown)
                    Resilience.Go
                    "a ledger that refused until it had evidence would refuse the call that brings it"

        testCase "background stops at the reserve; work somebody asked for spends it" <| fun () ->
            // One pooled budget, and the poller draws on it every few seconds while nobody
            // watches. Without this it is the poller that spends the request a person is
            // waiting on.
            let nearlyOut = Resilience.Seen (50, atMinute 30.0)
            Expect.equal
                (Resilience.Quota.decide noon (reserving 100) Resilience.Background nearlyOut)
                (Resilience.Hold (atMinute 30.0))
                "background yields what is left"
            Expect.equal
                (Resilience.Quota.decide noon (reserving 100) Resilience.Foreground nearlyOut)
                Resilience.Go
                "and the reserve is exactly what foreground work is for"

        testCase "a window that has turned over is not a budget" <| fun () ->
            // A spent number from a window in the past is not news about this one, and
            // waiting on it is waiting for a moment that has been and gone.
            Expect.equal
                (Resilience.Quota.decide noon (reserving 0) Resilience.Background (Resilience.Seen (0, atMinute -1.0)))
                Resilience.Go
                "the reading is stale, not binding"

        testCase "a spent budget holds until the moment the provider named" <| fun () ->
            // GitHub's documented remedy for a primary limit: do not retry until the moment
            // x-ratelimit-reset names. A delay invented here would be a second opinion.
            Expect.equal
                (Resilience.Quota.decide noon (reserving 0) Resilience.Foreground (Resilience.Seen (0, atMinute 42.0)))
                (Resilience.Hold (atMinute 42.0))
                "the provider's own moment, not a backoff"

        testCase "a reply that said nothing about the budget leaves the reading alone" <| fun () ->
            // Headers for another of the provider's buckets, or none at all: that is a reply
            // which did not mention the budget, never evidence that the budget is unknown.
            let held = Resilience.Seen (4000, atMinute 30.0)
            Expect.equal (Resilience.Allowance.observed Resilience.Unknown held) held "unchanged"

        testCase "within one window the smaller reading wins" <| fun () ->
            // Replies to concurrent calls settle in whatever order the network gives them,
            // and believing a larger number that arrived late is how a client spends what it
            // has already spent.
            let window = atMinute 30.0
            Expect.equal
                (Resilience.Allowance.observed (Resilience.Seen (4900, window)) (Resilience.Seen (4800, window)))
                (Resilience.Seen (4800, window))
                "a straggler cannot hand budget back"

        testCase "a later window replaces the reading, and an earlier one is a straggler" <| fun () ->
            let held = Resilience.Seen (10, atMinute 30.0)
            Expect.equal
                (Resilience.Allowance.observed (Resilience.Seen (5000, atMinute 90.0)) held)
                (Resilience.Seen (5000, atMinute 90.0))
                "the window turned over and the budget with it"
            Expect.equal
                (Resilience.Allowance.observed (Resilience.Seen (5000, atMinute -30.0)) held)
                held
                "a reply from a window already gone teaches nothing"

        testCase "one ledger per credential, so every caller reads what the last one spent" <| fun () ->
            // The cell is the only stateful part, and this is what it buys: the poller learns
            // what the verb just spent without either being told about the other.
            let ledger = Resilience.Ledger.create ()
            Expect.equal
                (Resilience.Ledger.permit ledger noon (reserving 100) Resilience.Background)
                Resilience.Go
                "nothing read yet"
            Resilience.Ledger.observed ledger (Resilience.Seen (50, atMinute 30.0))
            Expect.equal
                (Resilience.Ledger.permit ledger noon (reserving 100) Resilience.Background)
                (Resilience.Hold (atMinute 30.0))
                "the next caller reads what that reply said"

        testCase "and a reading for one credential is never another's" <| fun () ->
            let ledgers = Resilience.Ledgers.create ()
            Resilience.Ledger.observed (Resilience.Ledgers.forCredential ledgers "") (Resilience.Seen (50, atMinute 30.0))
            Expect.equal
                (Resilience.Ledger.permit (Resilience.Ledgers.forCredential ledgers "someone") noon (reserving 100) Resilience.Background)
                Resilience.Go
                "someone's budget is not what no credential was told"
            Expect.equal
                (Resilience.Ledger.permit (Resilience.Ledgers.forCredential ledgers "") noon (reserving 100) Resilience.Background)
                (Resilience.Hold (atMinute 30.0))
                "and the same credential finds its own reading again"
    ]

// --- Breakers -----------------------------------------------------------------------------

/// A clock the test moves by hand, so an open-then-recover sequence is asserted without
/// waiting out a reset window.
let private stoppedClock () =
    let now = ref (DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
    now, (fun () -> now.Value)

/// A breaker over `Flaky`, opening after `failures` in a row and reopening a minute later.
let private circuit (failures: int) (now: unit -> DateTimeOffset) (trips: Flaky -> bool) =
    Resilience.Breaker.create
        { Failures = failures
          Reset = TimeSpan.FromMinutes 1.0
          Trips = trips
          Now = now
          Observe = ignore }

/// An operation that counts its calls and answers however `answer` says.
let private counting (calls: int ref) (answer: int -> Result<string, Flaky>) =
    fun (_: unit) ->
        async {
            calls.Value <- calls.Value + 1
            return answer calls.Value
        }

let private breakerTests =
    testList "A circuit over a resource" [
        testCaseAsync "opens on a streak of failures, and a refused call is never made" <|
            async {
                let _, now = stoppedClock ()
                let calls = ref 0
                let guarded =
                    counting calls (fun _ -> Error Congested)
                    |> Resilience.Breaker.guard (circuit 2 now Resilience.Breaker.everyFailure) Shut
                let! _ = guarded ()
                let! _ = guarded ()
                let! _ = guarded ()
                Expect.equal calls.Value 2 "the third call was turned away at the door, not spent on a resource that is down"
            }

        testCaseAsync "tells a refused caller when it will be asked again" <|
            async {
                let clock, now = stoppedClock ()
                let guarded =
                    counting (ref 0) (fun _ -> Error Congested)
                    |> Resilience.Breaker.guard (circuit 1 now Resilience.Breaker.everyFailure) Shut
                let! _ = guarded ()
                let! refused = guarded ()
                Expect.equal
                    refused
                    (Error (Shut (clock.Value.AddMinutes 1.0)))
                    "a refusal names the moment asking resumes — never a silent nothing"
            }

        testCaseAsync "is not opened by a fault that says nothing about the resource's health" <|
            async {
                let _, now = stoppedClock ()
                let calls = ref 0
                // One credential's refusal is not the provider being down; counting it would
                // let one bad token stop everybody else's calls.
                let guarded =
                    counting calls (fun _ -> Error Refused)
                    |> Resilience.Breaker.guard (circuit 2 now (fun fault -> fault = Congested)) Shut
                for _ in 1 .. 4 do
                    let! _ = guarded ()
                    ()
                Expect.equal calls.Value 4 "every call was made — the circuit had no evidence to act on"
            }

        testCaseAsync "lets exactly one attempt through once the window passes" <|
            async {
                let clock, now = stoppedClock ()
                let calls = ref 0
                let guarded =
                    counting calls (fun _ -> Error Congested)
                    |> Resilience.Breaker.guard (circuit 1 now Resilience.Breaker.everyFailure) Shut
                let! _ = guarded ()
                let! _ = guarded ()
                Expect.equal calls.Value 1 "shut while the window stands"
                clock.Value <- clock.Value.AddMinutes 2.0
                let! _ = guarded ()
                Expect.equal calls.Value 2 "and one trial goes through to find out whether the resource is back"
            }

        testCaseAsync "re-opens on a fresh window when the trial fails too" <|
            async {
                let clock, now = stoppedClock ()
                let calls = ref 0
                let guarded =
                    counting calls (fun _ -> Error Congested)
                    |> Resilience.Breaker.guard (circuit 1 now Resilience.Breaker.everyFailure) Shut
                let! _ = guarded ()
                clock.Value <- clock.Value.AddMinutes 2.0
                let! _ = guarded ()
                let! refused = guarded ()
                Expect.equal
                    refused
                    (Error (Shut (clock.Value.AddMinutes 1.0)))
                    "the window is measured from the failed trial, not from the first failure"
                Expect.equal calls.Value 2 "and nothing else got through"
            }

        testCaseAsync "closes when the trial answers, and forgets the streak that opened it" <|
            async {
                let clock, now = stoppedClock ()
                let calls = ref 0
                // Two failures open it, the trial recovers, then one more failure: a single
                // failure after a recovery starts a new streak rather than continuing the old
                // one, so it is still short of the two this circuit opens on.
                let guarded =
                    counting calls (fun call -> if call = 3 then Ok "served" else Error Congested)
                    |> Resilience.Breaker.guard (circuit 2 now Resilience.Breaker.everyFailure) Shut
                let! _ = guarded ()
                let! _ = guarded ()
                clock.Value <- clock.Value.AddMinutes 2.0
                let! _ = guarded ()
                let! _ = guarded ()
                let! _ = guarded ()
                Expect.equal calls.Value 5 "the fifth call was still admitted — the streak went with the recovery"
            }

        testCaseAsync "counts settled failures rather than attempts, when it wraps a guard" <|
            async {
                // Composed as documented — guard inside, breaker outside. An operation that
                // failed once and succeeded on its retry is a resource that WORKS, and a
                // breaker fed each attempt would have opened on it.
                let _, now = stoppedClock ()
                let calls = ref 0
                let guarded =
                    counting calls (fun call -> if call % 2 = 0 then Ok "served" else Error Congested)
                    |> Resilience.Policy.guard (held (ResizeArray ()) 3)
                    |> Resilience.Breaker.guard (circuit 1 now Resilience.Breaker.everyFailure) Shut
                let! _ = guarded ()
                let! second = guarded ()
                Expect.equal second (Ok "served") "the second call was admitted: the circuit never saw a failure to open on"
            }
    ]

// --- Fault classification at the HTTP boundary -------------------------------------------

/// The runtime's real `fetch`, shaped exactly as the browser's port is: total, carrying the
/// status on a refusal and the error text on a transport failure.
let private realHttpGet : Client.HttpGet =
    fun url ->
        async {
            match! TestHttp.attempt url with
            | Error reason -> return Error (Client.HttpUnreachable reason)
            | Ok reply when TestHttp.ok reply -> return Ok { Url = reply.Url; Body = reply.Body }
            | Ok reply -> return Error (Client.HttpStatus reply.Status)
        }

let private classificationTests =
    testList "HTTP faults are classified, not flattened" [
        testCaseAsync "a transport failure is an unreachable feed, not an empty log" <|
            async {
                let get : Client.HttpGet = fun _ -> async { return Error (Client.HttpUnreachable "ECONNREFUSED") }
                let! result = Client.EventFetch.overHttp get (RelativeUrl.under "" << SessionRoute.relative) None None
                Expect.equal
                    result
                    (Error (Client.FeedUnreachable "ECONNREFUSED"))
                    "the old design returned an empty FINAL page here, which reads as 'nothing new'"
                Expect.equal
                    (Client.FeedFault.verdict (Client.FeedUnreachable "ECONNREFUSED"))
                    Resilience.Retry
                    "and it is worth retrying"
            }

        testCaseAsync "a refusal keeps its status, so authorization and overload differ" <|
            async {
                let refusing (status: int) : Client.HttpGet = fun _ -> async { return Error (Client.HttpStatus status) }
                let! unauthorized = Client.EventFetch.overHttp (refusing 401) (RelativeUrl.under "" << SessionRoute.relative) None None
                let! overloaded = Client.EventFetch.overHttp (refusing 503) (RelativeUrl.under "" << SessionRoute.relative) None None
                Expect.equal unauthorized (Error (Client.FeedRefused 401)) "401 survives as 401"
                Expect.equal overloaded (Error (Client.FeedRefused 503)) "503 survives as 503"
                Expect.equal (Client.FeedFault.verdict (Client.FeedRefused 401)) Resilience.Fatal "retrying cannot fix a 401"
                Expect.equal (Client.FeedFault.verdict (Client.FeedRefused 503)) Resilience.Retry "a struggling session is worth waiting for"
                Expect.equal (Client.FeedFault.describe (Client.FeedRefused 401)) "not authorized" "and it says so in the UI"
            }

        testCaseAsync "a chunk that will not decode is corruption — a value, not a thrown page" <|
            async {
                let get : Client.HttpGet =
                    fun url -> async { return Ok { Url = url; Body = "{\"not\":\"an envelope\"}" } }
                match! Client.EventFetch.overHttp get (RelativeUrl.under "" << SessionRoute.relative) None None with
                | Error (Client.FeedCorrupt _) -> ()
                | other -> failwithf "expected FeedCorrupt, got %A" other
                Expect.equal
                    (Client.FeedFault.verdict (Client.FeedCorrupt "x"))
                    Resilience.Fatal
                    "a bad line will not decode next time either"
            }

        testCaseAsync "a real socket with nothing behind it reports unreachable" <|
            async {
                // The one thing a fake `HttpGet` cannot prove: that a genuine `fetch` rejection
                // maps to `FeedUnreachable`. Port 1 has no listener, so this is a real
                // connection failure, with no server to start or stop.
                match! Client.EventFetch.overHttp realHttpGet (SessionRoute.at "http://127.0.0.1:1") None None with
                | Error (Client.FeedUnreachable _) -> ()
                | other -> failwithf "a dead port must be an unreachable feed, got %A" other
            }
    ]

// --- The integration test ----------------------------------------------------------------

/// A stand-in for the Session's event cursor that can be switched off. When
/// up it serves the host's REAL log through the REAL codec — byte-identical to the HTTP route
/// (app/Host.fs `eventsEndpoint`); when down it fails the way an unreachable session does.
type private Socket =
    { /// The port `EventFetch.overHttp` is built over.
      Get : Client.HttpGet
      /// Bring the feed back up.
      GoOnline : unit -> unit
      /// Every request ever made, so a spin cannot hide.
      Attempts : unit -> int }

/// A read loop that re-requests on failure instead of parking is unbounded, and with an
/// instant test clock it is unbounded IMMEDIATELY — so a low ceiling turns that regression
/// into a named failure in milliseconds rather than a hung suite. A correct run needs at most
/// six requests (one attempt + five retries) per availability hint, and this test produces a
/// handful of hints.
let private spinLimit = 120

let private fakeSocket (host: Host.SessionHost) : Socket =
    let mutable offline = true
    let mutable attempts = 0
    { GoOnline = fun () -> offline <- false
      Attempts = fun () -> attempts
      Get =
        fun url ->
            async {
                attempts <- attempts + 1
                if attempts > spinLimit then
                    failwithf "the event feed spun: %d requests for one session's history" attempts
                if offline then
                    return Error (Client.HttpUnreachable "ECONNREFUSED")
                else
                    // `overHttp` builds `<base>/events` or `<base>/events/after/{n}`. The
                    // real server answers a cursor with a redirect to the range it chose;
                    // this collapses the two hops, because what is under test here is the
                    // retry policy around the fetch, not the shape of the address.
                    let after =
                        let last = url.Substring (url.LastIndexOf '/' + 1)
                        match System.Int64.TryParse last with
                        | true, offset -> EventOffset.create offset |> expect |> Some
                        | _ -> None
                    let! page = host.Log.Read after EventChunk.size
                    // The fake answers at the address that asked — it does not redirect, and
                    // what is under test here is the retry policy, not the addressing.
                    return
                        Ok
                            { Url = url
                              Body =
                                page.Events
                                |> List.map (Codec.toString Events.sessionEventEnvelope)
                                |> String.concat "\n" }
            } }

/// A client whose history arrives over `get` under the SHIPPED policy, with the policy's
/// interim reports dispatched into the model exactly as the browser wires them. `retries`
/// collects those reports so the test can assert the retry behaviour it cannot see from the
/// model alone (the model only ever holds the latest).
let private connectOverFeed (get: Client.HttpGet) (retries: ResizeArray<Failure>) =
    connectInMemoryClientVia (fun dispatch ->
        let feed =
            Client.EventFetch.overHttp get (RelativeUrl.under "" << SessionRoute.relative) None
            |> Resilience.Policy.guard
                (Client.EventFetch.policy (recordingSleep (ResizeArray ())) noJitter (fun attempt ->
                    Client.EventFetch.retrying attempt
                    |> Option.iter (fun failure ->
                        retries.Add failure
                        dispatch (ReadRetryingMsg failure))))
        { Client.ConnectOptions.defaults with FetchEvents = Some feed })

/// Why the reads gave up, while they have.
let private stalledFor (m: ClientModel) : string option =
    match m.Link with
    | SessionLink.Stalled (_, reason, _) -> Some reason
    | _ -> None

let private stalled (m: ClientModel) = (stalledFor m).IsSome

/// What is on the timeline, minus the session's own notes about itself (`Support.saidOn`):
/// these cases are about a transport dropping and catching back up, not about the log's first
/// line.
let private bodies (m: ClientModel) = Support.saidOn m

let private feedFailureTests =
    testList "A client whose history feed fails" [
        testCaseAsync "reports the failure, keeps working, and recovers where it left off" <|
            async {
                let! host = Host.start (SessionId.create "feed-failure" |> expect) 0
                let socket = fakeSocket host
                let retries = ResizeArray<Failure> ()
                // Ada's history feed is down from her first read; Bob reads over frames, so he
                // is the healthy peer hers is compared against.
                let! ada = connectOverFeed socket.Get retries host "ada" "Ada"
                let! bob = connectInMemoryClient host "bob" "Bob"

                // 1. The failure is REPORTED. Not an empty timeline that looks up to date — a
                //    stalled feed carrying the fault, which is what the old code could not say.
                do! ada.Runner.WaitFor stalled
                Expect.equal
                    (stalledFor (ada.Runner.Model ()))
                    (Some "ECONNREFUSED")
                    "the model carries the fault, not silence"
                Expect.isTrue
                    (SessionLink.live (ada.Runner.Model ()).Link)
                    "and the data channel is untouched — only the history leg is down"

                // 2. Retrying was bounded, and by the shipped schedule: five retries per read,
                //    numbered, then the read settles.
                Expect.isTrue (retries.Count >= 5) "the transient fault was retried"
                Expect.isTrue
                    (retries |> Seq.forall (fun failure -> failure.Count >= 1 && failure.Count <= 5))
                    "no read ever went past the policy's five retries"

                // 3. The client stays USABLE. Composing, sending, and titling are CRDT writes to
                //    a local doc relayed over the data channel — none of them reads the feed, so
                //    none of them cares that it is down.
                let peerId = ada.Hello.PeerId
                do! compose ada peerId "written while history was down"
                ada.Connection.SendDraft peerId
                ada.Runner.Dispatch (
                    user (EditTitleMsg (Text.insert 0 "still working" (ada.Runner.Model ()).Synced.Title)))

                // The Host drained her message and relayed her title: Bob sees both. This is the
                // graceful-degradation claim as an assertion — the failure is confined to Ada's
                // history feed and costs her nothing else.
                do! bob.Runner.WaitFor (fun m ->
                        Text.toString m.Synced.Title = "still working"
                        && bodies m = [ "written while history was down" ])
                do! ada.Runner.WaitFor (fun m -> Map.isEmpty m.Synced.Queue)
                Expect.equal
                    (bodies (ada.Runner.Model ()))
                    []
                    "her message is in the log but not her timeline: history is what is lost, and only that"
                Expect.isTrue (stalled (ada.Runner.Model ())) "the feed is still reported as stalled"

                // 4. Recovery, unassisted. The feed comes back; the next availability hint
                //    re-arms the read, which resumes from the untouched read position and
                //    replays everything missed, in order.
                socket.GoOnline ()
                do! compose bob bob.Hello.PeerId "sent after the feed came back"
                bob.Connection.SendDraft bob.Hello.PeerId
                do! ada.Runner.WaitFor (fun m ->
                        m.Link = SessionLink.Current
                        && bodies m = [ "written while history was down"; "sent after the feed came back" ])
                Expect.equal
                    (bodies (ada.Runner.Model ()))
                    [ "written while history was down"; "sent after the feed came back" ]
                    "history catches up in order, including what was appended while the feed was down"

                // 5. No spin. Requests are proportional to availability hints (four events were
                //    appended here), never to elapsed time: at most six per hint while the feed
                //    was down, one per hint after. The `spinLimit` above is the hard floor under
                //    this claim — a re-request-on-failure loop trips it long before this line.
                Expect.isTrue
                    (socket.Attempts () <= 36)
                    (sprintf "a stalled feed parks and re-arms on hints; %d requests is polling" (socket.Attempts ()))

                do! host.Stop ()
            }

        testCaseAsync "an unauthorized feed is reported at once and never hammered" <|
            async {
                let! host = Host.start (SessionId.create "feed-unauthorized" |> expect) 0
                let mutable attempts = 0
                let refusing : Client.HttpGet =
                    fun _ ->
                        async {
                            attempts <- attempts + 1
                            return Error (Client.HttpStatus 401)
                        }
                let retries = ResizeArray<Failure> ()
                let! ada = connectOverFeed refusing retries host "ada" "Ada"

                do! ada.Runner.WaitFor stalled
                Expect.equal
                    (stalledFor (ada.Runner.Model ()))
                    (Some "not authorized")
                    "the reason names the actual problem — a login, not a network"
                Expect.equal retries.Count 0 "a 401 is never retried, so nothing was ever reported as retrying"
                let settled = attempts
                do! compose ada ada.Hello.PeerId "still composable"
                Expect.equal attempts settled "and the feed is not re-requested behind the scenes"
                do! host.Stop ()
            }
    ]

// --- The other leg: opening the transport ------------------------------------------------

let private channelTests =
    testList "Opening the transport" [
        testCase "a handshake that runs out of time says the session did not answer" <| fun () ->
            // The browser's handshake used to settle ONLY on success, so this case had no
            // representation at all: the promise stayed pending and the shell stayed on
            // "connecting" with nothing to say. Now it is a fault with words a person can use.
            Expect.equal
                (Client.ChannelFault.describe Client.ChannelTimedOut)
                "the session did not answer"
                "it says something a person can act on"

        testCase "a freshly loaded client is connecting, and wears no strip for it" <| fun () ->
            // The optimistic start: a client that has just loaded is about to connect, so its
            // first paint says `Connecting` — which `connectionReport` keeps silent. Starting
            // `Disconnected` flashed the "not connected" strip until the transport was asked and
            // reflowed the panes under it up by the strip's height on every cold load.
            let init = ClientModel.init (peer "ada" "Ada")
            Expect.equal init.Link (SessionLink.Connecting Effort.fresh) "a fresh client is about to connect, not offline"
            let html = Support.render init
            Expect.isFalse (html.Contains Dom.Hooks.degraded) "and nothing degraded is on the first paint"

        testCase "a settled disconnection carries its reason into the model and the page" <| fun () ->
            let init = ClientModel.init (peer "ada" "Ada")
            // The one disconnection that settles: a session that heard this peer and refused
            // it. One that could not be reached is never settled — it is `Retrying`.
            let refused = Support.step (RejectedMsg "peer token expired") init
            Expect.equal refused.Link (SessionLink.Refused ("peer token expired", Phase.Opening))
                "a rejection keeps the reason the session gave"
            let html = Support.render refused
            Expect.isTrue (html.Contains (Dom.attr Dom.Hooks.connection Dom.Text.disconnected))
                "the status word is unchanged — the reason is additive"
            Expect.isTrue (html.Contains "peer token expired")
                "the reason is on the page, where the old model had nothing to show"
            Expect.isTrue (html.Contains (Dom.attr Dom.Hooks.degraded Dom.Text.degradedSignedOut))
                "and the strip reports the session leg, not the feed"
    ]

// --- The link's heartbeat -----------------------------------------------------------------

/// A clock the test advances by hand: `Sleep` parks until `Tick ()` releases everything
/// waiting on it. The rule under test counts ticks rather than measuring time, so this counts
/// them too — and these cases run in zero real time, like every other schedule here.
type private TestClock () =
    let waiting = ResizeArray<unit -> unit> ()

    member _.Sleep : TimeSpan -> Async<unit> =
        fun _ -> Async.FromContinuations (fun (cont, _, _) -> waiting.Add (fun () -> cont ()))

    /// Release everything parked, once. Snapshotted before releasing, because a beat that is
    /// released parks again immediately — and a tick that swept that up would be two ticks
    /// wearing one name.
    member _.Tick () =
        let due = waiting.ToArray ()
        waiting.Clear ()
        due |> Array.iter (fun release -> release ())

/// The shipped cadence on a clock the test owns, reporting what it decided.
let private linkPolicy (clock: TestClock) (seen: ResizeArray<Link.LinkEvent>) : Link.LinkPolicy =
    { Tick = TimeSpan.Zero
      QuietTicksBeforeDeath = Link.LinkPolicy.quietTicksBeforeDeath
      Sleep = clock.Sleep
      Observe = seen.Add }

let private died (seen: ResizeArray<Link.LinkEvent>) =
    seen |> Seq.exists (function Link.LinkDied _ -> true | _ -> false)

let private probes (seen: ResizeArray<Link.LinkEvent>) =
    seen |> Seq.filter (function Link.LinkProbed _ -> true | _ -> false) |> Seq.length

/// Anything that is not a heartbeat, for cases that only care that a frame is a frame.
let private traffic (payload: string) : SessionFrame<string> = State (StateSync payload)

let private linkTests =
    testList "A supervised link" [
        testCaseAsync "a link carrying traffic is never probed" <|
            async {
                let clock = TestClock ()
                let seen = ResizeArray ()
                let carrier, remote = Yession.Session.InMemoryChannel.createPair<string> ()
                let _link = Link.supervise (linkPolicy clock seen) carrier
                // Well past the death threshold, but never quiet for a whole tick.
                for i in 1 .. Link.LinkPolicy.quietTicksBeforeDeath * 3 do
                    do! remote.Send (traffic (string i))
                    clock.Tick ()
                Expect.equal (probes seen) 0 "a busy link is asked to prove nothing"
            }

        testCaseAsync "an answered probe keeps the link alive indefinitely" <|
            async {
                let clock = TestClock ()
                let seen = ResizeArray ()
                let carrier, remote = Yession.Session.InMemoryChannel.createPair<string> ()
                let _link = Link.supervise (linkPolicy clock seen) carrier
                // The other end supervises too, which is all that answering a probe takes.
                let _peer = Link.supervise (linkPolicy clock (ResizeArray ())) remote
                for _ in 1 .. Link.LinkPolicy.quietTicksBeforeDeath * 3 do
                    clock.Tick ()
                Expect.isFalse (died seen) "a link that answers is never given up on"
            }

        testCaseAsync "a link whose peer stops answering ends its own receive" <|
            async {
                let clock = TestClock ()
                let seen = ResizeArray ()
                let carrier, _remote = Yession.Session.InMemoryChannel.createPair<string> ()
                // `_remote` is never supervised and never speaks: the half-open transport a
                // backgrounded phone leaves behind — open, and carrying nothing.
                let link = Link.supervise (linkPolicy clock seen) carrier
                for _ in 1 .. Link.LinkPolicy.quietTicksBeforeDeath do
                    clock.Tick ()
                let! frame = link.Receive ()
                Expect.isNone frame "the pump is told the link is gone, rather than parked on it for ever"
            }

        testCaseAsync "a link whose peer stops answering tells the remote it has gone" <|
            async {
                let clock = TestClock ()
                let seen = ResizeArray ()
                let carrier, remote = Yession.Session.InMemoryChannel.createPair<string> ()
                let _link = Link.supervise (linkPolicy clock seen) carrier
                for _ in 1 .. Link.LinkPolicy.quietTicksBeforeDeath do
                    clock.Tick ()
                // The probes it never answered are still in flight ahead of the close, so what
                // is asserted is that the stream ENDS — not that the next frame is the end.
                let rec drain (budget: int) =
                    async {
                        if budget = 0 then return false
                        else
                            match! remote.Receive () with
                            | None -> return true
                            | Some _ -> return! drain (budget - 1)
                    }
                let! ended = drain (Link.LinkPolicy.quietTicksBeforeDeath + 1)
                Expect.isTrue ended "the far end learns too — a lease held by a peer that is gone is nobody's"
            }

        // What a client does while the session's first frames arrive, and what a session
        // does while a client sends it a document: it hears, and it has nothing to say.
        testCaseAsync "an end that hears and says nothing says that it is here, each tick" <|
            async {
                let clock = TestClock ()
                let carrier, remote = Yession.Session.InMemoryChannel.createPair<string> ()
                let _link = Link.supervise (linkPolicy clock (ResizeArray ())) carrier
                do! remote.Send (traffic "one way")
                clock.Tick ()
                let! said = remote.Receive ()
                Expect.equal said (Some (Control Pong)) "the far end hears the listener"
            }

        // The fault a phone on a relayed path showed, from the sender's side. The sender's
        // probes wait behind the long frame in the ordered channel, so no answer to them
        // comes. The listener is never quiet, so it used to send nothing. The sender then
        // ended a link that was carrying its own data.
        testCaseAsync "an end whose probes wait behind what it sends is not ended while the far end listens" <|
            async {
                let clock = TestClock ()
                let seen = ResizeArray ()
                let carrier, remote = Yession.Session.InMemoryChannel.createPair<string> ()
                let behindTheFrame =
                    { carrier with
                        Send =
                            fun frame ->
                                async {
                                    match frame with
                                    | Control Ping -> ()
                                    | _ -> do! carrier.Send frame
                                } }
                let sender = Link.supervise (linkPolicy clock seen) behindTheFrame
                let _listener = Link.supervise (linkPolicy clock (ResizeArray ())) remote
                for _ in 1 .. Link.LinkPolicy.quietTicksBeforeDeath * 3 do
                    // A piece of the long frame, as the listener's carrier reads one.
                    do! sender.Send (Control Pong)
                    clock.Tick ()
                Expect.isFalse (died seen) "the listener was heard at each tick"
            }

        testCaseAsync "a probe is answered without ever reaching the pump" <|
            async {
                let clock = TestClock ()
                let carrier, remote = Yession.Session.InMemoryChannel.createPair<string> ()
                let link = Link.supervise (linkPolicy clock (ResizeArray ())) carrier
                do! remote.Send (Control Ping)
                do! remote.Send (traffic "after the probe")
                let! frame = link.Receive ()
                Expect.equal frame (Some (traffic "after the probe"))
                    "the heartbeat is invisible above this module — the pump sees only the real frame"
            }

        testCaseAsync "an inbound probe is answered" <|
            async {
                let clock = TestClock ()
                let carrier, remote = Yession.Session.InMemoryChannel.createPair<string> ()
                let _link = Link.supervise (linkPolicy clock (ResizeArray ())) carrier
                do! remote.Send (Control Ping)
                let! answer = remote.Receive ()
                Expect.equal answer (Some (Control Pong)) "a probe is answered by the supervisor itself"
            }

        testCaseAsync "a probe cannot race ahead of the handshake" <|
            async {
                // The fatal case if heartbeats were visible: `PeerSession.run` rejects any
                // first frame that is not `PeerHello`, and a refused peer PARKS rather than
                // retrying — so a probe arriving first would end the session for good.
                let token = "handshake-token"
                let peerId = PeerId.create "peer-ada" |> expect
                let clock = TestClock ()
                let log = Yession.Session.InMemoryEventLog.create (SessionId.create "handshake" |> expect) (fun () -> DateTimeOffset (2026, 6, 14, 0, 0, 0, TimeSpan.Zero))
                let clientCarrier, serverCarrier = Yession.Session.InMemoryChannel.createPair<string> ()
                let server = Link.supervise (linkPolicy clock (ResizeArray ())) serverCarrier
                let client = Link.supervise (linkPolicy clock (ResizeArray ())) clientCarrier
                Async.StartImmediate (
                    Yession.Session.PeerSession.run
                        (SessionId.create "handshake" |> expect)
                        (fun t -> if t = token then Some Yession.Session.UnattributedAccess else None)
                        (Yession.Session.PeerSession.LivePeers ())
                        log
                        Yession.Session.PeerSession.PeerHandlers.none
                        server)
                // Both ends probe each other before a word of the protocol is spoken.
                clock.Tick ()
                clock.Tick ()
                do! client.Send (Control (PeerHello { PeerId = peerId; DisplayName = "Ada"; Token = token }))
                let! response = client.Receive ()
                match response with
                | Some (Control (PeerAccepted _)) -> ()
                | other -> failwithf "expected the peer to be accepted, got %A" other
            }
    ]

/// A channel that has stopped carrying anything WITHOUT closing — the half-open transport a
/// backgrounded phone leaves behind. Once gagged, sends are accepted and discarded and
/// anything the far end says is swallowed, but no close is ever signalled: nothing above it
/// can tell the difference between this and a quiet session.
let private gaggable (channel: FrameChannel<'S>) : FrameChannel<'S> * (unit -> unit) =
    let silent = ref false
    let rec receive () =
        async {
            match! channel.Receive () with
            | Some frame when not silent.Value -> return Some frame
            | Some _ -> return! receive ()
            | None -> return None
        }
    { Send = fun frame -> async { if not silent.Value then do! channel.Send frame }
      Receive = receive
      Close = channel.Close },
    fun () -> silent.Value <- true

// --- The session lifecycle ----------------------------------------------------------------

/// A lifecycle wired to a real Host over in-memory channel pairs — the same rules the browser
/// runs, with WebRTC and Lit swapped for the two things a test can hold: a channel it can cut,
/// and a record of every attempt.
type private Lifecycle =
    { Runner : Harness.Runner<ClientModel, Ylmish.Program.Message<ClientMsg>>
      /// Compose a body and send it through the LIVE connection — the app's own atomic send,
      /// so the drain sees one update and the timeline is reached the way it really is.
      Say : string -> Async<unit>
      /// Cut the SERVER end of the current session — a Session dropping its peer.
      DropSession : unit -> Async<unit>
      /// How many times a transport was opened.
      Opens : unit -> int
      /// Where each served session's first event read asked from, in order — the resume
      /// offset as the wire sees it, since nothing hands the connection one any more.
      Resumes : unit -> EventOffset option list
      /// Make the CURRENT session's transport go half-open: still open, carrying nothing.
      /// The failure the heartbeat exists for, and the one a closed channel cannot express.
      Silence : unit -> unit
      /// Advance the supervisor's clock by one tick.
      Tick : unit -> unit
      /// Every message the lifecycle routed, in order — the connection story as it happened.
      /// Asserted instead of the model, because over in-memory channels a whole reconnect can
      /// complete synchronously: a transient state like `Reconnecting` is real but is gone
      /// before anything could wait on it.
      Seen : unit -> ClientMsg list }

/// Start a lifecycle against `host`. `token` is the peer's credential — a bad one is refused by
/// the handshake, which is how the "never reconnect a refused peer" rule is exercised for real.
let private startLifecycle (host: Host.SessionHost) (token: string) (id: string) (name: string) : Lifecycle =
    let doc = Y.Doc.Create ()
    let local = peer id name
    let registry = BodyRegistry doc
    // What the program asks of the session — the event reads among it — goes to whichever
    // session is being served, as the browser's `connectionRef` does.
    let live : Client.Connection option ref = ref None
    let runner =
        Harness.run (Client.makeProgram { Client.Ports.offline with Client.Ports.Connection = fun () -> live.Value } doc (ClientModel.init local))
    let hello = { PeerId = local.PeerId; DisplayName = name; Token = token }
    let opens = ref 0
    let resumes = ref []
    let serverEnd : FrameChannel<string> option ref = ref None
    // The link is supervised here exactly as the browser supervises it, on a clock this test
    // owns — so a half-open transport is noticed by the production rule, on demand.
    let clock = TestClock ()
    let silence : (unit -> unit) ref = ref ignore
    let seen = ResizeArray<ClientMsg> ()
    let record msg =
        seen.Add msg
        runner.Dispatch (user msg)
    Async.StartImmediate (
        Client.SessionLifecycle.run
            (Resilience.Schedule.constant System.TimeSpan.Zero 0)
            { // What this harness drives is the FEED; the session leg makes one pass and stops
              // rather than supervising, so a refused peer here ends instead of parking.
              WaitBeforeRetry = fun _ -> async { return false }
              Open =
                fun () ->
                    async {
                        opens.Value <- opens.Value + 1
                        let clientEnd, server = Yession.Session.InMemoryChannel.createPair<string> ()
                        serverEnd.Value <- Some server
                        // The Host drives the server end exactly as it would a WebRTC connection.
                        host.Connect server
                        let carrier, gag = gaggable clientEnd
                        silence.Value <- gag
                        return Ok (Link.supervise (linkPolicy clock (ResizeArray ())) carrier)
                    }
              // This client has no store of its own to open.
              Ready = async { return () }
              Serve =
                fun () dispatch channel ->
                    async {
                        let asked = ref false
                        let reading =
                            { channel with
                                Send =
                                    fun frame ->
                                        match frame with
                                        | EventLog (ReadEventsAfter (_, after, _)) when not asked.Value ->
                                            asked.Value <- true
                                            resumes.Value <- resumes.Value @ [ after ]
                                        | _ -> ()
                                        channel.Send frame }
                        let connection =
                            Client.connect
                                Client.ConnectOptions.defaults
                                doc
                                registry
                                (TextRegistry doc)
                                (Carets ())
                                hello
                                dispatch
                                reading
                        live.Value <- Some connection
                        do! connection.Run
                        live.Value <- None
                    }
              Dispatch = record })
    { Runner = runner
      Say =
        fun markdown ->
            async {
                // A send needs a live session; after a drop that means the NEXT one.
                do! runner.WaitFor (fun m -> SessionLink.live m.Link)
                // The draft carries the queue key it will become, so any co-editor's send writes
                // the same one; this harness is the author, so it mints it here.
                runner.Dispatch (user (EnsureDraftMsg (local.PeerId, QueueId.create (string (System.Guid.NewGuid ())) |> expect)))
                do! runner.WaitFor (fun m -> Map.containsKey local.PeerId m.Synced.Drafts)
                Markdown.intoFragment markdown (registry.Fragment (BodyKey.draft local.PeerId))
                match live.Value with
                | Some connection -> connection.SendDraft local.PeerId
                | None -> failwith "no live connection to send through"
            }
      DropSession =
        fun () ->
            async {
                match serverEnd.Value with
                | Some server -> do! server.Close ()
                | None -> ()
            }
      Silence = fun () -> silence.Value ()
      Tick = fun () -> clock.Tick ()
      Opens = fun () -> opens.Value
      Resumes = fun () -> resumes.Value
      Seen = fun () -> List.ofSeq seen }

let private lifecycleTests =
    testList "The session lifecycle" [
        testCaseAsync "a dropped session reconnects and resumes from the offset it reached" <|
            async {
                let! host = Host.start (SessionId.create "lifecycle-resume" |> expect) 0
                let ada = startLifecycle host (host.MintPeerToken ()) "ada" "Ada"
                do! ada.Runner.WaitFor (fun m -> SessionLink.live m.Link)

                // Build history, so "resume from where it read" has something to mean.
                do! ada.Say "before the drop"
                do! ada.Runner.WaitFor (fun m -> bodies m = [ "before the drop" ])
                let readTo = (ada.Runner.Model ()).EventConsumer.LastProcessedOffset
                Expect.isTrue readTo.IsSome "the client consumed the message it sent"

                // The Session drops the peer. The old shell set `Reconnecting` and then
                // did nothing at all — a state that was a promise no code kept. Now the session
                // comes back on its own, and the client is usable again without a reload.
                do! ada.DropSession ()
                do! ada.Say "after the drop"
                do! ada.Runner.WaitFor (fun m -> bodies m = [ "before the drop"; "after the drop" ])

                Expect.equal (ada.Opens ()) 2 "it came back — once, not in a loop"
                Expect.equal
                    (ada.Resumes ())
                    [ None; readTo ]
                    "the first session read from the start; the second resumed where the model got to"
                Expect.equal
                    (bodies (ada.Runner.Model ()))
                    [ "before the drop"; "after the drop" ]
                    "history is continuous across the reconnect — no gap, no duplicate"

                // The connection story, in order: accepted, dropped (which is what puts the
                // model in `Reconnecting`), accepted again.
                let lifecycleStory =
                    ada.Seen ()
                    |> List.choose (function
                        | ConnectedMsg _ -> Some "connected"
                        | DisconnectedMsg -> Some "dropped"
                        | RejectedMsg _ -> Some "settled"
                        | _ -> None)
                Expect.equal lifecycleStory [ "connected"; "dropped"; "connected" ] "one clean round trip"
                do! host.Stop ()
            }

        testCaseAsync "a message sent over a half-open transport reaches the session anyway" <|
            async {
                // The bug this whole mechanism exists for. A send is a CRDT write, so the queue
                // row appears whether or not the frame carrying it went anywhere; with the
                // transport half-open, nothing drained it and nothing said so, and the only
                // cure was reloading the page. What must happen instead: the link notices, the
                // lifecycle brings it back, and the queued message lands.
                let! host = Host.start (SessionId.create "lifecycle-half-open" |> expect) 0
                let ada = startLifecycle host (host.MintPeerToken ()) "ada" "Ada"
                do! ada.Runner.WaitFor (fun m -> SessionLink.live m.Link)
                do! ada.Say "while the link was honest"
                do! ada.Runner.WaitFor (fun m -> bodies m = [ "while the link was honest" ])

                // The transport dies without closing: open, and carrying nothing.
                ada.Silence ()
                do! ada.Say "into the void"

                // Nothing above the link can tell yet — so let the supervisor look. One tick
                // more than the threshold: the link heard the honest traffic above, and the
                // first tick after the silence only forgets it. Ticking the threshold alone left
                // the client's link alive, and the case passed only because the Host's own
                // supervisor — on real time — noticed some three seconds later.
                for _ in 1 .. Link.LinkPolicy.quietTicksBeforeDeath + 1 do
                    ada.Tick ()

                do! ada.Runner.WaitFor (fun m ->
                        bodies m = [ "while the link was honest"; "into the void" ])
                Expect.equal (ada.Opens ()) 2 "the link was noticed to be dead, and replaced"
                Expect.isTrue
                    (Map.isEmpty (ada.Runner.Model ()).Synced.Queue)
                    "and the queue that had been stuck on screen is drained"
                do! host.Stop ()
            }

        testCaseAsync "a refused peer is not reconnected — it is told why" <|
            async {
                let! host = Host.start (SessionId.create "lifecycle-refused" |> expect) 0
                // A session that refuses the handshake will refuse it again; coming back would
                // be a retry loop against a decision — the trap the feed's 401 also avoids.
                let ada = startLifecycle host "not-a-minted-token" "ada" "Ada"
                do! ada.Runner.WaitFor (fun m ->
                        match m.Link with
                        | SessionLink.Refused _ -> true
                        | _ -> false)
                Expect.equal (ada.Opens ()) 1 "the transport was opened once and never again"
                do! host.Stop ()
            }

        testCaseAsync "a transport that cannot be opened keeps being tried, and says so each time" <|
            async {
                // "This attempt failed" and "give up on the session" are not the same claim. A
                // client that made them the same claim left "reload the tab" as the only cure
                // for a laptop that had been closed for a minute. And the first failure is
                // reported as it happens: there used to be a second, inner loop that spent five
                // attempts before this one heard of any, and a session that was not there wore
                // a silent "connecting" for the best part of a minute.
                //
                // The wait is a port, so this drives the rule with no clock in it at all.
                let opens = ref 0
                let waits = ResizeArray<System.TimeSpan option> ()
                let dispatched = ResizeArray<ClientMsg> ()
                let model = ref (ClientModel.init (peer "ada" "Ada"))
                do!
                    Client.SessionLifecycle.run
                        (Client.SessionLifecycle.supervision (fun () -> 0.0))
                        { Open =
                            fun () ->
                                async {
                                    opens.Value <- opens.Value + 1
                                    return Error Client.ChannelTimedOut
                                }
                          Ready = async { return () }
                          Serve = fun () _ _ -> async { failwith "must not serve a channel it never opened" }
                          // Three failures is enough to show it keeps going and to read the
                          // schedule off; a real client stops when the page does.
                          WaitBeforeRetry =
                            fun delay ->
                                async {
                                    waits.Add delay
                                    return waits.Count < 3
                                }
                          Dispatch =
                            fun msg ->
                                dispatched.Add msg
                                model.Value <- Support.step msg model.Value }
                Expect.equal opens.Value 3 "it kept trying rather than settling on the first failure"
                Expect.equal
                    (List.ofSeq dispatched)
                    [ ConnectingMsg
                      RetryingMsg ("the session did not answer", 1)
                      RetryingMsg ("the session did not answer", 2)
                      RetryingMsg ("the session did not answer", 3) ]
                    "the first attempt is announced, and every failure is reported at once, with its reason and its count"
                Expect.isTrue
                    (waits |> Seq.forall Option.isSome)
                    "an unreachable session is a scheduled wait, never the indefinite park"
                Expect.isTrue
                    (waits |> Seq.forall (fun d -> d.Value <= System.TimeSpan.FromMinutes 1.0))
                    "and the backoff is capped, so a session that never returns is not polled less and less for ever"
                Expect.equal
                    model.Value.Link
                    (SessionLink.Connecting { Effort.fresh with Failed = Some { Reason = "the session did not answer"; Count = 3 } })
                    "and the model holds that it is still trying, why, and how far it has got"
            }

        testCaseAsync "a session that cannot be asked who this is is asked again until it answers" <|
            async {
                // The probe before the transport used to settle on its first failure, so a page
                // opened while its session was down never tried again. Now "not reached" is the
                // one answer that means "ask again", reported the way the transport's own
                // failures are, and an answer — whatever it says — ends the asking.
                let asks = ref 0
                let waits = ResizeArray<System.TimeSpan option> ()
                let dispatched = ResizeArray<ClientMsg> ()
                let! answer =
                    Client.SessionLifecycle.reach
                        (Client.SessionLifecycle.supervision (fun () -> 0.0))
                        (fun () ->
                            async {
                                asks.Value <- asks.Value + 1
                                if asks.Value < 3 then return Error "HTTP 502" else return Ok "a token"
                            })
                        (fun delay -> async { waits.Add delay; return true })
                        dispatched.Add
                Expect.equal answer (Some "a token") "the third ask was answered, and that answer is the result"
                Expect.equal
                    (List.ofSeq dispatched)
                    [ RetryingMsg ("HTTP 502", 1); RetryingMsg ("HTTP 502", 2) ]
                    "each unreached ask was reported as a retry, with its reason and its count"
                Expect.isTrue (waits |> Seq.forall Option.isSome) "on a schedule, never the indefinite park"
            }

        testCaseAsync "an accepted session earns exactly one more attempt; the announcement is not repeated" <|
            async {
                // The loop's arithmetic, isolated from any transport: acceptance (and only
                // acceptance) buys another pass, and `Reconnecting` is never overwritten by a
                // second `Connecting` announcement.
                let accepted : PeerAcceptedPayload =
                    { SessionId = SessionId.create "lifecycle-unit" |> expect
                      AssignedDisplayName = "Ada"
                      LatestOffset = None }
                let serves = ref 0
                let waits = ResizeArray<System.TimeSpan option> ()
                let dispatched = ResizeArray<ClientMsg> ()
                do!
                    Client.SessionLifecycle.run
                        (Client.SessionLifecycle.supervision (fun () -> 0.0))
                        { Open = fun () -> async { return Ok () }
                          Ready = async { return () }
                          Serve =
                            fun () dispatch _ ->
                                async {
                                    serves.Value <- serves.Value + 1
                                    if serves.Value = 1 then
                                        // Accepted, then the channel closed under it.
                                        dispatch (ConnectedMsg accepted)
                                        dispatch DisconnectedMsg
                                    else
                                        // Refused this time: no schedule can help, so it parks.
                                        dispatch (RejectedMsg "peer token expired")
                                }
                          WaitBeforeRetry =
                            fun delay ->
                                async {
                                    waits.Add delay
                                    return false
                                }
                          Dispatch = dispatched.Add }
                Expect.equal serves.Value 2 "the ended session earned one more attempt straight away"
                Expect.equal
                    (List.ofSeq waits)
                    [ None ]
                    "and the refusal waited to be ASKED rather than backing off — a token no amount of waiting fixes"
                Expect.equal
                    (dispatched |> Seq.filter (fun m -> m = ConnectingMsg) |> Seq.length)
                    1
                    "announced once, on the first attempt — a reconnect keeps `Reconnecting`"
            }

        testCaseAsync "a transport is opened only once the page's own open has settled" <|
            async {
                // The first peer connection a browser process makes blocks its main thread for
                // up to a second at phone pace. Opened while the page's own open replays what it
                // kept, it lands before the kept copy paints, and the kept copy on the screen is
                // what ends the wait a person sees. So the transport waits for the open, and is
                // served once it is there. The probe is what goes while the open runs.
                let story = ResizeArray<string> ()
                let armed = ref false
                let release : (unit -> unit) ref = ref ignore
                let pageOpen =
                    Async.FromContinuations (fun (resume, _, _) ->
                        armed.Value <- true
                        release.Value <-
                            fun () ->
                                story.Add "the page's own open settled"
                                resume ())
                let finished = ref false
                Async.StartImmediate (
                    async {
                        do!
                            Client.SessionLifecycle.run
                                (Client.SessionLifecycle.supervision (fun () -> 0.0))
                                { Open =
                                    fun () ->
                                        async {
                                            story.Add "a transport opened"
                                            return Ok ()
                                        }
                                  Ready = pageOpen
                                  Serve = fun () _ _ -> async { story.Add "the transport was served" }
                                  WaitBeforeRetry = fun _ -> async { return false }
                                  Dispatch = ignore }
                        finished.Value <- true
                    })
                do! waitUntil "the lifecycle to wait on the page's own open" (fun () -> armed.Value)
                release.Value ()
                do! waitUntil "the lifecycle to end" (fun () -> finished.Value)
                Expect.equal
                    (List.ofSeq story)
                    [ "the page's own open settled"; "a transport opened"; "the transport was served" ]
                    "the transport waited for the page's own open"
            }

        testCaseAsync "a link that closes before the session answers is tried again on the schedule" <|
            async {
                // A refusal is a frame the session sends. A channel that closes with neither an
                // acceptance nor a refusal is a link lost on the way in, which trying again can
                // mend. Parked as a refusal is, it left the page at "reconnecting" until
                // somebody pressed a button.
                let supervision = Client.SessionLifecycle.supervision (fun () -> 0.0)
                let waits = ResizeArray<System.TimeSpan option> ()
                do!
                    Client.SessionLifecycle.run
                        supervision
                        { Open = fun () -> async { return Ok () }
                          Ready = async { return () }
                          Serve = fun () dispatch _ -> async { dispatch DisconnectedMsg }
                          WaitBeforeRetry =
                            fun delay ->
                                async {
                                    waits.Add delay
                                    return false
                                }
                          Dispatch = ignore }
                Expect.equal
                    (List.ofSeq waits)
                    [ supervision 1 ]
                    "the first wait of a streak on the schedule, never the park a refusal gets"
            }
    ]

// --- What a connection leaves behind ------------------------------------------------------

/// A channel that RECORDS what is sent over it and never refuses — not even after it is
/// closed. That last part is the whole instrument: a real transport swallows a post-mortem
/// send, so a doc listener nobody removed would keep firing into it and look exactly like a
/// doc listener that was.
let private recordingOver (channel: FrameChannel<string>) =
    let sent = ResizeArray<SessionFrame<string>> ()
    { channel with Send = fun frame -> async { sent.Add frame } }, sent

let private releaseTests =
    testList "A connection that has ended" [
        testCaseAsync "stops feeding the doc to the channel it spoke over" <|
            async {
                // The leak this pins is per-CONNECTION and the doc is per-CLIENT, so it grows
                // by one listener per reconnect — which the link heartbeat makes routine — and
                // every local update then walks all of them, sending into channels that shut
                // long ago.
                let doc = Y.Doc.Create ()
                let registry = BodyRegistry doc
                let local = peer "ada" "Ada"
                let clientEnd, serverEnd = Yession.Session.InMemoryChannel.createPair<string> ()
                let channel, sent = recordingOver clientEnd
                let connection =
                    Client.connect
                        Client.ConnectOptions.defaults
                        doc
                        registry
                        (TextRegistry doc)
                        (Carets ())
                        { PeerId = local.PeerId; DisplayName = "Ada"; Token = "t" }
                        ignore
                        channel
                let finished = ref false
                Async.StartImmediate (async {
                    do! connection.Run
                    finished.Value <- true })

                let states () = sent |> Seq.filter (function State _ -> true | _ -> false) |> Seq.length
                let write (markdown: string) =
                    Markdown.intoFragment markdown (registry.Fragment (BodyKey.draft local.PeerId))

                // Anti-vacuity, and the reason the silence below means anything: while the pump
                // runs, a local write really does reach the channel. Without this the test
                // passes on a connection that never sent in the first place.
                write "while the pump runs"
                do! waitUntil "the live connection sends a local doc update" (fun () -> states () > 0)

                do! serverEnd.Close ()
                do! waitUntil "the pump ends when the far end goes" (fun () -> finished.Value)

                let afterTheEnd = states ()
                write "after the pump ended"
                Expect.equal
                    (states ())
                    afterTheEnd
                    "a doc update after the pump ended was still being sent — the connection's listener outlived it"
            }

        testCaseAsync "presence reported before the handshake waits for it, and is not lost" <|
            async {
                // The browser holds the connection the moment `connect` returns — BEFORE `Run`
                // has sent the hello — and a caret can move at any time. So presence can be asked
                // for while the channel has said nothing yet, and the hello has to stay the first
                // thing on the wire: the Session reads an unannounced peer's frame as a peer it
                // does not know, and the connection dies there, which presents as a browser that
                // never reaches Connected.
                //
                // WHEN to send is the model's rule (`ClientModel.presenceToSend`), pinned in the
                // cheap tier beside it. This is the composition around it: the program, `perform`
                // and the connection, wired as the browser wires them, so a rule that is right in
                // the model still has to reach the wire in the right order.
                let doc = Y.Doc.Create ()
                let local = peer "ada" "Ada"
                let clientEnd, serverEnd = Yession.Session.InMemoryChannel.createPair<string> ()
                let channel, sent = recordingOver clientEnd
                let wired : Client.Connection option ref = ref None
                let runner =
                    Harness.run (
                        Client.makeProgram
                            { Client.Ports.offline with Client.Ports.Connection = fun () -> wired.Value }
                            doc
                            (ClientModel.init local))
                let carets = Carets ()
                let connection =
                    Client.connect
                        Client.ConnectOptions.defaults
                        doc
                        (BodyRegistry doc)
                        (TextRegistry doc)
                        carets
                        { PeerId = local.PeerId; DisplayName = "Ada"; Token = "t" }
                        (user >> runner.Dispatch)
                        channel
                wired.Value <- Some connection
                // Reported before anything runs, which is exactly what an editor can do — into
                // the slot, which tells the model of the field, as the browser's reporter does.
                let caret : Focus = { Field = Title; Pos = { Anchor = "AQI="; Head = "AQI=" } }
                carets.Report
                    (Some caret)
                    (CaretMovedMsg >> user >> runner.Dispatch)
                    (fun () -> Client.Ports.sendPosition wired.Value (runner.Model ()))
                Async.StartImmediate connection.Run

                do! waitUntil "the connection announces itself" (fun () -> sent.Count > 0)
                match Seq.head sent with
                | Control (PeerHello _) -> ()
                | other -> failwithf "the first frame on the wire was %A, not the hello" other
                Expect.isFalse
                    (sent |> Seq.exists (function Presence _ -> true | _ -> false))
                    "presence jumped the handshake — the peer had not been announced yet"

                // Accepted: the caret reported while the channel was coming up is stated, rather
                // than waiting for a move that may never come. Presence has no keepalive.
                do!
                    serverEnd.Send (
                        Control (
                            PeerAccepted
                                { SessionId = SessionId.create "presence-handshake" |> expect
                                  AssignedDisplayName = "Ada"
                                  LatestOffset = None }))
                do! waitUntil "the accepted connection states what it was told" (fun () ->
                    sent |> Seq.exists (function Presence _ -> true | _ -> false))
                let focus =
                    sent
                    |> Seq.pick (function Presence p -> Some p.Focus | _ -> None)
                Expect.equal focus (Some caret) "the flushed frame carried the caret that was reported before the handshake"
            }
    ]

// --- What the failure looks like ----------------------------------------------------------

/// The error iOS Safari raises when it loses the page's IndexedDB connection: one a page
/// could plausibly stop on.
let private indexedDbLost : PageFault =
    { Name = "UnknownError"
      Message = "Connection to Indexed Database server lost"
      Stack = [ "openDB@https://example.test/assets/client.js:1:2" ] }

/// A page on `link` that has heard `indexedDbLost`.
let private heardOnTheWay (link: SessionLink) : ClientModel =
    { ClientModel.init (peer "ada" "Ada") with Link = link; PageFault = Some indexedDbLost }

let private surfaceTests =
    testList "Degradation is visible and never blocking" [
        testCase "a refused client is offered a way back in; a connected one is not" <| fun () ->
            // The affordance GAPS asked for, and the availability invariant behind it: the
            // supervised loop is already trying, but the one client it deliberately will not
            // carry — a peer whose token was refused — parks until a person acts, and a park
            // with nothing to press is a dead end wearing a reason. What it needs is its
            // sign-in back: asking again with the same token is refused again.
            let model = ClientModel.init (peer "ada" "Ada")
            let refused =
                Support.render { model with Link = SessionLink.Refused ("peer token expired", Phase.Opening) }
            Expect.isTrue
                (refused.Contains Dom.Hooks.sessionSignIn)
                "a refusal offers the sign-in"
            let connected = Support.render { model with Link = SessionLink.Current }
            Expect.isFalse
                (connected.Contains Dom.Hooks.sessionSignIn || connected.Contains "data-retry-now")
                "a working session offers nothing"

        testCase "a client still trying to reach its session says it is trying, and how far it has got" <| fun () ->
            // Positive feedback, not a fault: what a person should take from a session that is
            // not there yet is that the client is at work on it. The status is the running
            // kind; the fault and the count of failed attempts go behind it.
            let model = ClientModel.init (peer "ada" "Ada")
            let retrying failures =
                Support.render
                    { model with
                        Link =
                            SessionLink.Connecting
                                { Effort.fresh with Failed = Some { Reason = "the session did not answer"; Count = failures } } }
            let second = retrying 1
            Expect.isTrue
                (second.Contains (Dom.attr Dom.Hooks.degraded Dom.Text.degradedRetrying))
                "the strip reports a session leg that is retrying"
            Expect.isTrue (second.Contains Dom.Text.connectingStatus) "the status says it is still connecting"
            Expect.isFalse (second.Contains "not connected") "and it does not read as broken"
            Expect.isTrue
                ((retrying 2).Contains (Dom.Text.retryingWhy "the session did not answer" 2))
                "the count moves when another attempt fails"
            Expect.isTrue
                (second.Contains (Dom.Text.retryingWhy "the session did not answer" 1))
                "why it is still trying is there for whoever asks"
            Expect.isTrue (second.Contains "data-retry-now") "and a person can ask for the next attempt now"

        testCase "a connect that has lasted is on the strip" <| fun () ->
            // The first attempt is the one a person waits through on a cold open, and it used
            // to say nothing at all until it failed — which, behind a ten-second handshake,
            // looked exactly like a page that had loaded with nothing in it.
            let model = ClientModel.init (peer "ada" "Ada")
            let html = Support.render { model with Link = SessionLink.Connecting { Effort.fresh with Slow = true } }
            Expect.isTrue
                (html.Contains (Dom.attr Dom.Hooks.degraded Dom.Text.degradedConnecting))
                "the strip reports a session leg that is still connecting"

        testCase "a connect offers no retry" <| fun () ->
            // Nothing has failed yet, so there is nothing to ask for again.
            let model = ClientModel.init (peer "ada" "Ada")
            let html = Support.render { model with Link = SessionLink.Connecting { Effort.fresh with Slow = true } }
            Expect.isFalse (html.Contains "data-retry-now") "an attempt that is still running is not offered again"

        // An error nothing handled can stop the page on its way to its session, and the page
        // then said "connecting" for as long as it was open: no reason, nothing to press, and
        // on a phone no console to read why.
        testCase "an error heard on the way to the session is behind the connect's disclosure" <| fun () ->
            let html = Support.render (heardOnTheWay (SessionLink.Connecting { Effort.fresh with Slow = true }))
            Expect.isTrue
                (html.Contains (Dom.Text.pageFaultWhy "UnknownError" "Connection to Indexed Database server lost"))
                "the error is there for whoever asks"

        testCase "an error heard on the way to the session offers a reload" <| fun () ->
            let html = Support.render (heardOnTheWay (SessionLink.Connecting { Effort.fresh with Slow = true }))
            Expect.isTrue (html.Contains "data-page-reload") "a reload is the way to start again"

        testCase "an error heard on the way to the session keeps the connect's word" <| fun () ->
            // Whether the error stopped anything is not knowable: one the page recovered from
            // looks the same. So the line does not claim it did.
            let html = Support.render (heardOnTheWay (SessionLink.Connecting { Effort.fresh with Slow = true }))
            Expect.isTrue
                (html.Contains (Dom.attr Dom.Hooks.degraded Dom.Text.degradedConnecting))
                "the strip still reports a connect"

        testCase "an error on a page that has its session is not on the strip" <| fun () ->
            let html = Support.render (heardOnTheWay SessionLink.Current)
            Expect.isFalse (html.Contains "data-page-reload") "a working page offers no reload"

        testCase "the first error a page hears is the one it keeps" <| fun () ->
            let model = ClientModel.init (peer "ada" "Ada")
            let later = { Name = "TypeError"; Message = "a consequence"; Stack = [] }
            let kept =
                [ PageFaultMsg indexedDbLost; PageFaultMsg later ]
                |> List.fold (fun m msg -> fst (ClientModel.update msg m)) model
            Expect.equal kept.PageFault (Some indexedDbLost) "the cause, not what followed it"

        // A state has one name (docs/visual-design.md, Colour): a failing attempt to connect is
        // still connecting, and the failure is its reason. It used to change its word to
        // "retrying", a second name for one wait. And a page that has never connected does
        // not claim a reconnect.
        testCase "a failing first attempt is still connecting" <| fun () ->
            let model = ClientModel.init (peer "ada" "Ada")
            let failing =
                Support.render
                    { model with
                        Link = SessionLink.Connecting { Effort.fresh with Failed = Some { Reason = "the session did not answer"; Count = 2 } } }
            Expect.isTrue (failing.Contains Dom.Text.connectingStatus) "connecting, by name"
            Expect.isFalse (failing.Contains Dom.Text.reconnectingStatus) "and not a reconnect"

        // History that stopped arriving is not re-armed until the session has news, so the
        // line offers to ask for it again now.
        testCase "paused history is offered a way to ask again" <| fun () ->
            let model = ClientModel.init (peer "ada" "Ada")
            let paused =
                Support.render
                    { model with Link = SessionLink.Stalled (EventOffset.create 3L |> expect, "ECONNREFUSED", Phase.ReadThrough) }
            Expect.isTrue (paused.Contains "data-retry-now") "history paused offers the ask"

        testCase "asking again for paused history reads it again at once" <| fun () ->
            let paused =
                { ClientModel.init (peer "ada" "Ada") with
                    Link = SessionLink.Stalled (EventOffset.create 3L |> expect, "ECONNREFUSED", Phase.ReadThrough) }
            let asked, effects = ClientModel.update RetryNowMsg paused
            Expect.isTrue
                (effects |> List.exists (function ClientEffect.ReadEvents _ -> true | _ -> false))
                (sprintf "a read is asked (now %A)" asked.Link)

        testCase "a stalled feed shows history paused with its reason, and the composer stays live" <| fun () ->
            let model = ClientModel.init (peer "ada" "Ada")
            let html =
                Support.render
                    { model with
                        Link = SessionLink.Stalled (EventOffset.create 3L |> expect, "ECONNREFUSED", Phase.ReadThrough) }
            Expect.isTrue
                (html.Contains (Dom.attr Dom.Hooks.feed Dom.Text.feedPaused))
                "the sidebar reports the feed as paused"
            Expect.isTrue
                (html.Contains (Dom.attr Dom.Hooks.degraded Dom.Text.feedPaused))
                "the strip over the timeline says history is paused"
            Expect.isTrue (html.Contains "ECONNREFUSED") "with the fault that caused it"
            Expect.isTrue
                (html.Contains Dom.Text.localFallback)
                "and what still works — this is a local-first client, not a broken one"
            // The local-first promise, asserted rather than described: nothing about a dead
            // history feed takes the composer or its send away.
            Expect.isTrue (html.Contains (Dom.attr Dom.Hooks.sendDraft "ada")) "send is still offered"
            Expect.isTrue (html.Contains Dom.Hooks.draftEditor) "and the composer is still mounted"
            Expect.isFalse (html.Contains "disabled") "nothing is disabled by a stalled feed"

        testCase "a retrying feed shows its attempt; a healthy client shows no strip at all" <| fun () ->
            let model = { ClientModel.init (peer "ada" "Ada") with Link = SessionLink.Current }
            let retrying =
                Support.render
                    { model with
                        Link =
                            SessionLink.Fetching (
                                EventOffset.create 3L |> expect,
                                { Effort.fresh with Failed = Some { Reason = "HTTP 503"; Count = 3 } },
                                Phase.ReadThrough) }
            Expect.isTrue
                (retrying.Contains (Dom.attr Dom.Hooks.degraded Dom.Text.feedRetrying))
                "a retrying feed is strip-worthy: something is wrong but it is being handled"
            Expect.isTrue (retrying.Contains "HTTP 503") "with the fault"
            Expect.isTrue (retrying.Contains "attempt 3") "and how far along the retries are"
            let healthy = Support.render model
            Expect.isTrue (healthy.Contains (Dom.attr Dom.Hooks.feed Dom.Text.feedLive)) "a live feed says so quietly"
            Expect.isFalse (healthy.Contains Dom.Hooks.degraded) "and takes no room on the page"

        testCase "history this device does not hold is said when nothing is coming to fill it" <| fun () ->
            // A conversation that starts in the middle, on a client that cannot reach its
            // session: nothing here can repair it, so the timeline says what it is instead of
            // letting a truncated history read as the whole of one.
            let model = ClientModel.init (peer "ada" "Ada")
            let html =
                Support.render
                    { model with
                        Link = SessionLink.Refused ("session unreachable", Phase.Opening)
                        LocalCopy = LocalCopy.Kept (Some (EventOffset.create 22L |> expect)) }
            Expect.isTrue (html.Contains "data-history-gap") "the timeline says its earlier half is not here"

        testCase "a gap the feed is already filling says nothing" <| fun () ->
            // The regression that made this its own fact: a hole is found before a single
            // read leaves the client, and the read that follows resumes exactly where the
            // fill has to start. Reported as feed health it flashed a red "history paused"
            // over the cold open of anyone whose store had one — for the one round trip it
            // took to repair itself.
            let model = ClientModel.init (peer "ada" "Ada")
            let html =
                Support.render
                    { model with
                        Link = SessionLink.Fetching (EventOffset.create 40L |> expect, Effort.fresh, Phase.Opening)
                        LocalCopy = LocalCopy.Kept (Some (EventOffset.create 22L |> expect)) }
            Expect.isFalse (html.Contains "data-history-gap") "a hole being filled is catch-up, not a fact worth a line"
            Expect.isFalse (html.Contains Dom.Hooks.degraded) "and nothing about it is a degradation"

        // A Process that cannot be reached cannot serve its feed either, and a case once pinned
        // that the strip reported the one problem once. The page's link is one state now
        // (`SessionLink`): a page that cannot reach its session is not reading its history, so
        // the two cannot both be reported because they cannot both be.
    ]

// --- The session's answer ------------------------------------------------------------------

/// Gathering that never says it has finished: the case the bound exists for.
let private neverGathered : Async<string> = Async.FromContinuations (fun _ -> ())

/// A clock with no wait in it: the bound has run out as soon as it is asked.
let private elapsed (_: TimeSpan) : Async<unit> = async.Return ()

/// A clock that never runs out.
let private neverElapses (_: TimeSpan) : Async<unit> = Async.FromContinuations (fun _ -> ())

let private answerTests =
    testList "The session's answer is bounded" [
        testCaseAsync "an answer goes with what was gathered when gathering does not finish in time" <|
            async {
                let! answer = WebRtc.Answering.within elapsed (TimeSpan.FromSeconds 2.0) neverGathered (fun () -> Some "so far")
                Expect.equal answer (Ok "so far") "the candidates it had, rather than no answer at all"
            }

        testCaseAsync "an answer goes complete when gathering finishes in time" <|
            async {
                let! answer = WebRtc.Answering.within neverElapses (TimeSpan.FromSeconds 2.0) (async.Return "complete") (fun () -> Some "so far")
                Expect.equal answer (Ok "complete") "a finished gathering is the whole answer"
            }

        testCaseAsync "an answer goes with what was gathered when gathering fails" <|
            async {
                let failed : Async<string> = async { return failwith "gathering failed" }
                let! answer = WebRtc.Answering.within neverElapses (TimeSpan.FromSeconds 2.0) failed (fun () -> Some "so far")
                Expect.equal answer (Ok "so far") "a failed gathering still has candidates to send"
            }

        testCaseAsync "with nothing to send when time runs out, the session says so" <|
            async {
                let! answer = WebRtc.Answering.within elapsed (TimeSpan.FromSeconds 2.0) neverGathered (fun () -> None)
                Expect.isError answer "a refusal the browser can count, not a request left hanging"
            }
    ]

let tests =
    testList "Transport resilience" [
        scheduleTests
        guardTests
        verdictTests
        httpTests
        quotaTests
        deadlineTests
        breakerTests
        classificationTests
        feedFailureTests
        channelTests
        linkTests
        lifecycleTests
        releaseTests
        surfaceTests
        answerTests
    ]
