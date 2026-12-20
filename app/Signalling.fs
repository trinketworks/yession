module Yession.Host.Signalling

// HTTP serves static app bootstrap, temporary WebRTC signalling, and the read-only history
// surfaces — the event log and the terminal transcripts,
// both read by cursor. A client sends the position it has folded through
// (`/events/after/{n}`, `/terminals/{t}/after/{n}`) and this redirects to the range it chose
// (`/events/{first}-{last}`, `/terminals/{t}/{first}-{last}`), whose bounds do not move — so
// those bytes are the same for ever and a client can keep them, the growing tail included.
// Everything interactive stays
// on the data channel (technical-design.md §2.3). `/signal` accepts a peer's offer and returns the
// Session's answer; the established data channel becomes a session `FrameChannel`.

open Fable.Core.JsInterop
open Fable.NodeExtras
open Node.Api
open Node.Buffer
open Yession.Domain
open Yession.Domain.Link
open Yession.Session
open Yession.Host.Interop
open Yession.Host.WebRtc
open Fable.NodeDataChannel
open Yession.App
open Yession.App.Codecs
open Thoth.Json
open Thoth.Json.Net

/// The static bootstrap page is the client shell itself, rendered from the initial model.
/// The browser hydrates it and connects back over WebRTC; serving the same `View` keeps a
/// single source of truth for the shell markup. The local display name is assigned
/// randomly in the browser, so the server-rendered placeholder is left blank. The page
/// embeds the serving session's id, so the browser can key its local doc store by
/// session before (and without) any connection.
let private bootstrapHtml (sessionId: SessionId) (mount: string) (managerOrigin: string option) (ephemeralStorage: bool) (assets: AssetBuild) (nonce: string) =
    let placeholderPeer =
        match PeerId.create "browser" with
        | Ok peerId -> { PeerId = peerId; DisplayName = "" }
        | Error e -> failwith e
    // Seed the serving session id so the secondary identifier renders on first paint (the
    // browser re-learns it from `PeerAccepted` once connected), and this process's build so
    // the sidebar's foot says which Yession is serving.
    Ssr.page nonce sessionId mount managerOrigin ephemeralStorage assets
        { ClientModel.init placeholderPeer with Session = Some sessionId; Build = Some Version.current }

let private encodeUriComponent (value: string) : string = Fable.Core.JS.encodeURIComponent value

/// The auth-gated event-log read surface: a cursor, and the ranges it resolves to.
type EventsEndpoint =
    { /// Validates a `?token=` peer token (minted by this process via `/me`) — the
      /// cookie-less access path (Node tests, headless clients).
      ValidateToken : string -> bool
      /// The bounds of the answer to a cursor — `None` when the caller is already
      /// current, which is what makes `204` rather than an empty range the answer to
      /// "nothing has happened since". The server picks these; no client ever does.
      BoundsAfter : EventOffset option -> Async<(int64 * int64) option>
      /// The JSONL-encoded envelope lines at offsets `[first, last]`, or `None` when the
      /// log has not reached `last` — a range that does not exist yet is not a short
      /// answer, it is a 404.
      ReadRange : int64 -> int64 -> Async<string list option>
      /// The bounds of the next several answers, so a caller a long way behind can ask for
      /// them at once instead of a round trip apiece. Empty when the caller is current —
      /// the plural of `BoundsAfter`'s `None`, and answered the same way, with `204`.
      RangesAhead : EventOffset option -> Async<(int64 * int64) list> }

/// The same surface for a terminal's transcript (Plan 13, cursored in Plan 22) — separate
/// because the resource is a terminal's, not the session's, so every read takes the id it
/// belongs to. What a missing transcript means depends on which leg asked: a CURSOR answers
/// `204` (there are no lines you have not seen, and there being none at all is one way for
/// that to be true), while a RANGE answers `404` (this address promised lines that are not
/// there).
type TranscriptEndpoint =
    { ValidateToken : string -> bool
      /// The raw terminal segment off the path, deliberately unvalidated here — parsing it
      /// into a `TerminalId` is the endpoint's job, and an unparseable one is simply a
      /// terminal that does not exist.
      BoundsAfter : string -> int option -> Async<(int * int) option>
      ReadRange : string -> int -> int -> Async<string list option>
      /// The keyframe for one transcript line (Plan 14, stage 3), as its encoded JSON.
      /// `None` covers both "no such terminal" and "no keyframe at that line" — a client
      /// asking for one it cannot get plays the range without it, and says so.
      ReadKeyframe : string -> int -> Async<string option> }

/// Start the HTTP bootstrap + signalling server. For each offer posted to `/signal`, an
/// answering peer connection is created; when its data channel opens, the resulting frame
/// channel is handed to `onConnection`. When `events` is given, the event cursor and the
/// ranges it resolves to are served, gated by the auth cookie or a minted `?token=`. When
/// `auth` is given, the login surface
/// (`/login`, `/callback`, `/me`) rides the same server; the SHELL stays ungated and
/// cacheable — offline-first — because it is a pure function of the session id with no
/// content and no secrets; authorization gates the data surfaces, and the browser client
/// renavigates to `/login` when `/me` says it must.
/// Start the bootstrap/signalling server. Returns the server AND `closeConnections`:
/// close every peer connection this server accepted and resolve once libdatachannel has
/// reported each one closed — the deterministic drain a stopping Host runs before any
/// global teardown (no live native objects may outlive it).
/// `extraRoutes` composes additional HTTP routes onto the same server (Plan 08: the
/// session's connection surface, defined later in compile order): tried before the
/// final 404, `false` = not this handler's path.
let start
    (sessionId: SessionId)
    (onConnection: FrameChannel<string> -> unit)
    (events: EventsEndpoint option)
    // The per-terminal transcript cursor and its ranges, when this session has terminals
    // (Plan 13, Plan 22). Gated by the same cookie-or-token check the event surface uses,
    // and read the same way: a cursor in, a range back, kept by the client.
    (transcripts: TranscriptEndpoint option)
    (auth: SessionAuth.Auth option)
    (extraRoutes: (IncomingMessage -> ServerResponse -> bool) option)
    (mintPeerToken: PeerAttribution -> string)
    // The path this session is served under (`""` at an origin root).
    // The proxy forwards the PUBLIC path unchanged and the session strips its own prefix
    // — the opposite contract (proxy strips, session serves at root) would make
    // correctness depend on per-proxy rewriting behaviour that cannot be tested here.
    (mount: string)
    // The Manager's public origin, baked into the shell (Plan 11). Computed once with the
    // page: this is a deployment fact, fixed at boot, not something that varies per
    // request — which is why the shell stays a single cached string.
    (managerOrigin: string option)
    // Whether this deployment's sessions change address between launches (Plan 12). A
    // deployment fact, fixed at boot like the mount and the origin beside it.
    (ephemeralStorage: bool)
    (port: int)
    : Async<HttpServer * (unit -> Async<unit>)> =
    // Read and address the assets ONCE, here, rather than per request. Three things follow,
    // and all three are the point: the shell can name the exact bytes the server will hand
    // out (a per-request read could drift from the document that named it), the immutable
    // URLs are stable for the life of the process, and the static route stops doing a
    // synchronous `readFileSync` on every hit.
    let assets = Assets.configured ()
    let bootstrapHtml = bootstrapHtml sessionId mount managerOrigin ephemeralStorage assets.Build
    // The shell is a pure function of the session id, the mount, the Manager origin, and the
    // assets it names — all fixed at boot — so its validator is too, and a reload costs a 304
    // instead of the whole document. Taken over the shell WITHOUT a nonce: each 200 carries a
    // fresh one (`Ssr.ContentPolicy`), and the document is otherwise the same bytes.
    let shellEtag = sprintf "\"%s\"" (contentDigest (Some (bootstrapHtml "")))
    // The worker, computed once with the page for the same reason the page is: it is a pure
    // function of this build and this mount, and a per-request render could only drift from
    // the document that registers it. The program is the set's own (`AssetFile.service-worker`)
    // and what this build changes goes in front of it as data — `None` where the set was never
    // built, which is the same developer case `Assets.serve` answers for every other file.
    let serviceWorkerScript =
        let inWorker (route: SessionRoute) = RelativeUrl.inDocument DocumentBase.serviceWorker (SessionRoute.relative route)
        let config : WorkerConfig.Config =
            { WorkerConfig.Config.Build = AssetBuild.digest assets.Build
              Shell = inWorker Shell
              Assets = SessionRoute.assetsPrefix
              // The set this build actually left on disk, read from the same map the server
              // answers from. A list written by hand here would be a second thing that has to
              // agree with the build, which is exactly what the set-wide digest exists to avoid.
              Keep =
                assets.Files
                |> Map.toList
                |> List.map (fun (path, _) -> inWorker (Asset (AssetBuild.digest assets.Build, path))) }
        Map.tryFind (AssetFile.path AssetFile.``service-worker``) assets.Files
        |> Option.map (fun program -> WorkerConfig.script config (program.toString BufferEncoding.Utf8))
    // Every answered peer connection, so a stopping Host can drain them. Each one is also
    // closed by itself: when its channel ends, or when none has opened in time
    // (`Answering.shipped`), so an attempt a browser gave up on is not held for the life of
    // the session.
    let connections = Answering.create ()
    let routeOf (req: IncomingMessage) = SessionRoute.parseUnder mount req.``method`` (pathnameOf req.url)
    let authorized (req: IncomingMessage) (url: string) (validateToken: string -> bool) =
        (match auth with
         | Some a -> a.IsAuthenticated req
         | None -> false)
        || (queryParamOf url "token" |> Option.map validateToken |> Option.defaultValue false)
    let unauthorized (res: ServerResponse) =
        res.writeHead (401, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
        res.``end`` "unauthorized"

    let notFound (res: ServerResponse) =
        res.writeHead (404, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
        res.``end`` "not found"

    /// A sign-in asked for before the session has registered with its Manager, which has no
    /// address to send it to (`SessionAuth.Auth.BeginLogin`). Unreachable in practice: the
    /// session registers before it prints its readiness line.
    let stillRegistering (res: ServerResponse) =
        res.writeHead (503, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
        res.``end`` "session is still registering with its manager"

    /// A request this route cannot act on, said in the answer rather than by failing inside
    /// the handler. The signalling POST is the one route whose body is a peer's, so it is
    /// the one that has to refuse.
    let badRequest (why: string) (res: ServerResponse) =
        res.writeHead (400, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
        res.``end`` why

    /// Write a JSONL range. Shared by the event log and the transcripts, because the argument
    /// is identical: bounds that never move over an append-only sequence make the answer the
    /// same bytes for ever, and the copy that matters is the client's own.
    let writeLines (lines: string list) (res: ServerResponse) =
        res.writeHead (
            200,
            [ ResponseHeader.ContentType "application/x-ndjson; charset=utf-8"
              ResponseHeader.CacheControl "no-store" ])
        res.``end`` (lines |> List.map (fun l -> l + "\n") |> String.concat "")

    /// Redirect a cursor to the range that answers it. An absolute-path Location, built from
    /// the mount this session is served under: a RELATIVE one would resolve against the
    /// cursor's own path (`…/events/after/99`, `…/terminals/t/after/99`) and land two
    /// segments deep. The token rides along when the caller used one — a redirect drops the
    /// query, and the cookie-less path would arrive unauthorized.
    ///
    /// One function for both feeds, because both cursors mean the same thing and a second
    /// copy of this would be a second chance to get the mount or the token wrong.
    /// Where a route is, as this caller must ask for it: under this session's mount, with
    /// the caller's token carried over. ONE rule, because two surfaces hand out addresses —
    /// the cursor's redirect below and the plan above — and a second copy of it is a second
    /// chance to drop the mount or the token, which the cookie-less path arrives
    /// unauthorized without.
    let addressOf (url: string) (route: SessionRoute) : string =
        let path = RelativeUrl.under mount (SessionRoute.relative route)
        match queryParamOf url "token" with
        | Some token -> sprintf "%s?token=%s" path (encodeUriComponent token)
        | None -> path

    let redirectTo (url: string) (route: SessionRoute) (res: ServerResponse) =
        let target = addressOf url route
        res.writeHead (307, [ ResponseHeader.Location target; ResponseHeader.CacheControl "no-store" ])
        res.``end`` ""

    /// A cursor whose caller is already current. `204` rather than an empty range, because
    /// an empty range is a resource a client would keep, and "nothing yet" is exactly the
    /// thing that stops being true.
    let noContent (res: ServerResponse) =
        res.writeHead (204, [ ResponseHeader.CacheControl "no-store" ])
        res.``end`` ""

    /// The cursor. Never carries events and never caches: it answers where the events
    /// this caller has not seen are, and that moves.
    let serveCursor (endpoint: EventsEndpoint) (req: IncomingMessage) (url: string) (after: EventOffset option) (res: ServerResponse) =
        if not (authorized req url endpoint.ValidateToken) then unauthorized res
        else
            Async.StartImmediate (
                async {
                    match! endpoint.BoundsAfter after with
                    | None -> noContent res
                    | Some (first, last) -> redirectTo url (Events (first, last)) res
                })

    /// The events themselves, at an address that names its bounds — the same answer for
    /// ever, which is why the client keeps it. `no-store` all the same: the copy that
    /// matters is the one the client puts in its own store, and a second one in the HTTP
    /// cache would be a spare nobody reads.
    let serveRange (endpoint: EventsEndpoint) (req: IncomingMessage) (url: string) (first: int64) (last: int64) (res: ServerResponse) =
        if not (authorized req url endpoint.ValidateToken) then unauthorized res
        else
            Async.StartImmediate (
                async {
                    match! endpoint.ReadRange first last with
                    | Some lines -> writeLines lines res
                    | None -> notFound res
                })

    /// What is ahead of a cursor, as addresses. One line each, in log order, in the same
    /// relative form every other address here is written in — so a client fetches what it is
    /// given and keeps each answer under the address it was given, exactly as it does with
    /// the one a cursor redirects to.
    ///
    /// `no-store`, like the cursor: which addresses are ahead of you is a fact about now.
    /// What they POINT at is immutable, which is the whole point, and is the range's business
    /// rather than this one's.
    let serveAhead (endpoint: EventsEndpoint) (req: IncomingMessage) (url: string) (after: EventOffset option) (res: ServerResponse) =
        if not (authorized req url endpoint.ValidateToken) then unauthorized res
        else
            Async.StartImmediate (
                async {
                    match! endpoint.RangesAhead after with
                    | [] -> noContent res
                    | ranges ->
                        writeLines (ranges |> List.map (fun (first, last) -> addressOf url (Events (first, last)))) res
                })

    /// A terminal's cursor, and its range — the event pair one feed over.
    /// The two differ from their event counterparts in exactly one place, the terminal id,
    /// and in nothing about what a cursor or a range MEANS.
    let serveTranscriptCursor
        (endpoint: TranscriptEndpoint)
        (req: IncomingMessage)
        (url: string)
        (terminal: string)
        (after: int option)
        (res: ServerResponse)
        =
        if not (authorized req url endpoint.ValidateToken) then unauthorized res
        else
            Async.StartImmediate (
                async {
                    match! endpoint.BoundsAfter terminal after with
                    // A terminal with no transcript answers the same as one with nothing new:
                    // a cursor is asked "where are the lines I have not seen", and "there are
                    // none" is the honest answer to both. A 404 here would tell a client that
                    // a terminal it can SEE does not exist.
                    | None -> noContent res
                    | Some (first, last) -> redirectTo url (TerminalTranscriptRange (terminal, first, last)) res
                })

    let serveTranscriptRange
        (endpoint: TranscriptEndpoint)
        (req: IncomingMessage)
        (url: string)
        (terminal: string)
        (first: int)
        (last: int)
        (res: ServerResponse)
        =
        if not (authorized req url endpoint.ValidateToken) then unauthorized res
        else
            Async.StartImmediate (
                async {
                    match! endpoint.ReadRange terminal first last with
                    // `no-store` for the same reason the event ranges are: the copy that
                    // matters is the one the client puts in its own store, and a second one
                    // in the HTTP cache would be a spare nobody reads.
                    | Some lines -> writeLines lines res
                    | None -> notFound res
                })

    let serveKeyframe
        (endpoint: TranscriptEndpoint)
        (req: IncomingMessage)
        (url: string)
        (terminal: string)
        (seq: int)
        (res: ServerResponse)
        =
        if not (authorized req url endpoint.ValidateToken) then unauthorized res
        else
            Async.StartImmediate (
                async {
                    match! endpoint.ReadKeyframe terminal seq with
                    | Some json ->
                        res.writeHead (
                            200,
                            [ ResponseHeader.ContentType "application/json; charset=utf-8"
                              ResponseHeader.CacheControl CachePolicy.keyframe ])
                        res.``end`` json
                    | None -> notFound res
                })

    // The routes this server owns, dispatched by one match over `SessionRoute` — so the
    // paths it serves, the paths the shell emits, and the paths the browser fetches are
    // one declaration, and a route added there fails this build until it is handled here.
    // The connection-panel routes (`ClaudeStatus`/`Claude`, `GitHubStatus`/`GitHub`), the
    // repo picker's (`GitHubRepos`/`GitHubBranches`), the
    // query stream, the content route (`Content`, served by the artifact store, which owns
    // the containment check) and the model catalogue are the session's too but live in `extraRoutes`
    // (defined later in compile order), so they fall through to it exactly as an unknown
    // path does.
    let handler (req: IncomingMessage) (res: ServerResponse) =
        let handleWithExtraRoutes () =
            let handledByExtra =
                match extraRoutes with
                | Some tryRoutes -> tryRoutes req res
                | None -> false
            if not handledByExtra then
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "not found"
        match routeOf req with
        | Some Signal ->
            readBody req (fun body ->
                match Sdp.parse body with
                | None -> badRequest "no session description" res
                | Some { Kind = SdpKind.Answer } -> badRequest "an answer is not an offer" res
                | Some offer ->
                    Async.StartImmediate(
                        async {
                            match! Answering.answer Answering.shipped connections onConnection offer.Sdp with
                            | Ok answer ->
                                res.writeHead (200, [ ResponseHeader.ContentType "application/json" ])
                                res.``end`` answer
                            // Said, not hung: the browser counts a refusal as an attempt that
                            // failed, and tries again on its schedule.
                            | Error why ->
                                res.writeHead (503, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
                                res.``end`` why
                        }))
        | Some Shell ->
            // The document that NAMES the fingerprinted assets, so it is the one thing that
            // must never be served stale — a cached shell pins the whole UI to the build it
            // was rendered against. Revalidated every time; the ETag makes that a 304.
            //
            // A 304 carries NO policy. The browser keeps the document it holds, with the nonce
            // that document was sent with, and a 304's headers replace the stored ones: a fresh
            // policy on it would name a nonce the kept document does not carry, and its one
            // inline script would be refused.
            if headerOf req "if-none-match" = Some shellEtag then
                res.writeHead (304, [ ResponseHeader.CacheControl CachePolicy.shell; ResponseHeader.ETag shellEtag ])
                res.``end`` ""
            else
                let nonce = Ssr.ContentPolicy.nonce ()
                res.writeHead (
                    200,
                    [ ResponseHeader.ContentType "text/html; charset=utf-8"
                      ResponseHeader.CacheControl CachePolicy.shell
                      ResponseHeader.ETag shellEtag
                      Ssr.ContentPolicy.header
                          (Ssr.ContentPolicy.Document.SessionShell (
                              auth
                              |> Option.bind (fun a -> a.Provider ())
                              |> Option.map (fun issuer -> (requestUrl issuer).origin)))
                          nonce ])
                res.``end`` (bootstrapHtml nonce)
        | Some (Asset (build, path)) ->
            // Whatever this build left in its asset directory — the bundle, the stylesheet, a
            // typeface, something added after this line was written. A `build` that is not
            // ours holds nothing, so a stale shell gets a 404 and reloads.
            Assets.serve assets build path (headerOf req "accept-encoding") res
        // The two an INSTALL reads (`WebApp`), and the only routes here served to nobody in
        // particular: a browser fetches a manifest without credentials, and there is nothing
        // in either that a person outside the session could not see from the login page.
        // Neither is fingerprinted — the document names a fixed address and the manifest
        // names the icon — so both revalidate on the shell's policy rather than being
        // cached under an address whose bytes a release can change.
        | Some ServiceWorker ->
            // Same policy as the shell, and for the same reason one level up: this file is
            // what decides which build's assets survive offline, so a stale copy would pin a
            // client to a build that is gone. `no-cache` means revalidate, not "do not keep".
            match serviceWorkerScript with
            | Some script ->
                res.writeHead (
                    200,
                    [ ResponseHeader.ContentType "text/javascript; charset=utf-8"
                      ResponseHeader.CacheControl CachePolicy.shell ])
                res.``end`` script
            | None ->
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
                res.``end`` "not built (run: build)"
        | Some Manifest ->
            res.writeHead (
                200,
                [ ResponseHeader.ContentType "application/manifest+json; charset=utf-8"
                  ResponseHeader.CacheControl CachePolicy.shell ])
            res.``end`` WebApp.manifest
        | Some Icon ->
            res.writeHead (200, [ ResponseHeader.ContentType "image/png"; ResponseHeader.CacheControl CachePolicy.shell ])
            res.``end`` (buffer.Buffer.from (Brand.iconPngBase64, BufferEncoding.Base64))
        | Some Favicon ->
            res.writeHead (
                200,
                [ ResponseHeader.ContentType "image/svg+xml; charset=utf-8"
                  ResponseHeader.CacheControl CachePolicy.shell ])
            res.``end`` Brand.faviconSvg
        | Some (EventsAfter after) ->
            match events with
            | Some endpoint -> serveCursor endpoint req req.url after res
            | None -> notFound res
        | Some (Events (first, last)) ->
            match events with
            | Some endpoint -> serveRange endpoint req req.url first last res
            | None -> notFound res
        | Some (EventsAhead after) ->
            match events with
            | Some endpoint -> serveAhead endpoint req req.url after res
            | None -> notFound res
        | Some (TerminalTranscriptAfter (terminal, after)) ->
            match transcripts with
            | Some endpoint -> serveTranscriptCursor endpoint req req.url terminal after res
            | None -> notFound res
        | Some (TerminalTranscriptRange (terminal, first, last)) ->
            match transcripts with
            | Some endpoint -> serveTranscriptRange endpoint req req.url terminal first last res
            | None -> notFound res
        | Some (TerminalKeyframe (terminal, seq)) ->
            match transcripts with
            | Some endpoint -> serveKeyframe endpoint req req.url terminal seq res
            | None -> notFound res
        | Some Login ->
            // Begin the authorization-code + PKCE dance: 302 to the Manager's authorize
            // endpoint. The Manager's `/open` sends a browser to the shell rather than here,
            // and a shell told 401 by `/me` signs in in the background from the address that
            // answer names (`BackgroundSignIn`), so the shell is painted once. The BROWSER
            // navigates here only where the background sign-in cannot finish, by renavigation
            // from the shell. The cached shell itself never redirects, preserving offline
            // reopen.
            match auth with
            | None ->
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
                res.``end`` "this session has no authorization provider"
            // Already signed in: straight to the shell. A sign-in this browser holds is not
            // restarted — the bounce would only mint the cookie it already carries, three
            // redirects later. `./` relative to `<mount>/login` is the shell, as `/callback`
            // spells it below.
            | Some a when (a.IdentityOf req).IsSome ->
                res.writeHead (302, [ ResponseHeader.Location "./"; ResponseHeader.CacheControl "no-store" ])
                res.``end`` ""
            | Some a ->
                Async.StartImmediate (
                    async {
                        match! a.BeginLogin SignInBy.Navigation with
                        | Some url ->
                            res.writeHead (302, [ ResponseHeader.Location url; ResponseHeader.CacheControl "no-store" ])
                            res.``end`` ""
                        | None -> stillRegistering res
                    })
        | Some Callback ->
            match auth with
            | None ->
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
                res.``end`` "this session has no authorization provider"
            | Some a ->
                Async.StartImmediate (
                    async {
                        match! a.HandleCallback req.url with
                        | Ok signedIn ->
                            match signedIn.By with
                            // `./` relative to `<mount>/callback` is `<mount>/` — the shell,
                            // wherever this session is mounted, with no prefix to know.
                            | SignInBy.Navigation ->
                                res.writeHead (
                                    302,
                                    [ ResponseHeader.Location "./"
                                      ResponseHeader.SetCookie signedIn.SetCookie
                                      ResponseHeader.CacheControl "no-store" ])
                            // A page that signs in in the background is on the shell already,
                            // and a fetch follows a redirect: `./` made it fetch the whole shell
                            // again, for nothing, before it could ask `/me`. The cookie is the
                            // answer.
                            | SignInBy.Background ->
                                res.writeHead (
                                    204,
                                    [ ResponseHeader.SetCookie signedIn.SetCookie
                                      ResponseHeader.CacheControl "no-store" ])
                            res.``end`` ""
                        | Error (status, message) ->
                            res.writeHead (
                                status,
                                [ ResponseHeader.ContentType "text/plain"
                                  ResponseHeader.CacheControl "no-store" ])
                            res.``end`` message
                    })
        | Some Me ->
            // The browser's probe: a valid cookie (or no auth requirement at all) mints
            // a peer token for the WebRTC `PeerHello` — cookies cannot ride the data
            // channel. The minted token CARRIES the cookie's attribution,
            // so the Manager-verified user reaches the event log without riding any
            // peer-controlled frame. 401 tells the client to sign in, and names where
            // (below); a network error (offline) tells it to stay on the cached shell and
            // stores.
            //
            // `displayName` is the attributed user's real name (minted into the cookie
            // from the ID token's `name` claim — see `SessionAuth.create`), carried
            // along so the browser can put it into ITS OWN `PeerHello` instead of
            // inventing a random one. Without this the durable log never learns an
            // attributed peer's real name, and the roster and chat — which both fold
            // the SAME `PeerJoined` (see `Yession.Domain.Attribution`) — agree with
            // each other but are wrong together, forever showing a random peer name
            // beside messages correctly signed with the real one.
            let respondMe (subject: string) (displayName: string option) (attribution: PeerAttribution) =
                let attributed = match attribution with AttributedUser _ -> true | UnattributedAccess -> false
                let payload: MeProbe.Response =
                    { PeerToken = mintPeerToken attribution
                      Sub = subject
                      Attributed = attributed
                      DisplayName = displayName }
                res.writeHead (200, [ ResponseHeader.ContentType "application/json"; ResponseHeader.CacheControl "no-store" ])
                res.``end`` (MeProbe.toJson payload)
            match auth with
            | None -> respondMe "local" None UnattributedAccess
            | Some a ->
                match a.IdentityOf req with
                | Some identity -> respondMe identity.Subject identity.DisplayName identity.Attribution
                // No sign-in for this launch. The answer begins one in the background and
                // names the Manager's address for it (`MeRefusal`), because that is what the
                // page asks next: asking `/login` for it cost the page one more round trip
                // before the Manager's. A sign-in begun here and never finished is forgotten
                // when it expires (`PendingLogins`).
                | None ->
                    Async.StartImmediate (
                        async {
                            match! a.BeginLogin SignInBy.Background with
                            | Some url ->
                                res.writeHead (
                                    401,
                                    [ ResponseHeader.ContentType "application/json"
                                      ResponseHeader.CacheControl "no-store" ])
                                res.``end`` (MeRefusal.toJson { MeRefusal.Authorize = url })
                            | None -> stillRegistering res
                        })
        | Some (Claude _)
        | Some (GitHub _)
        | Some (Mcp _)
        | Some GitHubRepos
        | Some (GitHubBranches _)
        | Some (GitHubPullHead _)
        | Some Queries
        | Some OpenReported
        | Some (Content _)
        | Some (ContentUpload _)
        | Some (StagedUpload _)
        | None -> handleWithExtraRoutes ()

    let server = createServer handler
    let closeConnections () : Async<unit> = Answering.closeAll connections
    Async.FromContinuations(fun (cont, _, _) ->
        server.listen (port, "127.0.0.1", fun () -> cont (server, closeConnections)) |> ignore)
