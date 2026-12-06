namespace Yession.App

open Browser.Types
open Fable.BrowserExtras

/// The picture in the pane, looked at closely and left where the reader put it.
///
/// Unlike `PinchZoom`, which lifts a copy out of the conversation and lets it fall back, this
/// view HOLDS: the pane is the place to study a picture, so the zoom and the pan stay until
/// another picture loads. It opens at fit. A pinch, the wheel or the slider zooms; a finger or
/// the mouse drags it about once it is larger than its box.
///
/// Presentation, not the model's, as `PinchZoom` is: where the reader has looked is a fact
/// about a gesture, and a re-render must not fight it. The view is one transform on the
/// picture, kept in this module because there is one pane picture at a time.
module PaneZoom =

    /// The most the picture is enlarged, and the slider's far end.
    let maxScale = 8.

    /// A view: how much the picture is enlarged, and where its centre has moved from the box's
    /// centre, in pixels.
    type View = { Scale: float; X: float; Y: float }

    let fit = { Scale = 1.; X = 0.; Y = 0. }

    /// The view after `factor` more enlargement about the point (`px`, `py`), measured from the
    /// box's centre: the point of the picture under it stays under it. Never smaller than fit,
    /// never past `maxScale`. The pan is held so the picture never leaves its box: at most
    /// half the enlargement of the picture (`width`, `height`) off centre.
    let zoomAbout (width: float, height: float) (view: View) (factor: float) (px: float, py: float) : View =
        let scale = min maxScale (max 1. (view.Scale * factor))
        let ratio = scale / view.Scale
        let reach size = (scale - 1.) * size / 2.
        let hold size at = max (-(reach size)) (min (reach size) at)
        { Scale = scale
          X = hold width (px - (px - view.X) * ratio)
          Y = hold height (py - (py - view.Y) * ratio) }

    /// The view after the picture is dragged by (`dx`, `dy`), held inside its box as above.
    let panBy (width: float, height: float) (view: View) (dx: float, dy: float) : View =
        let reach size = (view.Scale - 1.) * size / 2.
        let hold size at = max (-(reach size)) (min (reach size) at)
        { view with X = hold width (view.X + dx); Y = hold height (view.Y + dy) }

    /// Which way a one-finger swipe steps through a gallery: -1 for the previous picture, 1 for
    /// the next, 0 for none. Only a swipe that is mostly sideways and long enough counts, and
    /// only at fit: a zoomed picture's finger is panning it.
    let swipeStep (view: View) (dx: float, dy: float) : int =
        if view.Scale > 1. || abs dx < 60. || abs dx < 2. * abs dy then 0
        elif dx < 0. then 1
        else -1

    let mutable private view = fit
    let mutable private swipeFrom : (float * float) option = None
    let mutable private swipeTo = (0., 0.)
    // Where the last touch or drag stood, so a move is the difference. `Spread` is 0 for one
    // finger and for the mouse.
    let mutable private lastAt : (float * float) option = None
    let mutable private lastSpread = 0.

    let private picture (box: Element) : HTMLElement option =
        box.querySelector ("[" + Dom.Hooks.contentImage + "]") |> Option.ofObj |> Option.map (fun img -> img :?> HTMLElement)

    let private slider (box: Element) : HTMLInputElement option =
        box.closest ("[" + Dom.Hooks.contentPane + "]")
        |> Option.bind (fun pane -> pane.querySelector ("[" + Dom.Hooks.contentZoom + "]") |> Option.ofObj)
        |> Option.map (fun input -> input :?> HTMLInputElement)

    let private show (box: Element) =
        picture box
        |> Option.iter (fun img ->
            setStyleProperty img "transform" (sprintf "translate(%.2fpx, %.2fpx) scale(%.4f)" view.X view.Y view.Scale)
            setStyleProperty img "cursor" (if view.Scale > 1. then "grab" else "")
            slider box |> Option.iter (fun input -> input.value <- string view.Scale))

    let private size (box: Element) : float * float =
        match picture box with
        | Some img -> let r = img.getBoundingClientRect () in r.width / view.Scale, r.height / view.Scale
        | None -> 0., 0.

    /// From the box's centre, the way a point is measured here.
    let private fromCentre (box: Element) (x: float, y: float) : float * float =
        let r = box.getBoundingClientRect ()
        x - (r.left + r.width / 2.), y - (r.top + r.height / 2.)

    let private zoom (box: Element) (factor: float) (at: float * float) =
        view <- zoomAbout (size box) view factor at
        show box

    let private pan (box: Element) (delta: float * float) =
        view <- panBy (size box) view delta
        show box

    /// A new picture is in the box: it opens at fit.
    let loaded (event: Event) =
        EventTargets.asElement event.currentTarget
        |> Option.bind (fun img -> img.closest ("[" + Dom.Hooks.contentPane + "]"))
        |> Option.bind (fun pane -> pane.querySelector ("[" + Dom.Hooks.contentBox + "]") |> Option.ofObj)
        |> Option.iter (fun box ->
            view <- fit
            show box)

    /// The slider moved: zoom about the box's centre.
    let slid (event: Event) =
        match EventTargets.asHTMLInputElement event.currentTarget with
        | Some input ->
            input.closest ("[" + Dom.Hooks.contentPane + "]")
            |> Option.bind (fun pane -> pane.querySelector ("[" + Dom.Hooks.contentBox + "]") |> Option.ofObj)
            |> Option.iter (fun box -> zoom box (float input.value / view.Scale) (0., 0.))
        | None -> ()

    /// The wheel turned over the picture: zoom about the pointer. Always the page's wheel to
    /// take, since the pane's box has nothing to scroll.
    let wheeled (wheel: WheelEvent) =
        EventTargets.asElement wheel.currentTarget
        |> Option.iter (fun box ->
            wheel.preventDefault ()
            zoom box (exp (-wheel.deltaY * 0.002)) (fromCentre box (wheel.clientX, wheel.clientY)))

    /// The mouse went down on the picture: a drag begins.
    let pressed (pointer: PointerEvent) =
        if pointer.pointerType = "mouse" && pointer.button = 0. then
            lastAt <- Some (pointer.clientX, pointer.clientY)

    let dragged (pointer: PointerEvent) =
        match lastAt, EventTargets.asElement pointer.currentTarget with
        | Some (x, y), Some box when pointer.pointerType = "mouse" ->
            lastAt <- Some (pointer.clientX, pointer.clientY)
            pan box (pointer.clientX - x, pointer.clientY - y)
        | _ -> ()

    let released (_: PointerEvent) = lastAt <- None

    let private spreadAndMidpoint (touches: Touch[]) : float * (float * float) =
        let a = touches.[0]
        let b = touches.[1]
        let dx, dy = a.clientX - b.clientX, a.clientY - b.clientY
        sqrt (dx * dx + dy * dy), ((a.clientX + b.clientX) / 2., (a.clientY + b.clientY) / 2.)

    /// Fingers on the picture: remember where they are.
    let touched (touch: TouchEvent) =
        match touch.touches.Length with
        | 1 ->
            lastAt <- Some (touch.touches.[0].clientX, touch.touches.[0].clientY)
            lastSpread <- 0.
            if swipeFrom.IsNone then
                swipeFrom <- lastAt
                swipeTo <- lastAt.Value
        | 2 ->
            let spread, at = spreadAndMidpoint touch.touches
            lastAt <- Some at
            lastSpread <- spread
        | _ ->
            lastAt <- None
            swipeFrom <- None

    /// The fingers moved. Two zoom about their midpoint and drag with it; one drags. The pane
    /// does not scroll under either.
    let touchMoved (touch: TouchEvent) =
        match lastAt, EventTargets.asElement touch.currentTarget with
        | Some (x, y), Some box ->
            touch.preventDefault ()
            match touch.touches.Length with
            | 2 when lastSpread > 0. ->
                let spread, (mx, my) = spreadAndMidpoint touch.touches
                zoom box (spread / lastSpread) (fromCentre box (mx, my))
                pan box (mx - x, my - y)
                lastAt <- Some (mx, my)
                lastSpread <- spread
            | 1 when lastSpread = 0. ->
                let t = touch.touches.[0]
                pan box (t.clientX - x, t.clientY - y)
                swipeTo <- (t.clientX, t.clientY)
                lastAt <- Some (t.clientX, t.clientY)
            | _ -> ()
        | _ -> ()

    /// A finger left: those that remain are the new starting point, so a lifted finger does not
    /// make the picture jump to the other one.
    ///
    /// The last finger leaving ends a swipe: at fit, a sideways one presses the pane's step
    /// button, which is disabled at either end of the gallery, so nothing happens past it.
    let touchEnded (touch: TouchEvent) =
        if touch.touches.Length = 0 then
            match swipeFrom, EventTargets.asElement touch.currentTarget with
            | Some (x, y), Some box ->
                let hook =
                    match swipeStep view (fst swipeTo - x, snd swipeTo - y) with
                    | -1 -> Some Dom.Hooks.galleryPrev
                    | 1 -> Some Dom.Hooks.galleryNext
                    | _ -> None
                hook
                |> Option.bind (fun h ->
                    box.closest ("[" + Dom.Hooks.contentPane + "]")
                    |> Option.bind (fun pane -> pane.querySelector ("[" + h + "]") |> Option.ofObj))
                |> Option.iter (fun button -> (button :?> HTMLElement).click ())
            | _ -> ()
            swipeFrom <- None
        touched touch
