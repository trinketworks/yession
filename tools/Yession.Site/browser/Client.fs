module Yession.Site.Browser.Client

// The landing page's program. The page reads complete without it (`Page.fs` renders every
// surface at rest), so this adds three things and takes nothing away:
//
//   * Copy: a control puts the prompt beside it on the clipboard and says so.
//   * The question: two people write the hero's sentence, once, on load.
//   * The story: from one number, how far the reader has scrolled through it, the program
//     stands each moving thing's animation at its own point. The stylesheet says what each
//     plays and when (`site.css`, "Motion"); the program only says where the reader is.
//
// It decides nothing about how anything looks. It finds things by the hooks `Hooks.fs` names,
// measures where they are, and writes numbers and words. A reader who asked for less motion
// gets copy and nothing else, because the page at rest is the whole page.
//
// The story's motion needs one thing only a script can know: where a person starts. Each of
// the four chats holds a slot for its person, and the person drawn there is the roster's own
// row, moved. How far it has to move depends on the width of the screen, so the program
// measures it, and measures again when the screen changes.

open Fable.Core
open Fable.BrowserExtras
open Browser.Types
open Browser.Dom
open Yession.Site

/// `[name]`: the selector for an attribute's presence.
let private has (name: string) = "[" + name + "]"

let private root () : Element = document.documentElement

let private within (scope: Element) (selector: string) : Element list =
    let found = scope.querySelectorAll selector
    [ for i in 0 .. found.length - 1 -> found.[i] ]

let private first (scope: Element) (selector: string) : Element option =
    match scope.querySelector selector with
    | null -> None
    | found -> Some found

let private attribute (element: Element) (name: string) : string option =
    match element.getAttribute name with
    | null -> None
    | value -> Some value

/// Set a custom property on an element. Every element this page moves is an HTML element.
let private setProperty (element: Element) (name: string) (value: string) : unit =
    setStyleProperty (element :?> HTMLElement) name value

let private pixels (value: float) : string = value.ToString "F1" + "px"

// --- Copy -------------------------------------------------------------------------------

/// How long a control says it has copied before it offers to copy again.
let private saidForMs = 1600

/// Put the prompt beside `control` on the clipboard. The control says so only once the
/// browser has taken it, and a refusal leaves the control as it was: the prompt is selectable
/// text on the page, so a person can still take it by hand.
let private copy (control: Element) : unit =
    let prompt =
        Option.ofObj control.parentElement
        |> Option.bind (fun cta -> first cta (has Hooks.prompt))
        |> Option.map (fun box -> box.textContent.Trim ())
    match prompt, attribute control Hooks.copied with
    | Some text, Some said when hasClipboard () ->
        promise {
            try
                do! writeClipboardText text
                let offered = control.textContent
                // The word changes and the control does not: it keeps the width of what it
                // offered, so the prompt beside it does not move.
                control.setAttribute ("style", sprintf "min-width:%.2fpx" (control.getBoundingClientRect ()).width)
                control.textContent <- said
                do! Promise.sleep saidForMs
                control.textContent <- offered
                control.removeAttribute "style"
            with _ -> ()
        }
        |> Promise.start
    | _ -> ()

// --- The question -----------------------------------------------------------------------

/// The pieces of the hero's question, as the page marks them.
type private Question =
    { Before: Element
      Word: Element
      After: Element
      Theirs: HTMLElement
      Mine: HTMLElement
      /// The word the author types, before the editor replaces it.
      First: string }

let private question () : Question option =
    first (root ()) (has Hooks.question)
    |> Option.bind (fun host ->
        match first host (has Hooks.before), first host (has Hooks.word), first host (has Hooks.after),
              first host (has Hooks.theirs), first host (has Hooks.mine), attribute host Hooks.first with
        | Some before, Some word, Some after, Some theirs, Some mine, Some firstWord ->
            Some
                { Before = before
                  Word = word
                  After = after
                  Theirs = theirs :?> HTMLElement
                  Mine = mine :?> HTMLElement
                  First = firstWord }
        | _ -> None)

/// One frame of the question as it is written.
type private Frame =
    { Before: string
      Word: string
      Selected: bool
      After: string
      /// Whether the author's caret shows, and the editor's.
      Mine: bool
      Theirs: bool }

let private draw (q: Question) (frame: Frame) : unit =
    q.Before.textContent <- frame.Before
    q.Word.textContent <- frame.Word
    if frame.Selected then q.Word.setAttribute (Hooks.selected, "") else q.Word.removeAttribute Hooks.selected
    q.After.textContent <- frame.After
    q.Mine.hidden <- not frame.Mine
    q.Theirs.hidden <- not frame.Theirs

/// How the question is paced, in milliseconds: as a joke is told. The setup is typed, it lands,
/// somebody else's caret turns up and holds a word, the punchline replaces it, and the answer
/// waits a beat after it.
///
/// A reader takes in about 240 words a minute: a word in a quarter of a second, a letter in
/// about 50 ms. Typing faster than that makes the eye wait for nothing at the end; typing a
/// little slower keeps the writing just ahead of a reader who follows it. Every pause is at
/// least a word's reading time, so each one reads as a pause and not a stutter.
type private Pace =
    { /// Before the first letter, for the eye to find the draft.
      Start: int
      /// After each letter of the setup, and after each space or line break in it.
      Letter: int
      Space: int
      /// With the setup written, for it to be read as a whole sentence.
      Land: int
      /// With the second person's caret there, before it does anything.
      Arrive: int
      /// With the word selected: the turn, held.
      Hold: int
      /// After the word is gone, before the new one starts.
      Gone: int
      /// After each letter of the punchline: slower than the setup, as a punchline is said.
      Punch: int
      /// After the punchline, before the answer comes.
      Beat: int }

let private pace =
    { Start = 450
      Letter = 60
      Space = 130
      Land = 900
      Arrive = 550
      Hold = 700
      Gone = 150
      Punch = 110
      Beat = 750 }

/// Write the question the way two people would: the author types it with their own word, the
/// editor's caret comes, selects that word and types theirs over it. It ends on what the page
/// showed at rest, and then says so on the root, which lets the rest of the hero arrive.
let private write (q: Question) : JS.Promise<unit> =
    promise {
        let before = q.Before.textContent
        let second = q.Word.textContent
        let after = q.After.textContent
        let typed = before + q.First + after
        let resting = { Before = before; Word = q.First; Selected = false; After = after; Mine = true; Theirs = true }
        draw q { Before = ""; Word = ""; Selected = false; After = ""; Mine = true; Theirs = false }
        do! Promise.sleep pace.Start
        for length in 1 .. typed.Length do
            draw q { Before = typed.Substring (0, length); Word = ""; Selected = false; After = ""; Mine = true; Theirs = false }
            do! Promise.sleep (if System.Char.IsWhiteSpace typed.[length - 1] then pace.Space else pace.Letter)
        do! Promise.sleep pace.Land
        draw q resting
        do! Promise.sleep pace.Arrive
        draw q { resting with Selected = true }
        do! Promise.sleep pace.Hold
        draw q { resting with Word = "" }
        do! Promise.sleep pace.Gone
        for length in 1 .. second.Length do
            draw q { resting with Word = second.Substring (0, length) }
            do! Promise.sleep pace.Punch
        draw q { resting with Word = second; Selected = true; Mine = false }
        do! Promise.sleep pace.Beat
        (root ()).classList.add [| Hooks.written |]
    }

// --- The story --------------------------------------------------------------------------

/// Tell each thing that flies how far it starts from where it rests, and each prompt how far
/// it is from the draft it gathers into. Measured with every animation stopped, so a place
/// read here is where the element rests.
let private measure (story: Element) : unit =
    let classes = (root ()).classList
    classes.add [| Hooks.measuring |]
    let slots = within story (has Hooks.slot)
    for flyer in within story (has Hooks.fly) do
        let key = attribute flyer Hooks.fly
        match slots |> List.tryFind (fun slot -> attribute slot Hooks.slot = key) with
        | Some slot ->
            let from = slot.getBoundingClientRect ()
            let rest = flyer.getBoundingClientRect ()
            setProperty flyer Hooks.dx (pixels (from.left - rest.left))
            setProperty flyer Hooks.dy (pixels (from.top - rest.top))
        | None -> ()
    match first story (has Hooks.draft) with
    | Some draft ->
        let target = draft.getBoundingClientRect ()
        for prompt in within story (has Hooks.gather) do
            let rest = prompt.getBoundingClientRect ()
            setProperty prompt Hooks.dx (pixels (target.left - rest.left))
            setProperty prompt Hooks.dy (pixels (target.top - rest.top))
    | None -> ()
    classes.remove [| Hooks.measuring |]

/// One thing the story moves: its animation, the window of the story it plays in, in beats,
/// and where it was last stood, in milliseconds.
type private Mover =
    { Animation: RunningAnimation
      From: float
      Span: float
      Length: float
      mutable Shown: float }

/// A number the stylesheet gave an element, as the browser computed it: a rule for a narrow
/// screen may have changed what `Page.fs` wrote.
let private computed (element: Element) (name: string) : float =
    let text : string = (computedProperty (element :?> HTMLElement) name).Trim ()
    match System.Double.TryParse text with
    | true, value -> value
    | _ -> 0.0

/// Everything the story moves, as the stylesheet set it up. A thing that is not drawn on this
/// screen has no animation and is left out. Read again whenever the animations are made
/// again: after a measure, and after the screen changes.
let private movers (story: Element) : Mover list =
    [ for element in within story (has Hooks.moves) do
        for animation in Animations.on element do
            yield
                { Animation = animation
                  From = computed element Hooks.from
                  Span = max 0.001 (computed element Hooks.span)
                  Length = Animations.duration animation
                  Shown = nan } ]

/// Stand every moving thing where the reader is, `progress` (0..1) of the way through a story
/// of `beats` beats. A thing whose window the reader is not in stays where it was, and is not
/// touched: so a frame restyles the few things that move in it, and not the whole story.
let private stand (movers: Mover list) (beats: float) (progress: float) : unit =
    let beat = progress * beats
    for mover in movers do
        let at = mover.Length * min 1.0 (max 0.0 ((beat - mover.From) / mover.Span))
        if at <> mover.Shown then
            Animations.pauseAt mover.Animation at
            mover.Shown <- at

/// One of the story's captions, and the beat from which it is the one shown.
type private Caption = { Element: Element; From: float }

let private captionsOf (story: Element) : Caption list =
    within story (has Hooks.caption)
    |> List.map (fun element -> { Element = element; From = computed element Hooks.from })

/// Show the caption the reader has reached, given the beat they are on. Nothing is written
/// until that changes. Then the caption that was shown is marked as leaving and the new one as
/// shown, and both say whether the reader went back, which turns the motion round.
let private turner (captions: Caption list) : float -> unit =
    let mutable current = -1
    fun beat ->
        let reached =
            captions
            |> List.tryFindIndexBack (fun caption -> caption.From <= beat)
            |> Option.defaultValue 0
        if reached <> current then
            let back = current >= 0 && reached < current
            let mark (element: Element) (name: string) (on: bool) =
                if on then element.setAttribute (name, "") else element.removeAttribute name
            captions
            |> List.iteri (fun index caption ->
                mark caption.Element Hooks.shown (index = reached)
                mark caption.Element Hooks.leaving (index = current)
                mark caption.Element Hooks.back back)
            current <- reached

/// How far the reader is through the story: 0 when its top reaches the top of the screen, 1
/// when its bottom reaches the bottom.
let private through (story: Element) : float =
    let box = story.getBoundingClientRect ()
    let room = box.height - window.innerHeight
    if room <= 0.0 then 0.0 else min 1.0 (max 0.0 (-box.top / room))

/// How far the hero has left the screen: 0 while its top is on it, 1 once its bottom is gone.
let private gone (hero: Element) : float =
    let box = hero.getBoundingClientRect ()
    if box.height <= 0.0 then 0.0 else min 1.0 (max 0.0 (-box.top / box.height))

/// A number the page follows the reader with: how to read where the reader is, what to do
/// with the number, and where the page has got to.
type private Followed =
    { Read: unit -> float
      Show: float -> unit
      mutable At: float }

/// Show a number as a custom property on an element, writing it only when it has changed: a
/// write restyles the element and everything in it, even when the value is the same.
let private written (element: Element) (name: string) : float -> unit =
    let mutable last = ""
    fun value ->
        let text = value.ToString "F4"
        if text <> last then
            last <- text
            setProperty element name text

/// How much of the way to where the reader is a number moves in one frame. Less than all of
/// it, so a wheel's steps read as one movement.
let private ease = 0.2

/// Closer than this, a number is where the reader is, and its frames stop.
let private settled = 0.0005

/// Follow the reader. A frame is asked for only while some number still moves. `measured` is
/// what to do again when the places things rest in may have changed.
let private follow (numbers: Followed list) (measured: unit -> unit) : unit =
    let mutable running = false
    let rec frame (_: float) =
        // Every place is read before anything is written. A read after a write makes the
        // browser work out the page's style again in the middle of the frame, and once more at
        // its end.
        let targets = numbers |> List.map (fun number -> number.Read ())
        let mutable moving = false
        for number, target in List.zip numbers targets do
            number.At <- number.At + (target - number.At) * ease
            if abs (target - number.At) < settled then number.At <- target else moving <- true
            number.Show number.At
        if moving then window.requestAnimationFrame frame |> ignore else running <- false
    let wake () =
        if not running then
            running <- true
            window.requestAnimationFrame frame |> ignore
    for number in numbers do
        number.Show number.At
    window.addEventListener ("scroll", fun _ -> wake ())
    // A new width moves every slot, and a face that has just loaded moves every word.
    let mutable pending = 0.0
    let again () =
        window.clearTimeout pending
        pending <- window.setTimeout ((fun () -> measured (); wake ()), 120)
    window.addEventListener ("resize", fun _ -> again ())
    window.addEventListener ("load", fun _ -> measured (); wake ())

// --- The screen's height ----------------------------------------------------------------

/// Hold a hundredth of the screen's height still, as the stylesheet's `--vh`. A phone's
/// toolbar comes and goes as the reader scrolls, and the page's lengths that are shares of the
/// screen (the story above all, six screens long) would change with it and move what the
/// reader is looking at. So the height is taken once, and again only when the width changes,
/// which a turn of the phone does and a toolbar does not.
let private holdScreen () : unit =
    let mutable width = window.innerWidth
    let take () = setProperty (root ()) Hooks.screen ((window.innerHeight / 100.0).ToString "F3" + "px")
    take ()
    window.addEventListener (
        "resize",
        fun _ ->
            if window.innerWidth <> width then
                width <- window.innerWidth
                take ()
    )

// --- Start ------------------------------------------------------------------------------

/// The stylesheet's own question, asked of the browser rather than decided again here.
let private lessMotion = "(prefers-reduced-motion: reduce)"

holdScreen ()

for control in within (root ()) (has Hooks.copy) do
    control.addEventListener ("click", fun _ -> copy control)

if not (mediaMatches lessMotion) then
    (root ()).classList.add [| Hooks.moving |]
    let story = first (root ()) (has Hooks.story)
    let hero = first (root ()) (has Hooks.hero)
    // Measuring stops every animation, and the browser makes them again after it, so the
    // movers are read again after each measure. The next frame stands them all.
    let mutable moved : Mover list = []
    let measured () =
        story
        |> Option.iter (fun element ->
            measure element
            moved <- movers element)
    measured ()
    follow
        [ for element in Option.toList story ->
            let beats = computed element Hooks.beats
            let turn = turner (captionsOf element)
            let show at =
                stand moved beats at
                turn (at * beats)
            { Read = (fun () -> through element); Show = show; At = through element }
          for element in Option.toList hero ->
            { Read = (fun () -> gone element); Show = written element Hooks.left; At = gone element } ]
        measured
    match question () with
    | Some q -> write q |> Promise.start
    | None -> (root ()).classList.add [| Hooks.written |]
