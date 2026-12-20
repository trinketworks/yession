module Yession.Browser.PaneShell

// The bits of the pane that the model drives but a Lit render cannot do: moving focus, and
// the root class the column's open state is expressed as (Plan 13; Plan 14, stages 2 and 5).
//
// The chat and the pane are two columns, and tapping a chip in one puts something new in the
// other. Focus has to follow, or a keyboard user presses Enter on a chip and stays exactly
// where they were with no way of knowing anything happened. Closing that tab has the mirror
// problem: the control that was focused leaves the document.
//
// Its own module because two entry points need all of it — the app (`Browser.fs`) and the
// host-free shell harness the `Browser`-tier E2E drives. A second copy would be a second
// thing to keep correct, and the one that rotted would be the one nothing runs.
//
// Everything here waits a frame: the model changes first, Lit renders second, and `focus()`
// on an element that is not in the document yet is a no-op.
//
// This file used to be `[<Emit>]` bodies — a hundred-odd lines of JavaScript in strings, and
// most of it POLICY rather than binding: which element is stranded, how a tab key becomes a
// selector, what the splitter's bounds are. Emit bodies are inlined into whatever calls them,
// and Fable does not treat a change to one as a change to its callers, so editing this file
// silently left every compiled caller stale — a test failing for a reason its source does not
// contain, three runs of the browser tier before anybody looked at the bundle. Ordinary F# has
// none of that: it is a module, so what depends on it recompiles. What is genuinely a binding
// went to `Fable.BrowserExtras`; the rest is `Browser.Dom`, typed, and readable.

open Browser.Dom
open Browser.Types
open Browser.WebStorage
open Fable.BrowserExtras
open Yession.Domain.Content

/// A frame later, which is when the render that has to have happened, has. Every act in this
/// module is "the model already changed, now do the part the DOM owns", and every one of them
/// needs the element to be in the document before it can be touched.
let private nextFrame (act: unit -> unit) : unit =
    window.requestAnimationFrame (fun _ -> act ()) |> ignore

/// The first element matching, as something focusable. Everything here selects by `data-*`
/// attributes the view puts on real controls, so the cast is the view's contract rather than
/// an assumption: a hook on something unfocusable would be the bug, not this.
let private find (selector: string) : HTMLElement option =
    Scan.one selector |> Option.map (fun element -> element :?> HTMLElement)

let private focusOn (element: HTMLElement option) : unit =
    element |> Option.iter (fun element -> element.focus ())

/// Make the browser flush layout, by reading something it can only answer by doing so. The
/// value is thrown away and the READ is the point, which is a thing to say out loud because it
/// looks exactly like a line that could be deleted. (esbuild keeps it, minified or not: a
/// property access may be a getter, so it is never assumed pure.)
let private reflow (element: HTMLElement) : unit = element.offsetWidth |> ignore


/// Whether focus has been left nowhere it can act from — on `body`, or nowhere at all — or
/// inside something that is on its way out of the document.
///
/// This is the guard that lets a focus move run from the render loop rather than from a press.
/// A press knows it is about to remove the thing under the hand; a render does not, and a
/// render that moved focus unconditionally would yank a caret out of whatever somebody was
/// typing in the moment something unrelated changed elsewhere on the page.
let private stranded (leaving: string list) : bool =
    match document.activeElement with
    | null -> true
    | active ->
        System.Object.ReferenceEquals (active, document.body)
        || leaving |> List.exists (fun selector -> (active.closest selector).IsSome)

/// Move focus into the side pane after a chip opened a tab there — onto its panel, or, in a
/// pane with nothing to show, onto its `all` item, which is the door to everything it has.
let private toPane () : unit =
    find "[data-pane-panel]"
    |> Option.orElseWith (fun () -> find "[data-pane-switcher]")
    |> focusOn

/// Onto where this peer types into a terminal. A terminal whose keyboard this peer HOLDS takes
/// keystrokes on its screen — the command line under it still queues for the hand-back, but
/// somebody who took the keyboard took it to type at the shell, so the screen comes first.
/// Otherwise THIS peer's command line, which is the one that is not `readonly` — every other
/// author's line in the same terminal is drawn beside it, read-only — and it is there whoever
/// else holds the keyboard. A closed terminal has neither, and the panel is what is left.
/// Never nothing: focus that lands nowhere lands on `body`.
let private toCommandLine (terminal: Yession.Domain.TerminalId) : unit =
    find (sprintf "[data-terminal-keys=\"%s\"]" (Yession.Domain.TerminalId.value terminal))
    |> Option.orElseWith (fun () ->
        find (sprintf "[data-terminal-input^=\"%s\"]:not([readonly])" (Yession.Domain.Collab.BodyKey.terminalDraftsIn terminal)))
    |> Option.orElseWith (fun () -> find "[data-pane-panel]")
    |> focusOn

/// Onto the control that shows the pane again — present exactly while the pane is shut, so a
/// frame after the render that shut it, it is there.
let private toPaneReopen () : unit = focusOn (find "[data-content-toggle=\"show\"]")

/// Onto the list's New terminal, once the pane is empty: the press that fills it. The
/// list button if that has not drawn.
let private toPaneEmpty () : unit =
    find "[data-content-list] [data-terminal-new]"
    |> Option.orElseWith (fun () -> find "[data-pane-switcher]")
    |> focusOn

/// Onto one terminal's row on the `all` page, or the page's pivot item when it has gone since.
let private toSwitcherRow (terminal: Yession.Domain.TerminalId) : unit =
    find (sprintf "[data-content-list] [data-terminal-list-row=\"%s\"]" (Yession.Domain.TerminalId.value terminal))
    |> Option.orElseWith (fun () -> find "[data-pane-switcher]")
    |> focusOn

/// Onto one file's row on the `all` page, or the page's pivot item when it has gone since.
let private toSwitcherFile (content: ContentRef) : unit =
    find (sprintf "[data-content-list] [data-artifact-list-row=\"%s\"]" (ContentRef.value content))
    |> Option.orElseWith (fun () -> find "[data-pane-switcher]")
    |> focusOn

/// Into the `all` page as it opens: onto the row of the terminal the pane is about (it says
/// so with `aria-current`), else the first name in it, else the page itself — an empty one
/// still holds the focus it was given — else its pivot item.
///
/// A frame late by construction, so a reader quick enough to have moved inside the page
/// already — a click on a row's verb, the arrow walk — is where they meant to be, and is left
/// there: this places focus that has nowhere to be yet, never focus somebody put down.
let private toSwitcher () : unit =
    let inside =
        match document.activeElement with
        | null -> false
        | active -> (active.closest "[data-content-list]").IsSome
    if not inside then
        find "[data-content-list] [data-terminal-list-row][aria-current=\"true\"]"
        |> Option.orElseWith (fun () -> find "[data-content-list] [data-terminal-list-row], [data-content-list] [data-artifact-list-row]")
        |> Option.orElseWith (fun () -> find "[data-pane-panel=\"all\"]")
        |> Option.orElseWith (fun () -> find "[data-pane-switcher]")
        |> focusOn

/// Onto the pivot's selected item, once the `all` page has gone: the terminal it
/// was laid over. With nothing under it the pane is empty, and the list button is what is there.
let private toPivot () : unit =
    find "[data-pane-pivot] [role=\"tab\"][aria-selected=\"true\"]"
    |> Option.orElseWith (fun () -> find "[data-pane-switcher]")
    |> focusOn

/// Onto one terminal's tab, or the panel when it has left the strip since.
let private toTab (terminal: Yession.Domain.TerminalId) : unit =
    find (sprintf "[data-pane-tab=\"%s\"]" (Yession.App.ClientModel.tabKey terminal))
    |> Option.orElseWith (fun () -> find "[data-pane-panel]")
    |> focusOn

/// Onto one file's tab — `toTab`'s move, for the strip's other kind of tab.
let private toFileTab (file: Yession.Domain.Content.ContentRef) : unit =
    find (sprintf "[data-pane-tab=\"%s\"]" (Yession.App.ClientModel.fileTabKey file))
    |> Option.orElseWith (fun () -> find "[data-pane-panel]")
    |> focusOn

/// Whether something painted over this element's centre is not the element — on a phone, the
/// pane laid over the whole chat column. Measured rather than assumed from a breakpoint,
/// because what decides it is the layout, and the layout is the one thing that knows. An
/// element scrolled out of the viewport has no centre on screen to ask about, and is NOT
/// covered: focusing it scrolls it into view, which is what a reader sent back to it wants.
let private covered (element: HTMLElement) : bool =
    let rect = element.getBoundingClientRect ()
    let x = rect.left + rect.width / 2.0
    let y = rect.top + rect.height / 2.0
    if x < 0.0 || y < 0.0 || x > window.innerWidth || y > window.innerHeight then false
    else
        match document.elementFromPoint (x, y) with
        | null -> false
        // The document element itself is what answers while a view transition plays
        // (`morph`): its overlay is painted over the whole page, which covers nothing a
        // reader will see once it has run. No answer either way, so not covered.
        | hit when System.Object.ReferenceEquals (hit, document.documentElement) -> false
        | hit -> not (element.contains hit)

/// Return focus to the chat item that opened a preview, once the preview is going — the
/// subject is the one thing the chip and the preview share (`PreviewSubject.chip`).
///
/// Where the chip cannot take it, focus goes to the pane: a chip that has scrolled out of the
/// rendered chat, a preview no chip opened (the list's file rows, the agent's `focus_tab`),
/// and a chip the pane is painted over — on a phone the pane IS the column, and a back that
/// sent focus behind it would put the cursor somewhere nobody can see. The way back into a
/// SHUT pane comes first, because hiding the pane is the other thing that sends focus here,
/// and then the panel the preview gave way to.
let private toChatItem (subject: Yession.App.PreviewSubject) : unit =
    let chip =
        let hook, value = Yession.App.PreviewSubject.chip subject
        find (sprintf "[%s=\"%s\"]" hook value)
    chip
    |> Option.filter (fun chip -> not (covered chip))
    |> Option.orElseWith (fun () -> find "[data-content-toggle=\"show\"]")
    |> Option.orElseWith (fun () -> find "[data-pane-panel]")
    |> focusOn

/// Hand focus to a terminal's watch toggle when the reader has been stranded (Plan 14,
/// stage 7; Plan 25, stage 3).
///
/// There used to be four controls here — rewind, jump-to-live, play, back-to-blocks — each
/// swapping another out of the document, so every press risked stranding focus and this had
/// to name all four to catch whichever had survived. One toggle that relabels in place needs
/// none of that: a press keeps its own focus.
///
/// What is left is the case no press causes. A rewound cast playing off its end unmounts the
/// player by itself, under whoever was reading it.
///
/// No terminal id: the toggle's VALUE is the face it will show, not which terminal it is
/// about, and the pane shows one tab at a time — so there is exactly one of these in the
/// document and naming a terminal could only ever name it wrongly.
let private toWatchToggle () : unit =
    if stranded [ "[data-pane-replay]" ] then focusOn (find "[data-terminal-watch]")

/// Onto a terminal's live screen's keys field (`data-terminal-keys`), wherever focus is: a
/// press on that screen asked for it (`DomMove.FocusTerminalKeys`).
let private toTerminalKeys (terminal: Yession.Domain.TerminalId) : unit =
    focusOn (find (sprintf "[data-terminal-keys=\"%s\"]" (Yession.Domain.TerminalId.value terminal)))

/// Hand focus to the live screen when this peer has just become the one typing into it.
///
/// Taking the keyboard is the whole of what live mode IS, and until this the keyboard did not
/// follow it. Pressing `take` removes the `take` button in the render the lease arrives on, so
/// focus falls to `body` and the person then types into nothing, which is indistinguishable
/// from a terminal that does not work.
///
/// The other route in leaves focus somewhere that is no longer where the keys belong. The
/// alt-screen flip hands a block's author the terminal it just took over — `vim`, typed into
/// this terminal's command line and run from it — and the command line stays (it queues for
/// the hand-back), so the person's focus is still in it, about to type `i` into a line under
/// the editor rather than into the editor. Being in THIS terminal's command line when its
/// keyboard becomes yours is counted as stranded.
///
/// The guard is what makes this safe to run on every lease edge: a lease can land on a
/// terminal while its holder is reading somewhere else entirely (the alt-screen flip follows
/// the block's AUTHOR, and the agent's blocks flip too), and yanking a caret out of the
/// message composer because a terminal three tabs away went full-screen would be worse than
/// the stranding it fixes.
///
/// The screen's field (`data-terminal-keys`), not the screen: the screen renders in three
/// variants, only the holder's takes keystrokes, and it takes them in that field.
let private toTerminalScreen (terminal: Yession.Domain.TerminalId) : unit =
    let ownLine =
        sprintf "[data-terminal-input^=\"%s\"]" (Yession.Domain.Collab.BodyKey.terminalDraftsIn terminal)
    if stranded [ ownLine ] then toTerminalKeys terminal

/// Scroll a terminal's history to one of its commands, and say which one (Plan 25, stage 3).
///
/// The other half of "show in terminal": the model moves the reader's POSITION to that block,
/// and this is the part a rendered string cannot do. One shot, from the press — not from the
/// render — because a reveal repeated on every render would fight the reader's own scrolling
/// the moment a record arrived.
///
/// It runs a frame late for the reason everything else here does (the element has to exist),
/// and that frame is also what puts it after `Tail.Restore`, which returns a freshly rendered
/// scrollback to its end. Landing after it is the whole trick: the reveal wins once — a scroll
/// UP, which `Tail` reads as the reader leaving the end — and every render afterwards puts
/// back the position the reader was left at, so the two never fight.
///
/// The mark is an animation that ends. A block scrolled to in a wall of identical mono is
/// still a block nobody can pick out; a permanent highlight would still be pointing at it
/// long after the reader had moved on.
/// Run a model change as a morph (`ViewActions.Morph`): inside a view transition, which
/// snapshots the page, runs the change, and snapshots it again once the update's promise
/// settles. Settled at once, because a dispatch draws before it returns (`Render.setState`)
/// and the browser holds every animation frame until it settles — a promise that waited on a
/// frame waited on itself, and the transition timed out. Not where the browser has none, and
/// not for a reader who asked for no motion: there the change simply happens, which is the end
/// state the morph would have arrived at.
let morph (change: unit -> unit) : unit =
    if Fable.BrowserExtras.ViewTransition.supported () && not (mediaMatches "(prefers-reduced-motion: reduce)") then
        Fable.BrowserExtras.ViewTransition.start (fun () ->
            change ()
            Promise.create (fun resolve _ -> resolve ()))
    else change ()

let revealBlock (terminalId: string) (blockId: string) : unit =
    nextFrame (fun () ->
        let scrollback =
            find (sprintf "[data-terminal-scrollback][data-terminal-id=\"%s\"]" terminalId)
        let block =
            scrollback
            |> Option.bind (fun scrollback ->
                match scrollback.querySelector (sprintf "[data-terminal-block=\"%s\"]" blockId) with
                | null -> None
                | block -> Some (block :?> HTMLElement))
        block
        |> Option.iter (fun block ->
            block.scrollIntoView ()
            // Restart the animation rather than add a class that is already there: removing
            // it, forcing a reflow by READING a layout property, and adding it back is the
            // only way to replay a CSS animation on an element that has already run it. The
            // read is the load-bearing line, which is why it is not `ignore` on a call that
            // does something — nothing is computed here, the browser is being made to flush.
            // `-line` and not the flash a MESSAGE gets: that one lights a padded ground and
            // rims it, and a block has neither — it is a bare `flex flex-col`, so an edge
            // would be drawn hard against the command's own glyphs.
            block.classList.remove [| "animate-reveal-line" |]
            reflow block
            block.classList.add [| "animate-reveal-line" |]))

// --- The nav column -------------------------------------------------------------------
// Here rather than in `Browser.fs` for the reason this module exists: the host-free harness
// drives the same moves, and the nav drawer and this pane are the two sheets a phone has.

/// The first control matching, focused. Nothing to do when there is none: every selector here
/// names the control the view mounts OPPOSITE the one that just went, so a miss is a face that
/// has not arrived rather than a state to repair.
let private focusFirst (selector: string) : unit = focusOn (find selector)

/// The shell's layout bits, which live on the ROOT element — outside `#app`, which is what
/// makes them survive every re-render.
let private rootClasses () = document.documentElement.classList

/// Whether the stylesheet's own desktop breakpoint matches right now — ASKED, never decided
/// again here. `mediaMatches` carries the reason: a script comparing `innerWidth` to a number
/// of its own is a second definition of the breakpoint, and it disagrees with the first
/// whenever a scrollbar, a zoom or a rounded viewport gets between them.
let onDesktop () : bool = mediaMatches Yession.App.Style.wideMedia

/// Move focus onto the settings face's counterpart control, TWO frames on: `move` waits the
/// first, as for every placing move, and this the second.
///
/// Two, because the face that is arriving is `visibility: hidden` until the transition it just
/// started reaches its first style flush, and `focus()` on a hidden element is a no-op — which
/// was measured: one frame left focus on `<body>`.
///
/// `focusPreventScroll`, not `focusFirst`: the control this lands on is the face's own
/// pivot, at a fixed corner (the head's collapse chevron, the foot's back/forward button)
/// — chrome that is reachable by Tab regardless, never the reason a reader opened the
/// face. A face taller than the screen opened to its TOP; a plain `focus()` on its foot
/// control then dragged the newly-opened pane straight back down to the bottom to show a
/// button nobody asked to see, which is what a reader who opened settings to read it met
/// instead of settings.
let private focusSettingsFace (selector: string) : unit =
    nextFrame (fun () -> find selector |> Option.iter focusPreventScroll)

/// The sidebar column (`Yession.App.Column`), as classes on the root element: outside `#app`,
/// so a Lit re-render never fights the column's transition — the same mechanism as `setOpen`
/// below, and like it a `set` from the model rather than a toggle. `nav-alt` means the opposite
/// thing on each side of the breakpoint (`Column.navAlt` says which); `settings-open` chooses
/// the face. The served shell's one inline script applies a remembered desktop collapse before
/// first paint, and the model is seeded with the same answer, so the first call here changes
/// nothing.
let setColumn (column: Yession.App.Column) : unit =
    let classes = rootClasses ()
    if Yession.App.Column.navAlt column then classes.add "nav-alt" else classes.remove "nav-alt"
    if Yession.App.ColumnFace.isSettings column.Face then classes.add "settings-open"
    else classes.remove "settings-open"

/// Whether the stylesheet's breakpoint matches, now and each time that changes.
let watchBreakpoint (changed: bool -> unit) : unit =
    (mediaQuery Yession.App.Style.wideMedia).addEventListener ("change", fun change -> changed change.matches)

/// Keep the shell on the part of the window that can be seen (`Style.app` reads what this
/// sets). iOS does not shorten `100dvh` for its keyboard: it leaves the layout full height and
/// pans the page up to the focused composer, so the top of the shell — the header, and the top
/// of the conversation's scrollport — sits above the screen where no scroll can reach it.
/// The visual viewport is the part that IS on screen, and its size and pan are what the
/// shell takes.
///
/// Not while pinch-zoomed: then the visual viewport is a magnified part of the page, and a
/// shell resized to it would re-lay out under the reader's fingers.
///
/// Set ON THE SHELL, and registered as not inherited (app/tailwind.css, `@property`). They
/// were set on `<html>`, and a custom property inherits by default, so WebKit answered every
/// change — each keyboard opening or closing — by recomputing the style of every element on
/// the page: 47ms of the 65ms a keyboard cost at a thousand items (8,300 nodes, desktop
/// WebKit; a phone is slower), for a value only the shell reads. On the shell and not
/// inherited, a change costs the shell's own style and the layout that follows (20ms there).
///
/// Called before the first render draws into the shell (`Browser.fs`). Fixing the shell takes
/// it out of the flow, and the browser rebuilds the layout of everything in it to do that:
/// nothing in an empty shell, and the whole page in a drawn one. Called after the first render,
/// it was an 80ms style pass in the task that opens the page, on a phone-sized page at a
/// phone's pace. Each fit reads both values before it writes either, because a write between
/// two reads has the second one lay the page out again to answer.
let followVisualViewport (shell: HTMLElement) : unit =
    let fit () =
        if Viewport.visualScale () <= 1.0 then
            let height = Viewport.visualHeight ()
            let top = Viewport.visualOffsetTop ()
            setStyleProperty shell "--visual-h" (sprintf "%fpx" height)
            setStyleProperty shell "--visual-top" (sprintf "%fpx" top)
    fit ()
    setStyleProperty shell "--shell-position" "fixed"
    Viewport.onVisualChange fit

/// The nav toggle pressed is the one about to disappear: focus goes to whichever control
/// replaces it — the column's collapse when it is on screen, the header's reopen when not.
let private toNavToggle (shown: bool) : unit =
    focusFirst (if shown then "button[data-nav-toggle=\"hide\"]" else "[data-nav-toggle=\"show\"]")

/// The same rule for the settings face's pivots.
let private toSettingsToggle (opened: bool) : unit =
    focusSettingsFace (if opened then "[data-settings-toggle=\"close\"]" else "[data-settings-toggle=\"open\"]")

/// A settings page replaced the menu row that opened it: onto the page's way back.
let private toSettingsBack () : unit = focusSettingsFace "[data-settings-back]"

/// The way back replaced the page: onto the menu's row for the page that was left.
let private toSettingsRow (page: Yession.App.SettingsPage) : unit =
    focusSettingsFace (sprintf "[data-settings-open=\"%s\"]" (Yession.App.SettingsPage.word page))

/// Scroll the conversation to one message and flash it — deliberately the same two moves
/// `revealBlock` makes: scroll it into view, then replay the reveal animation so the eye can
/// find which line moved. A jump that only scrolled would leave a reader looking at a screen
/// of text with no idea which of it they asked for.
///
/// Getting the drawer out of the way is part of taking somebody to a message, and the model
/// does it, in the same message that asks for this move (`MoveMsg (RevealMessage _)`).
let revealMessage (messageId: string) : unit =
    nextFrame (fun () ->
        find (sprintf "[data-conversation] [data-message-id=\"%s\"]" messageId)
        |> Option.iter (fun item ->
            // To the MIDDLE, unlike `revealBlock` above: this scrollport pins the author
            // line at its top, so aligning to the start puts the message under the very line
            // that says who said it. `Scrolling.scrollIntoMiddle` carries the rest of why.
            scrollIntoMiddle item
            // Removing, forcing a reflow by READING a layout property, and adding it back is
            // the only way to replay an animation an element has already run. See
            // `revealBlock`, whose comment this is the other half of.
            item.classList.remove [| "animate-reveal" |]
            reflow item
            item.classList.add [| "animate-reveal" |]
            // Take the reader's CURSOR there, not just their eye — a keyboard reader who asked
            // to be taken to a message and was left with focus on the control that scrolled
            // away has been shown the message and stranded away from it. The rail and the reply
            // ref both come through here, so both move focus by this one line. The article is
            // already centred and visible above, so `focus()` finds nothing to scroll and does
            // not fight that placement; `tabindex="-1"` is what lets it land on an article at
            // all — focusable on purpose, never a Tab stop.
            item.focus ()))

/// Take the reader to the message the page's address names (`#<id>`, as the menu's "Copy
/// link" writes it), now and whenever the fragment changes.
///
/// The message is not on the page when it is opened: the conversation arrives over the
/// connection after the page does. So it is looked for until it appears, and given up on
/// after `giveUpMs` — an id from a conversation this page never loads is not an error to
/// show anyone, only a link that goes nowhere. A fragment changed again while it waits
/// ends the wait, so the newest link is the one followed.
///
/// A conversation that has arrived is drawn from its newest end (`Unroll`), so a message
/// further up than the end is not on the page for the frames it takes to draw the rest, and
/// on a phone with a long session that can outlast the wait. Once anything of the
/// conversation is drawn and the message is not, the rest is asked for at once
/// (`UnrollWholeMsg`): the reader asked for that message, and the page draws everything
/// above it before it goes looking again.
let followLink (dispatch: Yession.App.ClientMsg -> unit) : unit =
    let giveUpMs = 15000
    let everyMs = 250
    let mutable waiting = 0
    let seek () =
        waiting <- waiting + 1
        let mine = waiting
        // The fragment is anybody's text: one that does not decode, or that would end the
        // attribute selector below, names no message.
        let id = try Fable.Core.JS.decodeURIComponent (window.location.hash.TrimStart '#') with _ -> ""
        if id <> "" && not (id.Contains "\"") && not (id.Contains "\\") then
            let rec attempt (asked: bool) (spent: int) =
                if mine = waiting then
                    if (find (sprintf "[data-conversation] [data-message-id=\"%s\"]" id)).IsSome then revealMessage id
                    elif spent < giveUpMs then
                        let drawing = not asked && (find "[data-conversation] [data-message-id]").IsSome
                        if drawing then dispatch Yession.App.UnrollWholeMsg
                        Fable.Core.JS.setTimeout (fun () -> attempt (asked || drawing) (spent + everyMs)) everyMs |> ignore
            attempt false 0
    seek ()
    window.addEventListener ("hashchange", fun _ -> seek ())

/// Scroll the conversation to one command's chip and flash it: `revealMessage`'s two moves
/// and its focus, on the chip a command leaves in the timeline. The chip is a `<button>`, so
/// focus lands on something a reader can press next — the preview of the command.
let revealCommand (terminalId: string) (blockId: string) : unit =
    nextFrame (fun () ->
        find (sprintf "[data-conversation] [data-chat-block=\"%s\"][data-terminal-id=\"%s\"]" blockId terminalId)
        |> Option.iter (fun chip ->
            scrollIntoMiddle chip
            // A chip is a bare row like a block, so it takes the line's flash, not the
            // message's rimmed ground (`revealBlock` says why).
            chip.classList.remove [| "animate-reveal-line" |]
            reflow chip
            chip.classList.add [| "animate-reveal-line" |]
            chip.focus ()))

/// Scroll the settings pane to one query's panel, and flash it — `revealMessage`'s two
/// moves, aimed at the settings face. Flashes the one row named, when there is one
/// (`data-query-row`, `tabindex="-1"` like a message's own article); otherwise the panel
/// itself (`data-query-panel`, `tabindex="-1"` for the same reason) — a landing even when
/// the press could not name a single row.
///
/// Focus lands on whichever was flashed, and nowhere else: `FocusSettingsToggle`'s own
/// landing is the face's pivot at the pane's foot, and focusing that AFTER this would pull
/// the scrollport back down past what was just scrolled to. This move carries its own
/// focus instead, for the reason `revealMessage`'s comment gives — a keyboard reader taken
/// somewhere and left stranded elsewhere has not really been taken there.
///
/// TWO frames on, not one: the target lives on the settings face, which this move's own
/// model change (`ClientModel.update`, `RevealQueryRow`) may just have turned to for the
/// first time, and the face is `visibility: hidden` until the transition it started reaches
/// its first style flush — `focusSettingsFace`'s measurement, which applies here for the
/// same reason.
let revealQueryRow (query: string) (row: string option) : unit =
    nextFrame (fun () -> nextFrame (fun () ->
        let panel = find (sprintf "[data-settings-panel] [data-query-panel=\"%s\"]" query)
        let named =
            row
            |> Option.bind (fun row ->
                panel
                |> Option.bind (fun panel ->
                    match panel.querySelector (sprintf "[data-query-row=\"%s\"]" row) with
                    | null -> None
                    | element -> Some (element :?> HTMLElement)))
        match named |> Option.orElse panel with
        | None -> ()
        | Some target ->
            scrollIntoMiddle target
            target.classList.remove [| "animate-reveal-line" |]
            reflow target
            target.classList.add [| "animate-reveal-line" |]
            target.focus ()))

/// The "jump to latest" press: the keyboard put where the reader now is. Taking them there
/// is the model's (the press makes them follow the surface's end, and `Tail` puts a follower
/// at it). The press takes its own control away — a surface at its end has no way back to
/// offer — so focus has to land somewhere or it lands on `body`: on the surface itself when
/// it can hold focus (the chat, a screen whose keyboard this peer has), else on the nearest
/// box around it that can (the pane's panel, around a terminal's blocks). Never a Tab stop of
/// its own making — every one of those is `tabindex` already.
let jumpToLatest (surface: Yession.App.TailSurface) : unit =
    find (sprintf "[%s=\"%s\"]" Yession.App.Dom.Hooks.tail (Yession.App.TailSurface.key surface))
    |> Option.bind (fun el ->
        match el.closest "[tabindex]" with
        | Some holder -> Some (holder :?> HTMLElement)
        | None -> None)
    |> focusOn

/// Put focus back on one item's actions control, once the menu it opened has gone.
///
/// A frame later like every act here, and for the sharper reason: the control is what the
/// menu was hanging off, and the render that removed the menu is the one that has to have
/// happened before this can find it. Nothing to fall back to if it cannot — the item has
/// scrolled out of the window this client holds, and there is no second right place for a
/// cursor that was inside a menu about it.
let private toItemActions (messageId: string) : unit =
    focusOn (find (sprintf "[data-item-actions=\"%s\"]" messageId))

/// Onto where a terminal will start: the ticked place while the sheet lists the places, else
/// the link that opens that list, else New terminal beside it.
let private toStartIn () : unit =
    find "[data-start-in-choice][aria-pressed=\"true\"]"
    |> Option.orElseWith (fun () -> find "[data-start-in]")
    |> Option.orElseWith (fun () -> find "[data-terminal-new]")
    |> focusOn

/// Onto the question of the card at the front of the ask slot (`DomMove.FocusAsk`): the pane
/// on screen's heading, not one in a pane waiting off to the side, which is `inert`. An agent's
/// surface has no heading of ours, so the keyboard goes to its first control: its way out.
let private toAsk () : unit =
    Scan.all "[data-ask-stack] > section h2"
    |> List.tryFind (fun heading -> (heading.closest "[inert]").IsNone)
    |> Option.map (fun heading -> heading :?> HTMLElement)
    |> Option.orElseWith (fun () -> find "[data-ask-stack] > section button")
    |> focusOn

/// Onto the message composer's field — this peer's own, the one that is not read-only — or,
/// where no composer is on offer, the session's title: the first control of the column a
/// notice in it sat over (`DomMove.FocusComposer`).
let private toComposer () : unit =
    find "[data-draft-input][data-rich-readonly=\"false\"] [contenteditable=\"true\"]"
    |> Option.orElseWith (fun () -> find "input[data-session-title]")
    |> focusOn

/// The pane's tab strip scrolls sideways, and a scroll box keeps nothing in view by itself: the
/// fourth terminal at the pane's default width opened past the right-hand edge, selected and
/// invisible, and the arrow walk moved focus onto tabs nobody could see. Where to scroll is
/// `TabStrip`'s arithmetic; measuring and scrolling is this.
module private Strip =

    let private selector = "[" + Yession.App.Dom.Hooks.paneStrip + "]"

    let private port (scroller: HTMLElement) : Yession.App.TabStrip.Scrollport =
        { Yession.App.TabStrip.Scrollport.Scrolled = scroller.scrollLeft
          Yession.App.TabStrip.Scrollport.Shown = scroller.clientWidth
          Yession.App.TabStrip.Scrollport.Holds = scroller.scrollWidth }

    /// The strip a node is in, if it is in one.
    let around (node: Element) : HTMLElement option =
        node.closest selector |> Option.map (fun strip -> strip :?> HTMLElement)

    /// Write which ends have tabs past them, for the fade to key on — and only on a change,
    /// because this runs on every scroll event and an attribute write is a style recalc.
    ///
    /// Read now, written by what this hands back, so a caller can read every strip's geometry
    /// with the rest of its reads and write after them (`syncStrip`).
    let marking (scroller: HTMLElement) : unit -> unit =
        let token = Yession.App.TabStrip.Hidden.token (Yession.App.TabStrip.hidden (port scroller))
        fun () ->
            if scroller.getAttribute Yession.App.Dom.Hooks.paneStripHidden <> token then
                scroller.setAttribute (Yession.App.Dom.Hooks.paneStripHidden, token)

    let mark (scroller: HTMLElement) : unit = marking scroller ()

    /// Scroll the strip the least distance that shows this tab clear of both edges, and not at
    /// all when it already is. The tab's span is taken in the scroller's own content
    /// coordinates: where it is on screen, less where the scroll box is, plus how far it has
    /// scrolled.
    let reveal (scroller: HTMLElement) (tab: HTMLElement) : unit =
        let box = scroller.getBoundingClientRect ()
        let span = tab.getBoundingClientRect ()
        let start = span.left - box.left - scroller.clientLeft + scroller.scrollLeft
        Yession.App.TabStrip.reveal (port scroller) start (start + span.width)
        |> Option.iter (fun left -> scroller.scrollLeft <- left)
        mark scroller

    /// The pivot's selected tab scrolled into view whole, when the model has said the strip
    /// owes a reveal (`DomMove.RevealPivot`). A strip with no width is not laid out, and
    /// measures zero for everything, so it is left alone; the column opening is a reveal of
    /// its own.
    let revealSelected () : unit =
        match find selector with
        | Some scroller when scroller.clientWidth > 0.0 ->
            match scroller.querySelector "[role=\"tab\"][aria-selected=\"true\"]" with
            | null -> mark scroller
            | selected -> reveal scroller (selected :?> HTMLElement)
        | Some _ | None -> ()

    /// The strip's fade, on whichever ends have tabs past them.
    let markShown () : unit = find selector |> Option.iter mark

/// Carry out a move the model asked for (`Yession.App.DomMove`) — the one place a move is
/// turned into the document call that makes it, for the page and the harness alike.
///
/// A move that PLACES focus waits one frame, for the render that has to have happened, and
/// then is judged and made in that same frame (`place`). A guarded move used to be judged a
/// frame before it was made: the guard ran on the first frame and asked for the move, and the
/// move waited a frame of its own. A hand put down in the frame between — the × of the tab
/// whose shell had just died, focused in the frame after the swap dropped the keyboard on
/// `body` — was then taken by a verdict about a `body` it had already left, and its Enter
/// pressed the panel instead of the ×. A verdict about where the hand is is only true in the
/// frame it is read, so it is acted on there or not at all.
let rec move (asked: Yession.App.DomMove) : unit =
    match asked with
    | Yession.App.DomMove.RevealBlock (terminalId, blockId) ->
        revealBlock (Yession.Domain.TerminalId.value terminalId) (Yession.Domain.BlockId.value blockId)
    | Yession.App.DomMove.RevealMessage messageId -> revealMessage (Yession.Domain.MessageId.value messageId)
    | Yession.App.DomMove.RevealCommand (terminalId, blockId) ->
        revealCommand (Yession.Domain.TerminalId.value terminalId) (Yession.Domain.BlockId.value blockId)
    | Yession.App.DomMove.RevealQueryRow (query, row) -> revealQueryRow query row
    | Yession.App.DomMove.JumpToLatest surface -> jumpToLatest surface
    // A frame on, for the render that drew the selection; not a placement, so not guarded.
    | Yession.App.DomMove.RevealPivot -> nextFrame Strip.revealSelected
    // NOW, inside the press that asked for it, and not a frame on: a phone raises its keyboard
    // only for a focus made while the press is still being handled. Nothing to wait for — the
    // field is in the screen that was pressed.
    | Yession.App.DomMove.FocusTerminalKeys terminal -> toTerminalKeys terminal
    | placing -> nextFrame (fun () -> place placing)

/// A placing move, made NOW — `move` has already waited the frame. Every guard here is read in
/// the frame its move is made, by the call that makes it.
and private place (asked: Yession.App.DomMove) : unit =
    match asked with
    | Yession.App.DomMove.FocusPane -> toPane ()
    | Yession.App.DomMove.FocusCommandLine terminal -> toCommandLine terminal
    | Yession.App.DomMove.FocusPaneReopen -> toPaneReopen ()
    | Yession.App.DomMove.FocusPaneEmpty -> toPaneEmpty ()
    | Yession.App.DomMove.FocusSwitcherRow terminal -> toSwitcherRow terminal
    | Yession.App.DomMove.FocusSwitcherFile content -> toSwitcherFile content
    | Yession.App.DomMove.FocusSwitcher -> toSwitcher ()
    | Yession.App.DomMove.FocusPivot -> toPivot ()
    | Yession.App.DomMove.FocusTab terminal -> toTab terminal
    | Yession.App.DomMove.FocusFileTab file -> toFileTab file
    // A frame on, after the render the arrival caused — which is the render that took the
    // pressed control away, so a hand still on it reads as stranded by then.
    | Yession.App.DomMove.OnArrival inner -> if stranded [ "[data-content-panel]" ] then place inner
    // The same frame on, and only for a hand that the render dropped — or that the last drop
    // left on the panel, which is a catch rather than somewhere a reader chose to be.
    | Yession.App.DomMove.IfDropped inner ->
        let onPanel =
            match document.activeElement with
            | null -> false
            | active -> active.hasAttribute Yession.App.Dom.Hooks.panePanel
        if stranded [] || onPanel then place inner
    | Yession.App.DomMove.FocusChat subject -> toChatItem subject
    | Yession.App.DomMove.FocusItemActions messageId -> toItemActions (Yession.Domain.MessageId.value messageId)
    | Yession.App.DomMove.FocusStartIn -> toStartIn ()
    | Yession.App.DomMove.FocusComposer -> toComposer ()
    | Yession.App.DomMove.FocusAsk -> toAsk ()
    // Not placements, and nothing guards one: made as `move` makes them.
    | Yession.App.DomMove.RevealBlock _
    | Yession.App.DomMove.RevealMessage _
    | Yession.App.DomMove.RevealCommand _
    | Yession.App.DomMove.RevealQueryRow _
    | Yession.App.DomMove.JumpToLatest _ -> move asked
    | Yession.App.DomMove.RevealPivot -> Strip.revealSelected ()
    | Yession.App.DomMove.FocusTerminalScreen terminal -> toTerminalScreen terminal
    | Yession.App.DomMove.FocusTerminalKeys terminal -> toTerminalKeys terminal
    | Yession.App.DomMove.FocusWatchToggle -> toWatchToggle ()
    | Yession.App.DomMove.FocusNavToggle shown -> toNavToggle shown
    | Yession.App.DomMove.FocusSettingsToggle opened -> toSettingsToggle opened
    | Yession.App.DomMove.FocusSettingsBack -> toSettingsBack ()
    | Yession.App.DomMove.FocusSettingsRow page -> toSettingsRow page
    | Yession.App.DomMove.FocusConnectSheet -> focusSettingsFace "[data-connect-heading]"
    | Yession.App.DomMove.FocusConnectOpener -> focusSettingsFace "[data-connect-open], [data-connect-service]"
    | Yession.App.DomMove.FocusMcpUrl -> focusSettingsFace "[data-mcp-url]"
    | Yession.App.DomMove.FocusMcpName -> focusSettingsFace "[data-mcp-name]"

/// The pane's open state, as a class on the shell root — the same mechanism the sidebar uses,
/// so a Lit re-render never fights the CSS transition. A `set` rather than a toggle, because
/// the model holds the bit and this only reflects it: the app opens this column itself
/// whenever a chip or a tab is chosen. The served shell (`Ssr.page`) writes the same class
/// from the same field before the first paint, so the first call here changes nothing —
/// which is the point: a column that painted open and was then shut is a jump.
let setOpen (isOpen: bool) : unit =
    if isOpen then document.documentElement.classList.remove [| Yession.App.Dom.termClosedClass |]
    else document.documentElement.classList.add [| Yession.App.Dom.termClosedClass |]

/// After every render: the strip's fade on whichever ends have tabs past them. Which tab is in
/// view is the model's to ask for (`ClientModel.pivotReveal`), never every render's: a reveal
/// on EVERY render would take the strip back from a reader scrolling it to look at the other
/// tabs the moment anything at all arrived.
///
/// The strips the render drew are handed in (`HostRole.PaneStrip`), not found: a render asks
/// the document nothing. Their geometry is read NOW, and the fade written by what this hands
/// back, so a render reads it in its one read pass and writes after (`Render`).
let syncStrip (strips: HTMLElement list) : unit -> unit =
    let writes = strips |> List.map Strip.marking
    fun () -> writes |> List.iter (fun write -> write ())

/// The listeners that keep the strip honest between renders — bound once per page, delegated
/// from the document so they survive Lit replacing the strip.
///
/// FOCUS is revealed as it lands, from whichever path moved it (the arrow walk, Home/End, the
/// neighbour a Delete hands focus to, Tab). Only KEYBOARD focus, which is what `:focus-visible`
/// says: a pointer pressing a half-hidden tab focuses it on the way down, and a strip that
/// scrolled under the pointer then would release it over a different tab — a click whose two
/// halves land on different elements goes to neither. A pointer's selection is revealed a frame
/// after the render it causes (`DomMove.RevealPivot`).
let installStrip () : unit =
    document.addEventListener (
        "focusin",
        fun event ->
            match EventTargets.asHTMLElement event.target with
            | Some focused when focused.matches ":focus-visible" ->
                match focused.closest "[role=\"tab\"]", Strip.around focused with
                | Some tab, Some strip -> Strip.reveal strip (tab :?> HTMLElement)
                | _ -> ()
            | _ -> ())
    // Scroll does not bubble, so captured; and the strip is Lit's to replace, so delegated.
    document.addEventListener (
        "scroll",
        (fun event ->
            match EventTargets.asHTMLElement event.target with
            | Some scrolled when scrolled.hasAttribute Yession.App.Dom.Hooks.paneStrip -> Strip.mark scrolled
            | _ -> ()),
        true)
    // A narrower window is a narrower strip, and what fits changes with it.
    window.addEventListener ("resize", fun _ -> Strip.markShown ())

/// What this browser had open in one session's pane, kept across a reload (P0-4): the strip,
/// the pins, the tab on top and whether the column was open. Per session, because a strip is
/// a set of things in ONE session; per browser, like the split below, because it is one
/// person's view and never anybody else's.
///
/// The model decides what is remembered and when (`ClientModel.paneToRemember`), and when it is
/// put back (`ClientModel.remembered`, then the fold's `recall`); this only reads and writes it.
module Memory =

    let private key (session: Yession.Domain.SessionId) : string =
        "yession:pane:" + Yession.Domain.SessionId.value session

    /// The pane this browser remembered for this session.
    ///
    /// `None` for nothing kept, for storage that will not answer (a private window), and for
    /// a value that will not decode. The last is a forgetting rather than a refusal on
    /// purpose: what is lost is one person's tab arrangement, the page that cannot read it
    /// starts exactly as a session never seen, and the next change overwrites it.
    let read (session: Yession.Domain.SessionId) : Yession.App.Codecs.PaneMemory option =
        try
            match localStorage.getItem (key session) with
            | null | "" -> None
            | text ->
                Yession.Codecs.Codec.fromString Yession.App.Codecs.PaneMemory.codec text
                |> Result.toOption
        with _ -> None

    /// Write the pane down. Which pane, and whether there is anything new to write, is the
    /// model's (`ClientModel.paneToRemember`).
    let write (session: Yession.Domain.SessionId) (memory: Yession.App.Codecs.PaneMemory) : unit =
        // Denied in a private window, and a pane that cannot be remembered is still a pane
        // that works.
        try
            localStorage.setItem (key session, Yession.Codecs.Codec.toString Yession.App.Codecs.PaneMemory.codec memory)
        with _ ->
            ()

/// The pane's width on desktop, as a custom property on the shell root — the same mechanism
/// the open state uses, and for the same reason: a Lit re-render must not fight the column's
/// transition. The width itself is the model's (`ClientModel.paneSplit`), bounds and default
/// included; what is here is the measuring the model cannot do and the drawing of what it
/// decided.
module private Split =

    /// Where a reader's chosen width survives a reload. Per browser profile, like the peer id:
    /// it is a preference about this screen, not a fact about the session.
    let key = "yession:term-width"

    let private root = document.documentElement

    /// How wide the window is, for the shell that fills it: the root's own width, which leaves
    /// out a scrollbar the shell does not lay out under.
    let windowWidth () : float = root.clientWidth

    /// The width this browser kept from an earlier visit, if it kept one.
    let kept () : float option =
        try
            match System.Double.TryParse (localStorage.getItem key) with
            | true, width when width > 0.0 -> Some width
            | _ -> None
        with _ -> None

    let draw (split: Yession.App.PaneSplit) : unit =
        setStyleProperty root "--term-w" (sprintf "%dpx" split.Width)

/// Draw the split the model holds, once it holds one.
let setPaneSplit (split: Yession.App.PaneSplit option) : unit = split |> Option.iter Split.draw

/// The room the pane has, as this browser measures it: the window's width, and the width a
/// reader chose here on an earlier visit. The app reads it before its first render
/// (`Browser.fs`), so that render draws the split the page keeps.
///
/// The split is a custom property on the root (`Split.draw`) that every element inherits, so
/// the first value written restyles the whole page. Written by the first render, that is the
/// style pass the first render takes anyway. Measured only at install, the split was first
/// drawn by the first render worth drawing, the one showing the conversation kept here, and
/// that render restyled every element on the page again (592 at a phone's size).
let room () : Yession.App.PaneRoom =
    let measured = Yession.App.PaneRoom.unmeasured |> Yession.App.PaneRoom.windowed (Split.windowWidth ())
    match Split.kept () with
    | Some width -> Yession.App.PaneRoom.kept width measured
    | None -> measured

/// Keep a width the reader chose. Denied in a private window, and a split that cannot be
/// remembered is still a split that works.
let rememberPaneWidth (width: int) : unit =
    try localStorage.setItem (Split.key, string width) with _ -> ()

/// Install the splitter: the pane's width becomes something the reader sets, with a pointer or
/// with the keyboard, and keeps.
///
/// Installed once, delegated from the document so it survives every re-render of the handle.
/// The handle is a `separator` with a value, so the arrow keys have to move it — a splitter
/// that only answers a drag is a control a keyboard cannot reach at all.
let installPaneResize (dispatch: Yession.App.ClientMsg -> unit) : unit =
    // Which handle an event happened on, asked as "does a handle contain this": a press on
    // the grip's own children is a press on the handle. A target that is not a node at all is
    // under no handle.
    //
    // Asked UP from the target, never of the document: these listeners hear every key and
    // press on the page, and a whole-document scan for the handles on each one was a walk of
    // every node per keystroke typed anywhere.
    let handleUnder (target: EventTarget) : HTMLElement option =
        EventTargets.asNode target
        |> Option.bind (fun node ->
            match EventTargets.asElement target with
            | Some element -> Some element
            | None -> Option.ofObj node.parentElement)
        |> Option.bind (fun element -> element.closest "[data-term-resize]")
        |> Option.map (fun handle -> handle :?> HTMLElement)
    let setTo (wanted: float) = dispatch (Yession.App.PaneSplitMsg wanted)
    let nudge (by: float) = dispatch (Yession.App.PaneNudgedMsg by)

    // The window is measured at install as well, for a page whose model was given no `room`
    // before its first render (the shell harness): the model has a split to draw — and the
    // arrow keys a width to step from — before anybody touches the separator; never a column
    // measured mid-transition (a shut pane is its own 1px left border). On a page that was
    // given one, this measures the same window and changes nothing.
    dispatch (Yession.App.PaneWindowMsg (Split.windowWidth ()))
    Split.kept () |> Option.iter (fun width -> dispatch (Yession.App.PaneKeptMsg width))
    // A window that changed size changed what the two columns share: the model lays the split
    // out again, growing a pane nobody sized and holding one somebody did.
    window.addEventListener ("resize", fun _ -> dispatch (Yession.App.PaneWindowMsg (Split.windowWidth ())))

    document.addEventListener (
        "pointerdown",
        Events.pointer (fun event ->
            match handleUnder event.target with
            | None -> ()
            | Some handle ->
                event.preventDefault ()
                handle.focus ()
                handle.setPointerCapture event.pointerId
                document.documentElement.classList.add "term-resizing"
                // One message a frame, however many moves the pointer reports in it: a drag
                // reports far faster than a screen draws, and each message measures the
                // columns (`Split.widest`) and remembers the width it lands on. The render
                // already draws once a frame (`Render.setState`); this is the measuring and
                // the remembering.
                let pending : float option ref = ref None
                // The pane's edge is on the LEFT of a right-hand column, so its width is the
                // distance from the pointer to the right of the window.
                let move = Events.pointer (fun moving ->
                    let first = pending.Value.IsNone
                    pending.Value <- Some (window.innerWidth - moving.clientX)
                    if first then
                        nextFrame (fun () ->
                            pending.Value |> Option.iter setTo
                            pending.Value <- None))
                let rec finish =
                    fun (_: Event) ->
                        document.documentElement.classList.remove "term-resizing"
                        handle.removeEventListener ("pointermove", move)
                        handle.removeEventListener ("pointerup", finish)
                        handle.removeEventListener ("pointercancel", finish)
                handle.addEventListener ("pointermove", move)
                handle.addEventListener ("pointerup", finish)
                handle.addEventListener ("pointercancel", finish)))

    document.addEventListener (
        "keydown",
        Events.key (fun event ->
            match handleUnder event.target with
            | None -> ()
            | Some _ ->
                // Left GROWS this column, because the column is on the right and its edge is
                // what moves.
                let step = if event.shiftKey then 64.0 else 16.0
                let moved =
                    match event.key with
                    | "ArrowLeft" -> Some (fun () -> nudge step)
                    | "ArrowRight" -> Some (fun () -> nudge -step)
                    // The window is wider than any split, so this asks for the widest there is.
                    | "Home" -> Some (fun () -> setTo (Split.windowWidth ()))
                    | "End" -> Some (fun () -> setTo (float Yession.App.PaneSplit.narrowest))
                    | _ -> None
                match moved with
                | None -> ()
                | Some act ->
                    act ()
                    event.preventDefault ()))
