module Yession.Tests.TranscriptHttp

// A terminal's transcript over HTTP, read by CURSOR (Plan 22): a client sends the line
// it has folded through (`GET /terminals/{t}/after/{n}?token=…`) and the server redirects to
// the range it chose (`/terminals/{t}/{first}-{last}`), whose bytes never change because line
// index IS sequence number and those bounds do not move.
//
// The event feed's tests are next door in `EventsHttp.fs` and this is deliberately their
// shape: same cursor, same redirect, same refusals. What is different, and is what these
// pin, is that a transcript is a TERMINAL's and its lines do not carry their own index.

open Fable.Core
open Fable.NodeExtras
open Fable.Pyxpecto
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Terminals
open Yession.App
open Yession.Host
open Yession.Tests.Support
open Yession.Peer
open Yession.App.Codecs
open Yession.App.Collab
open Yession.Domain.Link
open Yjs

let private terminal = TerminalId.create "term-http" |> expect
let private token = "minted-for-this-test"

/// A server serving one terminal's transcript of `records` output lines (plus the header at
/// line 0), and the base URL it is on. The arrangement every case here shares; what each one
/// asserts is its own.
let private serving (records: int) =
    async {
        let store = TranscriptStore.inMemory ()
        let transcript = store.Open terminal { Width = 80; Height = 24; Timestamp = 0L }
        for i in 1 .. records do
            transcript.Append { At = 0.0; Kind = TranscriptOutput; Data = sprintf "line %d" i } |> ignore
        // The REAL endpoint the Session serves from, not a stand-in: what these cases
        // are about is the wire, and a hand-built endpoint here would agree with the store by
        // construction and prove nothing about the one production uses.
        let endpoint = TranscriptStore.endpoint (fun t -> t = token) store
        let! server, _ =
            Signalling.start
                (SessionId.create "transcript-http" |> expect)
                ignore
                None
                (Some endpoint)
                None
                None
                (fun _ -> token)
                ""
                None
                false
                0
        let port = serverPort server
        let at (route: SessionRoute) (t: string) =
            sprintf "%s?token=%s" (SessionRoute.at (sprintf "http://127.0.0.1:%d" port) route) t
        return at, (fun () -> async { server.close ignore })
    }

let private lines (body: string) = body.Split '\n' |> Array.filter (fun l -> l.Trim().Length > 0)

let private endpointTests =
    testList "HTTP endpoint" [
        testCaseAsync "a cursor with no position redirects to the range that starts the recording" <|
            async {
                let! at, stop = serving 10
                let! start = TestHttp.getUnredirected [] (at (TerminalTranscriptAfter (TerminalId.value terminal, None)) token)
                Expect.equal start.Status 307 "a cursor redirects rather than answering"
                Expect.stringContains
                    (TestHttp.requiredHeader "location" start)
                    (sprintf "terminals/%s/0-10" (TerminalId.value terminal))
                    "to the header and the ten records after it"
                do! stop ()
            }

        testCaseAsync "the cursor's own answer is never kept" <|
            async {
                // Where the lines are is the one thing on this surface allowed to change its
                // mind, so it must not be stored anywhere — by the client or by a cache.
                let! at, stop = serving 10
                let! start = TestHttp.getUnredirected [] (at (TerminalTranscriptAfter (TerminalId.value terminal, None)) token)
                Expect.equal (TestHttp.requiredHeader "cache-control" start) "no-store" "a cursor is never cached"
                do! stop ()
            }

        testCaseAsync "a redirect carries the token a redirect would otherwise drop" <|
            async {
                // The cookie-less path: a Node client authorizes with `?token=`, and a
                // redirect drops the query — so the range would arrive unauthorized.
                let! at, stop = serving 10
                let! start = TestHttp.getUnredirected [] (at (TerminalTranscriptAfter (TerminalId.value terminal, None)) token)
                Expect.stringContains (TestHttp.requiredHeader "location" start) "token=" "so the range is reachable with what got here"
                do! stop ()
            }

        testCaseAsync "the range a cursor resolves to begins one line past it" <|
            async {
                // The contract the client's numbering rests on, seen from the wire. A
                // transcript line cannot carry its own index, so a client numbers an answer
                // from what it ASKED — and this is what makes that true.
                let! at, stop = serving 10
                let! start = TestHttp.getUnredirected [] (at (TerminalTranscriptAfter (TerminalId.value terminal, Some 4)) token)
                Expect.stringContains
                    (TestHttp.requiredHeader "location" start)
                    (sprintf "terminals/%s/5-10" (TerminalId.value terminal))
                    "a client sitting at line 4 is sent to a range starting at line 5"
                do! stop ()
            }

        testCaseAsync "a range answers the lines it names, and the client keeps them" <|
            async {
                let! at, stop = serving 10
                let! answer = TestHttp.get (at (TerminalTranscriptRange (TerminalId.value terminal, 0, 10)) token)
                Expect.equal answer.Status 200 "the range serves"
                Expect.equal (lines answer.Body).Length 11 "the header and ten records"
                Expect.equal (TestHttp.requiredHeader "cache-control" answer) "no-store" "the client keeps this, not the HTTP cache"
                do! stop ()
            }

        testCaseAsync "the same range answers the same bytes after the terminal printed more" <|
            async {
                // The whole argument for keeping an answer for ever, and the thing a chunk
                // INDEX could never give the tail: `terminals/{t}/3` meant whatever chunk 3
                // holds now, which grows.
                let store = TranscriptStore.inMemory ()
                let transcript = store.Open terminal { Width = 80; Height = 24; Timestamp = 0L }
                for i in 1 .. 4 do
                    transcript.Append { At = 0.0; Kind = TranscriptOutput; Data = sprintf "line %d" i } |> ignore
                let endpoint = TranscriptStore.endpoint (fun t -> t = token) store
                let! server, _ =
                    Signalling.start
                        (SessionId.create "transcript-http-grow" |> expect)
                        ignore None (Some endpoint) None None (fun _ -> token) "" None false 0
                let port = serverPort server
                let url =
                    sprintf
                        "%s?token=%s"
                        (SessionRoute.at (sprintf "http://127.0.0.1:%d" port) (TerminalTranscriptRange (TerminalId.value terminal, 0, 4)))
                        token
                let! before = TestHttp.get url
                for i in 5 .. 20 do
                    transcript.Append { At = 0.0; Kind = TranscriptOutput; Data = sprintf "line %d" i } |> ignore
                let! after = TestHttp.get url
                Expect.equal after.Body before.Body "the tail's address still answers the tail it named"
                server.close ignore
            }

        testCaseAsync "a range the transcript has not reached does not exist yet" <|
            async {
                // Never a short answer: a partial body at an address that promised the whole
                // range is what a client would keep, for ever, as if it were the whole range.
                let! at, stop = serving 10
                let! unreached = TestHttp.get (at (TerminalTranscriptRange (TerminalId.value terminal, 100, 199)) token)
                Expect.equal unreached.Status 404 "a range beyond the recording is a 404"
                do! stop ()
            }

        testCaseAsync "a caller at the tail is told it is current, not given an empty range" <|
            async {
                // An empty range is a resource a client keeps, and "nothing yet" is exactly
                // the thing that stops being true.
                let! at, stop = serving 10
                let! current = TestHttp.getUnredirected [] (at (TerminalTranscriptAfter (TerminalId.value terminal, Some 10)) token)
                Expect.equal current.Status 204 "the caller has every line"
                do! stop ()
            }

        testCaseAsync "a terminal with no recording answers its cursor rather than refusing it" <|
            async {
                // A 404 here would tell a client that a terminal it can SEE does not exist.
                // "There are no lines you have not seen" is the honest answer, and it is the
                // same one a caller at the tail gets.
                let! at, stop = serving 10
                let! unknown = TestHttp.getUnredirected [] (at (TerminalTranscriptAfter ("term-never-opened", None)) token)
                Expect.equal unknown.Status 204 "a cursor over nothing says there is nothing"
                do! stop ()
            }

        testCaseAsync "both legs are gated on minted tokens" <|
            async {
                let! at, stop = serving 10
                let! cursor = TestHttp.get (at (TerminalTranscriptAfter (TerminalId.value terminal, None)) "stolen")
                Expect.equal cursor.Status 401 "the cursor is gated"
                let! range = TestHttp.get (at (TerminalTranscriptRange (TerminalId.value terminal, 0, 10)) "stolen")
                Expect.equal range.Status 401 "and so are the lines themselves"
                do! stop ()
            }
    ]

// --- What a client keeps, and what it does with it (Plan 22, step 2) ----------------------
// The store is a port, so these need no browser: a list standing in for the Cache API answers
// the same questions, and what is under test is the client's reasoning about what it holds —
// replay each terminal in order, notice a hole in one without losing the others.

/// A `TranscriptCaches` over per-terminal lists, ordered the way the Cache API orders `keys()`:
/// insertion first, which is fetch order, which is ascending.
let private storeOf (entries: (TerminalId * (string * int * string) list) list) =
    let kept = System.Collections.Generic.Dictionary<string, ResizeArray<string * int * string>> ()
    for (terminal, answers) in entries do
        kept.[TerminalId.value terminal] <- ResizeArray answers
    let forTerminal (terminal: TerminalId) =
        match kept.TryGetValue (TerminalId.value terminal) with
        | true, answers -> answers
        | _ ->
            let answers = ResizeArray ()
            kept.[TerminalId.value terminal] <- answers
            answers
    { Client.For =
        fun terminal ->
            let answers = forTerminal terminal
            // Annotated, because `Stored`/`Read`/`Write` are field names both history stores
            // share and inference would otherwise pick whichever was declared last.
            async.Return
                ({ Stored = fun () -> async.Return (answers |> Seq.map (fun (u, _, _) -> u) |> List.ofSeq)
                   Read =
                     fun url ->
                         async.Return (
                             answers
                             |> Seq.tryPick (fun (u, first, body) -> if u = url then Some (first, body) else None))
                   Write = fun url first body -> async { answers.Add (url, first, body) } } : Client.TranscriptCache)
      Client.Kept = fun () -> async.Return (entries |> List.map fst) } : Client.TranscriptCaches

/// One kept answer: the JSONL the server served for lines [first, first + count - 1], and the
/// address it came back from. The header goes at line 0, exactly as the recording has it.
let private answerOf (first: int) (count: int) =
    let line (seq: int) =
        if seq = 0 then
            Codec.toString Transcripts.line (TranscriptHeaderLine { Width = 80; Height = 24; Timestamp = 0L })
        else
            Codec.toString
                Transcripts.line
                (TranscriptRecordLine { At = 0.0; Kind = TranscriptOutput; Data = sprintf "line %d" seq })
    let last = first + count - 1
    sprintf "terminals/%s/%d-%d" (TerminalId.value terminal) first last,
    first,
    [ first .. last ] |> List.map line |> String.concat "\n"

let private recordsIn (seen: ResizeArray<ClientMsg>) (of': TerminalId) =
    seen
    |> Seq.collect (fun msg ->
        match msg with
        | TerminalPageMsg (t, records, _, _) when t = of' -> records |> List.map fst
        | _ -> [])
    |> List.ofSeq

let private storeTests =
    testList "What a client keeps" [
        testCaseAsync "a replay folds what was kept for a terminal, in order, with no network" <|
            async {
                let store = storeOf [ terminal, [ answerOf 0 3; answerOf 3 2 ] ]
                let seen = ResizeArray ()
                do! Client.TranscriptFetch.replay store seen.Add
                // Line 0 is the header and is no record, so the records are lines 1..4.
                Expect.equal (recordsIn seen terminal) [ 1; 2; 3; 4 ] "every kept line, once, in recording order"
            }

        testCaseAsync "a replay carries the header, without which a rebuilt cast is not one" <|
            async {
                // The recorded width and height are what make a replay come out the shape the
                // terminal actually was, and they live on line 0 alone.
                let store = storeOf [ terminal, [ answerOf 0 3 ] ]
                let seen = ResizeArray ()
                do! Client.TranscriptFetch.replay store seen.Add
                let header =
                    seen |> Seq.tryPick (fun msg ->
                        match msg with
                        | TerminalPageMsg (_, _, Some h, _) -> Some h
                        | _ -> None)
                Expect.equal (header |> Option.map (fun h -> h.Width)) (Some 80) "the recording's own width"
            }

        testCaseAsync "a replay says how far it read, so the next fetch resumes rather than refetches" <|
            async {
                let store = storeOf [ terminal, [ answerOf 0 3; answerOf 3 2 ] ]
                let seen = ResizeArray ()
                do! Client.TranscriptFetch.replay store seen.Add
                let readThrough =
                    seen |> Seq.fold (fun acc msg ->
                        match msg with
                        | TerminalPageMsg (_, _, _, seq) -> max acc seq
                        | _ -> acc) 0
                Expect.equal readThrough 5 "one past the last line kept"
            }

        // A replay that said one thing per record re-drew the whole page per record, back
        // when a message was a render — thousands of times on a reopen — and a phone sat
        // frozen through it; the render draws once a frame now, but a message per record is
        // still a pass of the update loop per record. Per kept ANSWER would not do either: a
        // terminal watched live keeps one answer per record. What is pinned is that a
        // terminal's whole contiguous run is folded as ONE message, so the passes a replay
        // costs is the number of terminals.
        testCaseAsync "a replay is one message per terminal, however many answers and lines it kept" <|
            async {
                let store = storeOf [ terminal, [ answerOf 0 3; answerOf 3 2 ] ]
                let seen = ResizeArray ()
                do! Client.TranscriptFetch.replay store seen.Add
                let forThisTerminal =
                    seen
                    |> Seq.filter (fun msg ->
                        match msg with
                        | TerminalPageMsg (t, _, _, _)
                        | TerminalRecordsMsg (t, _)
                        | TerminalHeaderMsg (t, _)
                        | TerminalReadThroughMsg (t, _) -> t = terminal
                        | _ -> false)
                    |> List.ofSeq
                Expect.equal (List.length forThisTerminal) 1 "two answers, four lines, one message"
            }

        testCaseAsync "answers the store hands back out of order still fold in recording order" <|
            async {
                // The store's own order is not ascending and cannot be made to be: the Cache
                // API's `put` of an address already held deletes the entry and appends the new
                // one, so two tabs of one session fetching the same range moves the earliest
                // answer to the end. The line an answer starts on is kept beside its bytes,
                // and that — never the store's order — is what the walk goes by.
                let store = storeOf [ terminal, [ answerOf 3 2; answerOf 0 3 ] ]
                let seen = ResizeArray ()
                do! Client.TranscriptFetch.replay store seen.Add
                Expect.equal (recordsIn seen terminal) [ 1; 2; 3; 4 ] "every kept line, once, in recording order"
            }

        testCaseAsync "a hole stops that terminal's walk at its edge" <|
            async {
                // An entry evicted from the middle leaves the rest kept. Folding over the gap
                // would advance the read position past lines nothing will ever offer again.
                let store = storeOf [ terminal, [ answerOf 0 3; answerOf 8 2 ] ]
                let seen = ResizeArray ()
                do! Client.TranscriptFetch.replay store seen.Add
                Expect.equal (recordsIn seen terminal) [ 1; 2 ] "everything up to the hole, and nothing past it"
            }

        testCaseAsync "a hole in one terminal costs that terminal alone" <|
            async {
                // What one store per terminal buys, and the reason they are not one store: a
                // walk that had to sort a shared store by address would stop them all.
                let other = TerminalId.create "term-other" |> expect
                let store =
                    storeOf
                        [ terminal, [ answerOf 0 3; answerOf 8 2 ]
                          other, [ answerOf 0 3 ] ]
                let seen = ResizeArray ()
                do! Client.TranscriptFetch.replay store seen.Add
                Expect.equal (recordsIn seen terminal) [ 1; 2 ] "the holed terminal stops at its hole"
                Expect.equal (recordsIn seen other) [ 1; 2 ] "and the other one is folded in full"
            }

        testCaseAsync "an answer is kept under the address it came back FROM, at the line asked for" <|
            async {
                // The cursor moves; the range it resolves to does not. And the line it starts
                // on is kept beside the bytes, because a transcript line cannot carry its own
                // index and the address must never be parsed for one.
                let store = storeOf []
                let answering : Client.HttpGet =
                    fun _ ->
                        async {
                            let url, _, body = answerOf 5 2
                            return Ok { Url = url; Body = body }
                        }
                let feed = Client.TranscriptFetch.overHttp store answering (RelativeUrl.under "" << SessionRoute.relative) None
                let! _ = feed terminal 5
                let! cache = store.For terminal
                // The answer comes back before it is kept, so the case waits for the store.
                let! _ = settledWithinAsync 5_000 (fun () -> async { let! kept = cache.Stored () in return not (List.isEmpty kept) })
                let! kept = cache.Stored ()
                Expect.equal kept [ sprintf "terminals/%s/5-6" (TerminalId.value terminal) ] "the resolved range is the key"
                let! entry = cache.Read (List.head kept)
                Expect.equal (entry |> Option.map fst) (Some 5) "with the line it starts on beside it"
            }

        testCaseAsync "an answer is served while its terminal's store has not opened" <|
            async {
                // Opening a terminal's store queued behind the event history's writes on a
                // phone, for seconds. Keeping is for the next open, so a read hands its answer
                // back without waiting for the store to open, let alone to write.
                let unopened =
                    { Client.TranscriptCaches.none with Client.For = fun _ -> Async.FromContinuations (fun _ -> ()) }
                let answering : Client.HttpGet =
                    fun _ ->
                        async {
                            let url, _, body = answerOf 5 2
                            return Ok { Url = url; Body = body }
                        }
                let feed = Client.TranscriptFetch.overHttp unopened answering (RelativeUrl.under "" << SessionRoute.relative) None
                let served = ref None
                let! _ = Async.StartChild (async { let! page = feed terminal 5 in served.Value <- Some page })
                do! waitUntil "the answer, with the store still unopened" (fun () -> served.Value.IsSome)
                match served.Value with
                | Some (Ok page) -> Expect.equal (page.Records |> List.map fst) [ 5; 6 ] "the lines it was asked for"
                | Some (Error e) -> failwithf "the feed faulted: %A" e
                | None -> failwith "the wait above held, so an answer is here"
            }

        testCaseAsync "a client told it is current keeps nothing" <|
            async {
                // The `204` arrives as an answer with no lines, from the CURSOR's address —
                // no redirect happened. Keeping it would put an empty entry in the store that
                // the replay would then read as a hole in the recording.
                let store = storeOf []
                let answering : Client.HttpGet =
                    fun url -> async { return Ok { Url = url; Body = "" } }
                let feed = Client.TranscriptFetch.overHttp store answering (RelativeUrl.under "" << SessionRoute.relative) None
                let! _ = feed terminal 7
                let! cache = store.For terminal
                let! kept = cache.Stored ()
                Expect.equal kept [] "nothing to keep, so nothing kept"
            }
    ]

// --- What a client asks for -----------------------------------------------------------------
//
// The read loop over the feed — decided by `ClientModel.update`, carried out by
// `Client.connect` — when a terminal's transcript is read, and what is done with the answer. A burst of output is the case that matters — `seq 100000` is
// some 170 records in under three seconds — because each record is a signal that there is
// more, and a loop that answered every signal with a read of its own put ~170 reads of the
// same position on the wire at once and rendered every answer.

/// A feed that answers nothing until told to: every read it was asked for, in order, with the
/// position it was asked from and the hand that settles it.
let private heldFeed () =
    let asked = ResizeArray<int * (Result<TranscriptPage, Client.FeedFault> -> unit)> ()
    let feed : Client.TranscriptFetch.TranscriptFeed =
        fun _ fromSeq -> Async.FromContinuations (fun (answer, _, _) -> asked.Add (fromSeq, answer))
    feed, asked

let private outputAt (seq: int) : TranscriptRecord =
    { At = 0.0; Kind = TranscriptOutput; Data = sprintf "line %d\r\n" seq }

/// A complete page of lines `[fromSeq, toSeq)` — the tail, as a `204`-free answer says.
let private pageOf (fromSeq: int) (toSeq: int) : TranscriptPage =
    { Records = [ for seq in fromSeq .. toSeq - 1 -> seq, outputAt seq ]
      Header = None
      NextSeq = toSeq
      IsEnd = true }

/// A client reading one terminal, and what it did. `Session` is the far end of its channel,
/// which is how a case plays the Session.
type private Reader =
    { Session : FrameChannel<string>
      /// Each live fold, as how many records it carried.
      Folds : ResizeArray<int>
      /// The client's model as it stands.
      Model : unit -> ClientModel
      /// The availability hints it was given, in order.
      Hints : ResizeArray<int> }

/// A client connected over an in-memory pair and reading this terminal's transcript through
/// `feed`. `readThrough` is where its model already holds the terminal to — a replay out of
/// the client's own store — and `0` is a client that holds nothing.
let private readingThrough (feed: Client.TranscriptFetch.TranscriptFeed) (readThrough: int) =
    let doc = Y.Doc.Create ()
    // The reads the model asks for go to the connection, as the browser wires them.
    let wired : Client.Connection option ref = ref None
    let runner =
        Harness.run (
            Client.makeProgram
                { Client.Ports.offline with Client.Ports.Connection = fun () -> wired.Value }
                doc
                (ClientModel.init (peer "reader" "Reader")))
    runner.Dispatch (user (TerminalReadThroughMsg (terminal, readThrough)))
    let clientEnd, serverEnd = Yession.Session.InMemoryChannel.createPair<string> ()
    let reader = { Session = serverEnd; Folds = ResizeArray (); Model = runner.Model; Hints = ResizeArray () }
    let dispatch (msg: ClientMsg) =
        match msg with
        | TerminalRecordsMsg (_, live) -> reader.Folds.Add (List.length live)
        | TerminalAvailableMsg (_, length) -> reader.Hints.Add length
        | _ -> ()
        runner.Dispatch (user msg)
    let connection =
        Client.connect
            { Client.ConnectOptions.defaults with FetchTranscripts = Some feed }
            doc
            (BodyRegistry doc)
            (TextRegistry doc)
            (Carets ())
            { PeerId = PeerId.create "reader" |> expect; DisplayName = "Reader"; Token = "t" }
            dispatch
            clientEnd
    wired.Value <- Some connection
    Async.StartImmediate connection.Run
    reader

/// The Session printing `count` records live, from line 1.
let private burst (serverEnd: FrameChannel<string>) (count: int) =
    async {
        for seq in 1 .. count do
            do! serverEnd.Send (Terminal (TerminalRecord (terminal, seq, outputAt seq)))
    }

let private readLoopTests =
    testList "What a client asks for" [
        // "A burst of live records costs one render per frame, not one per record" used to be
        // pinned here, when the connection held records for a frame itself. Drawing is the
        // render's business, so the rule moved there (`Render.setState`) and so did its case:
        // the shell harness's, in the browser tier (`Browser.fs`), where renders are counted.
        testCaseAsync "a burst of live records keeps one transcript read out, not one per record" <|
            async {
                let feed, asked = heldFeed ()
                let reader = readingThrough feed 0
                do! burst reader.Session 50
                do! waitUntil "the client to see the whole burst" (fun () -> Seq.sum reader.Folds = 50)
                Expect.equal asked.Count 1 "fifty signals that there is more, one read"
            }

        testCaseAsync "records that arrive during a read are read after it, from where it got to" <|
            async {
                // The burst is not dropped by the single read: what arrived while it was out
                // is owed one more, asked once the first has landed — from its end, so nothing
                // is read twice.
                let feed, asked = heldFeed ()
                let reader = readingThrough feed 0
                do! burst reader.Session 50
                do! waitUntil "the client to see the whole burst" (fun () -> Seq.sum reader.Folds = 50)
                let _, answer = asked.[0]
                answer (Ok (pageOf 1 20))
                do! waitUntil "the owed read" (fun () -> asked.Count = 2)
                Expect.equal (fst asked.[1]) 20 "asked from where the first read ended"
            }

        testCaseAsync "an answer that takes the reader nowhere is not folded" <|
            async {
                // An answer that ends where the reader already is holds nothing it lacks: the
                // `204` — "you are current" — as a page of no lines, or lines below the read
                // position, as a read left out by a connection that has since ended brings
                // back. Folding it is a pass of the whole page for nothing.
                //
                // This used to assert that no page message was DISPATCHED, when the connection
                // decided what to fold. The model decides now, and every answer reaches it, so
                // the invariant is said where it lives: the terminal's feed is what it was.
                // Answered with lines, so that a fold would show — the `204`'s empty page
                // changes nothing whether it is folded or not.
                let feed, asked = heldFeed ()
                let reader = readingThrough feed 10
                do! reader.Session.Send (Terminal (TerminalRecord (terminal, 10, outputAt 10)))
                do! waitUntil "the client to ask" (fun () -> asked.Count = 1)
                let held = ClientModel.terminalFeed terminal (reader.Model ())
                let _, answer = asked.[0]
                answer (Ok (pageOf 7 10))
                do! waitUntil "the read to settle" (fun () ->
                    not (Map.containsKey terminal (reader.Model ()).TranscriptReads))
                Expect.equal
                    (ClientModel.terminalFeed terminal (reader.Model ()))
                    held
                    "nothing folded for an answer that took the reader nowhere"
            }
    ]

let tests =
    testList "TranscriptHttp" [
        endpointTests
        storeTests
        readLoopTests
    ]
