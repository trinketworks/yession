namespace Yession.App

open Browser.Types
open Fable.BrowserExtras

/// A picture in the conversation, pinched to be looked at closely.
///
/// Two fingers on a picture lift a COPY of it out of the timeline, which stands in its own
/// place so nothing around it shifts. The copy is fixed to the viewport, above everything,
/// because the timeline scrolls and clips: scaled inside it, the picture would be cut off at
/// the chat's edge, which is the one place a reader wants to look past. The copy follows the
/// fingers' spread and midpoint, and on release eases back to its box and goes.
///
/// Presentation, not the model's, as `Glide` is: where two fingers are is a fact about a
/// gesture, and a re-render must not fight it. Delegated on the timeline, like `contentOpen`,
/// because a picture is a pure template.
module PinchZoom =

    /// The most a picture is enlarged: enough to read a screenshot's small print, short of
    /// the blur that says there is nothing more to see.
    let maxScale = 5.

    /// Where a copy stands for a pinch that began with the fingers `startSpread` apart about
    /// `startAt`, and now has them `spread` apart about `at`: its transform, with the origin
    /// at the copy's own top left (`left`, `top`). The point of the picture that was under the
    /// first midpoint stays under the second, so the picture is held by its fingers, not
    /// scaled about a corner. Never smaller than it was laid out: a pinch in only returns it.
    let transform (left: float, top: float) (startSpread: float) (startAt: float * float) (spread: float) (at: float * float) : string =
        let scale = if startSpread <= 0. then 1. else min maxScale (max 1. (spread / startSpread))
        let x0, y0 = startAt
        let x1, y1 = at
        let dx = x1 + scale * (left - x0) - left
        let dy = y1 + scale * (top - y0) - top
        sprintf "translate(%.2fpx, %.2fpx) scale(%.4f)" dx dy scale

    type private Lifted =
        { Copy: HTMLElement
          Left: float
          Top: float
          Spread: float
          At: float * float }

    let mutable private lifted : Lifted option = None

    let private spreadAndMidpoint (touches: Touch[]) : float * (float * float) =
        let a = touches.[0]
        let b = touches.[1]
        let dx, dy = a.clientX - b.clientX, a.clientY - b.clientY
        sqrt (dx * dx + dy * dy), ((a.clientX + b.clientX) / 2., (a.clientY + b.clientY) / 2.)

    let private pictureUnder (target: EventTarget) : HTMLImageElement option =
        EventTargets.asElement target
        |> Option.bind (fun el -> el.closest ("[" + Dom.Hooks.content + "], [data-surface-choice], [" + Dom.Hooks.draftPicture + "]"))
        |> Option.bind (fun link -> link.querySelector "img" |> Option.ofObj)
        |> Option.map (fun img -> img :?> HTMLImageElement)

    let private lift (picture: HTMLImageElement) (spread: float, at: float * float) =
        let r = picture.getBoundingClientRect ()
        let copy = Browser.Dom.document.createElement "img" :?> HTMLImageElement
        copy.src <- picture.currentSrc
        copy.alt <- ""
        copy.setAttribute ("aria-hidden", "true")
        copy.setAttribute ("data-pinch-copy", "")
        let fit = computedProperty picture "object-fit"
        let set name value = setStyleProperty copy name value
        set "position" "fixed"
        set "left" (sprintf "%.2fpx" r.left)
        set "top" (sprintf "%.2fpx" r.top)
        set "width" (sprintf "%.2fpx" r.width)
        set "height" (sprintf "%.2fpx" r.height)
        set "object-fit" fit
        set "transform-origin" "0 0"
        set "z-index" "1000"
        set "pointer-events" "none"
        set "will-change" "transform"
        set "box-shadow" "0 8px 32px rgb(0 0 0 / .5)"
        Browser.Dom.document.body.appendChild copy |> ignore
        lifted <- Some { Copy = copy; Left = r.left; Top = r.top; Spread = spread; At = at }

    let private release (held: Lifted) =
        lifted <- None
        let copy = held.Copy
        let here = styleProperty copy "transform"
        if here = "" || mediaMatches "(prefers-reduced-motion: reduce)" then copy.remove ()
        else
            setStyleProperty copy "transform" "none"
            Elements.playBetween copy here "none" 220. "cubic-bezier(0.2, 0.8, 0.2, 1)" (fun () -> copy.remove ())

    /// A touch began: a second finger on a picture lifts it.
    let started (touch: TouchEvent) =
        if lifted.IsNone && touch.touches.Length = 2 then
            match pictureUnder touch.target with
            | Some picture ->
                touch.preventDefault ()
                lift picture (spreadAndMidpoint touch.touches)
            | None -> ()

    /// The fingers moved: the copy follows them. The page does not scroll under a pinch.
    let moved (touch: TouchEvent) =
        match lifted with
        | Some held when touch.touches.Length = 2 ->
            touch.preventDefault ()
            let spread, at = spreadAndMidpoint touch.touches
            setStyleProperty held.Copy "transform" (transform (held.Left, held.Top) held.Spread held.At spread at)
        | Some _ | None -> ()

    /// A finger left: with fewer than two there is no pinch, and the copy goes home.
    let ended (touch: TouchEvent) =
        match lifted with
        | Some held when touch.touches.Length < 2 ->
            // The browser may take the lifted finger's last move for a press on the link.
            touch.preventDefault ()
            release held
        | Some _ | None -> ()
