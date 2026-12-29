[<Yession.App.Harness>]
module Yession.Browser.EditorHarness

// A host-free browser harness for the rich-editor E2E. Mounts a ProseMirror editor on a fresh
// Yjs fragment into `#host` and exposes its serialized Markdown as `window.__md`. There is NO
// Session, NO WebRTC and NO native addon here — just the editor and a doc — so the
// editor-rendering E2E (`Tag.needs [Browser]`) runs wherever Chromium exists, decoupled from
// `node-datachannel`. Pure F# (the no-authored-JS invariant holds); Fable-compiles alongside
// the app browser entry, and the `Browser`-cap test build esbuilds it into the served bundle.
//
// It also exercises presence cursors headlessly-but-in-a-browser: the editor reports its own
// selection (base64 relative anchor/head) through `reportFocus`; `window.__pushRemote(name)`
// feeds that same selection back in as a *remote* peer's cursor, so the on-screen decorations
// (the caret widget + label and the selection highlight) render for the E2E to assert on.
//
// Module-level `do` runs on import — module scripts are deferred, so `#host` already exists.

open Fable.Core
open Lit
open Yjs
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Agent
open Yession.Domain.Link
open Yession.Domain.Terminals
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.Domain.Chat
open Yession.Domain.Content
open Yession.Domain.Sandboxes
open Yession.Domain.Repos
open Yession.Domain.Tools
open Yession.Domain.Access
open Fable.BrowserExtras
open Fable.ProseMirror
open Yession.App
open Yession.App.Codecs
open Thoth.Json

/// The fixtures — the editor, the players, the two peers — out of the page on the shell's page
/// (`/`) and in its flow, above the shell, on theirs (`/?fixtures`). The page says why it is two
/// (`tests/browser/editor-harness.html`). Put back before anything mounts into them, so a
/// fixture is laid out from the start where its case will press it.
let private fixtures : Browser.Types.HTMLElement = Browser.Dom.document.getElementById "fixtures"

do if Browser.Dom.window.location.search = "?fixtures" then fixtures.removeAttribute "style"

let private host : Browser.Types.HTMLElement = Browser.Dom.document.getElementById "host"

/// The replay mount (Plan 13, stage 3e). It shares this page rather than getting one of its
/// own because it is the same KIND of thing — a host-free surface that needs a real browser
/// and nothing else — and a second harness would be a second bundle, a second page and a
/// second static server for one `create` call.
let private replayHost : Browser.Types.Element = Browser.Dom.document.getElementById "replay"

let private gappyReplayHost : Browser.Types.Element = Browser.Dom.document.getElementById "replay-gappy"

// What this page publishes on `window` is `Yession.App.HarnessPage`: the interface the browser
// cases and bench scenarios call, declared where both sides can name it.

let private doc = Y.Doc.Create ()
let private fragment = doc.getXmlFragment "body"

do
    // The editor reports its local selection here; keep the latest so the harness can replay it
    // as a remote peer's cursor on demand.
    let mutable lastSelection : (string * string) option = None
    let mutable sends = 0
    PageGlobal.set HarnessPage.sends 0
    let handle =
        Editor.mountEditor
            host
            fragment
            false
            (fun sel -> lastSelection <- sel)
            (Some (fun () ->
                sends <- sends + 1
                PageGlobal.set HarnessPage.sends sends))
            // The harness IS the composer, so it wears the composer's prompt: the browser
            // tier can then read the placeholder where the editor really draws it.
            Dom.Text.composerPlaceholder
            // One other person in the room, so the browser tier can address them.
            (fun () -> [ "swift-heron" ])
    PageGlobal.set HarnessPage.md (fun () -> Markdown.ofFragment fragment)
    PageGlobal.set HarnessPage.pushRemote (fun name ->
        match lastSelection with
        | Some (anchor, head) ->
            handle.PushPresences
                [ ({ Colour = "hsl(200, 70%, 55%)"
                     Selection = "hsla(200, 70%, 55%, 0.25)"
                     Name = name
                     Anchor = anchor
                     Head = head } : Editor.RemoteBodyCursor) ]
        | None -> ())

    // The replay, mounted from a `.cast` rebuilt by the very function the client uses. This
    // is the one part of stage 3e no DOM-free test can reach: whether `asciinema-player`'s
    // named export actually resolves through the bundle and renders the recording.
    let cast =
        TranscriptReplay.castWithMarkers
            { Width = 80; Height = 24; Timestamp = 0L }
            [ 0, { At = 0.0; Kind = TranscriptInput; Data = "ls -la\r\n" }
              1, { At = 0.1; Kind = TranscriptOutput; Data = "total 0\r\n" } ]
            [ 0.0, "ls -la" ]
    // The chapter rides IN the cast (Plan 25, stage 1) — `castWithMarkers` above — because
    // that is how the client builds one, and whether chapters survive the bundle is the same
    // question the import itself is. A `startAt` is deliberately absent here: it would skip
    // past the very frame the replay assertion waits for.
    Replay.mount
        replayHost
        { Cast = cast
          StartAt = None
          LandedAt = None
          Poster = None
          BehindLive = None }
        None
    |> ignore

    // The same machinery over a recording with DEAD AIR in it, which is the shape the pane
    // actually replays and the one the mount above cannot fail in: thirty seconds of nothing
    // between the first command and the second, a chapter on the far side of the gap, and a
    // start position naming it.
    //
    // Under the player's `markers` option all three disagree — the option list stays on the
    // recording's raw clock while the events are idle-compressed as they load, so the chapter
    // past the gap becomes the last event (and is dropped from the chapter list by its
    // `time < duration` filter), the duration reads uncompressed, and `startAt` lands short.
    // With the chapters written into the cast they are all one clock, and a reader reaches
    // the second command in about as long as it takes to press play.
    let gappy =
        TranscriptReplay.castWithMarkers
            { Width = 80; Height = 24; Timestamp = 0L }
            [ 0, { At = 0.0; Kind = TranscriptInput; Data = "echo first\r\n" }
              1, { At = 0.1; Kind = TranscriptOutput; Data = "first\r\n" }
              2, { At = 30.0; Kind = TranscriptInput; Data = "echo second\r\n" }
              3, { At = 30.1; Kind = TranscriptOutput; Data = "second\r\n" } ]
            [ 0.0, "echo first"
              30.0, "echo second" ]
    Replay.mount
        gappyReplayHost
        { Cast = gappy
          StartAt = Some 30.0
          LandedAt = None
          Poster = None
          BehindLive = None }
        None
    |> ignore

    // A terminal that ran three commands as blocks, each recorded the way the Session records
    // one — the command as its input record, then what it printed — with a chapter at each,
    // and one command long enough that its label is wider than a phone. Resting at its start,
    // so its chapters are on the bar before anybody presses play.
    //
    // Mounted on demand (`__chapters`), last among the fixtures: out of the page but on the
    // fixtures' own (`fixtures`).
    let loop = "for i in 1 2 3; do echo \"step $i\"; sleep 1; done"
    let chaptered =
        TranscriptReplay.castWithMarkers
            { Width = 80; Height = 24; Timestamp = 0L }
            [ 0, { At = 0.0; Kind = TranscriptInput; Data = "echo one\r\n" }
              1, { At = 0.5; Kind = TranscriptOutput; Data = "one\r\n" }
              2, { At = 2.0; Kind = TranscriptInput; Data = loop + "\r\n" }
              3, { At = 3.0; Kind = TranscriptOutput; Data = "step 1\r\n" }
              4, { At = 4.0; Kind = TranscriptOutput; Data = "step 2\r\n" }
              5, { At = 5.0; Kind = TranscriptOutput; Data = "step 3\r\n" }
              6, { At = 6.5; Kind = TranscriptInput; Data = "echo three\r\n" }
              7, { At = 7.0; Kind = TranscriptOutput; Data = "three\r\n" }
              8, { At = 9.0; Kind = TranscriptOutput; Data = "end\r\n" } ]
            [ 0.0, "echo one"
              2.0, loop
              6.5, "echo three" ]
    PageGlobal.set HarnessPage.chapters (fun () ->
        let chaptersHost = Browser.Dom.document.createElement "div"
        chaptersHost.id <- "replay-chapters"
        chaptersHost.setAttribute ("style", "height: 14rem")
        fixtures.appendChild chaptersHost |> ignore
        Replay.mount
            chaptersHost
            { Cast = chaptered
              StartAt = None
              LandedAt = Some 0.0
              Poster = None
              BehindLive = None }
            None
        |> ignore)

// --- Two peers converging on one body (the caret write-back) -----------------------------
//
// What only a browser can answer about remote carets, and what no cheap test could reach
// before this: whether pushing presence DECORATIONS while content is still arriving stops the
// content arriving at all.
//
// The reason it needs saying at all. `PushPresences` dispatches a ProseMirror transaction
// carrying no steps — but ProseMirror runs every plugin's `view.update` on every state update,
// and `ySyncPlugin`'s hook is not gated on `docChanged`: it calls `_prosemirrorChanged`, which
// walks the WHOLE document and reconciles it back into Yjs. The binding exempts its own
// dispatches by holding a mutex across them; an unsolicited one holds nothing. So a caret push
// is a write, and a caret push during convergence is a write that races the content.
//
// This surface is that race, reduced: two docs, two editors, relayed to each other IN THIS
// PAGE. No WebRTC, no Session, no native addon — so it runs in the `Browser` tier
// wherever Chromium exists, in seconds. The two-peer WebRTC E2E can also see this bug, but
// only under enough load to lose the race, which cost two runs of the gate to learn once.

let private peerAHost : Browser.Types.HTMLElement = Browser.Dom.document.getElementById "peer-a"

let private peerBHost : Browser.Types.HTMLElement = Browser.Dom.document.getElementById "peer-b"

let private onFrame (f: unit -> unit) : unit =
    Browser.Dom.window.requestAnimationFrame (fun _ -> f ()) |> ignore

/// Count the Yjs updates a doc takes from `ySyncPlugin`'s OWN write-back — the ones whose
/// origin is `ySyncPluginKey`, which is what `_prosemirrorChanged` tags its transaction with.
///
/// This is the instrument the caret question turns on, and it exists because the write-back
/// is otherwise completely silent: it walks the whole document, it can emit CRDT operations,
/// and it leaves no trace anywhere that a test could read. Counting from OUR side rather than
/// patching the library keeps it honest — the number is real doc updates, not a hook we hoped
/// was called.
///
/// Counts BOTH, and the second one is what makes the first believable: `__docUpdates` is every
/// update this doc took, `__writebacks` only those the write-back produced. A write-back count
/// of zero means "drawing a caret wrote nothing" only if the doc was moving at all — otherwise
/// it means the observer was never wired up, and the two look identical from a test.
///
/// Answers the write-back count so far, for the harness's own reading of it.
let private countWritebacks (doc: Y.Doc) (syncKey: ProseMirror.PluginKey<'State, 'Meta>) : unit -> int =
    let mutable updates = 0
    let mutable writebacks = 0
    PageGlobal.set HarnessPage.docUpdates updates
    PageGlobal.set HarnessPage.writebacks writebacks
    doc.onUpdate (Y.UpdateHandler (fun _ origin _ _ ->
        updates <- updates + 1
        PageGlobal.set HarnessPage.docUpdates updates
        if System.Object.ReferenceEquals (origin, syncKey) then
            writebacks <- writebacks + 1
            PageGlobal.set HarnessPage.writebacks writebacks))
    fun () -> writebacks

/// The two docs' content and the two editors' rendered text, side by side. `docA`/`docB` are
/// what the CRDT holds; `pmA`/`pmB` are what each editor actually put on screen. A gap between
/// a doc and its own editor is a binding that stopped rendering; a gap between the two docs is
/// a relay that stopped carrying.
let private convStateJson (docA: string) (docB: string) (pushes: int) (writebacks: int) : string =
    /// What an editor put on screen, or `null` for an editor that is not mounted.
    let rendered (selector: string) : JsonValue =
        match Browser.Dom.document.querySelector selector with
        | null -> Encode.nil
        | editor -> Encode.string editor.textContent

    Encode.object
        [ "docA", Encode.string docA
          "docB", Encode.string docB
          "caretPushes", Encode.int pushes
          "writebacks", Encode.int writebacks
          "pmA", rendered "#peer-a .ProseMirror"
          "pmB", rendered "#peer-b .ProseMirror" ]
    |> Encode.toString 0

// --- The performance surface's interop ---------------------------------------------------

let private now () : float = Browser.Performance.performance.now ()

/// Resolve on the next animation frame — the browser saying "I have painted". Every latency
/// here is measured against this and nothing else.
let private nextFrame () : JS.Promise<unit> =
    JS.Constructors.Promise.Create (fun resolve _ ->
        Browser.Dom.window.requestAnimationFrame (fun _ -> resolve ()) |> ignore)

/// The per-burst typing DIAGNOSTIC, which exists because the `type` series can only come up
/// short two ways and a bare `collected 3 samples` says neither: a keydown that never reached
/// the co-editor (focus elsewhere), or a sample frame that had not fired by the time the driver
/// read the series. `docKeydowns` counts every keydown the page saw (a document-level capture,
/// which fires even when focus left the editor); `hostKeydowns` counts only those that reached
/// the listened-to host; `rafs` counts the sample frames that had fired at read time; and
/// `focus` records where `activeElement` sat for each key, so a burst that started in the editor
/// and drifted out says exactly when. This is the instrument the size-200 flake turned on: it
/// showed the keystrokes always landed (`hostKeydowns` 32, focus never leaving) while `rafs`
/// swung from 32 down to 0 — the frames were pending, not the keys missing.
///
/// The counters live here and are republished to `window.__benchDiagState` on every change, for
/// the same reason the write-back counters are on `window`: a Playwright `evaluate` can read a
/// global and cannot read a module binding. That global is this instrument's interface.
module private TypingDiagnostic =

    /// How many keys' focus one burst records. A burst is a few dozen keystrokes and the
    /// question the label answers is WHEN focus left, which the first few dozen settle; the cap
    /// is what stops a page left typing into growing an array nobody reads.
    [<Literal>]
    let private FocusCap = 60

    let mutable private hostKeydowns = 0
    let mutable private docKeydowns = 0
    let mutable private rafs = 0
    let private focus = ResizeArray<string> ()

    let private state () =
        { HarnessPage.BenchDiagState.hostKeydowns = hostKeydowns
          HarnessPage.BenchDiagState.docKeydowns = docKeydowns
          HarnessPage.BenchDiagState.rafs = rafs
          HarnessPage.BenchDiagState.focus = focus.ToArray () }

    let private publish () : unit = PageGlobal.set HarnessPage.benchDiagState (state ())

    /// Where focus sat when a key was pressed: the co-editor by name, anything else by its id
    /// or, having none, by its tag — and `none` for a page whose focus is nowhere at all.
    let private focusLabel () : string =
        match Browser.Dom.document.activeElement with
        | null -> "none"
        | active when (active.closest "#peer-b").IsSome -> "peer-b"
        | active when active.id <> "" -> "#" + active.id
        | active -> active.tagName.ToLower ()

    /// A keydown the PAGE saw, wherever focus was — counted with where that was, up to the cap.
    /// One verb, because a count without its label is the half that cannot say why a burst
    /// came up short.
    let recordPageKey () : unit =
        docKeydowns <- docKeydowns + 1
        if focus.Count < FocusCap then focus.Add (focusLabel ())
        publish ()

    /// A keydown that reached the host being timed.
    let recordHostKey () : unit =
        hostKeydowns <- hostKeydowns + 1
        publish ()

    /// A sample frame that fired — one per timed keystroke, once the browser has painted.
    let recordFrame () : unit =
        rafs <- rafs + 1
        publish ()

    /// Clear for a fresh burst. Called by `__benchReset`, beside the sample arrays.
    let reset () : unit =
        hostKeydowns <- 0
        docKeydowns <- 0
        rafs <- 0
        focus.Clear ()
        publish ()

    /// The diagnostic as JSON, for the driver to print each burst and to quote when a series
    /// comes up short.
    let asJson () : string = JS.JSON.stringify (state ())

/// Every keystroke reaching `host`, timed from the browser's OWN event timestamp to the frame
/// it paints on. `event.timeStamp` shares `performance.now()`'s time origin, so the difference
/// is real input-to-paint including the browser's dispatch — which is what a person means by
/// "does typing feel instant".
///
/// Deliberately NOT the Event Timing API: `PerformanceEventTiming.duration` is rounded to 8ms
/// for privacy. That is a fine threshold for judging one interaction and useless for watching
/// a trend move, which is this suite's whole job.
///
/// Two listeners, both capturing (`true`) so a keystroke is counted and timed from before the
/// editor sees it, and they measure different things: the document-level one counts every
/// keydown the page took and records where focus was, the host-level one counts the ones that
/// arrived here and times each to the frame it paints on.
let private onKeystrokePainted (host: Browser.Types.HTMLElement) (take: float -> unit) : unit =
    TypingDiagnostic.reset ()
    Browser.Dom.document.addEventListener ("keydown", (fun _ -> TypingDiagnostic.recordPageKey ()), true)
    host.addEventListener (
        "keydown",
        (fun event ->
            TypingDiagnostic.recordHostKey ()
            let pressed = event.timeStamp
            onFrame (fun () ->
                TypingDiagnostic.recordFrame ()
                take (now () - pressed))),
        true)

/// One number series, as the JSON array the driver reads.
let private series (xs: float[]) : JsonValue = xs |> Array.map Encode.float |> Encode.array

/// Two named number series as one JSON object — the shape every scenario returns.
let private twoSeries (a: string) (xs: float[]) (b: string) (ys: float[]) : string =
    Encode.object [ a, series xs; b, series ys ] |> Encode.toString 0

/// One named number series as JSON — `twoSeries` for a scenario that measures one thing.
let private oneSeries (a: string) (xs: float[]) : string =
    Encode.object [ a, series xs ] |> Encode.toString 0

/// What the scroll scenario recorded, in the series shape the driver reads everywhere else,
/// plus the counts that say whether it measured anything: renders against records sent, and
/// where the scroll started and ended.
/// Every render's phases while a scenario ran (`Render.phases`), one array per phase in the
/// order the renders happened — the `phases` of a scenario's report, which the bench reads
/// as `<scenario>.render.<phase>` and `<scenario>.nodes`. Every render, the ones drawn at a
/// frame's end included, because the hook is in the render rather than around a dispatch.
let private phaseReport (log: Render.RenderPhases seq) =
    // A `ResizeArray`, which is a JavaScript array: a `float[]` is a `Float64Array` under
    // Fable, and `JSON.stringify` writes one of those as an object keyed by index.
    let column (f: Render.RenderPhases -> float) = ResizeArray<float> (Seq.map f log)
    {| view = column (fun p -> p.View)
       lit = column (fun p -> p.Lit)
       richBodies = column (fun p -> p.RichBodies)
       terminalInputs = column (fun p -> p.TerminalInputs)
       replays = column (fun p -> p.Replays)
       screens = column (fun p -> p.Screens)
       paneShell = column (fun p -> p.PaneShell)
       terminalSlots = column (fun p -> p.TerminalSlots)
       listingFoot = column (fun p -> p.ListingFoot)
       presences = column (fun p -> p.Presences)
       inputCursors = column (fun p -> p.InputCursors)
       title = column (fun p -> p.Title)
       tail = column (fun p -> p.Tail)
       total = column (fun p -> p.Total)
       nodes = column (fun p -> float p.Nodes)
       scans = column (fun p -> float p.Scans) |}

/// Start keeping every render's phases, and hand back what has been kept so far. One
/// scenario measures at a time, so a second begin replaces the first's sink.
let private measurePhases () : ResizeArray<Render.RenderPhases> =
    let log = ResizeArray<Render.RenderPhases> ()
    Render.phases <- Some log.Add
    log

/// Every doc update's phases while a scenario ran (`Render.updates`), one array per phase —
/// the `updates` of a scenario's report, which the bench reads as `<scenario>.update.<phase>`.
/// How MANY there were is the array's length.
let private updateReport (log: Render.UpdatePhases seq) =
    let column (f: Render.UpdatePhases -> float) = ResizeArray<float> (Seq.map f log)
    {| terminalInputs = column (fun p -> p.TerminalInputs)
       presences = column (fun p -> p.Presences)
       scans = column (fun p -> float p.Scans) |}

/// Start keeping every doc update's phases, as `measurePhases` keeps renders'.
let private measureUpdates () : ResizeArray<Render.UpdatePhases> =
    let log = ResizeArray<Render.UpdatePhases> ()
    Render.updates <- Some log.Add
    log

let private scrollReport
    (frames: float[]) (renders: float[]) (rendersN: int) (recordsN: int) (scrolledFrom: float) (scrolledTo: float)
    (phases: Render.RenderPhases seq)
    : string =
    JS.JSON.stringify
        {| frame = frames
           render = renders
           renders = rendersN
           records = recordsN
           scrolledFrom = scrolledFrom
           scrolledTo = scrolledTo
           phases = phaseReport phases |}

/// One frame's look at the conversation, as far as an eye can tell two frames apart: where
/// its box is, what is scrolled into it, how much is in it, and which item is under the
/// middle of it.
[<RequireQualifiedAccess>]
type private Look =
    { Top : float
      ScrollTop : float
      ScrollHeight : float
      Items : int
      Chars : int
      /// Everything on the page, not just the conversation: a chip changing from
      /// "connecting" to "connected" is a picture a person sees too.
      PageChars : int
      Anchor : Browser.Types.Element option }

/// A turn of the event loop — a task, not a microtask, so the page may paint in between.
/// Fixture stores answer through this because the Cache API answers that way, and the
/// asynchrony is not incidental: it is what separates the pictures a person sees on opening
/// (the empty shell, then the conversation, then the transcripts) — a store that answered
/// synchronously would fold everything into one frame and measure a page that never moved.
/// A message port rather than `setTimeout`, which the browser clamps to 4ms once nested.
let private nextTask () : JS.Promise<unit> =
    JS.Constructors.Promise.Create (fun resolve _ ->
        // A message handler takes the event, which nothing here reads: what this port
        // carries is the TURN, not a value.
        let channel = MessageChannel.create ()
        channel.port1.onmessage <- (fun _ -> resolve ())
        channel.port2.postMessage 0)

/// What the open scenario recorded. Counts and distances, mostly, because what a person sees
/// on opening a session is not a latency: how many different pictures the page showed, how
/// far the words under their eye moved, and how long the page sat frozen.
let private openReport
    (renders: int) (paints: int) (jumps: int) (jump: float) (blocked: float) (time: float)
    (items: int) (connection: string) (replaced: int)
    : string =
    JS.JSON.stringify
        {| renders = renders
           paints = paints
           jumps = jumps
           jump = jump
           blocked = blocked
           time = time
           items = items
           connection = connection
           replaced = replaced |}

/// Markdown of roughly `chars` characters, as paragraphs rather than one enormous line: what
/// the reconciliation walks is NODES, so a document's structure is part of what is being
/// measured and a single block would flatter it.
let private filler (chars: int) : string =
    let sentence = "The quick brown fox jumps over the lazy dog. "
    let perPara = 200
    let one = (String.replicate (perPara / sentence.Length + 1) sentence).Substring (0, perPara)
    String.concat "\n\n" (List.replicate (max 1 (chars / perPara)) one)

/// Set by the bench wiring below, called by the relay. A mutable seam rather than a second
/// relay registration, because two listeners on one doc would make the ORDER of "carry it" and
/// "start the clock" something the reader has to guess at.
let mutable private relayObserved : unit -> unit = ignore

let private docA = Y.Doc.Create ()
let private docB = Y.Doc.Create ()

do
    // The relay: each doc's local updates become the other's remote ones, exactly as the
    // Session relays them between two browsers — minus the transport.
    DocSync.onLocalUpdate docA (fun payload -> DocSync.applyRemote docB payload) |> ignore
    DocSync.onLocalUpdate docB (fun payload ->
        relayObserved ()
        DocSync.applyRemote docA payload)
    |> ignore

    // Watch the MIRROR: it is the one whose carets are pushed, so it is the one whose
    // write-back would race the content arriving into it.
    let writebacksSoFar = countWritebacks docB ProseMirror.ySyncPluginKey

    let fragmentA = docA.getXmlFragment "shared"
    let fragmentB = docB.getXmlFragment "shared"

    // BOTH editable, because that is the arrangement the bug appears in: a co-editor JOINS the
    // draft rather than watching it, so the second editor is a composer bound to the same body,
    // with its own binding writing back into its own doc. A read-only mount is the easier case
    // and proves less — it was the first thing this surface tried, and it converged happily.
    let mutable selectionA : (string * string) option = None
    let mutable selectionB : (string * string) option = None
    Editor.mountEditor peerAHost fragmentA false (fun sel -> selectionA <- sel) None "" (fun () -> []) |> ignore
    let mirror = Editor.mountEditor peerBHost fragmentB false (fun sel -> selectionB <- sel) None "" (fun () -> [])

    let mutable storming = false
    let mutable pushes = 0
    PageGlobal.set HarnessPage.caretPushes 0
    // A's caret, drawn in B — decoded against B's own doc, so the positions are real rather
    // than replayed constants. Before A has reported a selection there is nothing to draw and
    // the frame still counts as a push: what is under test is the dispatch, not the geometry.
    let rec storm () =
        if storming then
            (match selectionA with
             | Some (anchor, head) ->
                 mirror.PushPresences
                     [ ({ Colour = "hsl(200, 70%, 55%)"
                          Selection = "hsla(200, 70%, 55%, 0.25)"
                          Name = "ada"
                          Anchor = anchor
                          Head = head } : Editor.RemoteBodyCursor) ]
             | None -> mirror.PushPresences [])
            pushes <- pushes + 1
            PageGlobal.set HarnessPage.caretPushes pushes
            onFrame storm
    // What each side holds, as one JSON blob. A convergence failure has four candidate
    // stories — the author never wrote it, the relay never carried it, the co-editor's doc has
    // it but its editor never rendered it, or something wrote over it — and they are
    // indistinguishable from the DOM alone. This tells them apart in the failure message
    // instead of in a debugging session.
    PageGlobal.set HarnessPage.convState (fun () ->
        convStateJson
            (Markdown.ofFragment fragmentA)
            (Markdown.ofFragment fragmentB)
            pushes
            (writebacksSoFar ()))

    PageGlobal.set HarnessPage.caretStorm (fun on ->
        if on && not storming then
            storming <- true
            onFrame storm
        else storming <- on)

    // --- What a person waits for ----------------------------------------------------------
    //
    // Three latencies and one budget, over the same two peers. `check` proves behaviour and
    // says nothing about time, so a cost like y-prosemirror's whole-document reconciliation on
    // every caret push (`view.update` is not gated on `docChanged`) degrades silently until
    // somebody notices typing feels bad on a long message.
    //
    // Every measurement is the same primitive: mark a start, and let the browser say when it
    // painted. Three uses, one thing to get right.
    //
    // Sampled at several document SIZES by the driver, which is the whole point — the concern
    // is O(document), and a number taken at one size cannot show a complexity regression at
    // all. The size sweep is what turns four latencies into a slope.

    let typeSamples = ResizeArray<float> ()
    let receiveSamples = ResizeArray<float> ()

    // Local echo: the author's own keystroke, from the browser's event timestamp to the frame
    // it paints on. Peer B is the one the driver types into, so B is the one listened to.
    onKeystrokePainted peerBHost typeSamples.Add

    // The other half of the same keystroke: the co-editor's screen. Marked at the relay, which
    // is where an update "arrives" — everything after it (apply, render, paint) is what the
    // person on the other end is waiting through.
    relayObserved <- fun () ->
        let t0 = now ()
        onFrame (fun () -> receiveSamples.Add (now () - t0))

    PageGlobal.set HarnessPage.benchReset (fun () ->
        typeSamples.Clear ()
        receiveSamples.Clear ()
        TypingDiagnostic.reset ())

    PageGlobal.set HarnessPage.benchTyping (fun () ->
        twoSeries "type" (typeSamples.ToArray ()) "receive" (receiveSamples.ToArray ()))
    PageGlobal.set HarnessPage.benchDiag TypingDiagnostic.asJson

    // Drain this burst's pending sample frames before the driver reads the series. Every `type`
    // and `receive` sample lands in a `requestAnimationFrame` callback, and the driver reads the
    // instant `TypeAsync` returns — so on a busy frame (a large doc reconciling each keystroke,
    // or the cold first size) few or none have fired yet, and the series comes back short or
    // empty (`type@2000 collected 0 samples`, `rafs` anywhere from 0 to 32 across runs while the
    // keystrokes all landed). This resolves once the sample count has held steady across two
    // frames — every scheduled frame has fired — and it also stops a size's late frames leaking
    // into the next size's reset window. Bounded so it can never hang: a genuinely empty series
    // settles at zero and the driver's `< 5` guard still refuses it.
    PageGlobal.set HarnessPage.benchSettle (fun () ->
        async {
            let mutable last = -1
            let mutable stable = 0
            let mutable frames = 0
            while stable < 2 && frames < 180 do
                do! nextFrame () |> Async.AwaitPromise
                frames <- frames + 1
                let n = typeSamples.Count + receiveSamples.Count
                if n = last then
                    stable <- stable + 1
                else
                    stable <- 0
                    last <- n
        }
        |> Async.StartAsPromise)

    // What one render's worth of transcript reading costs.
    //
    // A pane draws every block of the terminal it is showing, and each block asks the feed for
    // its OWN range (`terminalBlockView` -> `TerminalFeed.outputText`). So the thing a person
    // waits through is the sum over blocks, and what matters about it is not any single call —
    // no single call ever looks slow — but how that sum grows with the transcript. `slice` used
    // to answer a range by materialising every record the terminal held and filtering it down,
    // which made the sum the transcript times the number of blocks: measured through this very
    // hook, 0.4ms at 400 records, 4.6ms at 1,500 and 70.2ms at 6,000, against 0.5 / 0.8 / 2.5
    // once the walk was bounded by the range — a slope of 175x where there is now one of 5x.
    //
    // Hence a SWEEP rather than a number, and hence measured here rather than on the .NET side
    // where the same F# is far easier to call: `Map` is Fable's implementation in the browser
    // and .NET's in a test, and it is the browser's cost that a person pays.
    //
    // Nothing is rendered — this is the read the render does, isolated, so a change in what the
    // pane draws cannot be mistaken for a change in what the transcript costs to read.
    PageGlobal.set HarnessPage.benchTranscript (System.Func<_, _, _, _> (fun records blockSize samples ->
        let feed =
            Seq.fold
                (fun f seq ->
                    TerminalFeed.withRecord seq { At = float seq; Kind = TranscriptOutput; Data = "line\n" } f)
                TerminalFeed.empty
                (seq { 0 .. records - 1 })
        let blocks = [ for b in 0 .. records / blockSize - 1 -> b * blockSize, (b + 1) * blockSize ]
        let taken = ResizeArray<float> ()
        for _ in 1 .. samples do
            let t0 = now ()
            let mutable read = 0
            for (fromSeq, toSeq) in blocks do
                read <- read + (TerminalFeed.outputText fromSeq toSeq feed).Length
            let elapsed = now () - t0
            // Anti-vacuity, and the one thing this scenario can silently get wrong: a feed that
            // came out empty, or ranges that miss it, measure a loop over nothing at whatever
            // speed nothing takes — and report it as a beautifully flat line.
            if read = 0 then
                failwith
                    "the transcript sweep read no output at all — the feed or the block ranges are \
                     empty, and this series would be a measurement of nothing"
            taken.Add elapsed
        oneSeries "transcript.read" (taken.ToArray ())))

    // Fill BOTH docs to roughly `chars`, through the real relay, and settle. One write rather
    // than a keystroke drip: this is setup, and nothing here is timed.
    PageGlobal.set HarnessPage.benchSeed (fun chars ->
        async {
            Markdown.intoFragment (filler chars) fragmentA
            do! nextFrame () |> Async.AwaitPromise
            do! nextFrame () |> Async.AwaitPromise
            return (Markdown.ofFragment fragmentB).Length
        }
        |> Async.StartAsPromise)

    // The caret push, timed twice: the WORK (everything `view.dispatch` sets off, which is the
    // reconciliation this suite exists to watch) and the WAIT (until it is on screen).
    //
    // A frame is yielded between samples so the browser can actually paint. A tight loop would
    // measure a hot cache and a starved compositor, which is nobody's experience.
    PageGlobal.set HarnessPage.benchCarets (fun samples ->
        async {
            let push = ResizeArray<float> ()
            let paint = ResizeArray<float> ()
            for _ in 1 .. samples do
                // The decoration set is rebuilt on every `setMeta` regardless of whether the
                // position moved (`presenceDecorationsPlugin`'s `apply`), so one position is
                // enough to make the work real. It is B's OWN reported selection, which means
                // it is a position that resolves in B's doc rather than a replayed constant.
                let cursors =
                    match selectionB with
                    | Some (anchor, head) ->
                        [ ({ Colour = "hsl(200, 70%, 55%)"
                             Selection = "hsla(200, 70%, 55%, 0.25)"
                             Name = "ada"
                             Anchor = anchor
                             Head = head } : Editor.RemoteBodyCursor) ]
                    | None -> []
                let t0 = now ()
                mirror.PushPresences cursors
                push.Add (now () - t0)
                do! nextFrame () |> Async.AwaitPromise
                paint.Add (now () - t0)
            return twoSeries "push" (push.ToArray ()) "paint" (paint.ToArray ())
        }
        |> Async.StartAsPromise)

// --- The shell, host-free (Plan 14, stage 2) --------------------------------------------
//
// The same page, for the same reason the replay shares it: this is the same KIND of thing —
// a surface that needs a real browser and nothing else. What only a browser can answer here
// is where FOCUS goes when a chip in the chat opens a tab in the pane, and whether the tab
// strip is a tablist the arrow keys actually walk. Both are DOM-swap behaviours a rendered
// string cannot show, and neither needs a Session, a channel or a native addon.
//
// A minimal Elmish: the app's own render (`Render.create`) over a `ClientModel`, re-run on
// dispatch. The reducer, the view, the syncs after it and the focus moves are the app's own —
// only the loop is local, because Program would want a doc and a connection this page
// deliberately does not have, and what the render would send to a session goes nowhere.

let private shellHost : Browser.Types.HTMLElement = Browser.Dom.document.getElementById "shell"

/// The shell's own container class, taken from `Style.app` rather than written into the
/// harness page — the served document sets exactly this on `<main id="app">`, and a second
/// copy in HTML would be a layout free to drift from the one people get.
let private dressShell (className: string) : unit = shellHost.className <- className

let private expect = function Ok v -> v | Error e -> failwith e

/// What the shell model's conversation is filled with: a column of one-liners, or a person and
/// an agent taking turns, the agent in paragraphs with a list and a fence. Every render walks
/// every body's parsed Markdown into templates again (`RichText.render`, which parses a text
/// only the first time it sees it), so what a render costs is the prose on the page — and a
/// column of one-liners measured at a fifth of what a working session did.
///
/// `Mixed` is a working session's proportions rather than a conversation's: the session this
/// filler is drawn from held 114 replies, 1,369 tool calls and 232 commands, so for each reply
/// a person's message, twelve tool calls and two commands, with a chapter every 48 items
/// (`mixedParts`). What a render costs over that is mostly folds, chips and cards, and only a
/// little prose.
type private Filler =
    | Lines
    | Replies
    | Mixed

module private Filler =
    /// The name a bench driver passes. An unknown name is the driver's mistake, so it fails
    /// here, where it can say so, and is not read as some default filler.
    let parse (name: string) : Filler =
        match name with
        | "lines" -> Lines
        | "replies" -> Replies
        | "mixed" -> Mixed
        | other -> failwithf "no filler is named '%s'; the harness has lines, replies and mixed" other

/// The block-mode terminal the shell model opens. Module-level because two things name it:
/// the model, and the scroll scenario below that streams records into it.
let private harnessTerminal : TerminalId = TerminalId.create "term-harness" |> expect

/// A command the agent has QUEUED in it and that has not run yet. Module-level for the same
/// reason the terminal is: the model puts the act in the queue, and the mount below seeds the
/// `Y.Text` root holding its command — which is the only place that text can come from, since
/// a pending command is editable by every peer and so lives in the doc rather than the model.
let private harnessQueued : QueueId = QueueId.create "queue-harness" |> expect

/// What it is about to run. A command nothing in this fixture has run, so a case reading it
/// off the chip cannot be satisfied by a block that happens to say the same thing.
let private harnessQueuedCommand = "npm run lint"

/// What the agent says in reply number `i`: paragraphs, a list and a fence — the prose a
/// working session's replies are made of, and so what a render of one costs. Shared by the
/// shell model's `Replies` filler and the open scenario's event fixture, so the two sweeps
/// draw the same conversation and their numbers can be read against each other.
let private replyBody (i: int) : string =
    String.concat
        "\n"
        [ sprintf "Looked at line %d. The fold runs once per record, and the render after it reads the layout back twice — once to keep the reader's place and once to put it back." i
          ""
          "- `Client.fs` dispatches a message per record"
          "- `setState` renders the whole view for each of them"
          "- the conversation and the scrollback both restore their scroll"
          ""
          "```"
          "for i in $(seq 1 300); do echo line-$i; sleep 0.01; done"
          "```"
          ""
          "So the cost is records × the page, and the number that says so is a count of renders." ]

/// A session that has run one command: one open terminal, one finished block, and the two
/// transcript records it produced. Enough for a chip to render in the chat and for its tab
/// to have something to show.
///
/// `fillerItems` is how long the conversation is, and `filler` what it is made of. Sixteen
/// lines is what the browser-tier cases were written against (`msg-filler-8` is a chapter, a
/// jump target, and the middle of a column those cases scroll to); the scroll scenario sweeps
/// the length over replies, because what a render costs while a person scrolls grows with
/// what is on the page, and one length of one-liners cannot show that growing.
/// When the harness terminal's commands ran: one moment for all, since no case here asks when.
let private harnessRanAt = System.DateTimeOffset (2026, 8, 2, 0, 0, 0, System.TimeSpan.Zero)

/// What the agent says at the end of a `Mixed` turn: the reply above, and the change it
/// made, as a fenced diff. A working session's replies show what changed, and a fence is the
/// most expensive thing in a body to render.
let private mixedReplyBody (i: int) : string =
    String.concat
        "\n"
        [ replyBody i
          ""
          "```diff"
          sprintf "@@ -%d,7 +%d,8 @@ let render (model: ClientModel) =" (10 * i) (10 * i)
          "     let tails = tail.Before ()"
          "-    Lit.render deps.Root (View.view deps.Actions model dispatch)"
          "+    let template = View.view deps.Actions model dispatch"
          "+    Lit.render deps.Root template"
          "     syncRichBodies ()"
          "     syncTerminalInputs ()"
          "```" ]

/// The terminal a `Mixed` session's commands ran in: the agent's, as a working session has
/// one. Its own rather than `harnessTerminal`, because the scroll scenario streams records
/// into that one from line 2, and a block of this filler's would read them as its own.
let private mixedTerminal : TerminalId = TerminalId.create "term-mixed" |> expect

/// How many items one `Mixed` turn takes: a person's message, twelve tool calls, two commands
/// and the agent's reply.
let private mixedTurnItems = 16

/// A chapter opens every this many turns: every 48 items, a chapter every ~50.
let private mixedTurnsPerChapter = 3

/// The rows of a `Mixed` conversation of `items` items, and everything the model has to hold
/// for them to draw: the said items, the tool calls and commands on the timeline, the calls
/// themselves, which turn ran each command, the blocks and their transcript, the chapters, and
/// the folds a reader has opened. Built from the same records the shell model's own burst and
/// tool call are, item `i` at offset `10 + i` as the other fillers' are.
///
/// Within a turn, the calls are a turn's work run, folded to one line; the commands are chips,
/// or a task card when the turn ran them back to back (every other turn); one turn in four has
/// its run open and its first call's input and output showing. One call in ten failed, and
/// one command in five.
let private mixedParts (peerId: PeerId) (items: int) =
    let offset (n: int64) : EventOffset = EventOffset.create n |> expect
    let said = ResizeArray<ConversationItem> ()
    let timeline = ResizeArray<_> ()
    let toolUses = ResizeArray<_> ()
    let blockTurns = ResizeArray<string * AgentTurnId> ()
    let blocks = ResizeArray<_> ()
    let records = ResizeArray<int * TranscriptRecord> ()
    let chapters = ResizeArray<_> ()
    let mutable opened : Set<FoldKey> = Set.empty
    let tools = [| "read_file"; "search"; "edit_file"; "read_file"; "list_directory"; "write_file" |]
    let commands =
        [| "dotnet fsi tasks.fsx check --only \"Client performance\""
           "git diff --stat origin/master"
           "rg -n 'syncRichBodies' app/browser"
           "npm run build" |]
    for i in 1 .. items do
        let turnNo = (i - 1) / mixedTurnItems
        let k = (i - 1) % mixedTurnItems
        let turn : AgentTurnId = AgentTurnId.create (sprintf "turn-mixed-%d" turnNo) |> expect
        let at = offset (int64 (10 + i))
        // Every other turn runs its two commands back to back, which the timeline draws as a
        // card; the others run one in the middle of their calls and one at the end, two chips.
        let isCommand = if turnNo % 2 = 0 then k = 7 || k = 14 else k = 13 || k = 14
        let message (author: ActorRef) (body: string) =
            let id = MessageId.create (sprintf "msg-filler-%d" i) |> expect
            said.Add
                { MessageId = id
                  Author = author
                  Content = ItemContent.Message body
                  Status = Complete
                  Offset = at
                  Woke = None; CausedBy = None }
            id
        if k = 0 then
            let id = message (PeerRef peerId) (sprintf "and then line %d, which is here to make the column long" i)
            if turnNo % mixedTurnsPerChapter = 0 then
                chapters.Add (id, { Opens = true; Name = Ylmish.Text.empty })
        elif k = mixedTurnItems - 1 then
            message ActorRef.Agent (mixedReplyBody i) |> ignore
        elif isCommand then
            let id : BlockId = BlockId.create (sprintf "block-mixed-%d" i) |> expect
            let command = commands.[i % commands.Length]
            let from = records.Count
            for line in 1 .. 3 do
                records.Add (
                    records.Count,
                    { At = float records.Count; Kind = TranscriptOutput; Data = sprintf "%s: line %d of 3\r\n" command line })
            blocks.Add
                { BlockId = id
                  QueueId = None
                  Authority = Authority.agentFor (Principal.Peer peerId)
                  Command = command
                  Description = None
                  Background = false
                  FromSeq = from
                  ToSeq = Some records.Count
                  Status = BlockFinished (if i % 5 = 0 then CommandFailed 1 else CommandSucceeded 0)
                  StoppedBy = None
                  StartedAt = harnessRanAt }
            blockTurns.Add (BlockId.value id, turn)
            timeline.Add (TimelineBlock (at, mixedTerminal, id))
        else
            let id : ToolUseId = ToolUseId.create (sprintf "tool-mixed-%d" i) |> expect
            let name = tools.[i % tools.Length]
            toolUses.Add (
                ToolUseId.value id,
                { ToolUseId = id
                  AgentTurnId = turn
                  Namespace = "yession"
                  Name = name
                  Arguments = Some (sprintf "{\"path\":\"app/browser/Render.fs\",\"line\":%d}" (10 * i))
                  Outcome = Some (if i % 10 = 0 then ToolCallFailed "no such file" else ToolCallOk)
                  Block = None
                  Result =
                    if i % 10 = 0 then None
                    else Some (String.concat "\n" [ for line in 0 .. 4 -> sprintf "%d: let render (model: ClientModel) = // %s" (10 * i + line) name ])
                  Queueing = None })
            timeline.Add (TimelineToolUse (at, id))
            // The first call of a turn's run, in one turn in four: the run open, and the call.
            if turnNo % 4 = 1 && k = 1 then
                opened <- opened |> Set.add (FoldKey.ToolRun id) |> Set.add (FoldKey.ToolCall id)
    {| Said = List.ofSeq said
       Timeline = List.ofSeq timeline
       ToolUses = List.ofSeq toolUses
       BlockTurns = List.ofSeq blockTurns
       Blocks = List.ofSeq blocks
       Records = List.ofSeq records
       Chapters = List.ofSeq chapters
       Opened = opened |}

let private shellModelOf (filler: Filler) (fillerItems: int) : ClientModel =
    let terminalId = harnessTerminal
    /// A second terminal, in LIVE mode and held by this peer — the screen that takes
    /// keystrokes (Plan 14, stage 6). Its own terminal rather than the first one's, so the
    /// block-mode flows above keep a block-mode terminal to run in.
    let liveId : TerminalId = TerminalId.create "term-live" |> expect
    /// A CLOSED terminal, for the list's other half — a recording rather than a place to type.
    let doneId : TerminalId = TerminalId.create "term-done" |> expect
    let blockId : BlockId = BlockId.create "block-harness" |> expect
    /// A burst: commands ONE agent turn ran, so the chat has a task card to draw
    /// (Plan 20, stage 4). More than two, and in different states, because
    /// what a card does that a chip cannot is count and order them — a burst that was all
    /// one state would exercise the disclosure and nothing else.
    let agentTurn : AgentTurnId = AgentTurnId.create "turn-harness" |> expect
    let burstOk : BlockId = BlockId.create "block-burst-ok" |> expect
    let burstFailed : BlockId = BlockId.create "block-burst-failed" |> expect
    let burstRunning : BlockId = BlockId.create "block-burst-running" |> expect
    /// A refusal on a long command: the status is the widest one a block wears ("refused by"
    /// and a name), and the command is several words past a phone's column.
    let refusedLong : BlockId = BlockId.create "block-refused-long" |> expect
    /// A build in the same burst that the kernel killed for memory, when the machine ran
    /// out: the mark is a phrase rather than a number, and the block names which of the two
    /// causes it was.
    let killedForMemory : BlockId = BlockId.create "block-killed-memory" |> expect
    let refusedLongCommand =
        "cd /repos/trinketworks/yession && git fetch origin master -q && git log --oneline -5 origin/master"
    let peerId : PeerId = PeerId.create "ada" |> expect
    let toolUseId : ToolUseId = ToolUseId.create "tool-harness" |> expect
    let messageId : MessageId = MessageId.create "msg-harness" |> expect
    /// What the agent actually says, which is the hard case for a phone: a fenced block whose
    /// lines are far wider than the screen, and prose carrying tokens no line break fits
    /// inside — a path, a URL. Nothing here may be allowed to size the timeline, or the whole
    /// conversation slides sideways under a header that stays put (photographed on iOS).
    let wideId : MessageId = MessageId.create "msg-wide" |> expect
    let wideBody =
        String.concat
            "\n"
            [ "Cleared the broken checkout at /home/user/.yession/sessions/AAZFRYD11S65Q4P64KHATP8YYG/workspace/repos/NickDarvey/yession"
              "and retried, see https://github.com/NickDarvey/yession/actions/runs/1234567890123/job/9876543210987."
              ""
              "```"
              "git -C /home/user/.yession/sessions/AAZFRYD11S65Q4P64KHATP8YYG/workspace/repos clone --depth 1 --filter=blob:none https://github.com/NickDarvey/yession.git"
              "```" ]
    let offset (n: int64) : EventOffset = EventOffset.create n |> expect
    /// Enough said, under ONE author, that the column genuinely scrolls and the pinned author
    /// line has something riding under it. Both are preconditions for the thing the rail's
    /// jump has to get right — landing its target where a person can READ it, rather than
    /// beneath the line saying who spoke — and a two-message fixture can show neither, so a
    /// test written against one passes whatever the jump does.
    let mixed = mixedParts peerId (match filler with Mixed -> fillerItems | Lines | Replies -> 0)
    let said : ConversationItem list =
        [ for i in 1 .. (match filler with Mixed -> 0 | Lines | Replies -> fillerItems) ->
            let person = (match filler with Lines | Mixed -> true | Replies -> i % 2 = 1)
            { MessageId = MessageId.create (sprintf "msg-filler-%d" i) |> expect
              Author = if person then PeerRef peerId else ActorRef.Agent
              Content =
                ItemContent.Message (
                    if person then sprintf "and then line %d, which is here to make the column long" i
                    else replyBody i)
              Status = Complete
              Offset = offset (int64 (10 + i))
              Woke = None; CausedBy = None } ]
    let filler : ConversationItem list = match filler with Mixed -> mixed.Said | Lines | Replies -> said
    { ClientModel.init { PeerId = peerId; DisplayName = "swift-heron" } with
        // A client already at work in the session, so what `__fold` brings is news rather
        // than a log being replayed on load (`ClientModel.heardThrough`).
        Link = SessionLink.Current
        Waited = true
        Session = Some (SessionId.create "harness" |> expect)
        // Two chapters, so the chapter rail has strokes to draw. Where a stroke
        // LANDS is arithmetic a model test settles; whether it lands beside the reading
        // column or on top of it is geometry, and only a rendered page knows that.
        //
        // The second one is in the MIDDLE of the conversation, and that is what a case about
        // a stroke standing level with its message needs: the first item cannot be scrolled
        // to the middle of a scrollport it is already at the top of, so a rail measured
        // against it is only ever measured outside the zone where the placement is exact.
        Synced =
            { (SyncedSessionState.empty CollabText.ylmish) with
                // One chapter somebody has named and one nobody has, which is what a session
                // holds: a name is written over the heuristic's guess, never instead of it.
                Chapters =
                    Map.ofList (
                        [ messageId, { Opens = true; Name = Ylmish.Text.ofString "Where it was settled" }
                          MessageId.create "msg-filler-8" |> expect,
                          { Opens = true; Name = Ylmish.Text.empty } ]
                        @ mixed.Chapters)
                // One command the agent has asked for and that has not run: the chip at the
                // tail of the conversation, which is the only surface whose text comes out
                // of the doc rather than out of the model.
                Pending =
                    Map.ofList
                        [ harnessQueued,
                          { QueueId = harnessQueued
                            Terminal = terminalId
                            Authority = Authority.agentFor (Principal.Peer peerId)
                            Order = 1.0
                            Background = false
                            Stdin = false
                            Description = None
                            Size = None
                            ToolUseId = None } ] }
        Conversation =
                [ // Two of a repo's sandboxes, up. The sheet's list of places to start a
                  // terminal in reads the starts on the timeline, so a harness without them
                  // could draw that surface and never show what it has to survive.
                  //
                  // The DESCRIPTIONS are whole sentences, as a real `yession.yaml` writes
                  // them — this repository's own are 170 and 100 characters. A fixture that
                  // said "day-to-day work" was the reason a menu that grows to its text and
                  // hangs off the left of a phone shipped: it fitted, here, on fifteen
                  // characters nobody writes.
                  { MessageId = MessageId.create "msg-harness-dev" |> expect
                    Author = ActorRef.Configured (RepoRef.create "octo/hello" |> expect)
                    Content =
                        ItemContent.Act (
                            Act.SandboxStarted
                                { MessageId = MessageId.create "msg-harness-dev" |> expect
                                  Sandbox = SandboxRef.parse "octo/hello:dev" |> expect
                                  Backend = "docker"
                                  Description = Some "day-to-day work — the toolchain, and where `check`, `build` and `lint` run; also where `gh` runs, for anything GitHub the first-party tools do not cover"
                                  Checkout = Some "/repos/octo/hello"
                                  Forwarded = []
                                  Realisation = []
                                  Actor = ActorRef.Configured (RepoRef.create "octo/hello" |> expect)
                                  OnBehalfOf = None
                                  CausedBy = None })
                    Status = Complete
                    Offset = offset 0L
                    Woke = None; CausedBy = None }
                  { MessageId = MessageId.create "msg-harness-gate" |> expect
                    Author = ActorRef.Configured (RepoRef.create "octo/hello" |> expect)
                    Content =
                        ItemContent.Act (
                            Act.SandboxStarted
                                { MessageId = MessageId.create "msg-harness-gate" |> expect
                                  Sandbox = SandboxRef.parse "octo/hello:gate" |> expect
                                  Backend = "docker"
                                  Description = Some "the long `verify`, so it runs beside interactive work instead of holding it; not the one to reach for to run tests"
                                  Checkout = Some "/repos/octo/hello"
                                  Forwarded = []
                                  Realisation = []
                                  Actor = ActorRef.Configured (RepoRef.create "octo/hello" |> expect)
                                  OnBehalfOf = None
                                  CausedBy = None })
                    Status = Complete
                    Offset = offset 0L
                    Woke = None; CausedBy = None }
                  { MessageId = messageId
                    Author = PeerRef peerId
                    Content = ItemContent.Message ("ship it")
                    Status = Complete
                    Offset = offset 1L
                    Woke = None; CausedBy = None }
                  { MessageId = wideId
                    Author = ActorRef.Agent
                    Content = ItemContent.Message (wideBody)
                    Status = Complete
                    Offset = offset 3L
                    Woke = None; CausedBy = None }
                  // Where that turn stopped, and why — AFTER the burst of commands it ran
                  // (offsets 3–5), which is where a turn stops: the signpost's whole point is
                  // that it stands at the end of the work and not under the words.
                  { MessageId = MessageId.create "msg-stopped" |> expect
                    Author = ActorRef.Agent
                    Content = ItemContent.Stopped (TurnStop.Failed "the session was restarted while this turn was running")
                    Status = ConversationItemStatus.Failed
                    Offset = offset 6L
                    Woke = None; CausedBy = None } ]
                @ filler
                // A detached reply at the BOTTOM whose source is the very first message — the
                // long column between them is what makes the ref's jump a real scroll, the same
                // precondition the rail's own jump case needs. `CausedBy = Some` because it is
                // pushed far from what it answers; the ref renders as a live jump control.
                @ [ { MessageId = MessageId.create "msg-reply" |> expect
                      Author = ActorRef.Agent
                      Content = ItemContent.Message ("Rebased and pushed, as you asked up top.")
                      Status = Complete
                      Offset = offset 30L
                      Woke = None; CausedBy = Some (Cause.Item messageId) }
                    // The other way a turn stops: a person's hand. Its signpost names them
                    // — resolved to a name the way every person on this screen is.
                    { MessageId = MessageId.create "msg-interrupted" |> expect
                      Author = ActorRef.Agent
                      Content = ItemContent.Stopped (TurnStop.Interrupted peerId)
                      Status = Complete
                      Offset = offset 31L
                      Woke = None; CausedBy = None } ]
                |> ConversationProjection.ofItems
        Timeline =
            { TimelineProjection.empty with
                TerminalItems =
                    [ TimelineBlock (offset 2L, terminalId, blockId)
                      TimelineBlock (offset 3L, terminalId, burstOk)
                      TimelineBlock (offset 4L, terminalId, burstFailed)
                      TimelineBlock (offset 5L, terminalId, killedForMemory)
                      TimelineBlock (offset 6L, terminalId, burstRunning)
                      // A tool call, so the page holds the OTHER kind of fold row: its title
                      // is mono and its own type step brings its own line-height, which is
                      // exactly what the arrow used to be measured wrong against.
                      TimelineToolUse (offset 7L, toolUseId) ]
                    @ mixed.Timeline
                ToolUses =
                    Map.ofList (
                        mixed.ToolUses
                        @ [ ToolUseId.value toolUseId,
                          { ToolUseId = toolUseId
                            AgentTurnId = agentTurn
                            Namespace = "yession"
                            Name = "read_file"
                            Arguments = Some """{"path":"src/Program.fs"}"""
                            Outcome = Some ToolCallOk
                            Block = None
                            Result = Some "src/Program.fs lines 1-2 of 2"
                            Queueing = None } ])
                BlockTurns =
                    Map.ofList (
                        [ BlockId.value burstOk, agentTurn
                          BlockId.value burstFailed, agentTurn
                          BlockId.value killedForMemory, agentTurn
                          BlockId.value burstRunning, agentTurn ]
                        @ mixed.BlockTurns) }
        Terminals =
            { Terminals =
                [ { TerminalId = terminalId
                    // The longest title an agent's terminal gets: the reason it was opened,
                    // cut at `ProseLength`. Sixty characters is wider than a phone's column,
                    // and the chip that names this terminal in the chat has to fit it in
                    // rather than let it out.
                    Title = TerminalTitle.fromProse "dotnet fsi tasks.fsx build 2>&1 | tail -30 && dotnet fsi tasks.fsx check"
                    OpenedBy = PeerRef peerId
                    Sandbox = Some SandboxRef.defaultRef
                    Renewable = false
                    IsOpen = true
                    Closed = None
                    Lease = None
                    Lost = None
                    Blocks =
                      [ { BlockId = blockId
                          QueueId = None
                          Authority = Authority.ofAuthor (Principal.Peer peerId)
                          Command = "ls -la"
                          Description = None
                          Background = false
                          FromSeq = 0
                          ToSeq = Some 2
                          Status = BlockFinished (CommandSucceeded 0)
                          StoppedBy = None
                          StartedAt = harnessRanAt }
                        { BlockId = burstOk
                          QueueId = None
                          Authority = Authority.agentFor (Principal.Peer peerId)
                          Command = "npm run build"
                          Description = None
                          Background = false
                          FromSeq = 2
                          ToSeq = Some 2
                          Status = BlockFinished (CommandSucceeded 0)
                          StoppedBy = None
                          StartedAt = harnessRanAt }
                        { BlockId = burstFailed
                          QueueId = None
                          Authority = Authority.agentFor (Principal.Peer peerId)
                          Command = "npm test"
                          Description = None
                          Background = false
                          FromSeq = 2
                          ToSeq = Some 2
                          Status = BlockFinished (CommandFailed 1)
                          StoppedBy = None
                          StartedAt = harnessRanAt }
                        { BlockId = killedForMemory
                          QueueId = None
                          Authority = Authority.agentFor (Principal.Peer peerId)
                          Command = "dotnet build -m"
                          Description = None
                          Background = false
                          FromSeq = 2
                          ToSeq = Some 2
                          Status = BlockFinished (CommandKilledForMemory MachineOutOfMemory)
                          StoppedBy = None
                          StartedAt = harnessRanAt }
                        { BlockId = burstRunning
                          QueueId = None
                          Authority = Authority.agentFor (Principal.Peer peerId)
                          Command = "git status"
                          Description = None
                          Background = true
                          FromSeq = 2
                          ToSeq = None
                          Status = BlockRunning
                          StoppedBy = None
                          StartedAt = harnessRanAt }
                        { BlockId = refusedLong
                          QueueId = None
                          Authority = Authority.agentFor (Principal.Peer peerId)
                          Command = refusedLongCommand
                          Description = None
                          Background = false
                          FromSeq = 2
                          ToSeq = Some 2
                          Status = BlockRejected (ActorRef.System, None)
                          StoppedBy = None
                          StartedAt = harnessRanAt }
                        // Enough history that the scrollback actually OVERFLOWS its box.
                        // "Show in terminal" (Plan 25, stage 3) scrolls to a command, and a
                        // history that fits on screen is one where every scroll is a no-op —
                        // a surface on which that case could not fail.
                        yield!
                          [ for i in 1 .. 24 ->
                              { BlockId = BlockId.create (sprintf "block-filler-%d" i) |> expect
                                QueueId = None
                                Authority = Authority.ofAuthor (Principal.Peer peerId)
                                Command = sprintf "echo line %d" i
                                Description = None
                                Background = false
                                FromSeq = 2
                                ToSeq = Some 2
                                Status = BlockFinished (CommandSucceeded 0)
                                StoppedBy = None
                                StartedAt = harnessRanAt } ] ]
                    DroppedBytes = 0 }
                  { TerminalId = liveId
                    Title = TerminalTitle.fromProse "shell"
                    OpenedBy = PeerRef peerId
                    Sandbox = Some SandboxRef.defaultRef
                    Renewable = false
                    IsOpen = true
                    Closed = None
                    Lease = Some (PeerRef peerId)
                    Lost = None
                    Blocks = []
                    DroppedBytes = 0 }
                  // A finished one, so the terminal LIST (Plan 20, stage 0) has both its
                  // halves here: the working set, and the history it is a census of. Without
                  // it the list would be exercised over open terminals only, which is the
                  // half that was never the problem.
                  { TerminalId = doneId
                    Title = TerminalTitle.fromProse "install"
                    OpenedBy = PeerRef peerId
                    Sandbox = Some SandboxRef.defaultRef
                    Renewable = false
                    IsOpen = false
                    Closed = Some { TerminalId = doneId; Reason = "the shell exited with code 0"; By = Some ActorRef.System }
                    Lease = None
                    Lost = None
                    Blocks = []
                    DroppedBytes = 0 } ]
                // The agent's terminal a `Mixed` session ran its commands in, open as an
                // agent's is while it works. Only with that filler: the others ran nothing.
                @ (if List.isEmpty mixed.Blocks then []
                   else
                       [ { TerminalId = mixedTerminal
                           Title = TerminalTitle.fromProse "agent"
                           OpenedBy = ActorRef.Agent
                           Sandbox = Some SandboxRef.defaultRef
                           Renewable = false
                           IsOpen = true
                           Closed = None
                           Lease = None
                           Lost = None
                           Blocks = mixed.Blocks
                           DroppedBytes = 0 } ]) }
        // The live terminal has a recording behind it too — that is what makes it
        // rewindable (Plan 14, stage 7), and a DVR with nothing recorded is a control with
        // nothing to do.
        TerminalFeeds =
            Map.ofList
                [ terminalId,
                  { Records =
                      Map.ofList
                          [ 0, { At = 0.0; Kind = TranscriptInput; Data = "ls -la\n" }
                            1, { At = 0.1; Kind = TranscriptOutput; Data = "total 0\n" } ]
                    KnownLength = 2
                    ReadThrough = 2
                    Header = Some { Width = 80; Height = 24; Timestamp = 0L }
                    Unrecorded = false }
                  liveId,
                  { Records =
                      Map.ofList
                          [ 0, { At = 0.0; Kind = TranscriptOutput; Data = "earlier output\r\n" }
                            1, { At = 0.2; Kind = TranscriptOutput; Data = "vim ~/notes\r\n" }
                            // A minute of nothing, then output a moment apart: a recording long
                            // enough for a rewind to land somewhere other than its start, and
                            // with the dead air the player squeezes, which is what the position
                            // it lands on has to be worked out through.
                            yield!
                              [ for n in 0 .. 7 ->
                                  2 + n, { At = 60.0 + 1.5 * float n; Kind = TranscriptOutput; Data = sprintf "line %d\r\n" n } ] ]
                    KnownLength = 10
                    ReadThrough = 10
                    // Recorded TALL and narrow — the shape of a terminal opened on a phone, and
                    // the one a panel runs out of height for before width. An 80x24 recording
                    // fits a pane whichever way the player is scaled, so a rewind of one could
                    // not show a player fitted to the width alone pushing its last lines and
                    // its control bar out of the bottom of the panel.
                    Header = Some { Width = 40; Height = 60; Timestamp = 0L }
                    Unrecorded = false }
                  doneId,
                  { Records = Map.ofList [ 0, { At = 0.0; Kind = TranscriptOutput; Data = "installed\r\n" } ]
                    KnownLength = 1
                    ReadThrough = 1
                    Header = Some { Width = 80; Height = 24; Timestamp = 0L }
                    Unrecorded = false }
                  // Read through, so nothing about it asks for a read.
                  if not (List.isEmpty mixed.Records) then
                      mixedTerminal,
                      { Records = Map.ofList mixed.Records
                        KnownLength = List.length mixed.Records
                        ReadThrough = List.length mixed.Records
                        Header = Some { Width = 80; Height = 24; Timestamp = 0L }
                        Unrecorded = false } ]
        // SHUT to begin with, like a fresh client: the phone case is about what happens when
        // a chip brings the pane on screen, which is nothing to watch if it is already there.
        // The screen the harness block's command began on — what a replay of that block rests
        // on before anybody presses play.
        TerminalKeyframes =
            Map.ofList [ (terminalId, 0), ({ Seq = 0; Cols = 80; Rows = 24; Screen = "before the command\r\n" } : TranscriptKeyframe) ]
        TerminalScreens = Map.ofList [ liveId, { LiveScreen.Text = "\u001b[32mvim ~/notes\u001b[0m"; LiveScreen.Cursor = None } ]
        // The two terminals this peer opened, as tabs — which is what the fold would have
        // made of them (Plan 20, stage 1). Set by hand because this model is BUILT rather
        // than folded, and without them the strip would be empty, which is a fresh client's
        // state rather than a working one.
        Tabs = [ terminalId; liveId ]
        TerminalsOpen = false
        OpenFolds = mixed.Opened }

let private shellModel : ClientModel = shellModelOf Lines 16

/// The agent's task list three of seven through the work: three done, one in hand, three to
/// come, the way a session's list stands in the middle of a change.
let private tasksModel : ClientModel =
    let add (subject: string) (activeForm: string) (description: string) =
        Tasks.TaskOperation.Add
            { Tasks.TaskAdded.Subject = subject
              Tasks.TaskAdded.ActiveForm = Some activeForm
              Tasks.TaskAdded.Description = Some description
              Tasks.TaskAdded.Stage = Tasks.TaskStage.Pending
              Tasks.TaskAdded.Place = None }
    let stage (id: int) (stage: Tasks.TaskStage) =
        Tasks.TaskOperation.Update
            { Tasks.TaskRevised.Id = Tasks.TaskId id
              Tasks.TaskRevised.Subject = None
              Tasks.TaskRevised.ActiveForm = None
              Tasks.TaskRevised.Description = None
              Tasks.TaskRevised.Stage = Some stage
              Tasks.TaskRevised.Place = None }
    let tasks =
        Tasks.TaskList.apply
            [ add "Read how plan mode reaches the prompt" "Reading how plan mode reaches the prompt" "Find the pattern the task list can copy, from the tool to what each turn is told."
              add "Add the task list to the domain" "Adding the task list to the domain" "The list, its numbers and its rules, with tests that pin them."
              add "Give the agent its tool" "Giving the agent its tool" "One call that adds, finishes or moves tasks, and answers with the list."
              add "Draw the list in the sidebar" "Drawing the list in the sidebar" "A bar and a checklist under the status block. Done when a screenshot at each width reads well."
              add "Show the bar in the header" "Showing the bar in the header" "Only while the sidebar is shut, and it opens the sidebar."
              add "Put the bar on the Manager's roster" "Putting the bar on the roster" "Each session's row shows how far its list has got."
              add "Open the pull requests" "Opening the pull requests" "Three pieces, each green on its own."
              stage 1 Tasks.TaskStage.Done
              stage 2 Tasks.TaskStage.Done
              stage 3 Tasks.TaskStage.Done
              stage 4 Tasks.TaskStage.Active ]
            Tasks.TaskList.empty
    match tasks with
    | Ok tasks -> { shellModel with Tasks = tasks }
    | Error reason -> failwith reason

/// The same list grown to the 20-task limit, past what the header's bar holds as squares, so
/// its segments narrow to fit.
let private tasksFullModel : ClientModel =
    let more =
        List.init 13 (fun n ->
            Tasks.TaskOperation.Add
                { Tasks.TaskAdded.Subject = sprintf "Follow-up step %d" (n + 1)
                  Tasks.TaskAdded.ActiveForm = None
                  Tasks.TaskAdded.Description = None
                  Tasks.TaskAdded.Stage = Tasks.TaskStage.Pending
                  Tasks.TaskAdded.Place = None })
    match Tasks.TaskList.apply more tasksModel.Tasks with
    | Ok tasks -> { tasksModel with Tasks = tasks }
    | Error reason -> failwith reason

/// The task list beside one pull request in the state `word`, so the status block shows how
/// that pull request's line is said, under the agent's own word.
let private prModel (word: string) : ClientModel =
    let row =
        [ Prs.PrStatus.Columns.pr, CellText "octo/hello#398"
          Prs.PrStatus.Columns.state, CellStatus (word, ToneMuted)
          Prs.PrStatus.Columns.status, CellStatus ("ok", ToneMuted) ]
    { tasksModel with
        Queries =
            { tasksModel.Queries with
                Values = tasksModel.Queries.Values |> Map.add Prs.PrStatus.Columns.query (RowsOf [ row ]) } }

/// The shell with an act whose sentence points at things — a sandbox, a connection — so
/// the page holds a reference drawn INSIDE a line of words. What a rendered string cannot
/// say about one is where it sits: a reference is part of the sentence, and only a browser
/// knows whether its name shares the line's baseline or rides above it.
let private actsModel : ClientModel =
    let offset (n: int64) : EventOffset = EventOffset.create n |> expect
    let start : ConversationItem =
        { MessageId = MessageId.create "msg-act-start" |> expect
          Author = ActorRef.Agent
          Content =
            ItemContent.Act (
                Act.SandboxStarted
                    { MessageId = MessageId.create "msg-act-start" |> expect
                      Sandbox = SandboxRef.defaultRef
                      Backend = "srt"
                      Description = None
                      Checkout = None
                      Forwarded = [ ConnectionName.create "github" |> expect ]
                      Realisation = []
                      Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None })
          Status = Complete
          Offset = offset 31L
          Woke = None; CausedBy = None }
    // And one still coming up, so the page holds the mark an act in flight wears in its
    // gutter — which, like a reference's name, is a question of where on the line it stands.
    // The session's, as a sandbox brought up at boot is: the agent's own mark stands at the
    // end of a message, where the caret case measures it.
    let starting : ConversationItem =
        { MessageId = MessageId.create "msg-act-starting" |> expect
          Author = ActorRef.Session
          Content =
            ItemContent.Act (
                Act.SandboxStarting
                    { MessageId = MessageId.create "msg-act-starting" |> expect
                      Sandbox = SandboxRef.defaultRef
                      Backend = "srt"
                      Description = None
                      Commit = None
                      Actor = ActorRef.Session; OnBehalfOf = None; CausedBy = None })
          Status = ConversationItemStatus.Running
          Offset = offset 32L
          Woke = None; CausedBy = Some (Cause.Item (MessageId.create "msg-act-start" |> expect)) }
    { shellModel with Conversation = { shellModel.Conversation with Recent = List.rev (shellModel.Conversation.Items @ [ start; starting ]) } }

/// The session's FIRST screen: connected, the log read to an end holding nothing, and the
/// provider's listing arrived — so the ask card stands where the timeline's first line will
/// (`Launch.offered`). Folded through the same messages a browser takes, in the order it
/// takes them, rather than assembled by hand: a card that only stands over a model nothing
/// produces is a card this page proves nothing about.
///
/// Two rows and no more, one of them described: what the card's geometry needs is a row to
/// hold and a row's second line beside it, and a longer list is a scroll to fight.
/// One candidate, as the picker holds it. Module-level because two things name it: the model
/// the card opens on, and the page the harness answers a cursor with.
let private candidateRow (name: string) : Repos.RepoCandidate =
    { Repos.RepoCandidate.Repo = RepoRef.create name |> expect
      Description = None
      DefaultBranch = "main"
      Private = false
      PushedAt = None }

/// An agent's question, as an A2UI surface: some prose, a choice of several with one chosen, a
/// field, and a submit whose check waits on the choice. What the camera photographs
/// (`frames --harness surface`); nothing in the product writes a surface yet.
let private harnessSurface : A2ui.Surface =
    let plain id kind : A2ui.Component = { Id = id; Accessibility = None; Weight = None; Kind = kind }
    let option value label : A2ui.ChoiceOption = { Label = A2ui.Literal label; Value = value; Image = None }
    let components =
        [ plain "root" (A2ui.ComponentKind.Column (A2ui.Static [ "question"; "detail"; "choice"; "note"; "actions" ], None, None))
          plain "question" (A2ui.ComponentKind.Text (A2ui.Literal "Which branches should I rebase onto master?", Some A2ui.TextVariant.H3))
          plain "detail" (A2ui.ComponentKind.Text (A2ui.Literal "Three are behind. Pick any you want brought up to date.", None))
          plain
              "choice"
              (A2ui.ComponentKind.ChoicePicker (
                  None,
                  Some A2ui.ChoiceVariant.MultipleSelection,
                  [ option "feat/a2ui-surfaces" "feat/a2ui-surfaces"
                    option "fix/layout-reads-head" "fix/layout-reads-head"
                    option "agent/sheet-upload-row" "agent/sheet-upload-row" ],
                  None,
                  A2ui.Bound "/choice",
                  None,
                  None,
                  []
              ))
          plain "note" (A2ui.ComponentKind.TextField (A2ui.Literal "Anything I should know?", Some (A2ui.Bound "/note"), None, None, []))
          plain "actions" (A2ui.ComponentKind.Row (A2ui.Static [ "submit"; "skip" ], None, Some A2ui.Align.Center))
          plain "submitLabel" (A2ui.ComponentKind.Text (A2ui.Literal "Rebase", None))
          plain
              "submit"
              (A2ui.ComponentKind.Button (
                  "submitLabel",
                  Some A2ui.ButtonVariant.Primary,
                  A2ui.Action.Event ("submit", [ "choice", A2ui.Bound "/choice" ]),
                  [ { Condition = A2ui.Dynamic.Call { Function = A2ui.Required (A2ui.Bound "/choice"); ReturnType = None }
                      Message = "Pick at least one branch." } ]
              ))
          plain "skipLabel" (A2ui.ComponentKind.Text (A2ui.Literal "Not now", None))
          plain "skip" (A2ui.ComponentKind.Button ("skipLabel", None, A2ui.Action.Event ("skip", []), [])) ]
    { CatalogId = A2ui.Codec.BasicCatalogId
      Theme = None
      SendDataModel = false
      Components = components |> List.map (fun c -> c.Id, c) |> Map.ofList
      DataModel = A2ui.JObject [ "choice", A2ui.JArray [ A2ui.JString "fix/layout-reads-head" ] ] }

let private surfaceModel : ClientModel =
    { shellModel with Synced = { shellModel.Synced with Surfaces = Map.ofList [ "ask", harnessSurface ] } }

/// The same question in the state `?surface=<state>` names: `waiting`, with nothing chosen,
/// so its button waits; `sending`, with the answer on its way, so its button holds; `answered`,
/// with the answer on the record and the agent still to act on it; `folded`, put away to its
/// line above the composer.
let private surfaceModelIn (state: string) : ClientModel =
    match state with
    | "waiting" ->
        { surfaceModel with
            Synced = { surfaceModel.Synced with Surfaces = Map.ofList [ "ask", { harnessSurface with DataModel = A2ui.JObject [] } ] } }
    | "sending" ->
        let sent = Yession.Domain.Link.PressSurfaceButton ("ask", "submit", "")
        { surfaceModel with Asked = Map.ofList [ Yession.Domain.RequestId.fresh (), sent ] }
    | "answered" ->
        let answer : Yession.Domain.Surfaces.SurfaceActionTaken =
            { MessageId = MessageId.create "harness-answer" |> expect
              SurfaceId = "ask"
              Component = "submit"
              Name = "submit"
              Context = "{\"choice\":[\"fix/layout-reads-head\"]}"
              Responses = [ "fix/layout-reads-head" ]
              Asked = [ "Which branch should I rebase onto?" ]
              By = Principal.Peer surfaceModel.Peer.PeerId }
        { surfaceModel with
            SurfaceAnswers = SurfaceAnswers.ofEvents [ SessionEvent.SurfaceActionTaken answer ] }
    | "folded" -> { surfaceModel with FoldedSurfaces = Set.singleton "ask" }
    | other -> failwithf "?surface=%s: give waiting, sending, answered or folded" other

/// The model that the shell's page shows first. `/?replies=<n>` shows the `Replies`
/// conversation with `n` items, so that a picture (`frames --harness replies`) shows the prose
/// of a working session; `/?mixed=<n>` the `Mixed` one, its tool calls and commands.
/// `/?surface` shows `surfaceModel`. Every other address shows `shellModel`, which the cases
/// use; `/?state=<name>` then swaps to that named state (`__state`) once the page is up.
let private openingModel : ClientModel =
    let search = Browser.Dom.window.location.search
    let filled (asked: string) (filler: Filler) =
        match System.Int32.TryParse (search.Substring asked.Length) with
        | true, items when items > 0 -> shellModelOf filler items
        | _ -> failwithf "%s: give a count above 0, for example %s24" search asked
    if search.StartsWith "?replies=" then filled "?replies=" Replies
    elif search.StartsWith "?mixed=" then filled "?mixed=" Mixed
    elif search = "?surface" then surfaceModel
    elif search.StartsWith "?surface=" then surfaceModelIn (search.Substring "?surface=".Length)
    elif search = "?markdown" || search = "?markdown=plain" then
        let file = ContentRef.create "artifacts/README.md" |> expect
        let body =
            "# Release notes\n\nThe **content viewer** now opens markdown, with `inline code` and a [link](https://example.com).\n\n"
            + "## Changes\n\n- Flip between source and formatted\n- Same renderer as the transcript\n\n"
            + "```fsharp\nlet answer = 6 * 7\n```\n\n> Formatted is the default.\n"
        { shellModel with
            Pane = Some (PaneMode.Previewing (Preview.ofSubject (PreviewSubject.Content file), Some (TerminalMode.Reading harnessTerminal)))
            TerminalsOpen = true
            ContentTexts = Map.ofList [ file, ContentText.Loaded body ]
            PlainContent = if search = "?markdown=plain" then Set.singleton file else Set.empty }
    else shellModel

let private launchModel : ClientModel =
    let peerId : PeerId = PeerId.create "ada" |> expect
    let sessionId : SessionId = SessionId.create "harness-launch" |> expect
    let offset (n: int64) : EventOffset = EventOffset.create n |> expect
    let at (n: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = sessionId
          Offset = offset n
          Actor = ActorRef.Session
          Timestamp = System.DateTimeOffset (2026, 9, 12, 0, 0, 0, System.TimeSpan.Zero)
          Event = event }
    let events =
        [ at 0L (SessionStarted { MessageId = MessageId.create "msg-started" |> expect })
          at 1L (PeerJoined { PeerId = peerId; DisplayName = "swift-heron"; User = None }) ]
    // A fixture of states, built by the reducer the page runs; nothing here has anyone to ask.
    let folded msg model = ClientModel.update msg model |> fst
    ClientModel.init { PeerId = peerId; DisplayName = "swift-heron" }
    |> folded
        (ConnectedMsg { SessionId = sessionId; AssignedDisplayName = "swift-heron"; LatestOffset = Some (offset 1L) })
    |> folded (EventsPageMsg { Events = events; LastOffset = Some (offset 1L); IsEnd = true })
    |> folded
        (LaunchMsg
            (LaunchListingArrived
                ("",
                 ListingLoaded
                    // Long enough that the foot starts outside the watch's own reach — the
                    // page is asked for while the foot is still a screenful below (see
                    // `Render.watchListingFoot`), which is the whole point of it and also what
                    // makes a short fixture unable to tell reaching the foot apart from the
                    // foot having been within reach all along.
                    { Repos.RepoPage.Candidates =
                        [ yield { candidateRow "octo/sandbox-runner" with
                                    Description = Some "a lightweight sandboxing runner for agents" }
                          for n in 1 .. 23 -> candidateRow (sprintf "octo/repo-%d" n) ]
                      Repos.RepoPage.Next = Some "harness-next" })))

/// The same card an instant earlier: offered and anchored exactly as `launchModel`, but with
/// its listing still UNKNOWN — the looking line where the rows will be. The two differ only in
/// the listing, so the step between them is the one a reserved-height card must not move under.
let private launchLookingModel : ClientModel =
    { launchModel with Launch = { launchModel.Launch with Listing = ListingUnknown; More = MoreIdle } }

/// `launchModel` over a column of acts: enough sandbox notes, none of which begins the
/// session, that the conversation scrolls behind the card. Acts rather than messages because
/// a message is what takes the card away; terminal chips, which is where this was first seen,
/// are acts of the same kind as far as the card is concerned.
let private launchOverModel : ClientModel =
    let act (n: int) : ConversationItem =
        let id = MessageId.create (sprintf "msg-launch-act-%d" n) |> expect
        { MessageId = id
          Author = ActorRef.Session
          Content =
            ItemContent.Act (
                Act.SandboxStarted
                    { MessageId = id
                      Sandbox = SandboxRef.defaultRef
                      Backend = "srt"
                      Description = None
                      Checkout = None
                      Forwarded = []
                      Realisation = []
                      Actor = ActorRef.Session; OnBehalfOf = None; CausedBy = None })
          Status = Complete
          Offset = EventOffset.create (int64 (100 + n)) |> expect
          Woke = None; CausedBy = None }
    { launchModel with
        Conversation = { launchModel.Conversation with Recent = List.rev [ for n in 1 .. 14 -> act n ] } }

// --- The named states (`__state`) --------------------------------------------------------
//
// Each is the shell model, or the launch model, with the one or two fields changed that the
// state IS — built from the model's own types, so a state the model cannot hold is a state
// this list cannot name. What they are for is LOOKING: a camera walks `__states` and takes a
// picture of each, which is how a redesign is judged across every state at once instead of
// across the three somebody remembered to reach by hand.

/// Claude's credential needing a sign-in — what `__signInLost` swaps in, and the `sign-in-lost`
/// state.
let private signInLostModel : ClientModel =
    let needing : CredentialRow option = Some { Kind = OAuthConnection; SignInRequired = Some "the refresh token has expired"; Offline = OfflineChoice.Off }
    { shellModel with
        Claude =
            { shellModel.Claude with
                Status =
                    Some { SessionCredential = None
                           MineCredential = needing
                           Owner = OwnedByUser
                           AgentAvailable = true
                           Models = ModelsUnknown } } }

/// Nothing connected to run the agent — what `__noAgent` swaps in, and the `no-agent` state.
/// One model for the two of them: a hook and a state drawing the same surface from two
/// constructions would be two surfaces the day one of them moved.
let private noAgentModel : ClientModel =
    { shellModel with
        Claude =
            { shellModel.Claude with
                Status =
                    Some { SessionCredential = None
                           MineCredential = None
                           Owner = OwnedByUser
                           AgentAvailable = false
                           Models = ModelsUnknown } } }

/// A fresh viewer of somebody else's work: the terminals open and NOTHING in the strip, since
/// a strip holds only what its reader opened. What `__freshViewer` swaps in, and the
/// `fresh-viewer` state. The breakpoint is the HOOK's to set, because the case that asks for
/// this one measures a desktop; a camera's swap keeps whichever width it is shooting at.
let private freshViewerModel : ClientModel = { shellModel with Tabs = [] }

/// The fixture's two other people, so a surface that is about somebody else — a queue of
/// several authors, a draft somebody else is writing — has somebody to be about.
let private bravePeer : PeerId = PeerId.create "brave-owl" |> expect
let private calmPeer : PeerId = PeerId.create "calm-otter" |> expect

/// `model` with all three people known by name, as the log's `PeerJoined`s would have made
/// them: a surface that names another person resolves the name from here.
let private withPeople (model: ClientModel) : ClientModel =
    { model with
        Peers =
            Map.ofList
                [ model.Peer.PeerId, model.Peer.DisplayName
                  bravePeer, "brave-owl"
                  calmPeer, "calm-otter" ] }

/// The shell's conversation without its sixteen filler lines: what the cases scroll through is
/// what a picture of one item has to scroll past, so a state about one item draws it short.
let private shortModel : ClientModel =
    let filler (item: ConversationItem) = (MessageId.value item.MessageId).StartsWith "msg-filler-"
    { shellModel with
        Conversation = ConversationProjection.ofItems (shellModel.Conversation.Items |> List.filter (filler >> not)) }

/// A Claude panel with a credential in it and the agent there to run turns.
let private claudeConnected : ClaudePanel =
    { SessionCredential = None
      MineCredential = Some ({ Kind = OAuthConnection; SignInRequired = None; Offline = OfflineChoice.Off } : CredentialRow)
      Owner = OwnedByUser
      AgentAvailable = true
      Models = ModelsUnknown }

let private withClaude (panel: ClaudePanel) (model: ClientModel) : ClientModel =
    { model with Claude = { model.Claude with Status = Some panel } }

/// The sidebar column on its Settings face and on screen, on whichever side of the breakpoint
/// the page is: collapsed off on a desktop, the drawer open on a phone.
let private inSettings (model: ClientModel) : ClientModel =
    { model with Column = { model.Column with Face = ColumnFace.Settings (Some SettingsPage.Connections); Collapsed = false; Drawer = true } }

/// A person's own MCP servers on the Connections page, beside Claude: one of theirs whose key
/// works, one open server that needs none, one whose sign-in never finished, and one held for
/// this session whose sign-in needs doing again. The `mcp-servers` state, and with the first
/// one's `⋮` open, `mcp-server-managed`.
let private mcpServersModel : ClientModel =
    let server name = McpServerName.create name |> expect
    let row name host scope auth credential : McpRow =
        { Server = server name; Host = host; Scope = scope; Auth = auth; Credential = credential }
    let held kind signIn = Some { Kind = kind; SignInRequired = signIn; Offline = OfflineChoice.Off }
    { inSettings (withClaude claudeConnected shellModel) with
        Mcp =
            { shellModel.Mcp with
                Status =
                    Some
                        { Rows =
                            [ row "issue_tracker" "mcp.tracker.example" "mine" McpAuth.Key (held StaticConnection None)
                              row "docs" "docs.example.org" "mine" McpAuth.Open None
                              row "wiki" "mcp.wiki.example" "mine" McpAuth.SignIn None
                              row "company_knowledge_base_search" "kb.internal.example.com" "session" McpAuth.SignIn (held OAuthConnection (Some "the server refused the stored token (401)")) ]
                          Owner = OwnedByUser
                          OpenAway = Some OfflineChoice.ThisSession } } }

/// The connect sheet adding a server, at `step`, with an address typed and its name suggested.
let private mcpAdding (step: McpAddStep) : ClientModel =
    let url = "https://mcp.linear.example/mcp"
    { mcpServersModel with
        Connect = ConnectSheet.AddMcp
        Mcp = { mcpServersModel.Mcp with Step = step; Url = url; Name = McpPress.suggestedName url } }

/// The pane open on `mode`.
let private paneOn (mode: PaneMode) (model: ClientModel) : ClientModel =
    { model with Pane = Some mode; TerminalsOpen = true }

/// Something the session refused, in its own words; `fromPane` says whether it answered one of
/// the pane's verbs, which is what decides the mount it is drawn in.
let private refusedWith (fromPane: bool) (model: ClientModel) : ClientModel =
    { model with
        Refused =
            Some
                { Refusal.Reason = "there is no sandbox named 'octo/hello:gpu' in this session — there is octo/hello:dev and octo/hello:gate"
                  Refusal.FromPane = fromPane
                  Refusal.FocusedIn = None } }

/// Three messages queued behind the agent by three different people, with what each says —
/// the bodies live in the doc rather than the model, so the mount seeds them from here.
let private queued : (QueueId * PeerId * string) list =
    [ QueueId.create "queue-msg-1" |> expect, shellModel.Peer.PeerId, "and when that is green, open the PR"
      QueueId.create "queue-msg-2" |> expect, bravePeer, "check the phone layout too — the pane was **clipped** last time"
      QueueId.create "queue-msg-3" |> expect, calmPeer, "then tag the release" ]

let private queueModel : ClientModel =
    let entries =
        queued
        |> List.mapi (fun i (id, author, _) -> id, ({ QueueId = id; Author = author; Order = float (i + 1) } : QueuedMessage))
    { withPeople shellModel with
        Synced = { shellModel.Synced with Queue = Map.ofList entries }
        // Past the wait (`ClientModel.QueueShown`) already — this fixture is for a camera
        // on the band itself, not on the flash the wait exists to hide.
        QueueShown = entries |> List.map fst |> Set.ofList }

/// What the other two people are writing, which the mount seeds into their draft bodies.
let private draftBodies : (PeerId * string) list =
    [ bravePeer, "I think the **retry** belongs in the read loop, not in `Client.fs`"
      calmPeer, "one more thing about the release notes" ]

let private draftOf (peer: PeerId) : PeerId * DraftState =
    peer, { Author = peer; QueueId = QueueId.create ("draft-" + PeerId.value peer) |> expect }

/// The composer joined to brave-owl's draft: their words open, ours not started.
let private draftJoinedModel : ClientModel =
    { withPeople shellModel with
        Synced = { shellModel.Synced with Drafts = Map.ofList [ draftOf bravePeer ] }
        Composer = ComposerChoice.Joined bravePeer }

/// Our own composer open, and the other two drafts collapsed above it as summaries.
let private draftSummaryModel : ClientModel =
    { withPeople shellModel with
        Synced = { shellModel.Synced with Drafts = Map.ofList [ draftOf bravePeer; draftOf calmPeer ] }
        Composer = ComposerChoice.Own }

/// A terminal whose commands ended every way a command can, one of each, alternating between a
/// person and the agent so no two consecutive ones fold into a run and every mark is on screen.
let private statusesTerminal : TerminalId = TerminalId.create "term-statuses" |> expect

let private statusesModel : ClientModel =
    let peerId = shellModel.Peer.PeerId
    let person = Authority.ofAuthor (Principal.Peer peerId)
    let agent = Authority.agentFor (Principal.Peer peerId)
    let block (i: int) (command: string) (authority: Authority) (status: BlockStatus) : Block =
        { BlockId = BlockId.create (sprintf "block-status-%d" i) |> expect
          QueueId = None
          Authority = authority
          Command = command
          // Nothing said about any of them: what this state is about is how a command ENDED,
          // and a description is what a block is called instead of its command.
          Description = None
          Background = false
          FromSeq = i
          ToSeq =
            (match status with
             | BlockRunning -> None
             | BlockFinished _ | BlockRejected _ | BlockEnded _ -> Some (i + 1))
          Status = status
          StoppedBy = None
          StartedAt = harnessRanAt }
    let blocks =
        [ block 0 "npm run build" person (BlockFinished (CommandSucceeded 0))
          block 1 "npm test" agent (BlockFinished (CommandFailed 1))
          block 2 "sleep 600" person (BlockFinished CommandTimedOut)
          block 3 "git push --force" agent (BlockRejected (ActorRef.PeerRef peerId, Some "not on main"))
          block 4 "./scripts/missing.sh" person (BlockFinished (CommandExecutionFailed "no such file or directory"))
          block 5 "tail -f app.log" agent (BlockEnded "the terminal closed while it was running")
          block 6 "npm run watch" person BlockRunning ]
    let view : TerminalView =
        { TerminalId = statusesTerminal
          Title = TerminalTitle.fromProse "every way a command ends"
          OpenedBy = PeerRef peerId
          Sandbox = Some SandboxRef.defaultRef
          Renewable = false
          IsOpen = true
          Closed = None
          Lease = None
          Lost = None
          Blocks = blocks
          DroppedBytes = 0 }
    let feed : TerminalFeed =
        { Records =
            Map.ofList [ for i in 0 .. 6 -> i, { At = float i; Kind = TranscriptOutput; Data = sprintf "output of command %d\r\n" i } ]
          KnownLength = 7
          ReadThrough = 7
          Header = Some { Width = 80; Height = 24; Timestamp = 0L }
          Unrecorded = false }
    { shellModel with
        Terminals = ({ Terminals = shellModel.Terminals.Terminals @ [ view ] } : Projection)
        TerminalFeeds = shellModel.TerminalFeeds |> Map.add statusesTerminal feed
        Tabs = shellModel.Tabs @ [ statusesTerminal ] }
    |> paneOn (PaneMode.OnTerminal (TerminalMode.Reading statusesTerminal))

/// Two chapter rules with a session break between them: the short conversation, the eighth
/// filler line back as the second chapter's opening, and the session having been away for
/// seven hours just before it.
let private chaptersModel : ClientModel =
    let resumedId = MessageId.create "msg-resumed" |> expect
    let eighth = MessageId.create "msg-filler-8" |> expect
    let resumed : ConversationItem =
        { MessageId = resumedId
          Author = ActorRef.Session
          Content =
            ItemContent.Act (
                Act.SessionResumed (
                    ({ MessageId = resumedId
                       LastHeardAt = System.DateTimeOffset (2026, 9, 12, 0, 0, 0, System.TimeSpan.Zero) } : SessionResumed),
                    System.DateTimeOffset (2026, 9, 12, 7, 0, 0, System.TimeSpan.Zero)))
          Status = Complete
          Offset = EventOffset.create 17L |> expect
          Woke = None; CausedBy = None }
    let kept =
        shellModel.Conversation.Items
        |> List.filter (fun item -> not ((MessageId.value item.MessageId).StartsWith "msg-filler-") || item.MessageId = eighth)
        |> List.collect (fun item -> if item.MessageId = eighth then [ resumed; item ] else [ item ])
    { shellModel with Conversation = ConversationProjection.ofItems kept }

/// The agent's turn outgrew the window of the model, and the runner summarised its own work:
/// the short conversation, then the note that says so.
let private contextCompactedModel : ClientModel =
    let noteId = MessageId.create "msg-context-compacted" |> expect
    let note : ConversationItem =
        { MessageId = noteId
          Author = ActorRef.Agent
          Content =
            ItemContent.Act (
                Act.ContextCompacted
                    { AgentTurnId = AgentTurnId.create "turn-context-compacted" |> expect
                      MessageId = noteId
                      TokensBefore = 183412
                      TokensAfter = Some 41250 })
          Status = Complete
          Offset = EventOffset.create 90L |> expect
          Woke = None; CausedBy = None }
    { shellModel with Conversation = ConversationProjection.ofItems (shellModel.Conversation.Items @ [ note ]) }

/// The session wrote an account of the older conversation for the agent (`Compaction`): the
/// short conversation, then the note of that compaction in the state a case asks for.
let private conversationCompactionModel (settled: (ItemContent * ConversationItemStatus) option) (unfolded: bool) : ClientModel =
    let noteId = MessageId.create "msg-conversation-compacted" |> expect
    let through = EventOffset.create 12L |> expect
    let content, status =
        match settled with
        | Some shown -> shown
        | None ->
            ItemContent.Act (Act.ConversationCompacting { MessageId = noteId; Through = through; CausedBy = None }), ConversationItemStatus.Running
    let note : ConversationItem =
        { MessageId = noteId
          Author = ActorRef.Session
          Content = content
          Status = status
          Offset = EventOffset.create 90L |> expect
          Woke = None; CausedBy = None }
    let model = { shellModel with Conversation = ConversationProjection.ofItems (shellModel.Conversation.Items @ [ note ]) }
    if unfolded then { model with OpenFolds = Set.add (FoldKey.Act noteId) model.OpenFolds } else model

let private conversationCompacted : ItemContent * ConversationItemStatus =
    ItemContent.Act (
        Act.ConversationCompacted
            { MessageId = MessageId.create "msg-conversation-compacted" |> expect
              After = None
              Through = EventOffset.create 12L |> expect
              Kind = SealKind.Final
              Summary =
                String.concat
                    "\n"
                    [ "1. Requests: swift-heron asked for the migration of the billing tables, and then for a rollback plan."
                      "2. Instructions and limits: swift-heron: \"never run a migration against production from here\"."
                      "3. Decisions: the migration runs in two steps, so that the old column stays readable."
                      "4. Findings: migrations are in db/migrate. `check` runs them against a scratch database."
                      "5. Work done: wrote db/migrate/0042_split_amount.sql. `check` passed."
                      "6. Failures: the first version locked the table. It now adds the column first."
                      "7. Open items: the rollback plan is not written."
                      "8. Latest work: swift-heron said \"ship it\". The branch is rebased and pushed." ]
              TokensBefore = 41300
              TokensAfter = 11800 }
    ),
    Complete

let private conversationCompactionFailed : ItemContent * ConversationItemStatus =
    ItemContent.Act (
        Act.ConversationCompactionFailed
            { MessageId = MessageId.create "msg-conversation-compacted" |> expect
              Reason = "the provider answered 529: overloaded" }
    ),
    ConversationItemStatus.Failed

/// The repository the launch states hold.
let private launchRepo : RepoRef = RepoRef.create "octo/sandbox-runner" |> expect

/// The card's branch pane, for the first row, with its branches arrived.
let private launchBranchModel : ClientModel =
    { launchModel with
        Launch =
            { launchModel.Launch with
                Selected = Some launchRepo
                Pane = ChoosingBranch launchRepo
                Branches =
                    Map.ofList
                        [ launchRepo,
                          BranchesLoaded
                              { Repos.BranchPage.Names = [ "main"; "feature/caret-storm"; "fix/phone-pane"; "release/1.0" ]
                                Repos.BranchPage.Next = None } ] } }

/// The card whose listing answered "connect GitHub".
let private launchUnavailableModel : ClientModel =
    { launchModel with
        Launch =
            { launchModel.Launch with
                Listing = ListingUnavailable ("GitHub answered 401 — connect an account to list your repositories", true)
                More = MoreIdle } }

/// The card whose search was asked and refused: the provider's reason, said as why.
let private launchFailedModel : ClientModel =
    { launchModel with
        Launch =
            { launchModel.Launch with
                Listing = ListingUnavailable ("GitHub does not let this credential see that organisation", false)
                More = MoreIdle } }

/// A file refused on its way into the session's artifacts, past the cap: its row, in the
/// pane's list, says why.
let private uploadRefusedModel : ClientModel =
    { shellModel with
        TerminalsOpen = true
        Switcher = true
        Uploads =
            [ { Id = "u-huge"
                Name = "huge.iso"
                Bytes = 2_000_000_000L
                Into = UploadInto.Artifacts
                State = UploadState.Refused "huge.iso is 2 GB. A file may be at most 100 MB." } ] }

/// The add sent and admitted: the clone is under way, so the card has stepped aside for the
/// timeline (`Launch.committed`).
let private launchCloningModel : ClientModel =
    { launchModel with
        Launch =
            { launchModel.Launch with
                Selected = Some launchRepo
                Stage = Cloning { LaunchTarget.Repo = launchRepo; LaunchTarget.Branch = None } } }

/// The launch's next question: the repo just chosen, still cloning, asks to be trusted with the
/// reader's GitHub — so a line for it stands above the launch card (`View.askSlot`).
let private launchTrustModel : ClientModel =
    let asked =
        SessionEvent.RepoTrustAsked
            { RepoTrustAsked.MessageId = MessageId.create "msg-trust-asked" |> expect
              RepoTrustAsked.Repo = launchRepo
              RepoTrustAsked.Routes = [ ConnectionRoute.Git; ConnectionRoute.Api ]
              RepoTrustAsked.Actor = ActorRef.Configured launchRepo
              RepoTrustAsked.CausedBy = None }
    { launchCloningModel with Waits = Waits.apply Waits.empty [ asked ] }

/// Two questions waiting at once: the launch, still choosing, and a repo asking to be trusted.
/// The slot stacks them (`View.askSlot`), the launch in front as the oldest.
let private askStackModel : ClientModel =
    { launchModel with Waits = launchTrustModel.Waits }

/// Connected, the log read through, nothing said — and the opening question already answered
/// "none", so no card stands over the empty conversation.
let private emptyModel : ClientModel =
    { launchModel with Synced = { launchModel.Synced with LaunchDismissed = true } }

/// What a client that has been to this session before holds when it opens it again: the
/// event log as the kept answers of its own history store, and the one terminal's transcript
/// as the kept answers of its transcript store. Built as EVENTS rather than as a model,
/// because what the open scenario measures is the fold — every kept answer is a message, and
/// how many renders those messages cost is the question — and a model built by hand has no
/// fold to measure.
///
/// The conversation is the `Replies` shape: a person and the agent taking turns, the agent
/// in the same prose `replyBody` gives the shell model — STREAMED, a delta every few words,
/// because that is what the log holds (the session this was measured on had 97 items and
/// eleven thousand events) — with a command run every second reply so a task card, a
/// terminal chip and a transcript are all part of what opens. `perAnswer` is how many
/// events each kept answer holds; a session somebody watched live keeps one answer per
/// poll, and a poll answers with the few events that arrived since.
[<RequireQualifiedAccess>]
type private OpenFixture =
    { History : Client.HistoryCache
      Transcripts : Client.TranscriptCaches
      /// The log itself, in order — what the kept answers were cut from, and what a cold
      /// open reads over the network a page at a time.
      Log : EventEnvelope<SessionEvent> list }

let private openFixture (items: int) (perAnswer: int) : OpenFixture =
    let peerId : PeerId = PeerId.create "ada" |> expect
    let session : SessionId = SessionId.create "harness" |> expect
    let terminal : TerminalId = TerminalId.create "term-open" |> expect
    let events = ResizeArray<SessionEvent> ()
    events.Add (PeerJoined { PeerId = peerId; DisplayName = "ada"; User = None })
    events.Add (
        TerminalOpened
            { TerminalId = terminal
              OpenedBy = ActorRef.Agent
              Title = TerminalTitle.fromProse "build"
              Sandbox = Some SandboxRef.defaultRef
              Renewable = false })
    // The transcript's records, in line order; line 0 is the header, so the first record is
    // line 1 and a block's `FromSeq`/`ToSeq` count from there.
    let records = ResizeArray<TranscriptRecord> ()
    let mutable seq = 1
    for i in 1 .. items do
        let messageId : MessageId = MessageId.create (sprintf "msg-open-%d" i) |> expect
        if i % 2 = 1 then
            events.Add (
                MessageSent
                    { MessageId = messageId
                      QueueId = None
                      Author = Principal.Peer peerId
                      Body = sprintf "and then line %d, which is here to make the column long" i })
        else
            let turn : AgentTurnId = AgentTurnId.create (sprintf "turn-open-%d" i) |> expect
            let asked : MessageId = MessageId.create (sprintf "msg-open-%d" (i - 1)) |> expect
            events.Add (AgentTurnStarted { AgentTurnId = turn; Cause = TriggeredBy asked })
            events.Add (AgentMessageStarted { AgentTurnId = turn; MessageId = messageId; Antecedent = None })
            if i % 4 = 0 then
                let block : BlockId = BlockId.create (sprintf "block-open-%d" i) |> expect
                events.Add (
                    TerminalBlockStarted
                        { TerminalId = terminal
                          BlockId = block
                          QueueId = None
                          Authority = Authority.agentFor (Principal.Peer peerId)
                          Command = sprintf "echo build %d" i
                          FromSeq = seq
                          Description = None
                          Background = false
                          ToolUseId = None })
                for line in 1 .. 3 do
                    records.Add { At = float seq; Kind = TranscriptOutput; Data = sprintf "build %d line %d\r\n" i line }
                    seq <- seq + 1
                events.Add (
                    TerminalBlockCompleted
                        { TerminalId = terminal; BlockId = block; Result = CommandSucceeded 0; ToSeq = seq })
            let body = replyBody i
            for delta in body.Split ' ' |> Array.chunkBySize 3 do
                events.Add (AgentMessageDelta { AgentTurnId = turn; MessageId = messageId; Delta = String.concat " " delta + " " })
            events.Add (AgentMessageCompleted { AgentTurnId = turn; MessageId = messageId; Body = body })
    let log =
        [ for offset in 0 .. events.Count - 1 ->
            { EventId = EventId.fresh ()
              SessionId = session
              Offset = EventOffset.create (int64 offset) |> expect
              Actor = ActorRef.Session
              Timestamp = System.DateTimeOffset.UtcNow
              Event = events.[offset] } ]
    // The kept answers: the log cut every `perAnswer` events, each encoded the way the server
    // serves it, because a kept answer IS what the server returned (`EventFetch.decodeLines`).
    let answers =
        [ for chunk in log |> List.chunkBySize perAnswer ->
            let first = EventOffset.value (List.head chunk).Offset
            let last = EventOffset.value (List.last chunk).Offset
            sprintf "events/%d-%d" first last,
            chunk |> List.map (Codec.toString Events.sessionEventEnvelope) |> String.concat "\n" ]
    let answered (value: 'a) : Async<'a> =
        async {
            do! Async.AwaitPromise (nextTask ())
            return value
        }
    let history : Client.HistoryCache =
        { Client.HistoryCache.Stored = fun () -> answered (List.map fst answers)
          Client.HistoryCache.Read = fun url -> answered (answers |> List.tryPick (fun (u, body) -> if u = url then Some body else None))
          Client.HistoryCache.Write = fun _ _ -> async.Return () }
    // The transcript's kept answers, ten lines to each, the header on line 0 of the first.
    let linesPerAnswer = 10
    let lines =
        (Codec.toString Transcripts.line (TranscriptHeaderLine { Width = 80; Height = 24; Timestamp = 0L }))
        :: [ for r in records -> Codec.toString Transcripts.line (TranscriptRecordLine r) ]
    let transcriptAnswers =
        [ for first in 0 .. linesPerAnswer .. List.length lines - 1 ->
            sprintf "transcript/%d" first,
            (first, lines |> List.skip first |> List.truncate linesPerAnswer |> String.concat "\n") ]
    let transcript : Client.TranscriptCache =
        { Client.TranscriptCache.Stored = fun () -> answered (List.map fst transcriptAnswers)
          Client.TranscriptCache.Read = fun url -> answered (transcriptAnswers |> List.tryPick (fun (u, answer) -> if u = url then Some answer else None))
          Client.TranscriptCache.Write = fun _ _ _ -> async.Return () }
    let transcripts : Client.TranscriptCaches =
        { For = fun _ -> answered transcript
          Kept = fun () -> answered [ terminal ] }
    { OpenFixture.History = history; OpenFixture.Transcripts = transcripts; OpenFixture.Log = log }

/// What has been typed so far. The bytes accumulate HERE rather than on the global, which is
/// this instrument's output and not the place it keeps its count. A page that has typed
/// nothing has never written the global, and the E2E reads it as `''`, exactly as before.
let mutable private typed = ""

/// Every byte the live screen decided to send, for the E2E to read back. The keystroke
/// translation is the whole of what a terminal front end does with a keyboard event, and it
/// is the one part of it that only a real browser can exercise: `KeyboardEvent` is not
/// something a rendered string has.
let private recordTyped (_terminal: TerminalId) (data: string) : unit =
    typed <- typed + data
    PageGlobal.set HarnessPage.typed typed

let private recordResized (_terminal: TerminalId) (cols: int) (rows: int) : unit =
    PageGlobal.set HarnessPage.resized (sprintf "%dx%d" cols rows)

let private recordViewport (_terminal: TerminalId) (cols: int) (rows: int) : unit =
    PageGlobal.set HarnessPage.viewport (sprintf "%dx%d" cols rows)

do
    dressShell Style.app
    // Taking the keyboard is answered by the Session, which appends the lease event
    // and sends it back — so here the harness appends it to the projection itself, through
    // the same fold the real page uses. Without this the one act that puts a screen in front
    // of a keyboard is `ignore` in the harness, and the browser tier cannot reach live mode
    // except for the terminal that was born holding a lease.
    let mutable takeRef : TerminalId -> unit = ignore
    /// The listing's next page, answered below once dispatch exists — the same forward
    /// reference `takeRef` is, for the same reason.
    let mutable moreRef : string -> unit = ignore
    // The forward reference is the same shape `Browser.fs` uses: the render needs dispatch
    // (a rewound cast that plays off its end jumps back to live) and dispatch's render needs
    // the render.
    let mutable dispatchRef : ClientMsg -> unit = ignore
    let actions = { ViewActions.ssr with TypeIntoTerminal = recordTyped; Morph = PaneShell.morph }
    let shellDoc = Y.Doc.Create ()
    let shellTexts = TextRegistry shellDoc
    // Bound once rather than built inline at the render, because the draft-slot rule below
    // has to watch the same bodies the composer writes into.
    let shellRegistry = BodyRegistry shellDoc
    // The queued command's own text. The model holds the ENTRY; what it will run is a `Y.Text`
    // root every peer may edit until it drains, so a fixture that only put the act in the
    // queue would render a chip with nothing in it — and a case reading the command off that
    // chip would be asserting against the render's silence rather than against the doc.
    TerminalText.setTo shellTexts (BodyKey.terminalQueued harnessQueued) harnessQueuedCommand
    // Where this page's caret stands (`Carets`), as the app keeps it.
    let carets = Carets ()
    let renderer =
        Render.create
            { Doc = shellDoc
              Registry = shellRegistry
              Texts = shellTexts
              PeerId = shellModel.Peer.PeerId
              Root = shellHost
              Actions = actions
              Dispatch = fun msg -> dispatchRef msg
              Carets = carets
              // No session behind this page: a draft sent goes nowhere. A caret reported reaches
              // the slot and the model as it does in the app (`Browser.fs`); the presence that
              // asks for goes nowhere either, below, and nor does a move within a field.
              Links =
                { SendDraft = ignore
                  SendTerminalDraft = fun _ _ -> ()
                  ReportFocus = Render.focusReporter carets (fun field -> dispatchRef (CaretMovedMsg field)) ignore } }
    let mutable model = { openingModel with Column = { openingModel.Column with Wide = PaneShell.onDesktop () } }
    // The model's synced half, written into this page's doc by the app's own binding: the
    // options `Client.makeProgram` hands `withYlmish`, so the same codec. This page keeps its
    // model in a mutable rather than an Elmish program, and nothing else writes it back. The
    // publication rules below read their slots off the doc, so without this one would find its
    // slot unpublished on every keystroke and publish it again: a render per key, made by this
    // page and not by the app. Decoding hands the model back unchanged, because the page's
    // model is the mutable above and this program only carries it to the doc.
    //
    // Written only when the synced half is a different value (`render`), so a render of
    // anything else costs what it did and the other scenarios' numbers stay where they were.
    let mutable writeSynced : ClientModel -> unit = ignore
    let mutable writtenSynced = model.Synced
    Elmish.Program.mkProgram (fun () -> model, Elmish.Cmd.none) (fun (next: ClientModel) _ -> next, Elmish.Cmd.none) (fun _ _ -> ())
    |> Ylmish.Program.withYlmish
        { Doc = shellDoc
          Create = fun (m: ClientModel) -> SyncedStateSync.create m.Synced
          Update = fun a m -> SyncedStateSync.update a m.Synced
          Encode = SyncedStateSync.encode
          Decode = Ylmish.Codec.Decode.ask
          OnError = Ylmish.Program.OnError.log }
    |> Elmish.Program.withSetState (fun _ dispatch -> writeSynced <- fun next -> dispatch (Ylmish.Program.Message.User next))
    |> Elmish.Program.run
    /// What `HarnessPage.closed` reads, kept here for `typed`'s reason: the count is this
    /// instrument's output, not the place it keeps it.
    let mutable closed : string array = [||]
    let mutable openedTerminals : string array = [||]
    /// Where a render's cost goes while the scroll scenario below is running, and nowhere
    /// otherwise. Timed around the whole of `render` — the view, Lit's diff, and the syncs
    /// after it — because that is the task a frame waits on when a record lands mid-scroll.
    let mutable renderTimes : ResizeArray<float> option = None
    // What the page asked of a session, answered here because there is none — and only the
    // take, which is what puts a screen in front of a keyboard, and a resize, which is read
    // back because whether a box that changed reached the pty at all is a question the E2E
    // asks. The rest go nowhere, as they would in a client whose channel has not opened.
    let perform (effect: ClientEffect) : unit =
        match effect with
        | ClientEffect.TakeTerminal id -> takeRef id
        | ClientEffect.ResizeTerminal (id, size) -> recordResized id size.Cols size.Rows
        | ClientEffect.CloseTerminal id ->
            closed <- Array.append closed [| TerminalId.value id |]
            PageGlobal.set HarnessPage.closed closed
        | ClientEffect.OpenTerminal (_, sandbox) ->
            openedTerminals <- Array.append openedTerminals [| SandboxRef.render sandbox |]
            PageGlobal.set HarnessPage.opened openedTerminals
        | ClientEffect.ReleaseTerminal _
        | ClientEffect.SendPresence _
        | ClientEffect.InterruptTerminal _
        | ClientEffect.ReattachTerminal _
        | ClientEffect.InterruptTurn _
        | ClientEffect.TrustRepo _
        | ClientEffect.PressSurface _
        | ClientEffect.DismissSurface _
        | ClientEffect.DismissOfflineAsk _ -> ()
        // The listing's next page, answered here because this harness has no session to
        // ask: a page arrives with two more rows and no cursor after it, which is what
        // the browser tier needs in order to watch REACHING the foot bring rows in
        // without a press. What the cursor says is the session's business; that it is
        // carried back unread is what the harness stands in for.
        | ClientEffect.Launch (LaunchEffect.More cursor) -> moreRef cursor
        | ClientEffect.Launch _
        | ClientEffect.Claude _
        | ClientEffect.GitHub _
        | ClientEffect.Mcp _
        | ClientEffect.GitHubPoll _
        | ClientEffect.Upload _
        | ClientEffect.ForgetUpload _ -> ()
        | ClientEffect.Move move -> PaneShell.move move
        // A read from line 0 of a terminal this harness handed nothing for is answered as the
        // session's store would answer it: nothing, which is a terminal with no recording, and
        // what the client must hear to say so. Left unanswered, a closed terminal the page
        // folds in would stay unheard for ever, which no session does.
        //
        // Every other read stays out, unanswered, as a read to a slow session would: a read of
        // a terminal this harness holds lines for or streams records into. Every live record
        // past the read position asks one (`ClientModel.reads`), and an answer dispatched
        // from inside the dispatch that asked is a second model, so a second render, for each
        // streamed record. The bench's scroll scenario measures what a record costs to draw,
        // and answering here doubled its renders per record and the frames they land in. What
        // a read answer costs a streaming terminal in the app is a separate question, and one
        // this stand-in cannot answer: its store is not the session's.
        | ClientEffect.ReadTranscript (terminal, read, 0) when
            ClientModel.recordingOf terminal model = RecordingKnown.NotYetKnown ->
            dispatchRef (TranscriptReadMsg (terminal, read, Some { Records = []; Header = None; NextSeq = 0; IsEnd = true }))
        | ClientEffect.ReadTranscript _ -> ()
        // No session to read from: the pages this harness shows it hands in itself, as the
        // messages a read's answer would be.
        | ClientEffect.ReadEvents _
        // No session to ask for a keyframe: the replay plays without one.
        | ClientEffect.FetchKeyframe _
        | ClientEffect.FetchContentText _
        | ClientEffect.Remember _
        | ClientEffect.Copy _
        | ClientEffect.RetryNow -> ()
    let rec dispatch (msg: ClientMsg) : unit =
        let next, effects = ClientModel.update msg model
        model <- next
        effects |> List.iter perform
        // Read back off the MODEL rather than out of the message: a measurement the reducer
        // refused is not a width anything would claim, and a hook that reported it anyway
        // would say the opposite of what happened.
        match msg with
        | TerminalViewportMsg (terminal, _) ->
            Map.tryFind terminal model.TerminalViewports
            |> Option.iter (fun size -> recordViewport terminal size.Cols size.Rows)
        | _ -> ()
        let started = now ()
        let rendersBefore = Render.renders ()
        render ()
        // Only a call that DREW is a render's time: the render draws at most once a frame, and
        // a model that came after the frame's render is drawn at the frame's end, untimed here.
        if Render.renders () <> rendersBefore then
            renderTimes |> Option.iter (fun times -> times.Add (now () - started))
    and render () =
        if not (obj.ReferenceEquals (model.Synced, writtenSynced)) then
            writtenSynced <- model.Synced
            writeSynced model
        renderer.SetState model
    dispatchRef <- dispatch
    PaneShell.watchBreakpoint (fun wide -> dispatch (ViewportMsg wide))
    PaneShell.followLink ()
    // The publication rule the real client runs (`Browser.fs`), because without it this page
    // renders a composer that can never reach the states a composer actually has: a slot is
    // what says a draft EXISTS, and Send's weight and the verbs' row are
    // all read from it. A harness that never publishes one shows the empty composer forever
    // and calls the typed one green — which is how a Send nobody could press stayed
    // invisible to this tier.
    DraftSlot.follow shellDoc shellRegistry shellModel.Peer.PeerId (fun msg -> dispatchRef msg) |> ignore
    takeRef <-
        fun id ->
            let taken =
                SessionEvent.TerminalLeaseTaken
                    { TerminalId = id; By = ActorRef.PeerRef model.Peer.PeerId; FromSeq = 0 }
            let before = model
            model <- { model with Terminals = Projection.applyEvent model.Terminals System.DateTimeOffset.UtcNow taken }
            render ()
            // The real client folds this as an event arriving, and the reducer turns its edge
            // into the move that puts the keyboard on the screen and the resize that fits the
            // pty to it; this page folds it by hand, so it asks the same questions of the same
            // two models.
            ClientModel.leaseLanding before model |> Option.iter PaneShell.move
            ClientModel.ptyResizes before model |> List.iter (ClientEffect.ResizeTerminal >> perform)
    PageGlobal.set HarnessPage.snapshot (System.Action<_, _, _, _, _> (fun id seq screen cols rows ->
        match TerminalId.create id with
        | Ok terminal ->
            renderer.Screens.Snapshot
                terminal
                { Seq = seq; Cols = defaultArg cols 80; Rows = defaultArg rows 24; Screen = screen }
        | Error _ -> ()))
    // The turn's events, by offset: begun, a message opened, a first word. Each hook below
    // dispatches the stretch of them it stands for, so `__agentThinks` then `__agentSays` is
    // the same turn as `__agentTurn`, arriving in two pages instead of one.
    let liveTurn (offsets: int64 list) =
        let expect = function Ok v -> v | Error e -> failwith e
        let turn : AgentTurnId = AgentTurnId.create "turn-live" |> expect
        let messageId : MessageId = MessageId.create "msg-live" |> expect
        // The turn answers something a PERSON said — the fixture's first message. Naming the
        // agent's own message here instead makes the reply detached from itself, and the
        // timeline dutifully quotes the message above its own body.
        let asked : MessageId = MessageId.create "msg-harness" |> expect
        let event (offset: int64) : SessionEvent =
            match offset with
            | 40L -> SessionEvent.AgentTurnStarted { AgentTurnId = turn; Cause = TurnCause.TriggeredBy asked }
            | 41L -> SessionEvent.AgentMessageStarted { AgentTurnId = turn; MessageId = messageId; Antecedent = None }
            | _ -> SessionEvent.AgentMessageDelta { AgentTurnId = turn; MessageId = messageId; Delta = "Looking at it" }
        let envelope (offset: int64) : EventEnvelope<SessionEvent> =
            { EventId = EventId.fresh ()
              SessionId = model.Session |> Option.defaultWith (fun () -> SessionId.create "harness" |> expect)
              Offset = EventOffset.create offset |> expect
              Actor = ActorRef.Agent
              Timestamp = System.DateTimeOffset.UtcNow
              Event = event offset }
        dispatch (
            EventsPageMsg
                { Events = offsets |> List.map envelope
                  LastOffset = offsets |> List.tryLast |> Option.map (EventOffset.create >> expect)
                  IsEnd = true })
    PageGlobal.set HarnessPage.agentTurn (fun () -> liveTurn [ 40L; 41L; 42L ])
    PageGlobal.set HarnessPage.agentThinks (fun () -> liveTurn [ 40L; 41L ])
    PageGlobal.set HarnessPage.agentSays (fun () -> liveTurn [ 42L ])
    PageGlobal.set HarnessPage.fold (fun body ->
        match Client.EventFetch.decodeLines body with
        | Ok events ->
            dispatch (
                EventsPageMsg
                    { Events = events
                      LastOffset = events |> List.tryLast |> Option.map (fun e -> e.Offset)
                      IsEnd = true })
        // A page that will not decode is the CASE's mistake, and it says so where the case
        // can read it rather than folding nothing and passing on the silence.
        | Error fault -> failwithf "__fold: the page did not decode: %s" (Client.FeedFault.describe fault))
    PageGlobal.set HarnessPage.withdraw (fun id ->
        match QueueId.create id with
        | Ok queued ->
            model <- { model with Synced = { model.Synced with Pending = Map.remove queued model.Synced.Pending } }
            render ()
        | Error _ -> ())
    PageGlobal.set HarnessPage.lineEdited (System.Action<_, _> (fun key command ->
        let collaborator = Y.Doc.Create ()
        Y.applyUpdate (collaborator, Y.encodeStateAsUpdate shellDoc, box "harness")
        TerminalText.setTo (TextRegistry collaborator) key command
        Y.applyUpdate (shellDoc, Y.encodeStateAsUpdate collaborator, box "collaborator")))
    PageGlobal.set HarnessPage.caretBeforeWords (fun words ->
        async {
            // Grace's draft, on the page before anything is in it. Hers rather than this page's
            // own (this page is Ada), because this page publishes its own slot when words land
            // in its own draft, and that render would push every caret again whatever the doc did.
            let grace = PeerId.create "grace" |> expect
            dispatch (EnsureDraftMsg (grace, QueueId.create "queue-grace" |> expect))
            let collaborator = Y.Doc.Create ()
            Y.applyUpdate (collaborator, Y.encodeStateAsUpdate shellDoc, box "harness")
            let draft = (BodyRegistry collaborator).Fragment (BodyKey.draft grace)
            Markdown.intoFragment words draft
            // Where y-prosemirror says a caret is: an index into the paragraph's text.
            let line =
                Y.XmlFragment.tryOf (box (draft.get 0.))
                |> Option.bind (fun paragraph -> Y.Text.tryOf (box (paragraph.get 0.)))
                |> Option.defaultWith (fun () -> failwith "the words did not make one paragraph of text")
            let at = ProseMirror.relPosFromTypeIndex line words.Length |> ProseMirror.encodeRel
            carets.Receive
                dispatch
                { Who = ActorRef.PeerRef grace
                  DisplayName = "Grace"
                  Focus = Some { Field = DraftBody grace; Pos = { Anchor = at; Head = at } }
                  Viewing = None }
            // The caret is pushed at the frame after the render it arrived in, when there is
            // nothing here yet to resolve it against.
            do! nextFrame () |> Async.AwaitPromise
            do! nextFrame () |> Async.AwaitPromise
            Y.applyUpdate (shellDoc, Y.encodeStateAsUpdate collaborator, box "collaborator")
        }
        |> Async.StartAsPromise)
    PageGlobal.set HarnessPage.take (fun id ->
        match TerminalId.create id with
        | Ok terminal -> takeRef terminal
        | Error _ -> ())
    PageGlobal.set HarnessPage.queueShown (fun () ->
        model.Synced.Queue |> Map.toList |> List.iter (fun (id, _) -> dispatch (QueueShownMsg id)))
    moreRef <-
        fun _ ->
            dispatch (
                LaunchMsg (
                    LaunchMoreArrived
                        { Repos.RepoPage.Candidates = [ candidateRow "octo/next-one"; candidateRow "octo/next-two" ]
                          Repos.RepoPage.Next = None }))
    PageGlobal.set HarnessPage.launch (fun asking ->
        model <- (if asking then launchModel else shellModel)
        render ())
    PageGlobal.set HarnessPage.launchOver (fun () ->
        model <- launchOverModel
        render ())
    PageGlobal.set HarnessPage.launchLooking (fun () ->
        model <- launchLookingModel
        render ())
    PageGlobal.set HarnessPage.acts (fun () ->
        model <- actsModel
        render ())
    PageGlobal.set HarnessPage.signInLost (fun () ->
        model <- signInLostModel
        render ())
    PageGlobal.set HarnessPage.noAgent (fun () ->
        model <- noAgentModel
        render ())
    PageGlobal.set HarnessPage.freshViewer (fun () ->
        model <- { freshViewerModel with Column = { freshViewerModel.Column with Wide = PaneShell.onDesktop () } }
        render ())
    /// A collaborator's caret in chapter `id`'s name, from `anchor` to `head` — `__chapterCaret`,
    /// and the `remote-cursor` state.
    let chapterCaret (id: string) (anchor: int) (head: int) : unit =
        match MessageId.create id, PeerId.create "brave-owl" with
        | Ok messageId, Ok peerId ->
            let text = shellDoc.getText ("harness-chapter-name-" + id)
            // Only a chapter this page HAS gets seeded: a name nobody here holds is not an
            // empty one, and a caret taken over an empty text is a caret at index nothing.
            if text.length = 0 then
                ClientModel.chapterNameAt messageId model |> Option.iter (fun named -> text.insert (0, named))
            let at (index: int) = ProseMirror.relPosFromTypeIndex text index |> ProseMirror.encodeRel
            carets.Receive
                dispatch
                { Who = ActorRef.PeerRef peerId
                  DisplayName = "brave-owl"
                  Focus = Some { Field = ChapterName messageId; Pos = { Anchor = at anchor; Head = at head } }
                  Viewing = None }
        | _ -> ()
    PageGlobal.set HarnessPage.chapterCaret (System.Action<_, _, _> chapterCaret)
    PageGlobal.set HarnessPage.record (System.Action<_, _, _, _> (fun id seq kind data ->
        match TerminalId.create id, TranscriptKind.parse kind with
        | Ok terminal, Some kind ->
            dispatch (TerminalRecordsMsg (terminal, [ seq, { At = 0.0; Kind = kind; Data = data } ]))
        | _ -> ()))
    // The camera's switch (`__state`). A swap keeps the breakpoint this page last measured,
    // because the fixtures are built at a desktop's and a camera at a phone's width wants the
    // phone's column, not one the next viewport message would have to correct.
    let show (next: ClientModel) : unit =
        model <- { next with Column = { next.Column with Wide = model.Column.Wide } }
        render ()
    // A body somebody else is writing lives in the doc, not the model, so a state that shows
    // one writes it there first — once: the doc outlives every swap, and writing it again
    // would write it twice.
    let seed (key: string) (markdown: string) : unit =
        let body = shellRegistry.Fragment key
        if (Markdown.ofFragment body).Trim () = "" then Markdown.intoFragment markdown body
    let connection (link: SessionLink) () = show { shellModel with Link = link }
    let failing (reason: string) (count: int) : Effort = { Slow = true; Failed = Some { Reason = reason; Count = count } }
    let states : (string * (unit -> unit)) list =
        [ "rest", (fun () -> show shellModel)
          // Slow, because that is the connecting a person SEES: an attempt that lands inside
          // the quiet window says nothing, and a picture of it would be a picture of `rest`.
          "connecting", connection (SessionLink.Connecting { Effort.fresh with Slow = true })
          "reconnecting", connection (SessionLink.Reconnecting ({ Effort.fresh with Slow = true }, Phase.ReadThrough))
          // With a Manager, so the way back through it is behind the disclosure.
          "retrying",
          (fun () ->
              show
                  { shellModel with
                      Link = SessionLink.Reconnecting (failing "the session did not answer (502 Bad Gateway)" 3, Phase.ReadThrough)
                      Manager = Some "https://yession.example" })
          "catch-up",
          (fun () ->
              show
                  { shellModel with
                      EventConsumer =
                          { shellModel.EventConsumer with
                              LastProcessedOffset = Some (EventOffset.create 12L |> expect) }
                      Link =
                          SessionLink.Fetching (
                              EventOffset.create 40L |> expect,
                              { Effort.fresh with Slow = true },
                              Phase.ReadThrough) })
          "degraded",
          (fun () ->
              show
                  { shellModel with
                      Link =
                          SessionLink.Stalled (
                              EventOffset.create 40L |> expect,
                              "the history route answered 503 three times",
                              Phase.ReadThrough) })
          "signed-out",
          (fun () ->
              show
                  { shellModel with
                      Link = SessionLink.Refused ("invalid peer token", Phase.ReadThrough)
                      Manager = Some "https://yession.example" })
          "no-agent", (fun () -> show noAgentModel)
          // The task list with a turn running over it, so the task in hand turns its mark.
          "tasks",
          (fun () ->
              show tasksModel
              liveTurn [ 40L; 41L ])
          // The same with the sidebar toggled: shut on a wide screen, so the header carries the
          // bar, and open on a phone, where the drawer holds the checklist.
          "tasks-toggled",
          (fun () ->
              show tasksModel
              liveTurn [ 40L; 41L ]
              dispatch ToggleNavMsg)
          // A full list: the bars past their squares.
          "tasks-full",
          (fun () ->
              show tasksFullModel
              liveTurn [ 40L; 41L ])
          "tasks-full-toggled",
          (fun () ->
              show tasksFullModel
              liveTurn [ 40L; 41L ]
              dispatch ToggleNavMsg)
          // A conflicted pull request while the agent works on it: the status block's
          // second line, in ordinary ink. Toggled, so a phone shows the drawer.
          "pr-conflicted",
          (fun () ->
              show (withClaude claudeConnected (prModel "conflicted"))
              liveTurn [ 40L; 41L ]
              dispatch ToggleNavMsg)
          // A pull request in the merge queue under an idle agent with no command running: its
          // own line spins, and the agent says "watching" at rest, because the machines are
          // what it waits on.
          "pr-queued",
          (fun () ->
              show { withClaude claudeConnected (prModel "queued") with Terminals = Projection.empty }
              dispatch ToggleNavMsg)
          // The same, with a question of the agent's up: the answer is owed, so "waiting".
          "pr-queued-asking",
          (fun () ->
              let model = withClaude claudeConnected (prModel "queued")
              show
                  { model with
                      Terminals = Projection.empty
                      Synced = { model.Synced with Surfaces = Map.ofList [ "ask", harnessSurface ] } }
              dispatch ToggleNavMsg)
          "agent-thinking",
          (fun () ->
              show shellModel
              liveTurn [ 40L; 41L ])
          "agent-writing",
          (fun () ->
              show shellModel
              liveTurn [ 40L; 41L; 42L ])
          "interrupting",
          (fun () ->
              show shellModel
              liveTurn [ 40L; 41L; 42L ]
              dispatch (InterruptTurnMsg (AgentTurnId.create "turn-live" |> expect)))
          "queue",
          (fun () ->
              for (id, _, body) in queued do seed (BodyKey.queued id) body
              show queueModel)
          "draft-joined",
          (fun () ->
              for (peer, body) in draftBodies do seed (BodyKey.draft peer) body
              show draftJoinedModel)
          "draft-summary",
          (fun () ->
              for (peer, body) in draftBodies do seed (BodyKey.draft peer) body
              show draftSummaryModel)
          "quote", (fun () -> show { shellModel with Quote = Some "words selected in a message" })
          "settings", (fun () -> show (inSettings shellModel))
          "mcp-servers", (fun () -> show mcpServersModel)
          "mcp-add", (fun () -> show { mcpServersModel with Connect = ConnectSheet.AddMcp })
          "mcp-add-key",
          (fun () ->
              let report = { McpProbeReport.Answered = McpProbeAnswered.KeyNeeded "no sign-in metadata"; McpProbeReport.KeyInAddress = false }
              show (mcpAdding (McpAddStep.Found ("https://mcp.linear.example/mcp", report))))
          "mcp-add-sign-in",
          (fun () ->
              let report = { McpProbeReport.Answered = McpProbeAnswered.SignInNeeded "https://auth.linear.example"; McpProbeReport.KeyInAddress = true }
              show (mcpAdding (McpAddStep.Found ("https://mcp.linear.example/mcp?team=core", report))))
          "mcp-add-unreachable",
          (fun () ->
              let report = { McpProbeReport.Answered = McpProbeAnswered.Unreachable "the server answered 404"; McpProbeReport.KeyInAddress = false }
              show (mcpAdding (McpAddStep.Found ("https://mcp.linear.example/mcp", report))))
          "mcp-again-key",
          (fun () ->
              { mcpServersModel with
                  Connect = ConnectSheet.AddMcp
                  Mcp = { mcpServersModel.Mcp with Step = McpAddStep.Again ("issue_tracker", "mine", McpAuth.Key) } }
              |> show)
          "mcp-again-sign-in",
          (fun () ->
              { mcpServersModel with
                  Connect = ConnectSheet.AddMcp
                  Mcp = { mcpServersModel.Mcp with Step = McpAddStep.Again ("wiki", "mine", McpAuth.SignIn); Pending = Pending.Refused "the server answered 502" } }
              |> show)
          "mcp-add-approving",
          (fun () -> show (mcpAdding (McpAddStep.Approving ("https://auth.linear.example/authorize", "linear", "mine"))))
          "mcp-server-managed",
          (fun () ->
              let tracker = McpServerName.create "issue_tracker" |> expect
              show { mcpServersModel with Manage = Some (ConnectedService.Mcp tracker, "mine") })
          "model-panel",
          (fun () ->
              let modelId id = ModelId.create id |> expect
              let catalogue =
                  ModelsLoaded
                      [ AgentModel.create (modelId "claude-opus-4-1") "Claude Opus 4.1"
                        AgentModel.create (modelId "claude-sonnet-4-5") "Claude Sonnet 4.5"
                        AgentModel.create (modelId "claude-haiku-4-5") "Claude Haiku 4.5" ]
              show
                  { withClaude { claudeConnected with Models = catalogue } shellModel with
                      Synced = { shellModel.Synced with Model = Some (modelId "claude-sonnet-4-5") } })
          "claude-awaiting-code",
          (fun () ->
              show (
                  inSettings
                      { shellModel with
                          Claude =
                              { shellModel.Claude with
                                  Flow = ClaudeAwaitingCode ("https://claude.ai/oauth/authorize?client_id=harness&state=harness", "mine") } }))
          "github-awaiting-approval",
          (fun () ->
              show (
                  inSettings
                      { shellModel with
                          GitHub =
                              { shellModel.GitHub with
                                  Flow = GitHubAwaitingApproval ("WDJB-MJHT", "https://github.com/login/device", "mine", 5)
                                  Polling = PollWaiting 0 } }))
          "sign-in-lost", (fun () -> show signInLostModel)
          "refusal-chat", (fun () -> show (refusedWith false shellModel))
          "refusal-pane",
          (fun () ->
              show (refusedWith true (paneOn (PaneMode.OnTerminal (TerminalMode.Reading harnessTerminal)) shellModel)))
          "launch", (fun () -> show launchModel)
          "surface", (fun () -> show surfaceModel)
          "launch-looking", (fun () -> show launchLookingModel)
          "launch-over", (fun () -> show launchOverModel)
          "launch-branch", (fun () -> show launchBranchModel)
          "launch-unavailable", (fun () -> show launchUnavailableModel)
          "launch-failed", (fun () -> show launchFailedModel)
          "upload-refused", (fun () -> show uploadRefusedModel)
          "launch-cloning", (fun () -> show launchCloningModel)
          "launch-trust", (fun () -> show launchTrustModel)
          "ask-stack", (fun () -> show askStackModel)
          "ask-stack-front", (fun () -> show { askStackModel with AskFront = Some ("trust:" + RepoRef.value launchRepo) })
          // The agent's question in front of the launch and the trust ask: the stack with all
          // three kinds of ask in it.
          "ask-stack-surface", (fun () ->
              show
                  { askStackModel with
                      Synced = { askStackModel.Synced with Surfaces = Map.ofList [ "ask", harnessSurface ] }
                      AskFront = Some "surface:ask" })
          "terminal-closed",
          (fun () ->
              let doneId = TerminalId.create "term-done" |> expect
              show (paneOn (PaneMode.OnTerminal (TerminalMode.Reading doneId)) { shellModel with Tabs = shellModel.Tabs @ [ doneId ] }))
          "fresh-viewer", (fun () -> show freshViewerModel)
          // The pane shut over terminals that are still open: the header's way back to them
          // (`View.contentReopen`) is on screen only in this state.
          "pane-shut", (fun () -> show { shellModel with TerminalsOpen = false })
          "pane-content",
          (fun () ->
              let file = ContentRef.create "artifacts/release-notes.pdf" |> expect
              show (
                  paneOn
                      (PaneMode.Previewing (Preview.ofSubject (PreviewSubject.Content file), Some (TerminalMode.Reading harnessTerminal)))
                      shellModel))
          "pane-block",
          (fun () ->
              let block = BlockId.create "block-harness" |> expect
              show (
                  paneOn
                      (PaneMode.Previewing (Preview.ofSubject (PreviewSubject.Block (harnessTerminal, block)), Some (TerminalMode.Reading harnessTerminal)))
                      shellModel))
          "blocks-statuses", (fun () -> show statusesModel)
          "chapters", (fun () -> show chaptersModel)
          "context-compacted", (fun () -> show contextCompactedModel)
          "conversation-compacting", (fun () -> show (conversationCompactionModel None false))
          "conversation-compacted", (fun () -> show (conversationCompactionModel (Some conversationCompacted) false))
          "conversation-compacted-open", (fun () -> show (conversationCompactionModel (Some conversationCompacted) true))
          "conversation-compaction-failed", (fun () -> show (conversationCompactionModel (Some conversationCompactionFailed) false))
          "reply", (fun () -> show shortModel)
          "acts", (fun () -> show actsModel)
          "remote-cursor",
          (fun () ->
              show shortModel
              chapterCaret "msg-harness" 0 5)
          "empty", (fun () -> show emptyModel)
          // A cold open fetching the log, for long enough to say so, with nothing of it kept.
          "catching-up",
          (fun () ->
              show
                  { emptyModel with
                      LocalCopy = LocalCopy.NoneKept
                      Link =
                          SessionLink.Fetching (
                              EventOffset.create 40L |> expect,
                              { Effort.fresh with Slow = true },
                              Phase.Opening) })
          // Nothing kept, and the session out of reach: nothing folded at all.
          "history-not-here",
          (fun () ->
              show
                  { emptyModel with
                      Conversation = ConversationProjection.empty
                      Timeline = TimelineProjection.empty
                      LocalCopy = LocalCopy.NoneKept
                      Link = SessionLink.Connecting (failing "the session did not answer (502 Bad Gateway)" 3) }) ]
    let named = states |> List.map fst
    PageGlobal.set HarnessPage.states (Array.ofList named)
    let swapTo (name: string) =
        match states |> List.tryFind (fun (known, _) -> known = name) with
        | Some (_, swap) -> swap ()
        | None -> failwithf "__state: no state is named '%s'; the harness names %s" name (String.concat ", " named)
    PageGlobal.set HarnessPage.state swapTo
    render ()
    // `/?state=<name>` opens on that state: what `frames --harness state=<name>` loads, so a
    // camera that only loads a page takes its picture of any state this list names.
    let search = Browser.Dom.window.location.search
    if search.StartsWith "?state=" then swapTo (search.Substring "?state=".Length)
    // The shell harness drives the real render, so it gets the real page listeners too — a
    // splitter, a pinned surface or a rail that only worked in the app is one no browser-tier
    // test could reach.
    renderer.Attach ()

    // --- Scrolling while records arrive (the `bench` scroll scenario) ------------------------
    //
    // A person flinging back through a conversation while the agent is working. Measured on
    // the home deployment against a session with 57 items and a turn in progress: every frame
    // over 50ms during the fling held exactly one render, and a fling with no render in it
    // dropped no frame at all. A record arriving is a full render — the view, the diff, the
    // syncs — and one landing mid-fling is the stutter, so what this records is two things: how
    // long a render takes while the conversation is scrolled, and how far apart the frames were
    // while records were landing in them.
    //
    // The stream goes into the block-mode terminal as transcript records, which is what the
    // app's own record path dispatches (`TerminalRecordsMsg`); the running block in the burst
    // card grows with them, so the conversation redraws too. The fling itself is NOT made here:
    // a synthetic scroll would be a scroll the browser's input pipeline never saw, and the
    // driver has real touch input. So it is two calls — begin, fling, end — and the report says
    // how far the scroll went, so a driver whose fling never moved cannot mistake a quiet page
    // for a smooth one.
    //
    // What is timed is the app's own render (`Render.create`), the whole of it: a change
    // anywhere between a model and the page shows here.
    let conversation () =
        Browser.Dom.document.querySelector "#shell [data-conversation]" :?> Browser.Types.HTMLElement
    let mutable finish : (unit -> string) option = None
    let mutable sentSoFar : unit -> int = fun () -> 0
    let elsewhereTerminal : TerminalId = TerminalId.create "term-elsewhere" |> expect
    PageGlobal.set HarnessPage.benchScrollBegin (System.Action<_, _, _, _, _> (fun items records everyMs elsewhere filler ->
        model <- shellModelOf (Filler.parse filler) items
        render ()
        let surface = conversation ()
        surface.scrollTop <- surface.scrollHeight
        let scrolledFrom = surface.scrollTop
        let times = ResizeArray<float> ()
        renderTimes <- Some times
        let phaseLog = measurePhases ()
        // Counted rather than taken from `times`: a render owed to a frame's end is a render,
        // and it is not one `dispatch` timed.
        let rendersAtBegin = Render.renders ()
        let frames = ResizeArray<float> ()
        let mutable running = true
        let mutable lastFrame = now ()
        let rec frame () =
            if running then
                let t = now ()
                frames.Add (t - lastFrame)
                lastFrame <- t
                onFrame frame
        onFrame frame
        let mutable sent = 0
        sentSoFar <- fun () -> sent
        let interval =
            Browser.Dom.window.setInterval (
                (fun () ->
                    if sent < records then
                        let seq = 2 + sent
                        sent <- sent + 1
                        dispatch (
                            TerminalRecordsMsg (
                                (if elsewhere then elsewhereTerminal else harnessTerminal),
                                [ seq, { At = float seq; Kind = TranscriptOutput; Data = sprintf "line %d\r\n" seq } ]))),
                everyMs)
        finish <-
            Some (fun () ->
                running <- false
                Browser.Dom.window.clearInterval interval
                renderTimes <- None
                Render.phases <- None
                scrollReport
                    (frames.ToArray ()) (times.ToArray ()) (Render.renders () - rendersAtBegin) sent
                    scrolledFrom (conversation ()).scrollTop phaseLog)))
    PageGlobal.set HarnessPage.benchScrollSent (fun () -> sentSoFar ())
    PageGlobal.set HarnessPage.benchScrollEnd (fun () ->
        match finish with
        | Some report ->
            finish <- None
            report ()
        | None -> failwith "__benchScrollEnd without a __benchScrollBegin — nothing was being measured")

    // --- Typing in the composer of a long session (the `bench` compose scenario) -------------
    //
    // A person writing a message on a phone in a session that has been going for days.
    // Reported against a session of nineteen thousand events — 114 replies, 1,369 tool calls,
    // 232 commands — where typing had become slow enough to notice. A keystroke there was two
    // renders of the whole page. The editor's own Yjs transaction reached the program as a
    // remote one, because Ylmish signalled every update whose origin was not its own; since
    // 1.0.0-beta0236 it signals only an update to a root its codec binds, and a draft's body is
    // not one. The caret the keystroke moved was then reported a frame later (`CaretMovedMsg`),
    // and that render was the view, Lit's diff and every sync after it, over every item in the
    // conversation; it is now kept beside the model (`Carets`), which hears only of a change of
    // field. Nothing the keystroke changed is in the conversation, so this is the cost that
    // should NOT grow with it, and the sweep is what says whether it does.
    //
    // The draft's slot is published once, on the first keystroke, and the program above writes
    // it into the doc as the app's binding does, so the draft-slot rule (`DraftSlot.follow`,
    // wired above as the app wires it) finds it published on every key after that. Before this
    // page wrote its model back, the rule found the slot missing on every key and published it
    // again, and this scenario counted a render per key that the app no longer draws.
    //
    // A keystroke is timed from the browser's own event timestamp to the first task after the
    // frame it lands in — after the frame's own work, which is where the caret's render runs —
    // so the number is input to the next thing a person could see. One sample per key, however
    // many renders the key set off, so the cost is measured even where the answer is none.
    //
    // The renders are COUNTED, not timed. `dispatch` times only a render it draws itself; one
    // whose model came after the frame's render is drawn at the frame's end, untimed, and which
    // way a render goes depends on how long the one before it took. On a slow runner at a
    // thousand items most of them went the untimed way, and a series of render times came back
    // with three samples from fifty renders.
    let mutable composeFinish : (int -> JS.Promise<string>) option = None
    PageGlobal.set HarnessPage.benchComposeBegin (System.Action<_, _> (fun items filler ->
        model <- shellModelOf (Filler.parse filler) items
        render ()
        let keys = ResizeArray<float> ()
        let rendersAtBegin = Render.renders ()
        // Every render while the keys land: the caret's, a frame after each key, and the
        // draft slot's publication on the first.
        let phaseLog = measurePhases ()
        // And every doc update, which is what a key that renders nothing still costs.
        let updateLog = measureUpdates ()
        let mutable pressed = 0
        let listener : Browser.Types.Event -> unit =
            fun event ->
                // A key goes where focus is, so where focus is says whether it reached the
                // composer.
                let inComposer =
                    match Browser.Dom.document.activeElement with
                    | null -> false
                    | active -> (active.closest "#shell [data-draft-input]").IsSome
                if inComposer then
                    pressed <- pressed + 1
                    let at = event.timeStamp
                    onFrame (fun () -> JS.setTimeout (fun () -> keys.Add (now () - at)) 0 |> ignore)
        Browser.Dom.document.addEventListener ("keydown", listener, true)
        composeFinish <-
            Some (fun expected ->
                async {
                    // A keystroke's sample lands a frame and a task after it, so the last few
                    // are still in flight when the driver's typing returns. Bounded: a key that
                    // never reached the composer must come back short, not hang.
                    let mutable frames = 0
                    while keys.Count < expected && frames < 600 do
                        do! nextFrame () |> Async.AwaitPromise
                        frames <- frames + 1
                    Browser.Dom.document.removeEventListener ("keydown", listener, true)
                    Render.phases <- None
                    Render.updates <- None
                    return
                        JS.JSON.stringify
                            {| ``type`` = keys.ToArray ()
                               renders = Render.renders () - rendersAtBegin
                               keys = pressed
                               items = int (conversation ()).children.length
                               // What the model held: a `Mixed` conversation draws a turn's
                               // twelve calls as one row, so the rows on the page undercount it.
                               held = List.length (TimelineProjection.items model.Conversation model.Timeline)
                               phases = phaseReport phaseLog
                               docUpdates = updateLog.Count
                               updates = updateReport updateLog |}
                }
                |> Async.StartAsPromise)))
    PageGlobal.set HarnessPage.benchComposeEnd (fun expected ->
        match composeFinish with
        | Some report ->
            composeFinish <- None
            report expected
        | None -> failwith "__benchComposeEnd without a __benchComposeBegin — nothing was being measured")

    // --- A collaborator typing beside an idle reader (the `bench` watch scenario) -------------
    //
    // A person watching a long session while somebody else writes in its composer: their caret
    // moves every keystroke, and nothing the reader did asked for anything. Each move arrives as
    // a presence frame, which the connection hands to where carets are kept (`Carets.Receive`),
    // so here each is that frame, handed the same way: a Focus in this reader's draft whose
    // position has moved on by one character. Each one was a render of the whole page until the
    // position moved out of the model; this scenario is what shows a move draws with none.
    //
    // The conversation is the `Mixed` one, a working session's. The draft holds whatever the
    // compose scenario typed into it, or a line of words if nothing has, because a caret needs
    // text to stand in.
    PageGlobal.set HarnessPage.benchWatch (System.Func<_, _, _, _> (fun items moves everyMs ->
        async {
            let grace = PeerId.create "grace" |> expect
            // The sweep runs this once a size on one page, each over a fresh model, and where
            // carets stand is the page's: Grace is said to be nowhere first, so her first move
            // is news to the fresh model, as it is to a page that has just met her.
            carets.Receive dispatch { Who = ActorRef.PeerRef grace; DisplayName = "Grace"; Focus = None; Viewing = None }
            model <- shellModelOf Mixed items
            render ()
            let me = model.Peer.PeerId
            let draft = shellRegistry.Fragment (BodyKey.draft me)
            if (Markdown.ofFragment draft).Trim () = "" then
                Markdown.intoFragment "a line somebody else is writing, one character at a time" draft
            // Where y-prosemirror says a caret is: an index into the first paragraph's text.
            let line =
                Y.XmlFragment.tryOf (box (draft.get 0.))
                |> Option.bind (fun paragraph -> Y.Text.tryOf (box (paragraph.get 0.)))
                |> Option.defaultWith (fun () -> failwith "__benchWatch: the draft is not a paragraph of text")
            // Let the draft's own renders (its slot published, its editor mounted) land first:
            // they are this page's, not the collaborator's.
            for _ in 1 .. 3 do
                do! nextFrame () |> Async.AwaitPromise
            let rendersAtBegin = Render.renders ()
            let phaseLog = measurePhases ()
            let length = int line.length
            for move in 1 .. moves do
                let at = ProseMirror.relPosFromTypeIndex line (move % (length + 1)) |> ProseMirror.encodeRel
                carets.Receive
                    dispatch
                    { Who = ActorRef.PeerRef grace
                      DisplayName = "Grace"
                      Focus = Some { Field = DraftBody me; Pos = { Anchor = at; Head = at } }
                      Viewing = None }
                do!
                    JS.Constructors.Promise.Create (fun resolve _ -> JS.setTimeout resolve everyMs |> ignore)
                    |> Async.AwaitPromise
            Render.phases <- None
            // Anti-vacuity, from the page's side: the model holds the caret in this reader's
            // draft, the slot holds it where the last move put it, and the composer it is in is
            // on the page. A count of renders cannot say any of them, and the right count is
            // none.
            let last =
                ProseMirror.relPosFromTypeIndex line (moves % (length + 1)) |> ProseMirror.encodeRel
            let landed =
                match Map.tryFind (ActorRef.PeerRef grace) model.Presence with
                | Some presence ->
                    presence.Field = Some (DraftBody me)
                    && carets.Remote (ActorRef.PeerRef grace)
                       |> Option.exists (fun focus -> focus.Pos.Anchor = last)
                | None -> false
            let composer =
                Browser.Dom.document.querySelector (sprintf "#shell [data-rich-body='%s']" (BodyKey.draft me))
                |> isNull
                |> not
            return
                JS.JSON.stringify
                    {| renders = Render.renders () - rendersAtBegin
                       moves = moves
                       landed = landed
                       composer = composer
                       held = List.length (TimelineProjection.items model.Conversation model.Timeline)
                       phases = phaseReport phaseLog |}
        }
        |> Async.StartAsPromise))

    // --- Opening a session from what was kept (the `bench` open scenario) ---------------------
    //
    // A person opening a session they have been in before. Measured on the home deployment
    // against a session of 97 items: the app folded 179 kept answers, one message and one
    // render each, in a single 1.15s task (3s at a phone's pace) during which the page showed
    // an empty conversation under a "not connected" banner; then the conversation; then the
    // banner left and the conversation's box grew into its place; then the connection landed.
    // "It renders a couple of times before settling" is those pictures, and the freeze between
    // the first two.
    //
    // So what is recorded is what a person can see. Every frame, the conversation is looked
    // at the way an eye would — where its box is, what is scrolled into it, and which item is
    // under the middle of it — and a frame whose look changed is a PAINT. The item that was
    // under the middle last frame is measured again this frame, and how far it moved is the
    // JUMP: words a person was reading, somewhere else now. The longest gap between two
    // frames is how long the page sat frozen. And the renders are the app's own count.
    //
    // The open itself is the app's (`Client.LocalOpen.replay` — the kept events, the kept
    // transcripts, `Connecting`), over fixture stores, followed by the accepted connection.
    // What is NOT here is the network: the probe, the handshake, the sync that follows it.
    let anchorTop (el: Browser.Types.Element) = el.getBoundingClientRect().top
    let sameElement (a: Browser.Types.Element option) (b: Browser.Types.Element option) =
        match a, b with
        | Some a, Some b -> obj.ReferenceEquals (a, b)
        | None, None -> true
        | _ -> false
    let look () =
        let surface = conversation ()
        let rect = surface.getBoundingClientRect ()
        // The middle of what is ON SCREEN of the conversation, not of its box: the eye is
        // somewhere in the visible part, wherever the box's own middle has gone.
        let visibleTop = max rect.top 0.0
        let visibleBottom = min rect.bottom Browser.Dom.window.innerHeight
        let anchor =
            Browser.Dom.document.elementFromPoint (rect.left + rect.width / 2.0, (visibleTop + visibleBottom) / 2.0)
            |> Option.ofObj
            |> Option.bind (fun el -> el.closest "[data-conversation] > *")
        { Look.Top = rect.top
          Look.ScrollTop = surface.scrollTop
          Look.ScrollHeight = surface.scrollHeight
          Look.Items = int surface.children.length
          Look.Chars = surface.textContent.Length
          Look.PageChars = Browser.Dom.document.body.textContent.Length
          Look.Anchor = anchor }
    /// One open, watched: the sampler above the shell from the first render until ten still
    /// frames after `opening` has finished, then the report. `opening` is the open itself —
    /// what arrives, in what order, a task apart where the network or a store would put one.
    let measureOpen (opening: Async<unit>) : JS.Promise<string> =
        JS.Constructors.Promise.Create (fun resolve reject ->
            let peer : PeerState = { PeerId = PeerId.create "ada" |> expect; DisplayName = "swift-heron" }
            model <- ClientModel.init peer
            let rendersBefore = Render.renders ()
            let started = now ()
            let mutable paints = 0
            let mutable jumps = 0
            let mutable jump = 0.0
            let mutable replaced = 0
            let mutable blocked = 0.0
            let mutable lastFrame = started
            let mutable lastLook : Look option = None
            let mutable lastAnchor : (Browser.Types.Element * float) option = None
            let mutable lastRenders = rendersBefore
            let mutable opened = false
            let mutable quiet = 0
            let rec frame () =
                let t = now ()
                blocked <- max blocked (t - lastFrame)
                lastFrame <- t
                let seen = look ()
                let changed =
                    match lastLook with
                    | None -> true
                    | Some before ->
                        before.Top <> seen.Top || before.ScrollTop <> seen.ScrollTop || before.ScrollHeight <> seen.ScrollHeight
                        || before.Items <> seen.Items || before.Chars <> seen.Chars || before.PageChars <> seen.PageChars
                        || not (sameElement before.Anchor seen.Anchor)
                if changed then paints <- paints + 1
                match lastAnchor with
                | Some (el, top) when Nodes.isConnected el ->
                    let moved = abs (anchorTop el - top)
                    if moved > 1.0 then
                        jumps <- jumps + 1
                        jump <- jump + moved
                | Some _ -> replaced <- replaced + 1
                | None -> ()
                lastLook <- Some seen
                lastAnchor <- seen.Anchor |> Option.map (fun a -> a, anchorTop a)
                let renders = Render.renders ()
                if opened && renders = lastRenders && not changed then quiet <- quiet + 1 else quiet <- 0
                lastRenders <- renders
                // Ten still frames after the open has finished: settled.
                if quiet >= 10 then
                    resolve (
                        openReport
                            (renders - rendersBefore) paints jumps jump blocked (t - started)
                            (int (conversation ()).children.length)
                            (match model.Link with
                             | SessionLink.Fetching _
                             | SessionLink.Stalled _
                             | SessionLink.Current -> "Connected"
                             | SessionLink.Connecting { Failed = Some _ }
                             | SessionLink.Reconnecting ({ Failed = Some _ }, _) -> "Retrying"
                             | SessionLink.Connecting _ -> "Connecting"
                             | SessionLink.Reconnecting _ -> "Reconnecting"
                             | SessionLink.Refused _ -> "Disconnected")
                            replaced)
                else onFrame frame
            onFrame frame
            // The first paint: the shell with nothing in it, as a fresh page shows before its
            // stores have answered.
            render ()
            async {
                try
                    do! opening
                    opened <- true
                with e -> reject e
            }
            |> Async.StartImmediate)
    let accepted (fixture: OpenFixture) =
        ConnectedMsg
            { SessionId = SessionId.create "harness" |> expect
              AssignedDisplayName = "swift-heron"
              LatestOffset = fixture.Log |> List.tryLast |> Option.map (fun e -> e.Offset) }
    PageGlobal.set HarnessPage.benchOpen (System.Func<_, _, _> (fun items perAnswer ->
        let fixture = openFixture items perAnswer
        measureOpen (
            async {
                do! Client.LocalOpen.replay fixture.History fixture.Transcripts dispatch
                // The accepted connection lands from the network, never in the task that
                // asked for it — a task later at the very least.
                do! Async.AwaitPromise (nextTask ())
                dispatch (accepted fixture)
            })))

    // --- Opening a session from nothing (the `bench` cold-open scenario) ---------------------
    //
    // The same person on a phone whose store holds none of this session — a first visit, an
    // evicted store, a hole the replay stopped at. Everything comes over the network, a page
    // at a time from the oldest: the read loop (`ClientModel.reads`) asks from its cursor, folds
    // the answer, and asks again until the page it folded was the end. Measured on the home
    // deployment against that same session of 97 items: eleven thousand events, 116 pages,
    // 116 renders, and the conversation pinned to its foot the whole way — 65 frames on
    // which the words under the eye were somewhere else, forty-nine thousand pixels of it.
    //
    // The loop itself needs a channel; what is here is what it dispatches, in its order, a
    // round trip apart (`everyMs` — the driver says what a round trip is): the connection
    // accepted (which is what tells the model how far behind it is), then the pages. Pacing
    // a render while the client is catching up is the change this would show, and it lives
    // in `Render`, which this runs.
    PageGlobal.set HarnessPage.benchOpenCold (System.Func<_, _, _, _> (fun items pageSize everyMs ->
        let fixture = openFixture items pageSize
        let pages = fixture.Log |> List.chunkBySize pageSize
        let last = List.length pages - 1
        measureOpen (
            async {
                dispatch ConnectingMsg
                do! Async.AwaitPromise (nextTask ())
                dispatch (accepted fixture)
                for (i, page) in List.indexed pages do
                    do! Async.Sleep everyMs
                    dispatch (
                        EventsPageMsg
                            { Events = page
                              LastOffset = Some (List.last page).Offset
                              IsEnd = i = last })
            })))

// --- Hosts under lit's own structures (`Host lifecycle` in the browser suite) ---------------
//
// The passes after a render work on elements that register themselves as lit connects them
// and leave as lit takes them away (`Fable.LitExtras.host`, `Hosts`). Whether lit says so
// under each structure the view draws with is lit's behaviour, not ours, so it is asked of a
// real lit in a real page: each arrangement draws into a container of its own, through a sink
// that keeps the keys it holds, and answers them.
do
    PageGlobal.set HarnessPage.hostLifecycle (fun arrangement ->
        let container = Browser.Dom.document.createElement "div"
        Browser.Dom.document.body.appendChild container |> ignore
        let held = ResizeArray<string> ()
        let sink =
            { new Fable.LitExtras.HostSink with
                member _.Came (_, key, _) = held.Add key
                member _.Went (_, key, _) = held.Remove key |> ignore }
        let draw (template: TemplateResult) = Fable.LitExtras.renderHosted sink container template
        let item (key: string) = html $"""<span {Fable.LitExtras.host "probe" key}></span>"""
        let row (key: string) = Fable.LitExtras.memo key item
        // One template site each, so a second draw UPDATES the first rather than replacing it
        // (lit keys a template by its site), which is what puts each structure to the test.
        let list (keys: string list) (each: string -> TemplateResult) =
            html $"""<div>{LitBindings.repeat (keys, id, fun key _ -> each key)}</div>"""
        let parent (inner: TemplateResult) = html $"""<section>{inner}</section>"""
        match arrangement with
        // `repeat` drops an item: its host goes with it.
        | "repeat" ->
            draw (list [ "a"; "b"; "c" ] item)
            draw (list [ "a"; "c" ] item)
        // The timeline's shape: keyed rows, each behind a memo; one row dropped after a draw
        // in which every memo skipped.
        | "repeat-memo" ->
            draw (list [ "a"; "b"; "c" ] row)
            draw (list [ "a"; "b"; "c" ] row)
            draw (list [ "a"; "c" ] row)
        // A memo that skips keeps its host registered, once.
        | "memo-skipped" ->
            for _ in 1 .. 3 do
                draw (parent (row "a"))
        // A memo'd subtree that skipped its last update, then taken away whole by its parent.
        | "memo-removed" ->
            draw (parent (row "a"))
            draw (parent (row "a"))
            draw (html $"""<p></p>""")
        // The same element, drawn under another key.
        | "key-changed" ->
            draw (item "a")
            draw (item "b")
        | other -> failwithf "__hostLifecycle: no arrangement named %s" other
        container.remove ()
        String.concat "," held)
