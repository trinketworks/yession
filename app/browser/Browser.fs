module Yession.Browser.Main

// The browser client entry: the same Elmish/Ylmish program as everywhere else, wired to
// the Session over a *native* WebRTC data channel (the Node tests use
// libdatachannel; the protocol and signalling are identical). The shell is rendered by
// Fable.Lit — `View.view` into `#app` on every model change. Lit diffs the DOM, so focus,
// caret, and the collaborative textareas survive re-renders with no manual bookkeeping;
// interactive controls are inline template handlers, not attribute delegation.

open System
open Elmish
open Fable.Core
open Fable.Core.JsInterop
open Fable.BrowserExtras
open Yjs
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Link
open Yession.Domain.Repos
open Yession.Domain.Terminals
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.Domain.Tools
open Fable.ProseMirror
open Yession.App
open Yession.App.Codecs
open Lit

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

// --- Native WebRTC (non-trickle, mirroring app/WebRtc.fs) -----------------------------

/// The transport one handshake settles with: the channel frames ride on, and the peer
/// connection that carries it.
///
/// The connection is kept because this client has to be able to READ it. The handshake used to
/// settle with the data channel ALONE, so nothing could observe either state machine, nothing
/// could close a dead connection, and the only way a client learned its transport had died was
/// `dc.onclose` — an event a half-open channel never fires.
type private Transport =
    { Channel : Browser.Types.RTCDataChannel
      Peer : Browser.Types.RTCPeerConnection }

/// What one attempt at the handshake settled as. Four outcomes, four remedies: a transport to
/// use, a session that answered with a refusal, a session that answered and could not be
/// reached, and a session that did not answer at all.
type private Handshake =
    | Opened of Transport
    | Refused of detail: string
    | Unrouted
    | TimedOut

module private Handshake =

    /// What the handshake's own line says it settled as.
    let word =
        function
        | Opened _ -> "opened"
        | Refused _ -> "refused"
        | Unrouted -> "unrouted"
        | TimedOut -> "timed out"

/// This page's opening of its session, written down as it happens (`OpenTimings`): each
/// moment goes on the browser's own timeline the first time it is reached, so the Performance
/// panel shows where an opening's time went with nothing else installed.
module private Opening =
    let mutable private timings = OpenTimings.empty
    let mutable private shownAsked = false
    let mutable private told = false

    /// Tell the session how the opening went, once. A page that is not signed in is
    /// refused, and is about to leave for the sign-in: the page it comes back to tells of
    /// its own opening.
    let private tell () : unit =
        if not told then
            match OpenTimings.report timings (UserTiming.now ()) with
            | None -> ()
            | Some report ->
                told <- true
                Beacon.send (Page.href OpenReported) (OpenReport.toJson report) |> ignore

    /// These moments stood reached at `at`.
    let private reachedAt (at: float) (marks: OpenMark list) : unit =
        let next, fresh = OpenTimings.step timings at marks
        timings <- next
        for mark, at in fresh do
            UserTiming.mark (OpenTimings.markPrefix + OpenMark.name mark) at
            match mark with
            | OpenMark.Shown -> UserTiming.measure OpenTimings.measure 0.0 at
            | OpenMark.Responded
            | OpenMark.Booted
            | OpenMark.StoreAnswered
            | OpenMark.Authorized
            | OpenMark.ChannelOpen
            | OpenMark.Accepted
            | OpenMark.ReadThrough -> ()
        if OpenTimings.complete timings then tell ()

    /// These moments stand reached now.
    let reached (marks: OpenMark list) : unit = reachedAt (UserTiming.now ()) marks

    /// The app's code has begun to run. The document's first byte is behind it, at the
    /// time the browser wrote down. An opening that never completes is told of as the page
    /// is put away, with as far as it got.
    let booted () : unit =
        UserTiming.responseStart () |> Option.iter (fun at -> reachedAt at [ OpenMark.Responded ])
        reached [ OpenMark.Booted ]
        Browser.Dom.document.addEventListener (
            "visibilitychange",
            fun _ -> if Browser.Dom.document.visibilityState = "hidden" then tell ())

    /// The model the page now holds, after it was handed to the render. The timeline is
    /// `Shown` at the frame after the first model that draws it: the render that draws it
    /// runs inside this frame, and a page nobody is looking at runs none.
    let saw (model: ClientModel) : unit =
        reached (OpenTimings.ofModel model)
        if not shownAsked && ClientModel.showsFolded model then
            shownAsked <- true
            Browser.Dom.window.requestAnimationFrame (fun _ -> reached [ OpenMark.Shown ]) |> ignore

/// How long a whole handshake gets before it counts as "the session did not answer". Long
/// enough for ICE gathering on a slow machine, short enough that a dead session is reported
/// rather than waited on.
let private channelOpenTimeoutMs = 10000

/// Both of the peer connection's state machines, read as the one signal that matters: this
/// transport is finished. BOTH, because either can reach a terminal state without the other
/// following it there, and a client watching only `connectionState` goes on waiting for a
/// connection whose ICE agent has already given up.
///
/// `disconnected` is deliberately NOT here. It is a maybe, not a verdict, and the honest answer
/// to a maybe already exists: the heartbeat asks, and gets an answer or does not, inside about
/// three seconds. A grace timer here would be a second clock measuring the same doubt.
let private peerFinished (peer: Browser.Types.RTCPeerConnection) : bool =
    peer.connectionState = Browser.Types.RTCPeerConnectionState.Failed
    || peer.connectionState = Browser.Types.RTCPeerConnectionState.Closed
    || peer.iceConnectionState = Browser.Types.RTCIceConnectionState.Failed
    || peer.iceConnectionState = Browser.Types.RTCIceConnectionState.Closed

/// Register a listener and hand back the ONE way to unregister it. The target, the event name
/// and the handler are said once, so a teardown cannot drift from what it undoes — which is the
/// only thing three listeners and three removals can get wrong.
let private listening (target: #Browser.Types.EventTarget) (event: string) (handler: Browser.Types.Event -> unit) : unit -> unit =
    target.addEventListener (event, handler)
    fun () -> target.removeEventListener (event, handler)

/// Opening the data channel, as a TOTAL function: it settles with the transport, or with why it
/// could not be had. It used to resolve only on `dc.onopen`, so a signalling POST that failed
/// — or a session that simply was not there — left this promise pending forever and the shell
/// stuck on "connecting" with nothing to say and nothing to do.
///
/// Non-trickle, the way the Session's own side does it: gather first, then send ONE
/// complete SDP, so there are no candidate-timing races. Two events say gathering is done
/// (`iceGatheringState` reaching `complete`, and the null candidate) and a browser may fire
/// either — but many fire NEITHER for a long time: headless Chromium here reports `gathering`
/// for as long as anybody waits, with or without mDNS obfuscation, its one host candidate
/// having arrived inside 20ms. Waiting for the end therefore cost EVERY connect the whole
/// fallback, a second and a half of a handshake that is otherwise tens of milliseconds.
///
/// So the end is also inferred: once candidates have fallen quiet for `Gathering.quiet`, the
/// offer goes with what has arrived (that window is only honest while this client asks no
/// STUN or TURN server, and `Gathering.quiet` says why). And it goes at `Gathering.cap`
/// regardless, for the browser that produces no candidate at all — without that, a handshake
/// waits on an event that is never coming and can only ever time out.
///
/// `timeoutMs` bounds the whole thing (offer, gathering, answer, channel open); it is the
/// difference between "not connected, the session did not answer" and an eternal wait. What
/// the deadline says depends on how far the handshake got. Before an answer it is silence;
/// after one, the session DID answer and what failed is the route between the two sets of
/// addresses — no overlay, no relay — which wants the network looked at, never the session.
/// That is decided here, on this deadline, rather than by the connection's own `failed`:
/// headless Chromium never finishes gathering, and an ICE agent that has not finished
/// gathering never declares failure, so a verdict waiting on it would never arrive there.
let private openDataChannel (signalUrl: string) (timeoutMs: int) : JS.Promise<Handshake> =
    Promise.create (fun resolve _ ->
        // No ICE servers: host candidates only, which is what `Gathering.quiet` is sized for.
        let peer = Browser.WebRTC.RTCPeerConnection.Create (Browser.WebRTC.RTCConfiguration.Create [||])
        let channel = peer.createDataChannel "session"
        // Five things try to end this handshake and exactly one of them is heard. The flag and
        // the closing live INSIDE the one function that can end it, rather than beside each
        // caller: the timeout comes due whether or not the channel opened, and closing a live
        // connection because a timer fired is the fault a once-only settle exists to prevent.
        let mutable settled = false
        let settle (outcome: Handshake) =
            if not settled then
                settled <- true
                match outcome with
                | Opened _ -> ()
                | Refused _ | Unrouted | TimedOut -> try peer.close () with _ -> ()
                resolve outcome
        // The offer goes once. `sent` is what makes four triggers for one send idempotent;
        // `settled` is what keeps a timer — the quiet window or the cap — from posting an
        // offer for a handshake that is already over.
        let mutable sent = false
        // Whether the session has answered, which is what the deadline's verdict turns on.
        let mutable answered = false
        let send () =
            if not sent && not settled then
                sent <- true
                promise {
                    match peer.localDescription with
                    | None ->
                        // Nothing gathered yet, and nothing to offer. Only the cap can arrive
                        // here — no candidate, and so no quiet window, and neither gathering
                        // event can come before the description is local.
                        settle (Refused "no local description to offer")
                    | Some local when local.``type`` <> Browser.Types.RTCSdpType.Offer ->
                        settle (Refused "the local description is not an offer")
                    | Some local ->
                        let offer = Codec.toString Sdp.message { Kind = SdpKind.Offer; Sdp = local.sdp }
                        let! reply =
                            Fetch.fetchUnsafe
                                signalUrl
                                [ Fetch.Types.RequestProperties.Method Fetch.Types.HttpMethod.POST
                                  Fetch.requestHeaders [ Fetch.Types.HttpRequestHeaders.ContentType "application/json" ]
                                  Fetch.Types.RequestProperties.Body (U3.Case3 offer) ]
                        if reply.Ok then
                            let! body = reply.text ()
                            match Sdp.parse body with
                            | Some { Kind = SdpKind.Answer; Sdp = sdp } ->
                                do!
                                    peer.setRemoteDescription (
                                        Browser.WebRTC.RTCSessionDescriptionInit.Create (Browser.Types.RTCSdpType.Answer, sdp))
                                answered <- true
                            | Some { Kind = SdpKind.Offer } -> settle (Refused "the session answered with an offer")
                            | None -> settle (Refused "the session answered with no session description")
                        else
                            settle (Refused (sprintf "signalling refused: %d" reply.Status))
                }
                |> Promise.catchEnd (fun error -> settle (Refused error.Message))
        peer.onicegatheringstatechange <-
            fun _ -> if peer.iceGatheringState = Browser.Types.RTCIceGatheringState.Complete then send ()
        // Each candidate restarts the quiet window, so the offer goes once they stop arriving
        // rather than after the first. Clearing a window that already fired is harmless: `sent`
        // has already said no to everything after it.
        let mutable quietWindow : int option = None
        peer.onicecandidate <-
            fun ice ->
                match ice.candidate with
                | None -> send ()
                | Some _ ->
                    quietWindow |> Option.iter JS.clearTimeout
                    quietWindow <- Some (JS.setTimeout send (int Client.Gathering.quiet.TotalMilliseconds))
        JS.setTimeout send (int Client.Gathering.cap.TotalMilliseconds) |> ignore
        JS.setTimeout (fun () -> settle (if answered then Unrouted else TimedOut)) timeoutMs |> ignore
        channel.onopen <- fun _ -> settle (Opened { Channel = channel; Peer = peer })
        // One catch for both steps: a rejected `setLocalDescription` used to fall outside the
        // handler `createOffer` carried, and reached the page as an unhandled rejection with
        // the handshake still pending behind it.
        promise {
            let! offer = peer.createOffer ()
            do! peer.setLocalDescription offer
        }
        |> Promise.catchEnd (fun error -> settle (Refused error.Message)))

/// Look again the moment the page comes back — a phone returning from the background, a
/// network coming back, a tab being switched to. Returns the way to stop looking.
///
/// Not a second mechanism: it asks exactly the question `peerFinished` answers, at the one
/// moment a browser is most likely to have torn the transport down while no script was running
/// to hear about it. That moment is where the reported bug lived. It reads the CHANNEL too: a
/// channel can be closed under a connection that still reports itself connected, which is the
/// half-open case `onclose` never fires for.
///
/// A hidden page is not back yet — `visibilitychange` fires on the way out as well as the way
/// in, and answering while hidden reports a teardown the person cannot see and has not
/// returned to.
let private onResume (transport: Transport) (onFinished: unit -> unit) : unit -> unit =
    let look (_: Browser.Types.Event) =
        if Browser.Dom.document.visibilityState <> "hidden" then
            if peerFinished transport.Peer
               || transport.Channel.readyState <> Browser.Types.RTCDataChannelState.Open then
                onFinished ()
    let stops =
        [ listening Browser.Dom.window "pageshow" look
          listening Browser.Dom.window "online" look
          listening Browser.Dom.document "visibilitychange" look ]
    fun () -> for stop in stops do stop ()

/// The same question, asked by the connection itself whenever either state machine moves — and
/// once up front, because a connection can already be finished by the time anybody subscribes.
let private onPeerFinished (peer: Browser.Types.RTCPeerConnection) (onFinished: unit -> unit) : unit =
    let check (_: Browser.Types.Event) = if peerFinished peer then onFinished ()
    peer.addEventListener ("connectionstatechange", check)
    peer.addEventListener ("iceconnectionstatechange", check)
    if peerFinished peer then onFinished ()

let private frameCodec : Codec<SessionFrame<string>> = Frames.session Codec.string

/// Bridge the push-based browser data channel into the pull-based `FrameChannel`, and hold the
/// peer connection that carries it for as long as it lasts.
///
/// The channel ends exactly once, however the news arrives — the data channel closing, either
/// state machine reaching a terminal state, or a resumed page finding the transport already
/// gone. Three triggers, one mechanism: end of stream. Whoever is pumping learns it the way
/// they always did.
///
/// Closing closes the CONNECTION too. It used to close only the channel, which left a peer
/// connection (and its ICE agent) alive behind every reconnect for the life of the page.
let private frameChannel (transport: Transport) : FrameChannel<string> =
    let channel = transport.Channel
    let peer = transport.Peer
    let queue = System.Collections.Generic.Queue<SessionFrame<string> option> ()
    let mutable pending : (SessionFrame<string> option -> unit) option = None
    let mutable closed = false
    let mutable stopLooking : unit -> unit = ignore
    let deliver item =
        match pending with
        | Some cont -> pending <- None; cont item
        | None -> queue.Enqueue item
    let finish () =
        if not closed then
            closed <- true
            stopLooking ()
            deliver None
    let read = FramePieces.reader (Codec.fromString frameCodec)
    channel.onmessage <-
        fun message ->
            match read (string message.data) with
            | Ok frame -> deliver (Some frame)
            | Error detail -> JS.console.error ("frame decode failed: " + detail)
    channel.onclose <- fun _ -> finish ()
    onPeerFinished peer finish
    stopLooking <- onResume transport finish
    { Send =
        fun frame ->
            async {
                // A peer can vanish between frames; sending into a channel that is no longer
                // open is a no-op, not a throw. A frame longer than one message goes as
                // pieces (`FramePieces`); the browser refuses an oversized send.
                if channel.readyState = Browser.Types.RTCDataChannelState.Open then
                    FramePieces.split (Codec.toString frameCodec frame)
                    |> List.iter (fun piece -> channel.send (U4.Case1 piece))
            }
      Receive =
        fun () ->
            Async.FromContinuations (fun (cont, _, _) ->
                if queue.Count > 0 then cont (queue.Dequeue ())
                elif closed then cont None
                else pending <- Some cont)
      Close =
        fun () ->
            async {
                finish ()
                channel.close ()
                peer.close ()
            } }

/// One attempt at the transport, shaped as the resilience policy consumes it. What settles is
/// a CHANNEL, not the WebRTC objects behind it: the peer connection never leaves this module,
/// which is what lets everything above hold one idea of a transport.
let private connectChannel (signalUrl: string) : Async<Result<FrameChannel<string>, Client.ChannelFault>> =
    async {
        let startedAt = Browser.Performance.performance.now ()
        let! outcome = openDataChannel signalUrl channelOpenTimeoutMs |> Async.AwaitPromise
        // How long the handshake took, said out loud. Open latency is a property this repo has
        // already traded a whole ICE backend to protect (docs/decisions/2026-07-26), and it is
        // invisible from the outside: a slow session and a slow handshake look identical from
        // the shell. Free on success, and the one number worth having when they do not.
        JS.console.debug (
            sprintf
                "yession/link: handshake %s in %dms"
                (Handshake.word outcome)
                (int (Math.Round (Browser.Performance.performance.now () - startedAt))))
        return
            match outcome with
            | Opened transport ->
                Opening.reached [ OpenMark.ChannelOpen ]
                Ok (frameChannel transport)
            | TimedOut -> Error Client.ChannelTimedOut
            | Unrouted -> Error Client.ChannelUnrouted
            | Refused detail -> Error (Client.ChannelUnreachable detail)
    }

// --- DOM shell -------------------------------------------------------------------------

let private appRoot () : Browser.Types.HTMLElement = Browser.Dom.document.getElementById "app"

/// Put text on the system clipboard, and say whether the browser let us. Asynchronous
/// because the write may be a permission prompt, and refusable for reasons the page cannot
/// see coming — an insecure context has no `navigator.clipboard` at all, which is the
/// common one: a session reached over plain HTTP at a LAN address.
///
/// The refusal is written to the console rather than swallowed, because the only symptom
/// it has otherwise is a button that appears to do nothing — the same shape as a broken
/// binding, and nothing on the page tells the two apart.
let private writeClipboard (text: string) : Async<bool> =
    async {
        if not (hasClipboard ()) then
            JS.console.debug "yession/copy: no clipboard in this context"
            return false
        else
            match! writeClipboardText text |> Async.AwaitPromise |> Async.Catch with
            | Choice1Of2 () -> return true
            | Choice2Of2 refusal ->
                JS.console.debug (sprintf "yession/copy: refused %s" refusal.Message)
                return false
    }

// The auth probe: `me` answers with a peer token when the browser's cookie (or an
// auth-less session) allows it — total in BOTH axes it can fail on, because the two need
// opposite remedies: `authorized = false` means log in (the shell renavigates), while
// `reachable = false` means the session is not there at all (the shell stays local-first
// on its cached stores and says so). Collapsing them — which a thrown fetch did — turns
// "offline" into "log in", and a login bounce against an unreachable session goes nowhere.
//
// Expressed as an ordinary F# `async` pipeline over `MeProbe.Response` — the SAME codec
// (`Yession.App.Codecs.MeProbe`) the Session encodes its answer with — rather than one
// JS `Emit` string that encoded the branching itself. The fetch call itself goes through
// `Fable.Fetch` (https://github.com/fable-compiler/fable-fetch), a typed binding, not a
// hand-rolled Emit; `AbortSignal.timeout` is the one piece it does not cover and comes from
// `Fable.FetchExtras`, which is a binding too — and one the host shares, because that signal
// is a global in Node as well as here. What the answer MEANS is this file's `ProbeOutcome`
// and the match below, both type-checked.
//
// The URL is a PARAMETER: every fetch below takes its URL from `Page.href`, so it stays
// checked against the route table — and resolved against the base this page declared —
// rather than living as a literal only the runtime can see.
//
// A 401 from the session itself names where to sign in (`MeRefusal`): the session began that
// sign-in when it answered, so the page's next request can be the Manager's. A 401 or 403
// that names nothing (a proxy in front of the session said it) is still a refusal, with no
// background sign-in to try.
//
// A REFUSAL is 401/403 and nothing else. Every other error status — a 502 from the
// operator's proxy standing in front of a session that is gone, a 503 from one still
// starting — is the session not being there, which is the other axis entirely. Reading them
// as "log in" sent a client whose session had stopped off to a login bounce that could only
// fail, and (once the shell was served from a worker) replaced a perfectly good offline
// session with a browser error page.
//
// And an answer that does NOT arrive is the same axis again (`Client.Probe.deadline`): the
// fetch rejects — network failure, or the abort signal firing — which `Async.Catch` below
// turns into data a `match` must cover, rather than an exception a caller must remember to
// catch.

/// What a session that DID answer the probe said. A record of two independent bools (the
/// shape this replaced) let a caller ask whether `reachable = false, authorized = true` — a
/// combination that cannot actually happen; a case per real outcome makes it
/// unrepresentable instead of merely undocumented. Not reaching it at all is the `Error` of
/// `fetchMe`, because it is the one answer that means "ask again" (`SessionLifecycle.reach`).
type private ProbeAnswer =
    /// Refused, with the Manager's authorize address for a sign-in in the background when the
    /// session named one.
    | ProbeUnauthorized of authorize: string option
    | ProbeAuthorized of MeProbe.Response

let private fetchMe (url: string) (deadlineMs: float) : Async<Result<ProbeAnswer, string>> =
    async {
        // The deadline is the page's own timer rather than `AbortSignal.timeout`, whose timer
        // the platform keeps: a page timer is on the page's clock, so the case that pins a
        // probe nobody answers turns that clock past the deadline instead of sitting it out.
        let controller = Fetch.newAbortController ()
        let deadline = JS.setTimeout (fun () -> controller.abort ()) (int deadlineMs)
        let init =
            [ Fetch.Types.RequestProperties.Cache Fetch.Types.RequestCache.Nostore
              Fetch.Types.RequestProperties.Signal controller.signal ]
        // `fetchUnsafe`, not `fetch`: the plain binding throws on a non-2xx status, which
        // would fold the "refused" and "not there" axes back into one exception to
        // re-inspect. This wants the raw response so it can tell 401/403 (refused) apart
        // from everything else (not there) below.
        let! attempt = Fetch.fetchUnsafe url init |> Async.AwaitPromise |> Async.Catch
        JS.clearTimeout deadline
        match attempt with
        | Choice2Of2 exn -> return Error (string exn.Message)
        | Choice1Of2 response when response.Ok ->
            let! body = response.text () |> Async.AwaitPromise
            match MeProbe.ofJson body with
            | Ok me -> return Ok (ProbeAuthorized me)
            | Error err -> return Error err
        | Choice1Of2 response when response.Status = 401 || response.Status = 403 ->
            // A body that does not read names no address, and only costs the background try:
            // the page navigates to the sign-in, which needs none.
            let! body = response.text () |> Async.AwaitPromise |> Async.Catch
            let authorize =
                match body with
                | Choice1Of2 text -> MeRefusal.ofJson text |> Result.toOption |> Option.map (fun refusal -> refusal.Authorize)
                | Choice2Of2 _ -> None
            return Ok (ProbeUnauthorized authorize)
        | Choice1Of2 response -> return Error (sprintf "HTTP %d" response.Status)
    }

// `location.replace`, not `assign`: the one navigation this shell performs on its own is the
// sign-in bounce, which leaves THIS page and comes back to it — so it is a renavigation, not
// a place a person can return to. `assign` pushed it, and a new session sat two entries deep:
// Back landed on a shell with no cookie, which bounced forward again, and the Manager the
// session was opened from was a second press away. Replaced, the session is the one entry
// after wherever it was opened from.
//

// --- Client-side doc persistence (Step 20): IndexedDB via y-indexeddb ------------------

/// A `<meta name>`'s content, or None when the tag is absent. A missing tag, a missing
/// attribute and a BLANK one are all None — the last one deliberately, because a meta that
/// names nothing names nothing.
let private metaContent (name: string) : string option =
    Scan.one (sprintf "meta[name=\"%s\"]" name)
    |> Option.bind (fun tag -> tag.getAttribute "content" |> Option.ofObj)
    |> Option.filter (String.IsNullOrEmpty >> not)

// The store is keyed by SESSION: the serving Session embeds its session id in the
// bootstrap page (a synchronous, pre-connection identity), so two sessions served from one
// address never share a store. The KEY is stable wherever the session is served from; the
// STORE is not. IndexedDB is partitioned by origin and a port is part of one, so a deployment
// addressing sessions as `127.0.0.1:{port}` returns to an empty database after every relaunch
// — which is what `PublicAccess.sessionAddressIsStable` marks on the shell, and why the
// client's local-first copy is qualified there rather than promised.
//
// A page carrying no session meta — or one carrying it blank, which `metaContent` answers None
// for, and which names no session either — falls back to the address it was served from.
let private persistenceKey () : string =
    match metaContent Dom.sessionMetaName with
    | Some session -> "yession/session/" + session
    | None -> "yession/" + Browser.Dom.window.location.host + Browser.Dom.window.location.pathname

// Resolved against the shell's `<base href>`, so a session mounted under a path signals
// to its own prefix rather than the origin root. `document.baseURI` IS that base, or the
// document's own address where the shell declared none — and naming it here rather than
// inside the binding is the point: which base an address resolves against is this client's
// decision about its own document, and `Urls.resolve` resolves against whichever it is told.
let private absolute (relative: string) : string =
    Urls.resolve relative Browser.Dom.document.baseURI

// `location.replace` resolves against the DOCUMENT's URL, not `<base href>` — the one place
// relative resolution does not follow the base — so it is handed an address already resolved
// against `document.baseURI`, once, rather than resolved again at each call site.
let private renavigateTo (url: string) : unit = Browser.Dom.window.location.replace (absolute url)

// Every round trip this client makes below is the same program: ask, and hand back what came
// of it as DATA. It never rejects, because the information a rejection destroys is exactly the
// information the caller needs — whether retrying could help (`Client.HttpFailure`, the
// resilience policy), and whether a sign-in flow has ended or merely had a bad moment
// (`GitHubFlow.ended`).
//
// It was three `[<Emit>]` macros — a chunk GET, a JSON POST, a no-store GET — which is one
// JavaScript program written three times, in three spellings of the same outcome, each with
// its own chance to bury a decision where nothing but the runtime could read it. Written once
// in F# it is the shape `fetchMe` above already has, and the one
// `tests/Yession.Tests/TestHttp.fs` gives the suites.

/// What one round trip answered. `Status` rides beside `Ok` because the 2xx question and WHICH
/// status decide different things: a caller that knows only THAT a request failed cannot tell a
/// refusal from a session it could not reach, and a 401 is the one answer with a button
/// (connect GitHub) rather than a retry. `0` is a fetch that never answered — offline, refused,
/// DNS, TLS.
///
/// `Url` is the address the answer came back FROM, which after a redirect is not the one that
/// was asked for — and it is the one worth keeping, because a range's bounds never move while a
/// cursor's answer does (Plan 20). A request that never answered carries no address, so it
/// carries the empty string.
type private Answered =
    { Ok : bool
      Status : int
      Url : string
      Body : string }

/// A fetch as a TOTAL function: what the far end said, or the reason it said nothing.
///
/// `fetchUnsafe`, not `fetch`: the plain binding throws on a non-2xx status, which would fold a
/// refusal back into the same exception a dead network raises, and the status is the thing
/// every caller here is deciding on (`fetchMe` above carries the rest of why). Reading the body
/// sits INSIDE the caught region with the request, because a body that fails to arrive is the
/// same "no answer" as a request that never did, and there is one case for both. `Message` is
/// what the `String(e.message || e)` in the macros this replaces was reaching for.
let private answered (props: Fetch.Types.RequestProperties list) (url: string) : Async<Answered> =
    async {
        let! arrived =
            async {
                let! response = Fetch.fetchUnsafe url props |> Async.AwaitPromise
                let! body = response.text () |> Async.AwaitPromise
                return response, body
            }
            |> Async.Catch
        match arrived with
        | Choice1Of2 (response, body) ->
            return { Ok = response.Ok; Status = response.Status; Url = response.Url; Body = body }
        | Choice2Of2 exn -> return { Ok = false; Status = 0; Url = ""; Body = exn.Message }
    }

/// The event-chunk GET. A plain one, with no cache directive: a chunk is asked for by the
/// address its answer came back from, and the bytes at that address never move — which is the
/// same property the history store below keeps them on.
let private httpGet : Client.HttpGet =
    fun url ->
        async {
            let! reply = answered [] url
            return
                if reply.Ok then Ok { Url = reply.Url; Body = reply.Body }
                elif reply.Status = 0 then Error (Client.HttpUnreachable reply.Body)
                else Error (Client.HttpStatus reply.Status)
        }

// --- The history store (Plan 20, step 2): the Cache API, not the HTTP cache ---------------
// A cache header can say "reuse this without asking me"; it cannot say "keep this". The HTTP
// cache is a bounded pool shared with every other site, reclaimed under pressure and wiped by
// the browsing-data checkbox people tick casually — and it can be neither enumerated nor asked
// to persist. The Cache API is all three, and it needs no service worker: `window.caches` is
// reachable from the page in any secure context.
//
// Whole `Response` objects, keyed by the address they came back from — which after the
// cursor's redirect is the range, whose bounds never move. That is what makes an answer
// keepable, and the client never has to construct one.

/// What a kept answer is, and where the line it starts on rides. Named here because a writer
/// and the reader below must agree on both, and a header spelled twice is a store the next
/// build cannot read.
let private ndjson = "application/x-ndjson; charset=utf-8"

let private firstSeqHeader = "x-yession-first-seq"

/// Whether this client can keep anything at all: a secure context WITH a cache storage. Both
/// halves are asked defensively in the binding, because a bundle that evaluates where there is
/// no window must be able to ask without the asking being what fails.
let private canKeepHistory () : bool = isSecureContext () && (caches ()).IsSome

// The cache is named for the SESSION, which closes inside the client what a URL-keyed cache
// could not: the zero-config deployment addresses sessions as `127.0.0.1:{port}` and ports are
// recycled, so a shared key would hand one session the previous one's history. Derived from the
// doc store's key rather than spelled again — one rule for what identifies a session's storage.
let private historyCacheName () = persistenceKey () + "/events"

/// The named store. Only ever called behind `canKeepHistory`, which is what says there is a
/// storage to open one in — so a page with none is a case that does not reach here, rather
/// than one answered with a store that cannot keep anything.
let private openCache (name: string) : JS.Promise<Cache> =
    match caches () with
    | Some stores -> stores.openStore name
    | None -> failwith "this page has no cache storage. There is no store to open."

// `keys()` answers in insertion order, and insertion order is NOT log order: `put` of an
// address already kept deletes the entry and appends the new one, so an answer two tabs both
// fetched moves to the end of the enumeration. The replay orders by what the answers hold
// (`Client.EventFetch.replay`); this is a bag of addresses and promises nothing about their order.
let private cacheKeys (cache: Cache) : JS.Promise<string array> =
    cache.keys () |> Promise.map (Array.map (fun request -> request.url))

/// What the store kept for `url`, or nothing for an address it never held — which is an
/// answer rather than a fault, and is why `cacheMatch` is typed nullable.
let private cacheRead (cache: Cache) (url: string) : JS.Promise<string option> =
    cacheMatch cache url
    |> Promise.bind (fun kept ->
        if isNull kept then Promise.lift None else kept.text () |> Promise.map Some)

// A FRESH Response, never the one that came off the network: a response carrying
// `redirected = true` is a known trap in the Cache API, and re-wrapping also keeps the store
// free of anything about how the bytes were obtained.
let private cacheWrite (cache: Cache) (url: string) (body: string) : JS.Promise<unit> =
    // Swallowed on purpose: a store that refuses a write (out of quota, evicted mid-flight)
    // costs this client a cold open and nothing else, and there is no caller to tell.
    cache.put (url, keptResponse body [ "content-type", ndjson ])
    |> Promise.catch (fun _ -> ())


/// A heard error as the model keeps it. The frames are the stack's lines, less the one some
/// browsers lead it with that repeats the name and message.
let private pageFault (name: string, message: string, stack: string) : PageFault =
    let headline = Dom.Text.pageFaultWhy name message
    { Name = name
      Message = message
      Stack =
        stack.Split '\n'
        |> Array.map (fun line -> line.Trim ())
        |> Array.filter (fun line -> line <> "" && line <> headline)
        |> List.ofArray }

/// Register the worker that makes a cold open possible with no network (Plan 20).
///
/// Best-effort and deliberately unawaited-for-correctness: a client whose registration fails
/// (an insecure context, a browser that refuses) is exactly today's client — it just cannot
/// open cold. Nothing above this waits on it, and nothing breaks if it never resolves.
/// Returns `unit`, and HOW it gets there is load-bearing rather than stylistic. This was a
/// promise-returning emit whose result was discarded (`|> ignore`), which made the whole call
/// dead code to the compiler: it never reached the bundle at all, so the registration silently
/// did not ship — indistinguishable, from the outside, from a worker that will not take
/// control. `Promise.catchEnd` is what keeps that from coming back: it ends the chain in a
/// statement (`void (p.catch(f))`) over a real method call, rather than in a value nobody
/// reads.
let private registerWorker (url: string) : unit =
    match Browser.Navigator.navigator.serviceWorker with
    // No container at all: an insecure context, or a browser without service workers. An
    // answer rather than a fault, and the same one a refused registration ends at.
    | None -> ()
    // Swallowed on purpose. A refusal arrives as a rejection, and there is no caller to tell:
    // whatever the browser decided, this client carries on and loses only the offline open.
    | Some workers -> workers.register url |> Promise.catchEnd ignore

/// Ask for the store to be kept. A request, not a guarantee — granted for an engaged site on
/// Chrome, essentially only for an installed app on Safari — and best-effort by design: the
/// answer changes nothing this client does, it only changes how long what it kept survives.
///
/// Safari additionally caps script-writable storage at seven days without user interaction, and
/// that reaches the Cache API — so a granted request is not the end of it, and the session
/// nobody has opened in a week is the one this store is most likely to have lost.
let private requestPersistence () : JS.Promise<bool> =
    match PersistentStorage.storage () with
    // No storage manager to ask. Not kept, which is what a refusal says too — and the same
    // thing follows from either, so the two are not worth telling apart here.
    | None -> Promise.lift false
    // Swallowed for the reason the request is made at all: nothing above reads this, so a
    // request the browser rejected rather than decided answers what a refusal answers.
    | Some storage -> storage.persist () |> Promise.catch (fun _ -> false)

/// The history store for this session, or the one that keeps nothing when this context cannot
/// have one. Total either way: a client with no store is exactly today's client, asking the
/// network from its cursor.
let private openHistoryCache () : Async<Client.HistoryCache> =
    async {
        if not (canKeepHistory ()) then return Client.HistoryCache.none
        else
            let! cache = openCache (historyCacheName ()) |> Async.AwaitPromise
            let! _ = requestPersistence () |> Async.AwaitPromise
            return
                { Stored = fun () -> async { let! keys = cacheKeys cache |> Async.AwaitPromise in return List.ofArray keys }
                  Read = fun url -> cacheRead cache url |> Async.AwaitPromise
                  Write = fun url body -> cacheWrite cache url body |> Async.AwaitPromise }
    }

// --- One store per terminal (Plan 22) -----------------------------------------------------
// Same Cache API, one cache per terminal, so a replay can walk one terminal's answers without
// asking whose each entry is. The terminal's id is in the cache's NAME, which is what makes
// that question already answered when the walk starts — and what keeps a hole in one
// terminal's history from stopping another's.

let private transcriptCachePrefix () = persistenceKey () + "/terminals/"

let private transcriptCacheName (terminal: TerminalId) = transcriptCachePrefix () + TerminalId.value terminal

/// Every store this page holds. Behind `canKeepHistory` like `openCache`, for the same
/// reason: a page with no storage has no names to walk rather than an empty walk.
let private cacheNames () : JS.Promise<string array> =
    match caches () with
    | Some stores -> stores.names ()
    | None -> failwith "this page has no cache storage. There are no stores to name."

// The line an answer starts on, kept BESIDE the bytes rather than parsed back out of the
// address: a transcript line cannot carry its own index, and the address is the one thing this
// client is never allowed to read meaning out of. It rides a header on the stored `Response`,
// which the Cache API round-trips for nothing.
let private transcriptWrite (cache: Cache) (url: string) (firstSeq: int) (body: string) : JS.Promise<unit> =
    // Swallowed for the reason `cacheWrite` gives: a refused write costs a cold open.
    cache.put (url, keptResponse body [ "content-type", ndjson; firstSeqHeader, string firstSeq ])
    |> Promise.catch (fun _ -> ())

/// One cached transcript window: the sequence its first line carries, and the lines
/// themselves.
///
/// Nothing for an entry that is gone, and nothing for one written without the header — which
/// no build that shipped this ever wrote, but a store outlives the build that filled it, and
/// lines whose first sequence is unknown cannot be folded into anything. A header that is
/// present and not a number is that same store, read by a build that cannot understand what
/// wrote it.
let private transcriptRead (cache: Cache) (url: string) : Async<(int * string) option> =
    async {
        let! kept = cacheMatch cache url |> Async.AwaitPromise
        if isNullOrUndefined kept then
            return None
        else
            let first = cachedHeader kept firstSeqHeader
            if isNullOrUndefined first then
                return None
            else
                match Int32.TryParse first with
                | false, _ -> return None
                | true, firstSeq ->
                    let! body = kept.text () |> Async.AwaitPromise
                    return Some (firstSeq, body)
    }

/// Every terminal's store for this session, or the one that keeps nothing.
let private openTranscriptCaches () : Async<Client.TranscriptCaches> =
    async {
        if not (canKeepHistory ()) then return Client.TranscriptCaches.none
        else
            return
                { For =
                    fun terminal ->
                        async {
                            // Opening is idempotent and cheap, and doing it per call is what
                            // keeps this a lookup rather than a registry something has to
                            // remember to populate before a terminal is first written to.
                            let! cache = openCache (transcriptCacheName terminal) |> Async.AwaitPromise
                            return
                                { Stored =
                                    fun () ->
                                        async {
                                            let! keys = cacheKeys cache |> Async.AwaitPromise
                                            return List.ofArray keys
                                        }
                                  Read = fun url -> transcriptRead cache url
                                  Write =
                                    fun url first body -> transcriptWrite cache url first body |> Async.AwaitPromise }
                        }
                  Kept =
                    fun () ->
                        async {
                            let! names = cacheNames () |> Async.AwaitPromise
                            let prefix = transcriptCachePrefix ()
                            return
                                names
                                |> Array.filter (fun name -> name.StartsWith prefix)
                                |> Array.map (fun name -> name.Substring prefix.Length)
                                // An id the store held but this build cannot parse is a
                                // terminal this client cannot fold records for anyway.
                                |> Array.choose (fun id ->
                                    match TerminalId.create id with
                                    | Ok terminal -> Some terminal
                                    | Error _ -> None)
                                |> List.ofArray
                        } }
    }

// --- Waiting to try again (Plan 20, step 3) ----------------------------------------------
// ONE wait, poked by two triggers. "Keep trying", "the network came back" and "someone pressed
// retry" are three ways to want the same thing, and building them as three schedules would put
// three of them in a race. So: the lifecycle decides WHETHER and HOW LONG to wait, and these
// only ever cut a wait short.
//
// `ms < 0` is the park a refused peer gets — no timer at all, because no amount of waiting
// fixes a token. It ends when the network returns or a person asks, which are the two things
// that can.

/// Cut the current wait short, if one is running. Replaced each time a wait begins.
let mutable private pokeRetry : unit -> unit = ignore

/// One wait, ended by whichever comes first — the timer, the network returning, or the poke
/// the caller is handed. `ms < 0` is the park a refused peer gets: no timer at all.
///
/// Settling once is structural rather than a flag each path remembers: the clean-up IS the
/// token. Whoever reaches the cell takes what is in it and leaves `ignore` behind, so the two
/// paths that did not win run something that does nothing, and there is no state to read
/// before acting on.
let private waitOrPoke (ms: float) (register: (unit -> unit) -> unit) : Async<bool> =
    Async.FromContinuations (fun (resume, _, _) ->
        let ending = ref ignore
        let stopListening = listening Browser.Dom.window "online" (fun _ -> ending.Value ())
        let timer = if ms >= 0.0 then Some (JS.setTimeout (fun () -> ending.Value ()) (int ms)) else None
        ending.Value <-
            fun () ->
                ending.Value <- ignore
                stopListening ()
                timer |> Option.iter JS.clearTimeout
                resume true
        register (fun () -> ending.Value ()))

let private waitBeforeRetry (delay: System.TimeSpan option) : Async<bool> =
    let ms =
        match delay with
        | Some d -> d.TotalMilliseconds
        | None -> -1.0
    waitOrPoke ms (fun finish -> pokeRetry <- finish)

let private jsRandom () : float = JS.Math.random ()

let private mintId (prefix: string) =
    sprintf "%s-%d" prefix (int (jsRandom () * 1000000000.0))

// The peer id is STABLE per browser profile (Plan 07): minted once, kept in
// localStorage under a browser-wide key (not per session — it names the browser, the
// same human across sessions), so colours and draft slots survive reloads. Storage
// denied (private mode) falls back to the per-load mint.
//
// The display name is kept the same way, beside it, for the same reason: the same browser is
// the same person. A name drawn fresh on every load renamed the person on a reload, and the
// chat then attributed their earlier commands and lease stretches to somebody new.
//
// `minted` is a VALUE, evaluated once by whoever called this, so the fresh value stored and
// the one answered are the same value however many branches read it.
let private persisted (key: string) (minted: string) : string =
    try
        match Browser.WebStorage.localStorage.getItem key with
        | null | "" ->
            Browser.WebStorage.localStorage.setItem (key, minted)
            minted
        | existing -> existing
    with _ ->
        minted

let private urlEncode (value: string) : string = JS.encodeURIComponent value

// --- The sign-in in the background ---------------------------------------------------------

/// Sign this browser in to the session with no navigation, from the authorize address that
/// the session's `/me` answered its 401 with (`BackgroundSignIn` says the requests and why).
/// `true` when the browser holds a good cookie at the end.
///
/// `false` is each other end: the Manager wants a person to do something this page cannot do
/// for them, a proxy between the two refused the request, the login expired, or the network
/// failed. The caller then navigates to the sign-in, as the page did before, so this path can
/// only remove a page load and cannot lose a sign-in.
///
/// The first request carries credentials, because a deployment can put its Manager behind a
/// proxy that knows the person by a cookie. The second answers 204 with the cookie, and no
/// redirect to the shell this page already is.
let private signInInTheBackground (authorize: string) : Async<bool> =
    async {
        let fresh = Fetch.Types.RequestProperties.Cache Fetch.Types.RequestCache.Nostore
        let! granted =
            answered
                [ fresh
                  Fetch.Types.RequestProperties.Credentials Fetch.Types.RequestCredentials.Include ]
                authorize
        if not granted.Ok then return false
        else
            let! back = answered [ fresh ] (Page.href Callback + "?" + granted.Body)
            return back.Ok
    }

// --- Claude connection panel round-trips (Plan 08) --------------------------------------
// Thin fetches against the session's /claude* routes; the same-origin auth cookie rides
// each one, and IS the whole identity — the browser asserts nothing about who it is.
// An ACTION that fails lands as `ok: false` with the response text, and the panel shows it;
// a status probe that could not answer says nothing at all (`fetchStatusAt`).
//
// These used to carry the peer id, and the credential was owned by it. A peer id lives in
// origin-partitioned localStorage, so it changed under the person holding it and stranded
// the credential behind every new one; ownership now comes off the cookie, Manager-side.

/// The clock the connection panels' waits are measured against. Milliseconds since the
/// epoch, because `Pending`'s deadline is an elapsed time and nothing here needs a date.
let private nowMillis () : int64 = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()

/// A JSON POST: the one write shape both connection panels use. Every route they post to
/// decodes its body as JSON, so the content-type is stated once here rather than at each of
/// the six call sites — one of which would eventually be written without it.
let private postJson (url: string) (body: string) : Async<Answered> =
    answered
        [ Fetch.Types.RequestProperties.Method Fetch.Types.HttpMethod.POST
          Fetch.requestHeaders [ Fetch.Types.HttpRequestHeaders.ContentType "application/json" ]
          Fetch.Types.RequestProperties.Body (Fetch.Types.BodyInit.Case3 body) ]
        url

/// The body of a Claude panel write, as `Routes.fs` declares it for both ends of this POST.
///
/// There was a `sentIfGiven` here, turning `""` into a `None` so that `JSON.stringify` would
/// drop the key — a serialiser's quirk steered by hand, one step before a body whose shape
/// nothing checked against the session's decoder. Both are gone: the field is optional in
/// the type, the omission is the encoder's rule, and every caller below already knows
/// whether it has a code or a token, because each one refuses an empty field first.
let private claudeBody (request: ClaudeRequest) : string =
    Codec.toString ClaudeRequest.codec request

/// One Claude panel write, answered as the panel's next step. A sign-in answers with the
/// authorize URL it opens, and a reply that carries none is refused rather than taken as
/// accepted: there would be nothing for the human to approve.
let private claudeWrite (action: ClaudeAction) (request: ClaudeRequest) : Async<ClaudeAnswer> =
    async {
        let! reply = postJson (Page.href (Claude action)) (claudeBody request)
        if not reply.Ok then return Error reply.Body
        elif action = ClaudeAction.Begin then
            match Codec.fromString AuthorizeBegun.codec reply.Body with
            | Error reason -> return Error (sprintf "the session's sign-in reply could not be read: %s" reason)
            | Ok begun -> return Ok (Some begun.AuthorizeUrl)
        else return Ok None
    }

// --- GitHub connection panel round-trips (Plan 14) ---------------------------------------
// Same fetch shapes as the Claude panel's; the flow differs (device code) so the two
// extra parsers below read the begin/poll replies.

/// A GitHub panel write, off the same declaration the session decodes it with. (Master's
/// typed body; the status fetch that sat beside it is gone — the panel is pushed.)
let private githubBody (request: GitHubRequest) : string =
    Codec.toString GitHubRequest.codec request

/// One GitHub panel write, answered as the panel's next step. A begin answers with the device
/// flow it started, under the scope it was asked for; a reply that begins none is refused.
let private githubWrite (action: GitHubAction) (request: GitHubRequest) : Async<GitHubAnswer> =
    async {
        let! reply = postJson (Page.href (GitHub action)) (githubBody request)
        if not reply.Ok then return Error reply.Body
        elif action = GitHubAction.Begin then
            match Codec.fromString DeviceBegun.codec reply.Body with
            | Error reason -> return Error (sprintf "the session's device-flow reply could not be read: %s" reason)
            | Ok began ->
                return Ok (Some (GitHubAwaitingApproval (began.UserCode, began.VerificationUri, request.Scope, began.Interval)))
        else return Ok None
    }

/// One device-flow poll. A failed poll is not necessarily a flow that ended: only the
/// session's own 4xx says this one is over (`GitHubFlow.ended`); anything else is a bad
/// moment, and the code on screen is still good.
let private githubPoll (scope: string) : Async<GitHubPollAnswer> =
    async {
        let! reply = postJson (Page.href (GitHub GitHubAction.Poll)) (githubBody (GitHubRequest.scoped scope))
        if not reply.Ok then
            return if GitHubFlow.ended reply.Status then PollEnded reply.Body else PollFailed
        else
            match Codec.fromString DevicePoll.codec reply.Body with
            | Ok DevicePoll.Connected -> return PollConnected
            | Ok (DevicePoll.Pending interval) -> return PollPending interval
            // A reply this client cannot read is the session and this build disagreeing about
            // the wire, which asking again will not mend: end the flow and say why, rather than
            // wait on a grant nobody can tell has landed.
            | Error reason -> return PollEnded (sprintf "the session's poll reply could not be read: %s" reason)
    }

/// One write on a person's own MCP server. A probe answers with what the server wants and a
/// sign-in with where to approve; every other write is accepted or refused, because the rows
/// wait on the panel, not on what the write says back.
let private mcpWrite (action: McpAction) (request: McpRequest) : Async<McpAnswer> =
    async {
        let! reply = postJson (Page.href (Mcp action)) (Codec.toString McpRequest.codec request)
        if not reply.Ok then return Error reply.Body
        else
            match action with
            | McpAction.Probe ->
                return
                    Codec.fromString McpProbeReport.codec reply.Body
                    |> Result.map McpReply.Probed
                    |> Result.mapError (sprintf "the session's probe reply could not be read: %s")
            | McpAction.SignIn ->
                return
                    Codec.fromString AuthorizeBegun.codec reply.Body
                    |> Result.map (fun begun -> McpReply.Begun begun.AuthorizeUrl)
                    |> Result.mapError (sprintf "the session's sign-in reply could not be read: %s")
            | McpAction.Connect
            | McpAction.Disconnect
            | McpAction.Offline
            | McpAction.OpenAway -> return Ok McpReply.Accepted
    }

// --- The launch surface's reads ---------------------------------------------------------------
// Three GETs, answered on this person's own credential by the session, read in the codec the
// session encoded them with. A failure carries its status, because a 401 is the one answer
// with a button (connect GitHub) rather than a retry.

/// `no-store`, because each of these is asked at the moment somebody looks: a listing served
/// from a kept copy would answer with the repositories this person could reach when the tab
/// was opened rather than the ones they can reach now.
let private getText (url: string) : Async<Answered> =
    answered [ Fetch.Types.RequestProperties.Cache Fetch.Types.RequestCache.Nostore ] url

/// One page of the listing. The URL is composed here only for the FIRST page, from what was
/// typed; every page after it is asked for with the cursor the page before it carried, and
/// this browser never reads that cursor or builds a page url of its own — which is what
/// makes the cursor the session's to define (`Repos.RepoPage`).
let private fetchRepoPage (url: string) : Async<Result<RepoPage, string * bool>> =
    async {
        let! reply = getText url
        if not reply.Ok then
            return
                Error (
                    (if reply.Body = "" then sprintf "the session answered %d" reply.Status else reply.Body),
                    reply.Status = 401)
        else
            match Codec.fromString RepoPages.repos reply.Body with
            | Ok page -> return Ok page
            | Error reason -> return Error (reason, false)
    }

let private fetchRepoListing (query: string) : Async<LaunchListing> =
    async {
        let url =
            match query.Trim () with
            | "" -> Page.href GitHubRepos
            | text -> Page.href GitHubRepos + "?q=" + urlEncode text
        match! fetchRepoPage url with
        | Ok page -> return ListingLoaded page
        | Error (reason, signIn) -> return ListingUnavailable (reason, signIn)
    }

/// One page of a repo's branches, from a url the SESSION composed — the listing's rule, for
/// the listing's reason (`fetchRepoPage`).
let private fetchBranchPage (url: string) : Async<Result<BranchPage, string>> =
    async {
        let! reply = getText url
        if not reply.Ok then
            return Error (if reply.Body = "" then sprintf "the session answered %d" reply.Status else reply.Body)
        else
            match Codec.fromString RepoPages.branches reply.Body with
            | Ok page -> return Ok page
            | Error reason -> return Error reason
    }

let private fetchRepoBranches (repo: RepoRef) : Async<LaunchBranches> =
    async {
        let owner, name = RepoRef.owner repo, RepoRef.repo repo
        match! fetchBranchPage (Page.href (GitHubBranches (owner, name))) with
        | Ok page -> return BranchesLoaded page
        | Error reason -> return BranchesUnavailable reason
    }

/// Where a pull request comes from, so a pasted link to one can be launched: the one link
/// that has to be asked about before it can be sent.
let private fetchPullHead (repo: RepoRef) (number: int) : Async<Result<PullHead, string>> =
    async {
        let owner, name = RepoRef.owner repo, RepoRef.repo repo
        let! reply = getText (Page.href (GitHubPullHead (owner, name, string number)))
        if not reply.Ok then
            return Error (if reply.Body = "" then sprintf "the session answered %d" reply.Status else reply.Body)
        else
            return Codec.fromString RepoPages.pullHead reply.Body
    }

// --- Uploads into the artifacts ------------------------------------------------------------
// The bytes of every file a person handed this page to send, kept until the model lets them go
// (`ClientEffect.ForgetUpload`), with the request carrying them while one is out. What happens
// to them is the model's (`Uploads`); this keeps them and sends them, through the one request
// that reports progress (`Fable.BrowserExtras.Requests`).

let private keptUploads = Collections.Generic.Dictionary<string, Browser.Types.File * (unit -> unit) option> ()

/// Send the bytes kept under `id`: as the next version of `name`, or into the staging area under
/// `id` for the message they are attached to. The session's 4xx is a refusal a second try would
/// meet again; no answer, or a 5xx, is a try that may yet go.
let private sendUpload (peer: PeerId) (id: string) (name: string) (into: UploadInto) (onProgress: int64 -> unit) : Async<UploadAnswer> =
    let route =
        match into with
        | UploadInto.Artifacts ->
            Content.ArtifactRef.directoryOf name
            |> Result.map (fun content -> ContentUpload content, [ SessionRoute.uploaderHeader, PeerId.value peer ])
        | UploadInto.Message _ -> UploadId.create id |> Result.map (fun upload -> StagedUpload upload, [])
    match keptUploads.TryGetValue id, route with
    | (false, _), _ -> async.Return (UploadAnswer.Refused "this page no longer has the file. Choose it again.")
    | _, Error reason -> async.Return (UploadAnswer.Refused reason)
    | (true, (file, _)), Ok (route, headers) ->
        Async.FromContinuations (fun (resolve, _, _) ->
            let answered (status: int) (said: string) =
                let said = if String.IsNullOrWhiteSpace said then sprintf "the session answered %d" status else said
                if status >= 200 && status < 300 then resolve UploadAnswer.Uploaded
                elif status >= 400 && status < 500 then resolve (UploadAnswer.Refused said)
                else resolve (UploadAnswer.Failed said)
            let abort =
                Fable.BrowserExtras.Requests.put
                    (Page.href route)
                    headers
                    file
                    (fun loaded -> onProgress (int64 loaded))
                    answered
                    (fun reason -> resolve (UploadAnswer.Failed reason))
            keptUploads.[id] <- (file, Some abort))

let private forgetUpload (id: string) : unit =
    match keptUploads.TryGetValue id with
    | true, (_, Some abort) ->
        keptUploads.Remove id |> ignore
        abort ()
    | true, (_, None) -> keptUploads.Remove id |> ignore
    | false, _ -> ()

// The pictures attached to drafts, as the composer draws them: the file, and the `blob:` address
// made of it on first look. Kept apart from `keptUploads` because a picture stays on the draft
// after its bytes have gone to the session; it goes when the draft no longer names it
// (`prunePreviews`), which revokes the address.
let private previewFiles = Collections.Generic.Dictionary<string, Browser.Types.File * string option> ()

let private rememberPreview (id: string) (file: Browser.Types.File) : unit =
    if file.``type``.StartsWith "image/" then previewFiles.[id] <- (file, None)

let private previewOf (id: string) : string option =
    match previewFiles.TryGetValue id with
    | true, (_, Some url) -> Some url
    | true, (file, None) ->
        let url = Fable.BrowserExtras.ObjectUrls.create file
        previewFiles.[id] <- (file, Some url)
        Some url
    | false, _ -> None

let private prunePreviews (model: ClientModel) : unit =
    let named = model.Synced.Attachments |> Map.toSeq |> Seq.map (fun (id, _) -> UploadId.value id) |> Set.ofSeq
    for id in List.ofSeq previewFiles.Keys do
        if not (Set.contains id named) then
            match previewFiles.[id] with
            | _, Some url -> Fable.BrowserExtras.ObjectUrls.revoke url
            | _, None -> ()
            previewFiles.Remove id |> ignore

// --- The read surface's stream (Plan 15) --------------------------------------------------
// `EventSource` rather than the repo's fetch-based SSE reader: it is the browser's own SSE
// client, it reconnects on its own, and it carries the session cookie same-origin — which
// is the whole authentication story for a route that is cookie-gated.
//
// ONE connection carries every query. It is opened once at start and never closed: there
// is nothing to re-probe on, because a value arrives when it changes rather than when
// somebody looks.

/// The stream, with the handler already on it: opened, subscribed, handed back. The caller
/// keeps nothing — it never closes this, per the paragraph above — so what comes back is the
/// source itself rather than anything this client would have to remember how to undo.
let private openQueryStream (url: string) (onFrame: string -> unit) : EventSource =
    let source = EventSource.create url
    source.onmessage <- fun message -> onFrame (string message.data)
    source

// --- Entry -----------------------------------------------------------------------------

let private start () =
    async {
        Opening.booted ()
        let peerId =
            match PeerId.create (persisted "yession/peer-id" (mintId "peer")) with
            | Ok id -> id
            | Error e -> failwith e
        let displayName = persisted "yession/peer-name" (PeerName.random (Random ()))
        let doc = Y.Doc.Create ()
        // Seed from the shell. The session id was already SSR'd into the model
        // (`Signalling.bootstrapHtml`) and then dropped on hydration, so `data-session-id`
        // rendered on the server, blanked, and only came back once `PeerAccepted` landed.
        // Plan 11 makes that load-bearing rather than cosmetic: the reconnect offer names
        // the session to reopen, and it appears precisely when no `PeerAccepted` has
        // happened.
        let session =
            metaContent Dom.sessionMetaName
            |> Option.bind (fun value ->
                match SessionId.create value with
                | Ok id -> Some id
                | Error _ -> None)
        let initial =
            { ClientModel.init { PeerId = peerId; DisplayName = displayName } with
                Session = session
                Manager = metaContent Dom.managerMetaName
                EphemeralStorage = (metaContent Dom.ephemeralStorageMetaName).IsSome
                // The server's build: this bundle is one of its assets and has no version
                // of its own to report.
                Build = metaContent Dom.buildMetaName
                // The one place that can answer whether there is a store at all: the model
                // starts `Reading` because the SERVER renders this shell too and has no idea
                // what the browser can do.
                LocalCopy = if canKeepHistory () then LocalCopy.Reading else LocalCopy.Unkeepable
                // Asked of the stylesheet's own breakpoint, once: whether the pane would sit
                // BESIDE the chat here, which is what makes opening it unasked a courtesy
                // rather than the conversation taken off the screen (P1-4). The model decides
                // when, and whether anything else has answered first (`openOfItself`).
                PaneOpensItself = PaneShell.onDesktop ()
                // The breakpoint, and a desktop collapse this browser remembered — the answer
                // the served shell's inline script has already painted, so the first render
                // agrees with it rather than opening the column it just shut.
                Column =
                    { Column.initial with
                        Wide = PaneShell.onDesktop ()
                        Collapsed =
                            try Browser.WebStorage.localStorage.getItem "yession.nav" = "collapsed"
                            with _ -> false } }
            // What this browser had open in this session's pane (P0-4), read before the first
            // render so the column comes back open in the same paint that takes over the
            // served shell. The served shell painted it shut — the server cannot see this
            // browser's storage — so a reload into an open pane is one move, never two.
            |> ClientModel.remembered (session |> Option.bind PaneShell.Memory.read)

        // The connection is wired later (after persistence and signalling); the interrupt
        // control holds this ref so everything else works before — and without — the
        // network (local first). `dispatchRef` lets the connection driver feed inbound
        // frames into the same Elmish loop the view dispatches into.
        let mutable connectionRef : Client.Connection option = None
        let mutable dispatchRef : (ClientMsg -> unit) = ignore

        // The doc's roots by name: each rich body's live Y.XmlFragment (a top-level root keyed
        // by BodyKey, so the editor and the Session bind the same fragment), and the
        // plain-text roots the terminal composers live in (Plan 13), resolved the same way.
        let registry = BodyRegistry doc
        let texts = TextRegistry doc
        // Where this peer's caret stands, to the character (`Carets`): the page's, so it
        // outlives every channel, and read by each one as it sends.
        let carets = Carets ()
        // A caret moved: kept once per frame, when it moved at all. A change of field is told
        // to the model, which decides whether and when it reaches anybody
        // (`ClientModel.presenceToSend`); a move within the field goes straight to the
        // connection, if the latest model says the page is linked (`Client.Ports.sendPosition`).
        // That model is read off the renderer, which does not exist yet: the reporter is an
        // action the view is built with.
        let mutable modelHeld : unit -> ClientModel option = fun () -> None
        let sendFocus =
            Render.focusReporter
                carets
                (fun field -> dispatchRef (CaretMovedMsg field))
                (fun () -> modelHeld () |> Option.iter (Client.Ports.sendPosition connectionRef))

        // The collaborative text behind a field somebody's caret is in, for the fields worn by
        // a plain `<input>` — which report char offsets and so need the type to measure them
        // against. A body reports its own relative selection from inside its editor
        // (`Links.ReportFocus`) and never asks here.
        //
        // Neither path is reconstructed locally: the title is a named root and a chapter's
        // name rides its chapter's entry, and where each lives is the codec's answer
        // (`SyncedStateSync`), not a second one kept in step by hand.
        let textOfField (field: FocusField) : Y.Text option =
            match field with
            | Title -> Some (doc.getText "title")
            | ChapterName messageId -> SyncedStateSync.chapterNameText doc (MessageId.value messageId)
            | DraftBody _ | QueueBody _ | TerminalDraftBody _ | TerminalQueuedBody _ -> None

        // The connection panels are TOLD, on the read stream below — nothing here fetches a
        // status. What is left is the one thing a push cannot report: a stream that never
        // delivers. The net for that is the deadline the model declares for every wait
        // (`ClientModel.timers`), which is the clock's to keep and not an answer's.

        // The read surface (Plan 15): subscribe once, fold every frame. A malformed frame
        // is dropped rather than thrown — this is a best-effort push leg, and a stream
        // that dies on one bad line takes the whole surface down with it.
        //
        // Opened by the `/me` probe's authorized branch below, not here. This stream carries
        // the same cookie every other fetch does, so on a cold unauthenticated open it can
        // only 401 — and an EventSource reconnects on its own, so it 401s again and again in
        // the seconds before the login bounce navigates away. Nobody is waiting on a frame
        // that cannot arrive, and the console it was filling is the one anybody debugging a
        // real authorization fault has to read.
        let subscribeRead () =
            openQueryStream
                (Page.href SessionRoute.Queries)
                (fun data ->
                    match Codec.fromString Reads.readFrame data with
                    | Ok (Queried frame) -> dispatchRef (QueryFrameMsg frame)
                    | Ok (Panels (claude, github)) ->
                        dispatchRef (ClaudeStatusMsg claude)
                        dispatchRef (GitHubStatusMsg github)
                    | Ok (McpPanel panel) -> dispatchRef (McpStatusMsg panel)
                    | Error _ -> ())
            |> ignore

        // The side effects a template can't derive from the model. Send routes to the one
        // implementation in `Client.connect` (capture markdown, enqueue, seed the queue fragment).
        let actions : ViewActions =
            { SendDraft = fun peer -> connectionRef |> Option.iter (fun c -> c.SendDraft peer)
              Quote =
                fun peer words ->
                    // Markdown at the end of the body, as a paste is: the body is read out,
                    // the quote added after it and the whole written back in the one
                    // transaction, so the composer sees one edit.
                    let body = registry.Fragment (BodyKey.draft peer)
                    let quoted = words.Trim().Split('\n') |> Array.map (fun line -> "> " + line.TrimEnd()) |> String.concat "\n"
                    let existing = (Markdown.ofFragment body).TrimEnd()
                    let next = if existing = "" then quoted + "\n\n" else existing + "\n\n" + quoted + "\n\n"
                    doc.transact ((fun _ -> Markdown.intoFragment next body), null)
              ReportFieldSelection =
                fun field sel ->
                    // A collaborative input's caret, turned into relative positions over the
                    // `Y.Text` behind that field, so it survives concurrent edits exactly like
                    // a body one. rAF-throttled through the same path as bodies.
                    //
                    // No text, no report: a chapter whose entry has not reached this doc yet
                    // has nothing to measure against, and a position taken against the wrong
                    // type would encode, relay and decode into a caret somewhere else.
                    let focus =
                        sel
                        |> Option.bind (fun (anchor, head) ->
                            textOfField field
                            |> Option.map (fun text ->
                                let enc i = ProseMirror.relPosFromTypeIndex text i |> ProseMirror.encodeRel
                                { Field = field; Pos = { Anchor = enc anchor; Head = enc head } }))
                    sendFocus focus
              TypeIntoTerminal =
                fun id data -> connectionRef |> Option.iter (fun c -> c.TypeIntoTerminal id data)
              SendTerminalDraft =
                fun terminal author -> connectionRef |> Option.iter (fun c -> c.SendTerminalDraft terminal author)
              Upload =
                fun files ->
                    for file in files do
                        let id = mintId "upload"
                        keptUploads.[id] <- (file, None)
                        dispatchRef (UploadPickedMsg (id, file.name, int64 file.size, UploadInto.Artifacts))
              Attach =
                fun author files ->
                    // A GUID, not `mintId`: this id is a key in the shared doc, where every
                    // peer's attachments meet, and a staging file name on the session.
                    let mint () = string (Guid.NewGuid ())
                    for file in files do
                        match UploadId.create (mint ()), QueueId.create (mint ()) with
                        | Ok id, Ok fresh ->
                            keptUploads.[UploadId.value id] <- (file, None)
                            rememberPreview (UploadId.value id) file
                            dispatchRef (AttachPickedMsg (id, file.name, int64 file.size, author, fresh))
                        | Error e, _ | _, Error e -> failwithf "upload id invariant violated: %s" e
              Preview = previewOf
              Morph = PaneShell.morph }

        // Words selected in a message body are offered back as a quote (`ClientModel.Quote`).
        // `selectionchange` is the trigger rather than `copy`: the offer has to stand while the
        // reader is still deciding, and a callout's Copy is too late for one who only meant
        // to select. It fires on every handle drag on a phone, so it is told once the
        // selection has sat still for a moment. Both ends have to be inside a message body, so
        // a selection in the composer, the chrome or the side pane offers nothing.
        let selectionSettle : int option ref = ref None
        let insideBody (node: Browser.Types.Node) =
            let host = if node.nodeType = 1.0 then node :?> Browser.Types.Element else node.parentElement :> Browser.Types.Element
            not (isNull host) && (host.closest ("[" + Dom.Hooks.messageBody + "]")).IsSome
        let selectedWords () : string option =
            let selection = Browser.Dom.window.getSelection ()
            if selection.rangeCount = 0 || selection.isCollapsed || not (insideBody selection.anchorNode && insideBody selection.focusNode)
            then None
            else
                match selection.toString().Trim () with
                | "" -> None
                | words -> Some words
        Browser.Dom.document.addEventListener (
            "selectionchange",
            fun _ ->
                selectionSettle.Value |> Option.iter JS.clearTimeout
                selectionSettle.Value <- Some (JS.setTimeout (fun () -> dispatchRef (SelectionChangedMsg (selectedWords ()))) 300))

        let el = appRoot ()
        // Take over the server-rendered shell: from here Lit owns it. lit-html's `render`
        // inserts its content AFTER a container's existing children rather than replacing
        // them, so the first paint the server rendered would linger beside the live one —
        // clearing once, before the client's first render, is what stops that.
        Elements.clearChildren el

        // The shell fixed to what can be seen, and the room the pane has measured, both here:
        // the served page is gone and nothing is drawn yet, so each costs a layout of next to
        // nothing. After the first render each cost the whole page laid out or styled again,
        // the fixing in the task that opens the page and the split in the render that shows the
        // conversation (`PaneShell.followVisualViewport`, `PaneShell.room`). The room is
        // measured with the shell already fixed, as it stands at every measuring after this.
        PaneShell.followVisualViewport el
        let room = PaneShell.room ()

        // The render, composed here and run by Elmish on every model change. What it needs of
        // the session it is handed as links, because the connection is wired later — and
        // because the shell harness runs the same render with no session at all.
        let renderer =
            Render.create
                { Doc = doc
                  Registry = registry
                  Texts = texts
                  PeerId = peerId
                  Root = el
                  Actions = actions
                  Dispatch = fun msg -> dispatchRef msg
                  Carets = carets
                  Links =
                    { SendDraft = fun author -> connectionRef |> Option.iter (fun c -> c.SendDraft author)
                      SendTerminalDraft =
                        fun terminal author -> connectionRef |> Option.iter (fun c -> c.SendTerminalDraft terminal author)
                      ReportFocus = sendFocus } }
        let setState (model: ClientModel) (dispatch: Ylmish.Program.Message<ClientMsg> -> unit) =
            dispatchRef <- fun msg -> dispatch (Ylmish.Program.Message.User msg)
            renderer.SetState model
            prunePreviews model
            Opening.saw model

        let launchReads : Client.LaunchReads =
            { Client.LaunchReads.Listing = fetchRepoListing
              Client.LaunchReads.Page = fun cursor -> fetchRepoPage (Page.href GitHubRepos + "?page=" + urlEncode cursor)
              Client.LaunchReads.Branches = fetchRepoBranches
              Client.LaunchReads.BranchPage =
                fun repo cursor ->
                    let owner, name = RepoRef.owner repo, RepoRef.repo repo
                    fetchBranchPage (Page.href (GitHubBranches (owner, name)) + "?page=" + urlEncode cursor)
              Client.LaunchReads.PullHead = fetchPullHead }

        Client.makeProgram
            { Client.Ports.Connection = (fun () -> connectionRef)
              Client.Ports.Launch = Some launchReads
              Client.Ports.Panels =
                Some
                    { Client.PanelWrites.Claude = claudeWrite
                      Client.PanelWrites.GitHub = githubWrite
                      Client.PanelWrites.GitHubPoll = githubPoll
                      Client.PanelWrites.Mcp = mcpWrite
                      Client.PanelWrites.Now = nowMillis }
              Client.Ports.Moves = PaneShell.move
              Client.Ports.Clipboard = writeClipboard
              // Cut short whatever wait the lifecycle is in. On a refused peer that wait is
              // indefinite by design, so this is its only way back short of a reload.
              Client.Ports.Retry = fun () -> pokeRetry ()
              // Immutable at a position that never moves, so the browser cache serves a second
              // read. A keyframe that does not answer, or does not read, is not a failure: the
              // range still rebases and plays, as the naive slice.
              // Storage is denied in a private window, and a collapse that cannot be
              // remembered is still a collapse that works.
              Client.Ports.Remember =
                function
                | Preference.NavCollapsed collapsed ->
                    try Browser.WebStorage.localStorage.setItem ("yession.nav", (if collapsed then "collapsed" else "open"))
                    with _ -> ()
                | Preference.PaneWidth width -> PaneShell.rememberPaneWidth width
                | Preference.Pane (session, memory) -> PaneShell.Memory.write session memory
              Client.Ports.Keyframe =
                fun terminal seq ->
                    async {
                        match! httpGet (Page.href (TerminalKeyframe (TerminalId.value terminal, seq))) with
                        | Error _ -> return None
                        | Ok answer -> return Codec.fromString Transcripts.keyframe answer.Body |> Result.toOption
                    }
              Client.Ports.ContentText =
                fun file ->
                    async {
                        match! httpGet (Page.href (SessionRoute.Content file)) with
                        | Error _ -> return None
                        | Ok answer -> return Some answer.Body
                    }
              Client.Ports.Uploads =
                Some { Client.UploadPort.Send = sendUpload peerId; Client.UploadPort.Forget = forgetUpload } }
            doc
            { initial with PaneRoom = room }
        |> Client.withTimers Timer.system
        |> Client.withClock (fun () -> System.DateTimeOffset.UtcNow) Timer.system
        |> Program.withSetState setState
        |> Program.run

        renderer.Attach ()
        Unhandled.hear (fun heard -> dispatchRef (PageFaultMsg (pageFault heard)))
        modelHeld <- renderer.Latest

        // The column is beside the chat or a drawer over it according to the stylesheet's
        // breakpoint, which a window resized or a phone turned can cross at any time.
        PaneShell.watchBreakpoint (fun wide -> dispatchRef (ViewportMsg wide))
        PaneShell.followLink ()

        // The local peer's draft slot follows its body: published on the first keystroke,
        // retracted when the composer empties. Watches the body itself, so a keystroke and a
        // merged remote edit settle it and nothing else does.
        DraftSlot.follow doc registry peerId (fun msg -> dispatchRef msg) |> ignore

        // The worker first, because it is what makes the NEXT cold open work; this one is
        // already served. Fire and forget: nothing here depends on it, and a client that
        // cannot have one loses only the offline open.
        registerWorker (Page.href ServiceWorker)

        // Local-first: the doc persists in IndexedDB keyed by the session's address. Cold
        // loads render local state (drafts, queued messages) before — and without — the
        // network; on reconnect the full-state exchange reconciles. Durable history comes out
        // of this client's own store too, regardless of what `/me` is about to say (Plan 20).
        // The probe decides whether this client may CONNECT; it has never had any business
        // deciding whether a client may read what it was already given.
        //
        // And the probe does not wait for it either. The open is started here and `/me` goes
        // at once, so the probe's round trip (and a sign-in in the background, when the session
        // relaunched) overlaps the replay instead of following it: on a phone the replay of a
        // kept session took most of a second before `/me` was asked. The transport is opened
        // only once the open has settled (`Client.SessionLifecycle.Ports.Ready` says why).
        //
        // Every step is bounded (`Client.LocalOpen.run`): a store that never answers, or throws
        // what a store throws, is gone without for this page load, and the page says so,
        // rather than holding the connection at `Connecting` for good. A provider whose load runs
        // over is left in place: if it loads late, what it kept merges into the doc like any
        // other update, which is what a CRDT is for.
        //
        // A change the store cannot keep later on (its connection closed under the open page)
        // is lost to this device only: the doc goes on, and so does everything sent to peers.
        // Said once, because a closed store fails every change after it.
        let writeFailedSaid = ref false
        let writeFailed (error: exn) =
            if not writeFailedSaid.Value then
                writeFailedSaid.Value <- true
                JS.console.warn ("yession/doc-store: changes are no longer kept on this device: " + error.Message)
        let docStep =
            async {
                let persistence = Fable.YIndexeddb.create (persistenceKey ()) doc writeFailed
                do! persistence.whenSynced () |> Async.AwaitPromise
            }
        // Started, not awaited: the probe below goes while it runs, and the session leg waits
        // for what it answers.
        let! localOpen =
            Async.StartChild (
                async {
                    let! opened =
                        Client.LocalOpen.run
                            Resilience.Policy.sleep
                            Client.LocalOpen.limit
                            (Client.LocalOpen.expected DomException.name)
                            { Doc = docStep
                              History = openHistoryCache ()
                              Transcripts = openTranscriptCaches () }
                            (fun msg -> dispatchRef msg)
                    // The replayed doc is state that did not arrive as a body change, so settle
                    // the rule against it explicitly: a doc stored before publication followed
                    // the body can hold an empty-bodied slot, and this is where it goes.
                    DraftSlot.settle doc registry peerId (fun msg -> dispatchRef msg)
                    return opened
                })

        // Authorization: probe `/me` for a peer token. A 401 is a page with no sign-in for
        // this launch of the session, and every way here can be one: the Manager's `/open`
        // sends a browser to this shell whether or not it holds a cookie (`ManagerUi`'s
        // `openingPage` says why), and so does a bookmark, a home-screen icon or an expired
        // cookie. The page then signs in in the background (below) and is painted once. A
        // NETWORK failure (offline, session down) is `Retrying` with its reason, and the
        // probe is asked again until the session answers: the local-first shell — IndexedDB
        // doc plus the event ranges in this client's own store — stays fully usable
        // meanwhile, and the model says why it is alone and that it is still trying.
        let ask () =
            async {
                match! fetchMe (Page.href Me) Client.Probe.deadline.TotalMilliseconds with
                | Error detail -> return Error (Client.ChannelFault.describe (Client.ChannelUnreachable detail))
                | Ok answer -> return Ok answer
            }
        let reach () =
            Client.SessionLifecycle.reach (Client.SessionLifecycle.supervision jsRandom) ask waitBeforeRetry (fun msg -> dispatchRef msg)
        let! first = reach ()
        // A session keeps its sign-ins for one launch, so a first visit to this launch, and
        // the page of a session that relaunched, is signed out here. It signs in in the
        // background, at the address the refusal named, and asks again, and the person sees
        // one page and no second load. Where that does not work, or the refusal named no
        // address, the page leaves for the sign-in (`/login`: code + PKCE via the Manager),
        // which lands back on this shell, loaded a second time.
        let! reached =
            async {
                match first with
                | Some (ProbeUnauthorized (Some authorize)) ->
                    match! signInInTheBackground authorize with
                    | true -> return! reach ()
                    | false -> return first
                | other -> return other
            }
        match reached with
        | None -> ()
        | Some (ProbeUnauthorized _) -> renavigateTo (Page.href Login)
        | Some (ProbeAuthorized me) ->
            Opening.reached [ OpenMark.Authorized ]
            // Authenticated: the read stream has a cookie that will be accepted, and its
            // opening frames are what fill the panels and the query surface alike.
            subscribeRead ()
            // `me.DisplayName` is the attributed user's real name, when `/me` had one
            // (see `Signalling.fs`) — carried into OUR OWN `PeerHello` instead of the
            // random one so the durable `PeerJoined` this join appends records the name a
            // person actually goes by. Falling back to the random `displayName` when the
            // probe had none (unattributed access) keeps that case exactly as it was.
            let effectiveDisplayName =
                me.DisplayName |> Option.filter (fun name -> name <> "") |> Option.defaultValue displayName
            let hello =
                { PeerId = peerId
                  DisplayName = effectiveDisplayName
                  Token = me.PeerToken }
            // Events come over HTTP by CURSOR: a client asks from the position it has folded
            // through and is answered with a range whose bounds never move, so history is
            // served out of this client's own Cache API store and only what is past its
            // position reaches the Session. The HTTP cache holds none of it — every
            // response on that surface is `no-store`, because a second copy there would be a
            // spare nobody reads. Availability hints still arrive over the data channel. The
            // same-origin auth cookie rides each fetch, so no token in the URL (history stays
            // clean).
            //
            // Both resilience policies are composed HERE, at the transport, and nowhere else:
            // `Client.connect` is handed a feed that has already spent its retries, so the read
            // loop only ever sees a settled outcome and the application code holds no notion of
            // retrying, backoff, or attempt counts. Interim progress is the policy's to report,
            // which is the one thing a settled outcome cannot carry.
            let connectOptions (opened: Client.LocalOpen.Opened) : Client.ConnectOptions =
                let feed =
                    // `storing` sits UNDER the policy, so only a settled answer is kept — a
                    // retried fetch stores once, and a failed one stores nothing. It is applied
                    // INSIDE `aheadOf` rather than here, because which of the two addresses that
                    // feed asks for is keepable is the feed's own knowledge: a plan is a question
                    // about now, a range is the answer for ever.
                    Client.EventFetch.aheadOf opened.History httpGet Page.href None
                    |> Resilience.Policy.guard
                        (Client.EventFetch.policy Resilience.Policy.sleep jsRandom (fun attempt ->
                            Client.EventFetch.retrying attempt
                            |> Option.iter (fun failure -> dispatchRef (ReadRetryingMsg failure))))
                // Terminal history rides the same HTTP leg, by the same cursor, for the same
                // payoff: a reload replays a terminal out of this client's own store and only
                // what happened since crosses the network. No resilience policy on it — unlike
                // the event feed, a failed read here is re-armed by the next record or
                // availability hint that arrives, so there is nothing for a retry schedule to add.
                let transcripts =
                    Client.TranscriptFetch.overHttp opened.Transcripts httpGet Page.href None
                { Client.ConnectOptions.defaults with
                    FetchEvents = Some feed
                    FetchTranscripts = Some transcripts
                    // A terminal's screen seeds this client's emulator. The transcript stays
                    // the record; this is the view, and a peer that arrives mid-session gets
                    // one frame instead of every byte the terminal ever printed.
                    OnTerminalSnapshot = fun id keyframe -> renderer.Screens.Snapshot id keyframe }
            let openChannel () = connectChannel (absolute (Page.href Signal))

            // The session leg. The RULES — wait for the page's own open, announce, open, serve,
            // and come back only for a session that was accepted — are
            // `Client.SessionLifecycle`; this supplies the browser's ports and nothing else.
            do!
                Client.SessionLifecycle.run
                    (Client.SessionLifecycle.supervision jsRandom)
                    { Open = openChannel
                      // On the stores the open settled on: a store whose step failed is the one
                      // that keeps nothing by then. Asked once, so the feed is built once and
                      // keeps what it fetched ahead across a reconnect.
                      Ready = async { let! settled = localOpen in return connectOptions settled }
                      Serve =
                        fun options dispatch carrier ->
                            async {
                                // Supervised at the transport boundary, exactly as the event
                                // feed's resilience policy is composed here and nowhere else:
                                // `Client.connect` receives a channel that already knows how to
                                // notice its own death, and holds no notion of heartbeats.
                                //
                                // Its verdict is said out loud: a link the heartbeat ended
                                // reads, from the page, exactly like a network that dropped,
                                // and the two have different causes (a busy page misses its
                                // own pongs).
                                let channel =
                                    Link.supervise
                                        { Link.LinkPolicy.shipped with
                                            Observe =
                                                function
                                                | Link.LinkDied reason -> JS.console.debug ("yession/link: closed, " + reason)
                                                | Link.LinkProbed _ -> () }
                                        carrier
                                let connection =
                                    Client.connect
                                        options
                                        doc
                                        registry
                                        texts
                                        carets
                                        hello
                                        dispatch
                                        channel
                                connectionRef <- Some connection
                                do! connection.Run
                                connectionRef <- None
                            }
                      // Always `true`: a page that is still open is a client that still wants
                      // its session. The lifecycle ends when the page does.
                      WaitBeforeRetry = waitBeforeRetry
                      Dispatch = fun msg -> dispatchRef msg }
    }

Async.StartImmediate (start ())
