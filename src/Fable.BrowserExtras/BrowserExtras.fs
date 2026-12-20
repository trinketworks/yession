namespace Fable.BrowserExtras

// Bindings for the browser's `ResizeObserver`: a callback when an element's BOX changes,
// however it changed — a stylesheet, a parent's layout, a custom property, the window. That
// last clause is the whole reason to want one, because it is exactly the set of changes no
// render loop can see: nothing was dispatched, so nothing re-measured.
//
// Declared here rather than reached for with an `[<Emit>]` at the call site for the reason
// every binding in this repository is: an emit body is inlined into whatever calls it, so it
// is invisible to a reader of that file, unreachable from any other, and — the sharp edge —
// Fable does not treat a change to one as a change to its callers. Editing an emit leaves
// every compiled caller stale, which reads as a test failing for a reason the source does not
// contain. A binding project has none of those problems: it is a module, so it recompiles what
// depends on it.
//
// Only the slice actually used is declared. `ResizeObserverEntry` carries `contentRect`,
// `borderBoxSize` and friends; nothing here reads them, because the callback's value is that
// it FIRED — what the new size is gets measured from the element the same way it is measured
// on any other pass, so a second source for it could only disagree.

open Fable.Core
open Fable.Core.JsInterop
open Browser.Types

[<AllowNullLiteral>]
type ResizeObserver =
    /// Start reporting changes to this element's box. Fires once on `observe` with the
    /// element's current size, which is a feature rather than a quirk: a caller that wants
    /// the size measured is spared arranging the first pass itself.
    abstract observe : element: Element -> unit
    /// Stop reporting changes to one element, leaving the rest observed.
    abstract unobserve : element: Element -> unit
    /// Stop reporting everything. An observer holds a strong reference to what it observes,
    /// so an observer left behind for an element that has gone is a leak — with the callback
    /// still live to fire into whatever closed over it.
    abstract disconnect : unit -> unit

[<AutoOpen>]
module ResizeObserver =

    /// `new ResizeObserver(callback)`. The callback takes the entries and the observer; this
    /// declares neither, because the answer to "which element" is "the one you observed" as
    /// long as one observer watches one element — which is how every caller here uses it, and
    /// a rule the type cannot state but the call site can keep.
    [<Emit("new ResizeObserver($0)")>]
    let create (onResized: unit -> unit) : ResizeObserver = jsNative

    /// Whether this browser has one at all. Universally supported for years, so this is not a
    /// fallback path so much as an honest answer for a headless or synthetic host: a caller
    /// that would otherwise construct `undefined` and fail on the first `observe`.
    [<Emit("typeof ResizeObserver !== 'undefined'")>]
    let isSupported () : bool = jsNative

/// Bindings for the browser's `IntersectionObserver`: told when an element crosses into or out
/// of a scrollport, rather than a scroll handler asking after every frame whether it has.
///
/// It answers a question a scroll handler cannot, which is the reason to want one. A handler
/// only ever hears about MOVEMENT, so a target that was on screen from the first paint and has
/// never been scrolled past is a case it is structurally deaf to; an observer reports the state,
/// and reports it once on `observe` whether or not anything has moved.
///
/// Only the slice used is declared. `IntersectionObserverEntry` carries `intersectionRatio`,
/// `boundingClientRect`, `time` and friends, and the constructor takes `threshold`; none of that
/// is here, because the one question asked of it is whether the target and the root overlap at
/// all. What a caller does with several entries is a test over them, and a test is F# — not a
/// clause smuggled into an emit string where no compiler and no analyzer can read it.
[<AllowNullLiteral>]
type IntersectionObserverEntry =
    /// Whether this target and the root overlap as of this callback. A crossing back OUT is
    /// reported as readily as a crossing in, so a caller that only wants arrivals has to say so.
    abstract isIntersecting : bool

[<AllowNullLiteral>]
type IntersectionObserver =
    /// Start reporting this element's crossings. Fires once immediately with where the element
    /// stands, which is the whole point of the type rather than a quirk of it: something already
    /// on screen is reported as being on screen.
    abstract observe : element: Element -> unit
    /// Stop reporting everything. An observer holds its root and its targets, so one left behind
    /// for an element that has gone is a leak — with the callback still live to fire into
    /// whatever closed over it.
    abstract disconnect : unit -> unit

[<AutoOpen>]
module IntersectionObserver =

    /// `new IntersectionObserver(callback, { root, rootMargin })`. The callback takes the entries
    /// and the observer; this declares only the entries, for the same reason `ResizeObserver`
    /// declares neither — the answer to "which observer" is "the one you made".
    ///
    /// `root` is the scrollport the overlap is measured against, which is the card's own scroller
    /// whenever what scrolls is inside the page rather than the page itself. `rootMargin` grows
    /// that box in CSS margin syntax (`"400px 0px"`), so a target counts as on screen while it is
    /// still that far outside it — which is how a caller asks for what is coming rather than for
    /// what has arrived.
    [<Emit("new IntersectionObserver($0, { root: $1, rootMargin: $2 })")>]
    let create
        (onCrossed: IntersectionObserverEntry[] -> unit)
        (root: Element)
        (rootMargin: string)
        : IntersectionObserver =
        jsNative

/// The slice of the CSSOM the shell writes its layout through, which `Fable.Browser.Dom` does
/// not type: it stops at the DOM, and `element.style` belongs to the CSS bindings this
/// repository does not otherwise need.
///
/// Lengths the stylesheet owns, in both directions. The shell keeps its one layout number —
/// the width of the terminals column — as `--term-w` on the root element rather than in the
/// model, because it is presentation: a Lit re-render must not fight it, and a number of pixels
/// is not a fact about the session. The other direction is the same rule read backwards: what a
/// box is padded by is the stylesheet's to say, and code that measures a box must ask rather
/// than carry its own copy of the number.
[<AutoOpen>]
module Css =

    /// Set a custom property on an element. `value` carries its own unit — `"420px"`, not `420`.
    [<Emit("$0.style.setProperty($1, $2)")>]
    let setStyleProperty (element: Browser.Types.HTMLElement) (name: string) (value: string) : unit =
        jsNative

    /// Read a custom property back off an element's own inline style — what was SET, not what
    /// was computed. Empty when it is not set here, which is the honest answer: a property this
    /// element does not carry is not a number to fall back on.
    [<Emit("$0.style.getPropertyValue($1)")>]
    let styleProperty (element: Browser.Types.HTMLElement) (name: string) : string = jsNative

    /// Read a property as the cascade RESOLVED it — the design token, whichever stylesheet
    /// defined it. The counterpart to the one above: that answers "did anybody set this here",
    /// this answers "what is it".
    ///
    /// `getPropertyValue` is the CSSOM's general accessor, so this reads an ordinary property
    /// (`"padding-left"`, answered in pixels) as readily as a custom one. Both callers here
    /// want the same thing from it — a length the stylesheet decided, that no F# may assume.
    [<Emit("getComputedStyle($0).getPropertyValue($1)")>]
    let computedProperty (element: Browser.Types.HTMLElement) (name: string) : string = jsNative

    /// The colour a field's placeholder is painted in, as the cascade resolved it for the
    /// `::placeholder` pseudo-element.
    [<Emit("getComputedStyle($0, '::placeholder').color")>]
    let placeholderColor (element: Browser.Types.Element) : string = jsNative

/// The CSSOM's side of a `<link rel="stylesheet">`: the sheet it loaded, and the media that
/// sheet answers to.
///
/// Wanted for one difference from the `media` ATTRIBUTE, which `Fable.Browser.Dom` already
/// types. Changing the attribute re-evaluates the sheet asynchronously — measured in Chromium,
/// a box laid out in the same task as the change is laid out WITHOUT the sheet, however hard
/// the caller forces a style recalculation. Changing the sheet's own media list takes effect
/// at once, so code that turns a sheet on and then measures under it has to go this way.
[<AllowNullLiteral>]
type StyleSheetMedia =
    /// The media list as text — `"all"`, `"not all"`. Writable, and a write applies now.
    abstract mediaText : string with get, set

[<AllowNullLiteral>]
type LinkedStyleSheet =
    abstract media : StyleSheetMedia

module StyleSheets =

    /// The sheet a `<link>` loaded, or `null` while it has not — a link's sheet exists only
    /// once its bytes have arrived and parsed, so `null` is "not yet" (or "failed"), and the
    /// link's `load` and `error` events are which.
    [<Emit("$0.sheet")>]
    let ofLink (link: Browser.Types.HTMLLinkElement) : LinkedStyleSheet = jsNative

/// One face out of `document.fonts`. Nothing about it is read: what a caller wants from a
/// load is that it has HAPPENED.
type FontFace = interface end

/// `document.fonts` — the page's font loading, which `Fable.Browser.Dom` does not type.
///
/// A web font is fetched when something first renders in it, not when its `@font-face` is
/// parsed. So until then text measured in that family is measured in its FALLBACK, and code
/// that sizes anything off a measurement has to ask for the face first.
module Fonts =

    /// `document.fonts.load(font)`: fetch every face the CSS `font` shorthand names — a size
    /// and a family list, `"15px 'Monaspace Neon', monospace"` — and resolve once they have
    /// arrived, with the faces that matched (none, when nothing in the list is a web font).
    /// Rejects only on a shorthand that does not parse.
    [<Emit("document.fonts.load($0)")>]
    let load (font: string) : JS.Promise<FontFace array> = jsNative

/// Scrolling something into view, where the ALIGNMENT matters.
///
/// `Browser.Dom`'s `scrollIntoView ()` takes no options and therefore always aligns to the
/// start of the scrollport. That is the wrong end whenever the scrollport pins anything at
/// its top: the thing scrolled to arrives underneath it.
[<AutoOpen>]
module Scrolling =

    /// Scroll an element to the MIDDLE of its scrollport.
    ///
    /// Two reasons over the top: what is pinned at the top of a scrollport covers whatever
    /// aligns there — the timeline pins the author line, so a jump landed its target under
    /// the very line saying who was speaking — and a moment somebody has come back to is
    /// worth showing with the moments around it, which is most of why they came back.
    [<Emit("$0.scrollIntoView({ block: 'center' })")>]
    let scrollIntoMiddle (element: Browser.Types.HTMLElement) : unit = jsNative

    /// `scrollTo({ top, behavior: 'smooth' })`: a scroll the browser animates, in flight
    /// until it arrives or something takes it away.
    [<Emit("$0.scrollTo({ top: $1, behavior: 'smooth' })")>]
    let smoothlyTo (element: Browser.Types.Element) (top: float) : unit = jsNative

    /// `scrollIntoView({ block })`: `start`, `center`, `end` or `nearest`.
    [<Emit("$0.scrollIntoView({ block: $1 })")>]
    let intoView (element: Browser.Types.Element) (block: string) : unit = jsNative

    /// Scroll an element to its own bottom, animated. The caller decides WHETHER to animate
    /// (`mediaMatches "(prefers-reduced-motion: reduce)"`, in `Media` above) — this only
    /// knows how to ask for the moving form, same as `scrollIntoMiddle` only knows the
    /// centred one.
    [<Emit("(function (el) { el.scrollTo({ top: el.scrollHeight, behavior: 'smooth' }) })($0)")>]
    let scrollToBottomSmooth (element: Browser.Types.HTMLElement) : unit = jsNative

    /// Every write to an element's scroll from now on, said to `note`: `scrollTop` set, or
    /// `scrollTo`, `scroll` or `scrollBy` called, on THIS element, with the value, where the
    /// scroll stood, and the three frames of the page's code under the write. A write to the
    /// scroll ends a smooth scroll the browser has in flight, so this is the list of everything
    /// that could have taken one away. On the element itself, not the prototype, so nothing else
    /// on the page pays for it.
    [<Emit("""(function (el, note) {
      const top = Object.getOwnPropertyDescriptor(Element.prototype, 'scrollTop');
      const by = () => (new Error().stack || '').split('\n').slice(3, 6).map(s => s.trim()).join(' < ');
      Object.defineProperty(el, 'scrollTop', {
        configurable: true,
        get() { return top.get.call(this); },
        set(v) { note('scrollTop = ' + v + ' with the scroll at ' + top.get.call(this) + ', ' + by()); top.set.call(this, v); }
      });
      for (const name of ['scrollTo', 'scroll', 'scrollBy']) {
        const own = Element.prototype[name];
        el[name] = function (...args) { note(name + '(' + JSON.stringify(args) + ') with the scroll at ' + top.get.call(this) + ', ' + by()); return own.apply(this, args); };
      }
    })($0, $1)""")>]
    let noteWrites (element: Browser.Types.Element) (note: string -> unit) : unit = jsNative

    /// `element.focus({ preventScroll: true })`: move focus without the browser's own
    /// scroll-into-view. Plain `focus()` drags the nearest scrollport to wherever the
    /// element sits — right for a control the reader needs to SEE, wrong for one that is
    /// chrome at a fixed corner (a face's own back/forward pivot): bringing a corner
    /// control on screen by scrolling a whole pane to it undoes whatever scroll position
    /// the pane opened to, or a reveal just set.
    [<Emit("$0.focus({ preventScroll: true })")>]
    let focusPreventScroll (element: Browser.Types.HTMLElement) : unit = jsNative

/// What a key event is, beyond the keystroke: whether an IME was mid-composition when it
/// arrived.
///
/// `Fable.Browser.Dom`'s `KeyboardEvent` stops at the key and the modifiers, so this is the
/// one part of the event a handler cannot ask about — and it is the part that decides whether
/// an Enter is a person committing a candidate word or a person finishing a line.
[<AutoOpen>]
module KeyboardComposition =

    /// Whether this key event was dispatched while an input method editor was composing. True
    /// for every keystroke a candidate word is being assembled from, INCLUDING the Enter that
    /// accepts one — which is why a binding that acts on Enter has to ask.
    [<Emit("$0.isComposing")>]
    let isComposing (event: Browser.Types.KeyboardEvent) : bool = jsNative

    /// The same question of an `input` event (an `InputEvent`, which `Fable.Browser.Event` does
    /// not declare): true while what the field holds is a candidate word the IME has not
    /// committed — text a reader of the field must leave alone until `compositionend`.
    [<Emit("$0.isComposing")>]
    let isComposingInput (event: Browser.Types.Event) : bool = jsNative

/// Asking the browser what the STYLESHEET thinks, rather than deciding it again in F#.
///
/// A layout that changes at a breakpoint has two readers — the stylesheet, and whatever
/// script has to behave differently on each side of it — and the one thing they must never do
/// is each decide for themselves. A script comparing `innerWidth` to 768 is a second
/// definition of the breakpoint that disagrees with the first whenever a scrollbar, a zoom or
/// a rounded viewport gets between them.
[<AutoOpen>]
module Media =

    /// Whether a media query matches right now. The query is the stylesheet's own, passed in
    /// by the caller that shares a breakpoint with it.
    [<Emit("window.matchMedia($0).matches")>]
    let mediaMatches (query: string) : bool = jsNative

    /// What a media query's `change` event carries: whether it matches now.
    type MediaChange =
        abstract matches : bool

    /// A media query, kept so its changes can be heard rather than polled.
    type MediaQueryList =
        abstract matches : bool
        abstract addEventListener : eventType: string * listener: (MediaChange -> unit) -> unit

    [<Emit("window.matchMedia($0)")>]
    let mediaQuery (query: string) : MediaQueryList = jsNative

/// The View Transitions API: the browser snapshots the page, runs an update, snapshots it
/// again, and animates between the two — an element named the same in both (`view-transition-
/// name`) moves from where it was to where it is. Declared as the one call this repository
/// makes, and whether the browser has it, which a caller asks first: where it is missing the
/// update simply runs.
module ViewTransition =

    /// Whether this browser can run a view transition.
    [<Emit("typeof document !== 'undefined' && typeof document.startViewTransition === 'function'")>]
    let supported () : bool = jsNative

    /// Run `update` inside a view transition. The promise it returns says when the new state
    /// is on the page, which is when the browser takes its second snapshot.
    [<Emit("document.startViewTransition($0)")>]
    let start (update: unit -> JS.Promise<unit>) : unit = jsNative

/// The one write this repository makes to the system clipboard.
///
/// `Fable.Browser.Dom`'s `Navigator` stops at the navigator's older surface, and the async
/// clipboard is not on it. Only the write is declared, because only the write is made: reading
/// somebody's clipboard is a permission prompt this product has no reason to raise.
///
/// Asking whether there IS a clipboard is half the binding, and the half no caller may skip.
/// The API is absent outside a secure context — most commonly a session reached over plain
/// HTTP at a LAN address — and reaching through an absent `navigator.clipboard` throws where a
/// refusal would have rejected, which is a fault no handler on the promise can see.
[<AutoOpen>]
module Clipboard =

    /// Whether this context has a clipboard at all.
    [<Emit("!!navigator.clipboard")>]
    let hasClipboard () : bool = jsNative

    /// `navigator.clipboard.writeText`: resolved once the write has happened, rejected when
    /// the browser refused it — a denied permission, a page that was not the foreground one.
    [<Emit("navigator.clipboard.writeText($0)")>]
    let writeClipboardText (text: string) : JS.Promise<unit> = jsNative

/// `URL.createObjectURL` and its revoke: a `blob:` address over an in-memory `Blob`, which
/// the browser fetches like any other address until the address is revoked. `Fable.Browser.Dom`
/// stops short of `URL`; the upstream binding is `Fable.Browser.Url`, a package this
/// repository does not otherwise need, and two static members are not worth the NuGet closure
/// moving for.
///
/// Revoke is the caller's: a Blob lives as long as an address to it does, so a page that
/// mints one per mount and never revokes leaks one per mount.
module ObjectUrls =

    [<Emit("URL.createObjectURL($0)")>]
    let create (blob: Blob) : string = jsNative

    [<Emit("URL.revokeObjectURL($0)")>]
    let revoke (url: string) : unit = jsNative

/// The files an event carries — a file input's choice, a paste, a drop — as an array, empty
/// where it carries none. `Fable.Browser.Dom` types neither `clipboardData` nor `dataTransfer`,
/// and a `FileList` is not an array; each is read and converted once, here.
module CarriedFiles =

    [<Emit("Array.from($0.files || [])")>]
    let ofInput (input: HTMLInputElement) : File array = jsNative

    [<Emit("(function (e) { return Array.from((e.clipboardData && e.clipboardData.files) || []); })($0)")>]
    let ofPaste (e: Event) : File array = jsNative

    [<Emit("(function (e) { return Array.from((e.dataTransfer && e.dataTransfer.files) || []); })($0)")>]
    let ofDrop (e: Event) : File array = jsNative

    /// Whether a drag carries files — what `dragover` must cancel for, so that a drop of them
    /// lands here rather than the browser navigating to the first one. Asked of the types,
    /// because a drag's files are not readable until it is dropped.
    [<Emit("(function (e) { return !!(e.dataTransfer && Array.from(e.dataTransfer.types).includes('Files')); })($0)")>]
    let inDrag (e: Event) : bool = jsNative

    /// Whether a `dragleave` left the element it is heard on, rather than moving between
    /// that element's children (it fires for each). Out of the window, there is nothing it went into.
    [<Emit("(function (e) { return !(e.relatedTarget && e.currentTarget.contains(e.relatedTarget)); })($0)")>]
    let leftOut (e: Event) : bool = jsNative

/// A `PUT` that says how much of its body has gone — which `fetch` cannot, and which is the
/// only progress a person waiting on a large file has. Exactly one of `answered` (a status and
/// the response's text) or `unanswered` (why there was none) is called, unless the returned
/// abort is called first, which cancels it and then reports it unanswered.
module Requests =

    [<Emit("new XMLHttpRequest()")>]
    let private create () : obj = jsNative

    let put
        (url: string)
        (headers: (string * string) list)
        (body: Blob)
        (sent: float -> unit)
        (answered: int -> string -> unit)
        (unanswered: string -> unit)
        : unit -> unit =
        let request = create ()
        request?``open`` ("PUT", url)
        for name, value in headers do
            request?setRequestHeader (name, value)
        request?upload?onprogress <- fun (e: obj) -> sent (e?loaded : float)
        request?onload <- fun (_: obj) -> answered (request?status : int) (request?responseText : string)
        request?onerror <- fun (_: obj) -> unanswered "the session could not be reached"
        request?onabort <- fun (_: obj) -> unanswered "the send was cut short"
        request?send body
        fun () -> request?abort ()

/// What `Fable.Browser.Dom` leaves off `Node`.
module Nodes =

    /// Whether a node is still in the document. A node replaced by a render is detached, and
    /// measuring a detached node's box says nothing.
    [<Emit("$0.isConnected")>]
    let isConnected (node: Node) : bool = jsNative

/// What `Fable.Browser.Dom` leaves off `Element`.
module Elements =

    /// Empty an element of its children, in the one call the browser does it in:
    /// `replaceChildren()` with NO arguments, which the upstream bindings do not type at all —
    /// not the replacing form either, so there is nothing here to narrow.
    ///
    /// The alternative is a loop removing the last child until there is none, which reaches the
    /// same end state through one mutation per child — every one of them a chance for anything
    /// watching the tree to observe a half-emptied element. That the browser can be told to
    /// empty it once is the whole reason to bind this rather than write the loop.
    [<Emit("$0.replaceChildren()")>]
    let clearChildren (element: Element) : unit = jsNative

    /// Play an element in from somewhere else: from `transform` to where it is laid out, over
    /// `duration` milliseconds on `easing`. The Web Animations `animate`, narrowed to the one
    /// shape a FLIP needs — two keyframes of `transform`, the second none — so it runs on the
    /// compositor and leaves nothing behind once it ends.
    [<Emit("$0.animate([{ transform: $1 }, { transform: 'none' }], { duration: $2, easing: $3 })")>]
    let playFrom (element: Element) (transform: string) (duration: float) (easing: string) : unit = jsNative

    /// Play an element between two transforms and call `finished` when it ends or is cancelled.
    /// `playFrom`'s animation with an end the caller names, for a copy that is taken down
    /// once it has arrived.
    [<Emit("(function (element, from, target, duration, easing, finished) { const a = element.animate([{ transform: from }, { transform: target }], { duration: duration, easing: easing }); a.onfinish = finished; a.oncancel = finished })($0, $1, $2, $3, $4, $5)")>]
    let playBetween (element: Element) (from: string) (target: string) (duration: float) (easing: string) (finished: unit -> unit) : unit = jsNative

    /// Run `work` once the current task has finished but before the browser paints: the
    /// moment a renderer that builds its DOM off-document (Lit clones a template into a
    /// fragment, and only then inserts it) has put it on the page, and nothing has been drawn.
    [<Emit("queueMicrotask($0)")>]
    let afterInsertion (work: unit -> unit) : unit = jsNative

/// What `Fable.Browser.Dom` leaves off: `<template>`, the one parser whose scripts never run.
module Templates =

    /// Markup parsed inert, and its first element adopted into this document; `None` when it
    /// holds no element. A template's content takes any element, so a `<tr>` is parsed as a
    /// row rather than dropped as a stray cell outside a table. A `<script>` in it is marked
    /// as already started, so it does not run there or once the node is placed, which a
    /// `createContextualFragment` does not promise: that one runs it.
    [<Emit("(function (markup) { const template = document.createElement('template'); template.innerHTML = markup; const first = template.content.firstElementChild; return first ? document.adoptNode(first) : undefined })($0)")>]
    let firstElement (markup: string) : Element option = jsNative

/// What `Fable.Browser.Dom` leaves off: the event a Content-Security-Policy raises when it
/// refuses something.
module PolicyViolations =

    /// Hear every refusal from now on, as `<directive> <what was refused>`. On the document,
    /// where the event arrives whichever element caused it.
    [<Emit("(function (heard) { document.addEventListener('securitypolicyviolation', function (event) { heard(event.violatedDirective + ' ' + event.blockedURI) }) })($0)")>]
    let listen (heard: string -> unit) : unit = jsNative

/// Resolving one address against another: what the `URL` constructor is for, and what string
/// concatenation cannot be made to do. A reference may be absolute, rooted at the origin, or
/// relative to the base's DIRECTORY, and which of those it is decides how much of the base
/// survives — a question with an answer in the URL standard and no answer in an `if`.
///
/// `Fable.Browser.Dom` stops short of `URL`; `ObjectUrls` above is the other half of that same
/// absence, and says why the upstream package is not worth the closure moving for.
module Urls =

    /// `relative`, resolved against `baseAddress`, as an absolute address.
    ///
    /// The base is a parameter because WHICH base an address resolves against is a decision
    /// about the document, not a fact about resolution: a page may resolve against its own
    /// location, against a `<base href>` its shell declared, or against an address it was
    /// handed. A binding that reached for one of those itself would be answering a question it
    /// was not asked, in the one place no test can see the answer.
    [<Emit("new URL($0, $1).href")>]
    let resolve (relative: string) (baseAddress: string) : string = jsNative

    /// The path of an absolute address — everything after the authority, before any query or
    /// fragment.
    ///
    /// Absolute, and no base, because that is the question: a caller with a relative address
    /// wants `resolve` first, and one that has an absolute one has already decided what it is
    /// relative to. THROWS on an address `URL` cannot parse, which is what makes it a fact
    /// rather than a guess — a parser that answered `""` for a string that is not an address
    /// would hand a router something it would route.
    [<Emit("new URL($0).pathname")>]
    let pathname (address: string) : string = jsNative

    /// The origin of an absolute address — scheme, host and port, as the URL standard
    /// serializes them. Absolute, and THROWS on what `URL` cannot parse, for the reasons
    /// `pathname` gives.
    [<Emit("new URL($0).origin")>]
    let origin (address: string) : string = jsNative

/// One end of a `MessageChannel`.
[<AllowNullLiteral>]
type MessagePort =
    abstract onmessage : (MessageEvent -> unit) with get, set
    /// Post a message to the other end. Typed as the one message this repository posts: a
    /// tick, whose arrival is the point and whose value nobody reads.
    abstract postMessage : tick: int -> unit

/// A `MessageChannel`: two ports, and a message posted on one arrives on the other as a
/// TASK — a turn of the event loop the page may paint in, which is the one thing a
/// microtask cannot give. `Fable.Browser.Dom` stops at the DOM; the channel is in the
/// workers' bindings this repository does not otherwise need.
[<AllowNullLiteral>]
type MessageChannel =
    abstract port1 : MessagePort
    abstract port2 : MessagePort

module MessageChannel =

    [<Emit("new MessageChannel()")>]
    let create () : MessageChannel = jsNative

/// The browser's own Server-Sent Events client: a GET held open, its answer arriving as frames
/// for as long as it lives, reconnected by the browser itself when it drops and carrying the
/// page's cookies the way any same-origin request does. `Fable.Browser.Dom` stops at the DOM;
/// `EventSource` belongs to the HTML bindings this repository does not otherwise need.
///
/// Only the slice a reader of a stream uses is declared. `onopen` and `readyState` describe the
/// state of the connection, which nothing here acts on: the browser's own reconnection IS the
/// recovery story, so a handler layered over it could only duplicate what it does or race it.
/// `onerror` is the one exception, and it is not about recovery: a reader that opened a stream
/// for a NEW view is owed its first frame, and an error before that frame is the only moment
/// it can tell "this view never arrived" from an ordinary drop the browser will mend.
[<AllowNullLiteral>]
type EventSource =
    /// Called once per frame whose producer named no event type — which is every frame this
    /// repository's routes send. Settable rather than a `subscribe`, because that is the shape
    /// the API has: one handler, replaced by assigning another.
    abstract onmessage : (MessageEvent -> unit) with get, set
    /// Called when the connection fails or drops. The browser goes on to reconnect by itself
    /// (unless the failure was fatal), so this reports; it does not decide anything.
    abstract onerror : (Event -> unit) with get, set
    /// Stop the connection, and stop the browser reopening it. A stream nobody closes lives as
    /// long as its document does, so whether this is called says something about the caller's
    /// lifetime rather than about the stream.
    abstract close : unit -> unit

module EventSource =

    /// `new EventSource(url)`. The connection is opened by the construction, not by a later
    /// call, so a caller with nowhere to put the frames yet is a caller that should not have
    /// made one yet.
    [<Emit("new EventSource($0)")>]
    let create (url: string) : EventSource = jsNative

/// The slice of the Cache API this repository uses. `Fable.Browser.Dom` types none of it — it
/// stops at the DOM — and no `Fable.Browser.*` package types it either.
///
/// Two readers, with two shapes of answer. The page keeps answers it BUILT (`KeptResponse`)
/// and reads them back as text (`CachedResponse`); the service worker keeps what came off the
/// network and hands it back to the browser untouched, so its members take and give
/// `Fable.Fetch`'s own `Response` (`ServiceWorkerScope.fs` is the rest of its side).
[<AutoOpen>]
module CacheStorage =

    /// One kept `Response`, as much of one as this repository ever reads.
    ///
    /// Nullable because a MISS is exactly that: `cache.match` answers with nothing for an
    /// address the store never held, and that is an answer rather than a fault.
    [<AllowNullLiteral>]
    type CachedResponse =
        /// The stored body, decoded as text.
        abstract text : unit -> JS.Promise<string>

    /// One request a store kept an answer for. Its address is the whole of what a reader here
    /// asks of it — the store is a bag of addresses, and what was kept AT one is read through
    /// `cacheMatch` below.
    [<AllowNullLiteral>]
    type CachedRequest =
        abstract url : string

    /// A response built HERE to be kept — never the one that came off the network, because a
    /// response carrying `redirected = true` is a known trap in the Cache API, and re-wrapping
    /// also keeps the store free of anything about how its bytes were obtained. Opaque: a
    /// caller builds one and hands it straight to `put`, and reads it back as a
    /// `CachedResponse` above.
    [<AllowNullLiteral>]
    type KeptResponse =
        interface
        end

    /// `headers` as name/value pairs, which Fable compiles to two-element arrays — one of the
    /// shapes `HeadersInit` takes.
    [<Emit("new Response($0, { headers: $1 })")>]
    let private responseCarrying (body: string) (headers: (string * string) array) : KeptResponse = jsNative

    /// `body`, as a response to keep, carrying `headers` — which the Cache API round-trips
    /// for nothing, and is where a caller puts what the bytes alone cannot say.
    let keptResponse (body: string) (headers: (string * string) list) : KeptResponse =
        responseCarrying body (Array.ofList headers)

    /// One named store.
    ///
    /// This used to be `obj`, on the grounds that nothing ever asked a `Cache` anything but
    /// `match`. The browser client's kept history asks it four things, so it is a type now,
    /// and what a reader must know about each is written where the member is rather than at
    /// whichever call site learned it.
    [<AllowNullLiteral>]
    type Cache =

        /// Every address this store holds an answer for.
        ///
        /// In INSERTION order, which is not log order: `put` of an address already kept
        /// deletes the entry and appends the new one, so an answer two tabs both fetched moves
        /// to the end. A caller that needs an order sorts by what the answers hold.
        abstract keys : unit -> JS.Promise<CachedRequest array>

        /// Keep `response` as the answer for `url`, replacing whatever was there.
        abstract put : url: string * response: KeptResponse -> JS.Promise<unit>

        /// Keep a response that came off the NETWORK as the answer for `request`, replacing
        /// whatever was there — the service worker's write, which keeps what the server said
        /// rather than building an answer of its own. `Fable.Fetch`'s own request and response,
        /// so what a worker fetched goes straight in.
        [<Emit("$0.put($1, $2)")>]
        abstract keep : request: Fetch.Types.RequestInfo * response: Fetch.Types.Response -> JS.Promise<unit>

        /// Drop the answer kept for `url`, answering whether there was one.
        [<Emit("$0.delete($1)")>]
        abstract drop : url: string -> JS.Promise<bool>

    /// The page's named stores.
    [<AllowNullLiteral>]
    type Stores =

        /// The store called `name`, made if this page has none by that name.
        [<Emit("$0.open($1)")>]
        abstract openStore : name: string -> JS.Promise<Cache>

        /// The names of every store this page holds.
        [<Emit("$0.keys()")>]
        abstract names : unit -> JS.Promise<string array>

        /// Drop the store called `name`, answering whether there was one.
        [<Emit("$0.delete($1)")>]
        abstract drop : name: string -> JS.Promise<bool>

        /// The answer ANY store holds for `request`, or nothing — a miss resolves `undefined`,
        /// which is an answer rather than a fault.
        [<Emit("$0.match($1)")>]
        abstract lookup : request: Fetch.Types.RequestInfo -> JS.Promise<Fetch.Types.Response option>

    /// The page's stores, or nothing where this page has none: a document served insecurely
    /// has no `caches` at all, and reading the property would throw rather than answer.
    /// `globalThis` rather than `window`, because a bundle that also evaluates where there is
    /// no window must be able to ASK without the asking being the thing that fails.
    [<Emit("(typeof globalThis !== 'undefined' && globalThis.caches) ? globalThis.caches : undefined")>]
    let caches () : Stores option = jsNative

    /// Whether this document is a secure context — the condition every storage API here is
    /// gated on, asked the same defensive way for the same reason.
    [<Emit("(typeof globalThis !== 'undefined' && globalThis.isSecureContext === true)")>]
    let isSecureContext () : bool = jsNative

    /// `cache.match(url)` — the answer kept for one address, or null.
    [<Emit("$0.match($1)")>]
    let cacheMatch (cache: Cache) (url: string) : JS.Promise<CachedResponse> = jsNative

    /// One header off a kept response, or null when the stored response carries none — which
    /// is a store outliving the build that filled it, not an error.
    [<Emit("$0.headers.get($1)")>]
    let cachedHeader (response: CachedResponse) (name: string) : string = jsNative

/// The Storage Standard's `navigator.storage`, which no `Fable.Browser.*` package types:
/// `Fable.Browser.Navigator` carries `navigator` itself, and stops at a `// TODO: abstract
/// storage: StorageManager` — so the one member this repository asks for is declared here,
/// which is what this project is for.
///
/// Only `persist` is declared. `estimate`, `persisted` and the origin's file system are the
/// rest of the interface, and none of them is a question this client acts on: what it would
/// do differently knowing its store is kept, or how much room is left, is nothing.
[<AllowNullLiteral>]
type StorageManager =

    /// Ask for this origin's storage to be KEPT — not evicted when the browser is reclaiming
    /// room. A request rather than a guarantee: granted for an engaged site on Chrome,
    /// essentially only for an installed app on Safari, and the promise says which it was.
    /// A refusal is an ordinary answer, not a fault.
    abstract persist : unit -> JS.Promise<bool>

module PersistentStorage =

    /// The page's storage manager, or nothing where there is none to ask.
    ///
    /// Nothing covers two contexts and deliberately does not distinguish them, because a
    /// caller can do the same thing about either: a document served insecurely has no
    /// `navigator.storage` at all, and a browser old enough to carry one without `persist`
    /// cannot be asked — reaching through either would throw where a refusal would have
    /// answered false. `globalThis` rather than `window`, for the reason `caches` above gives:
    /// a bundle that also evaluates where there is no window must be able to ASK without the
    /// asking being the thing that fails.
    [<Emit("(typeof globalThis !== 'undefined' && globalThis.navigator && globalThis.navigator.storage && globalThis.navigator.storage.persist) ? globalThis.navigator.storage : undefined")>]
    let storage () : StorageManager option = jsNative

/// The page's errors that nothing handled, as far as anything here hears them.
[<RequireQualifiedAccess>]
module Unhandled =
    /// Hear every error this page did not handle, as `heard (name, message, stack)`: a throw
    /// nothing caught (`error`) and a rejection nobody waited on (`unhandledrejection`). Nothing
    /// is caught by this: the browser still reports each one to the console, and whatever the
    /// error stopped stays stopped. It is heard so the page can say it. A rejection with no
    /// error in it is named `Rejected`, with what was rejected as its message.
    [<Emit("""(function (heard) {
        const describe = (thrown) => {
          if (thrown !== null && typeof thrown === 'object' && 'message' in thrown)
            return [String(thrown.name || 'Error'), String(thrown.message || ''), String(thrown.stack || '')]
          return ['Rejected', String(thrown), '']
        }
        addEventListener('error', (event) =>
          heard(event.error != null ? describe(event.error) : ['Error', String(event.message || ''), '']))
        addEventListener('unhandledrejection', (event) => heard(describe(event.reason)))
      })($0)""")>]
    let hear (heard: string * string * string -> unit) : unit = jsNative

/// The origin's IndexedDB, as far as anything here reads it.
[<RequireQualifiedAccess>]
module IndexedDb =
    /// The names of the databases this origin holds.
    [<Emit("indexedDB.databases().then(held => held.map(database => database.name))")>]
    let names () : JS.Promise<string array> = jsNative

/// One of the page's running animations; nothing here reads it but to wait on it.
type RunningAnimation =
    interface end

/// The page's running animations, as far as a test waits on them.
[<RequireQualifiedAccess>]
module Animations =
    /// Every animation on the document that will finish — one with a finite iteration count.
    [<Emit("document.getAnimations().filter(running => running.effect && running.effect.getComputedTiming().iterations !== Infinity)")>]
    let finite () : RunningAnimation array = jsNative

    /// The animations one element is running itself.
    [<Emit("$0.getAnimations()")>]
    let on (element: Browser.Types.Element) : RunningAnimation array = jsNative

    /// The animations an element and everything under it are running.
    [<Emit("$0.getAnimations({ subtree: true })")>]
    let under (element: Browser.Types.Element) : RunningAnimation array = jsNative

    /// How long one iteration of the animation lasts, in milliseconds.
    [<Emit("$0.effect.getComputedTiming().duration")>]
    let duration (animation: RunningAnimation) : float = jsNative

    /// Pause the animation and stand it at this many milliseconds in.
    [<Emit("(function (animation, at) { animation.pause(); animation.currentTime = at })($0, $1)")>]
    let pauseAt (animation: RunningAnimation) (at: float) : unit = jsNative

    /// The CSS animation's name, as its `@keyframes` were named; empty for one that is not a
    /// CSS animation.
    [<Emit("($0.animationName ?? '')")>]
    let name (animation: RunningAnimation) : string = jsNative

    /// Settles when the animation finishes, or is cancelled.
    [<Emit("$0.finished.then(() => undefined, () => undefined)")>]
    let whenFinished (animation: RunningAnimation) : JS.Promise<unit> = jsNative

/// A CSS transition still running, as much of it as says what moved.
type RunningTransition =
    /// What is transitioning.
    abstract target : Browser.Types.Element
    /// The property it transitions, as the stylesheet named it.
    abstract transitionProperty : string

[<RequireQualifiedAccess>]
module Transitions =
    /// Every CSS transition on the document that has not finished.
    [<Emit("document.getAnimations().filter(running => running instanceof CSSTransition && running.playState !== 'finished').map(running => ({ target: running.effect.target, transitionProperty: running.transitionProperty }))")>]
    let unfinished () : RunningTransition array = jsNative

/// The box a run of characters inside one text node is drawn in.
[<RequireQualifiedAccess>]
module TextRange =
    [<Emit("(function (text, start, finish) { const range = document.createRange(); range.setStart(text, start); range.setEnd(text, finish); return range.getBoundingClientRect() })($0, $1, $2)")>]
    let boxOf (text: Browser.Types.Node) (start: int) (finish: int) : Browser.Types.ClientRect = jsNative

/// The slice of an SVG element's geometry a measurement reads.
[<RequireQualifiedAccess>]
module Svg =
    /// The bounding box of an SVG element's own geometry, in its user units.
    type Bounds =
        abstract x : float
        abstract y : float
        abstract width : float
        abstract height : float

    [<Emit("$0.getBBox()")>]
    let bounds (element: Browser.Types.Element) : Bounds = jsNative

    /// The width of an `<svg>`'s `viewBox`, in its user units.
    [<Emit("$0.viewBox.baseVal.width")>]
    let viewBoxWidth (svg: Browser.Types.Element) : float = jsNative

/// The visual viewport, as far as a measurement reads it.
[<RequireQualifiedAccess>]
module Viewport =
    /// The visual viewport's height, which a soft keyboard shortens; the inner height where
    /// there is no visual viewport to ask.
    [<Emit("(globalThis.visualViewport ? globalThis.visualViewport.height : globalThis.innerHeight)")>]
    let visualHeight () : float = jsNative

    /// How far the visual viewport is scrolled down the layout viewport; 0 where there is no
    /// visual viewport to ask.
    [<Emit("(globalThis.visualViewport ? globalThis.visualViewport.offsetTop : 0)")>]
    let visualOffsetTop () : float = jsNative

    /// How far the visual viewport is pinch-zoomed; 1 where there is no visual viewport to ask.
    [<Emit("(globalThis.visualViewport ? globalThis.visualViewport.scale : 1)")>]
    let visualScale () : float = jsNative

    /// Call `changed` whenever the visual viewport resizes or pans; nothing where there is no
    /// visual viewport, since then nothing about it can change.
    [<Emit("(function (changed) { const v = globalThis.visualViewport; if (v) { v.addEventListener('resize', changed); v.addEventListener('scroll', changed) } })($0)")>]
    let onVisualChange (changed: unit -> unit) : unit = jsNative

/// The document's selection, as far as a measurement reads it.
[<RequireQualifiedAccess>]
module Selection =
    /// What the selection holds, as text; empty when nothing is selected.
    [<Emit("String(globalThis.getSelection ? globalThis.getSelection() : '')")>]
    let text () : string = jsNative

/// The errors the browser's own APIs raise, as far as anything here tells them apart.
[<RequireQualifiedAccess>]
module DomException =
    /// The name of `error` when it is a `DOMException` (`UnknownError`, `QuotaExceededError`,
    /// …), which is how IndexedDB and the Cache API say what went wrong; `None` for anything
    /// else, and wherever there is no `DOMException` to ask about.
    [<Emit("(function (error) { return typeof DOMException !== 'undefined' && error instanceof DOMException ? error.name : undefined })($0)")>]
    let name (error: exn) : string option = jsNative

/// The browser's own timeline of what a page says about itself (User Timing): where a mark or
/// a measure written here shows in the Performance panel beside the browser's own entries.
/// Every time is in milliseconds since the navigation began, the clock `now` reads.
[<RequireQualifiedAccess>]
module UserTiming =
    [<Emit("performance.now()")>]
    let now () : float = jsNative

    /// A named moment, at `at`.
    [<Emit("performance.mark($0, { startTime: $1 })")>]
    let mark (name: string) (at: float) : unit = jsNative

    /// A named span, from `start` to `finish`.
    [<Emit("performance.measure($0, { start: $1, end: $2 })")>]
    let measure (name: string) (start: float) (finish: float) : unit = jsNative

    /// When the first byte of this document arrived, as the browser timed the navigation;
    /// nothing where the browser keeps no entry for it.
    [<Emit("(function () { const entry = performance.getEntriesByType('navigation')[0]; return entry ? entry.responseStart : undefined })()")>]
    let responseStart () : float option = jsNative

    /// The name of every mark whose name begins with `prefix`, in the order they stand on
    /// the timeline.
    [<Emit("performance.getEntriesByType('mark').filter(function (entry) { return entry.name.startsWith($0) }).map(function (entry) { return entry.name })")>]
    let marksUnder (prefix: string) : string array = jsNative

    /// The name of every measure on the timeline.
    [<Emit("performance.getEntriesByType('measure').map(function (entry) { return entry.name })")>]
    let measures () : string array = jsNative

/// A last word to this page's own server, which the browser sends although the page may be
/// on its way out (`navigator.sendBeacon`): a POST carrying the page's cookies, whose answer
/// nobody reads.
[<RequireQualifiedAccess>]
module Beacon =
    /// Queue `body` for `url`. False where the browser would not take it.
    [<Emit("navigator.sendBeacon($0, $1)")>]
    let send (url: string) (body: string) : bool = jsNative
