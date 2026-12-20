namespace Yession.App

open Elmish
open Yjs
open Ylmish.Codec
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Link
open Yession.Domain.Terminals
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.App.Codecs

/// Composition of the App: the Elmish program bound to a Yjs document through
/// the Ylmish sync boundary, and the wiring of a connected `FrameChannel` to that
/// document. The Elmish model stays the single typed snapshot; only `ClientModel.Synced`
/// crosses into the doc (docs/technical-design.md §1 "Ylmish is the sync boundary").
module Client =

    /// Decode direction: read the synced state out of the doc, carrying every other
    /// model field through untouched (`Decode.ask` supplies the current model, so
    /// connection state, the conversation projection, etc. survive remote updates).
    let private decodeModel : Decoder<ClientModel, ClientModel> =
        Decode.object {
            let! model = Decode.ask
            let! synced = SyncedStateSync.decode
            return
                { model with
                    Synced = synced
                    // Pruned to the doc's own keys here, the one place every snapshot this
                    // client reads passes through: an id the wait already marked shown
                    // (`ClientModel.QueueShown`) outlives its entry otherwise, forever, once
                    // the entry drains.
                    QueueShown = model.QueueShown |> Set.filter (fun id -> Map.containsKey id synced.Queue) }
        }

    /// Run the waits the model declares (`ClientModel.timers`) on `clock`, beside whatever the
    /// program already subscribes to — Ylmish's own binding to the doc among them, which is
    /// why this MAPS the subscription rather than setting one (`withSubscription` replaces).
    ///
    /// Applied by a composition root, never inside `makeProgram`: the root is what owns a
    /// clock. The browser hands in `Timer.system`; a test hands in one it advances itself and
    /// runs the product's timers without waiting on anything.
    let withTimers (clock: Timer.Clock) (program: Program<'arg, ClientModel, Ylmish.Program.Message<ClientMsg>, 'view>) =
        program
        |> Program.mapSubscription (fun existing model ->
            Sub.batch
                [ existing model
                  ClientModel.timers model |> Timer.subscribe clock |> Sub.map "timers" Ylmish.Program.Message.User ])

    /// How often the page's clock says the time again (`ClientModel.Now`): a minute, the
    /// finest step "how long ago" is told in.
    let clockPeriodMs = 60_000

    /// Tell the model what time it is (`ClockMsg`): once at once, then every
    /// `clockPeriodMs` on `clock`. A composition root's, as `withTimers` is — the root owns
    /// both the time (`now`) and the wait, and a test hands in its own of each.
    let withClock
        (now: unit -> System.DateTimeOffset)
        (clock: Timer.Clock)
        (program: Program<'arg, ClientModel, Ylmish.Program.Message<ClientMsg>, 'view>)
        =
        let tell (dispatch: ClientMsg -> unit) : System.IDisposable =
            let armed : System.IDisposable option ref = ref None
            let rec say () =
                dispatch (ClockMsg (now ()))
                armed.Value <- Some (clock clockPeriodMs say)
            say ()
            { new System.IDisposable with
                member _.Dispose () = armed.Value |> Option.iter (fun wait -> wait.Dispose ()) }
        program
        |> Program.mapSubscription (fun existing model ->
            Sub.batch
                [ existing model
                  [ [ "clock" ], tell ] |> Sub.map "clock" Ylmish.Program.Message.User ])

    /// A wired client connection: the frame pump to run, plus the actions that speak
    /// over it.
    type Connection =
        { /// Runs the handshake and frame pump until the channel closes.
          Run : Async<unit>
          /// Send the draft in the given peer's slot: enqueue it (Phase 3). ANY co-editor may
          /// send, so the `PeerId` names whose draft it is, which is not necessarily the local
          /// peer. A pure CRDT model update under the key the slot has carried since it was
          /// published — no command round-trip; the Session consumes the queue and the
          /// message lands in the timeline as events.
          SendDraft : PeerId -> unit
          /// Send the Session a command (`SessionCommand` says what each one asks for and
          /// when it is refused), answering with the request's id.
          ///
          /// ONE verb for every command, and it tells the model what it sent
          /// (`CommandSentMsg`) before the command leaves, because the answer comes back as
          /// a bare id (`CommandAnsweredMsg`) and only the model can say what it answers. A
          /// verb per command used to send and forget, so a refusal — the one answer a
          /// person needs to READ — arrived with nothing to say what it refused, and was
          /// dropped. Sending and recording are one act here so that no command can be
          /// sent without the second half.
          ///
          /// What a command CHANGES arrives as events, as ever — a new terminal is a
          /// `TerminalOpened`, not a response — one path for a durable fact, and the one
          /// every peer already reads.
          Ask : SessionCommand -> RequestId
          /// Broadcast where the local peer is: its caret+selection focus (`None` when it has
          /// left every collaborative field) and what it has OPEN in the pane (`None` when it has
          /// nothing on screen), so collaborators see the cursor and who else is reading a file
          /// or a terminal. Ephemeral presence — the Session relays it to other peers and never
          /// persists it.
          ///
          /// Both halves in one call because they leave as ONE frame, and when to send one is
          /// the model's to decide (`ClientModel.presenceToSend`, `positionToSend`). The caret
          /// goes as it stands when the frame leaves, read from the slot that holds it
          /// (`Carets.Own`), so a restate on acceptance says where it is now and not where it
          /// was when the model last heard of a field. The connection keeps no presence of its
          /// own, so it has nothing to forget or to restate.
          SendPresence : ViewRef option -> unit
          /// Keystrokes for a terminal this peer holds (Plan 14, stage 6). A FRAME, not a
          /// command: there is no response by design, because a keystroke that needed an
          /// acknowledgement would make typing a round trip. The Session checks the
          /// lease and drops what a non-holder sends.
          TypeIntoTerminal : TerminalId -> string -> unit
          /// The holder's viewport size, so the pty and the program inside it agree about
          /// the shape of the screen (Plan 14, stage 6).
          ResizeTerminal : TerminalId -> int -> int -> unit
          /// Send the command in a terminal composer slot: enqueue it. ANY co-editor may
          /// send, so the `PeerId` names whose slot it is. A pure CRDT write under the key
          /// the slot has carried since publication.
          SendTerminalDraft : TerminalId -> PeerId -> unit
          /// Discard a terminal composer slot by emptying its command line, which retracts
          /// the slot through the same publication rule that typing published it with.
          DiscardTerminalDraft : TerminalId -> PeerId -> unit
          /// One read of the event log after this offset, under the model's read number: one
          /// fetch over the HTTP feed when there is one, else one `ReadEventsAfter` frame. The
          /// answer comes back as `EventsReadMsg` under the same number. WHETHER to read is the
          /// model's (`ClientModel.reads`); this only reads.
          ReadEvents : int -> EventOffset option -> unit
          /// One read of a terminal's transcript from this line, under the model's read
          /// number, answered as `TranscriptReadMsg`. One fetch, never a loop: whether to read
          /// on is the model's, as for `ReadEvents`.
          ReadTranscript : TerminalId -> int -> int -> unit }

    /// The launch surface's reads (`LaunchEffect`): GETs answered by the session on this
    /// person's own credential. Each is total — a failure is an answer the surface shows, not
    /// an exception — and the cursors are the session's, carried back unread.
    [<RequireQualifiedAccess>]
    type LaunchReads =
        { /// The listing for what was typed; empty is "my repos".
          Listing : string -> Async<LaunchListing>
          /// The page a listing cursor names. A failure says whether signing in would help.
          Page : string -> Async<Result<Repos.RepoPage, string * bool>>
          /// One repo's branches.
          Branches : RepoRef -> Async<LaunchBranches>
          /// The page a branch cursor names.
          BranchPage : RepoRef -> string -> Async<Result<Repos.BranchPage, string>>
          /// Where a pull request's head lives, so a link to one can be launched.
          PullHead : RepoRef -> int -> Async<Result<Repos.PullHead, string>> }

    /// The connection panels' writes: POSTs to the session's own routes, answered as the
    /// panel's next step — refused, an authorize URL to open, or accepted. `Now` is the clock
    /// an accepted command's wait is measured from (`Pending.Awaiting`), read where the answer
    /// lands rather than in the reducer, which has none.
    [<RequireQualifiedAccess>]
    type PanelWrites =
        { Claude : ClaudeAction -> ClaudeRequest -> Async<ClaudeAnswer>
          GitHub : GitHubAction -> GitHubRequest -> Async<GitHubAnswer>
          /// One device-flow poll for a scope: the write that makes GitHub hand the grant over.
          GitHubPoll : string -> Async<GitHubPollAnswer>
          /// A write on one of the person's own MCP servers.
          Mcp : McpAction -> McpRequest -> Async<McpAnswer>
          Now : unit -> int64 }

    /// Where the bytes of the files this browser is sending are kept, and how they are sent
    /// (`ClientModel.Uploads` decides when). Keyed by the id the keeper minted as it took them.
    [<RequireQualifiedAccess>]
    type UploadPort =
        { /// Send the bytes kept under the id, as the name, to where they go, reporting the
          /// bytes sent so far as they go. Total: a failure is an answer.
          Send : string -> string -> UploadInto -> (int64 -> unit) -> Async<UploadAnswer>
          /// Let go of them, cutting short a send still out.
          Forget : string -> unit }

    /// What the program's effects are carried out against (`ClientEffect`).
    ///
    /// A getter rather than a connection because the program exists first: a client is local
    /// first, and renders, edits and syncs before — and without — a channel to its session.
    /// An effect asked for while there is none goes nowhere, which is what a press on a
    /// control that needs the session did before it was a message.
    [<RequireQualifiedAccess>]
    type Ports =
        { Connection : unit -> Connection option
          /// `None` where there is no page to read from: a headless peer, a test.
          Launch : LaunchReads option
          /// `None` where there is no page to post to, as for `Launch`.
          Panels : PanelWrites option
          /// The document's own moves (`DomMove`); `ignore` where there is no document.
          Moves : DomMove -> unit
          /// Put text on the system clipboard, answering whether the platform let it — a
          /// permission it may refuse, and the only place that knows whether it did.
          Clipboard : string -> Async<bool>
          /// Cut short whatever wait the connection's lifecycle is in (`ClientEffect.RetryNow`).
          Retry : unit -> unit
          /// One keyframe, by terminal and the transcript line it paints. `None` is any way of
          /// not having one: the replay plays without it.
          Keyframe : TerminalId -> int -> Async<TranscriptKeyframe option>
          /// One content file's text. `None` is any way of not having it.
          ContentText : Content.ContentRef -> Async<string option>
          /// Keep a preference for this browser's next load. Best effort: storage refused (a
          /// private window) is a preference that works now and is not remembered.
          Remember : Preference -> unit
          /// `None` where there is no page to send from, as for `Launch`.
          Uploads : UploadPort option }

    module Ports =

        /// A client with no session to ask: every request goes nowhere.
        let offline : Ports = { Ports.Connection = (fun () -> None); Ports.Launch = None; Ports.Panels = None; Ports.Moves = ignore; Ports.Clipboard = (fun _ -> async.Return false); Ports.Retry = ignore; Ports.Keyframe = (fun _ _ -> async.Return None); Ports.ContentText = (fun _ -> async.Return None); Ports.Remember = ignore; Ports.Uploads = None }

        /// This peer's caret moved within its field (`Carets.Report`'s `positionMoved`): the
        /// frame, over the connection there is, when the model says the page is linked
        /// (`ClientModel.positionToSend`). No message, because nothing the model holds moved;
        /// so asked of the latest model by whoever holds it.
        let sendPosition (connection: Connection option) (model: ClientModel) : unit =
            match ClientModel.positionToSend model, connection with
            | Some viewing, Some connection -> connection.SendPresence viewing
            | _ -> ()

        /// A launch read, answered as the message that carries its result.
        let private launchRead (reads: LaunchReads) (dispatch: ClientMsg -> unit) (effect: LaunchEffect) : Async<unit> =
            let answer msg = dispatch (LaunchMsg msg)
            async {
                match effect with
                | LaunchEffect.Search query ->
                    let! listing = reads.Listing query
                    answer (LaunchListingArrived (query, listing))
                | LaunchEffect.More cursor ->
                    match! reads.Page cursor with
                    | Ok page -> answer (LaunchMoreArrived page)
                    | Error (reason, _) -> answer (LaunchMoreFailed reason)
                | LaunchEffect.Branches repo ->
                    let! branches = reads.Branches repo
                    answer (LaunchBranchesArrived (repo, branches))
                | LaunchEffect.BranchesMore (repo, cursor) ->
                    match! reads.BranchPage repo cursor with
                    | Ok page -> answer (LaunchBranchMoreArrived (repo, page))
                    | Error reason -> answer (LaunchBranchMoreFailed reason)
                | LaunchEffect.Resolve link ->
                    // A pull request is asked about first, since which fork its branch lives
                    // in only the provider knows; then the one name is looked up in the same
                    // listing a search reads, which answers the row under the provider's
                    // current name with its real default branch.
                    let! resolved =
                        match link with
                        | Repos.RepoLink.Repo repo -> async.Return (Ok (repo, None))
                        | Repos.RepoLink.Branch (repo, branch) -> async.Return (Ok (repo, Some branch))
                        | Repos.RepoLink.PullRequest (repo, number) ->
                            async {
                                match! reads.PullHead repo number with
                                | Ok head -> return Ok (head.Repo, Some head.Branch)
                                | Error reason -> return Error reason
                            }
                    match resolved with
                    | Error reason -> answer (LaunchFailed reason)
                    | Ok (repo, branch) ->
                        let! listing = reads.Listing (RepoRef.value repo)
                        answer (LaunchResolved (repo, branch, listing))
                // The command goes over the connection, not a read; `perform` sends it.
                | LaunchEffect.Start _ -> ()
            }

        /// Carry out one effect, answering through `dispatch` where it has an answer. The whole
        /// map from what a message asked for to the verb that does it, so that no caller holding
        /// a connection decides it a second time.
        let perform (ports: Ports) (dispatch: ClientMsg -> unit) (effect: ClientEffect) : unit =
            let connected (send: Connection -> unit) = ports.Connection () |> Option.iter send
            // What it was is the model's to remember (`Connection.Ask` reports it); the id is
            // only wanted back by the launch, which waits on its own answer.
            let ask (command: SessionCommand) = connected (fun c -> c.Ask command |> ignore)
            match effect with
            | ClientEffect.TakeTerminal terminal -> ask (TakeTerminalLease terminal)
            | ClientEffect.ReleaseTerminal terminal -> ask (ReleaseTerminalLease terminal)
            | ClientEffect.ReattachTerminal terminal -> ask (ReattachTerminal terminal)
            | ClientEffect.CloseTerminal terminal -> ask (CloseTerminal terminal)
            | ClientEffect.InterruptTerminal terminal -> ask (InterruptTerminal terminal)
            | ClientEffect.ResizeTerminal (terminal, size) ->
                connected (fun c -> c.ResizeTerminal terminal size.Cols size.Rows)
            | ClientEffect.SendPresence viewing -> connected (fun c -> c.SendPresence viewing)
            | ClientEffect.ReadEvents (read, after) -> connected (fun c -> c.ReadEvents read after)
            | ClientEffect.ReadTranscript (terminal, read, fromSeq) -> connected (fun c -> c.ReadTranscript terminal read fromSeq)
            | ClientEffect.OpenTerminal (title, sandbox) -> ask (OpenTerminal (title, sandbox))
            | ClientEffect.InterruptTurn turn -> ask (InterruptAgentTurn turn)
            | ClientEffect.TrustRepo (repo, shown, ticked) -> ask (TrustRepo (repo, shown, ticked))
            | ClientEffect.PressSurface (surfaceId, componentId, scope) -> ask (PressSurfaceButton (surfaceId, componentId, scope))
            | ClientEffect.DismissSurface surfaceId -> ask (DismissSurface surfaceId)
            | ClientEffect.DismissOfflineAsk connection -> ask (DismissOfflineAsk connection)
            | ClientEffect.Launch (LaunchEffect.Start target) ->
                connected (fun c ->
                    dispatch (LaunchMsg (LaunchSent (c.Ask (AddRepo (target.Repo, target.Branch)), target))))
            | ClientEffect.Launch read ->
                ports.Launch |> Option.iter (fun reads -> Async.StartImmediate (launchRead reads dispatch read))
            | ClientEffect.Claude call ->
                ports.Panels
                |> Option.iter (fun panels ->
                    Async.StartImmediate (
                        async {
                            let! answer = panels.Claude call.Action call.Request
                            dispatch (ClaudeAnsweredMsg (call, answer, panels.Now ()))
                        }))
            | ClientEffect.GitHub call ->
                ports.Panels
                |> Option.iter (fun panels ->
                    Async.StartImmediate (
                        async {
                            let! answer = panels.GitHub call.Action call.Request
                            dispatch (GitHubAnsweredMsg (call, answer, panels.Now ()))
                        }))
            | ClientEffect.Mcp call ->
                ports.Panels
                |> Option.iter (fun panels ->
                    Async.StartImmediate (
                        async {
                            let! answer = panels.Mcp call.Action call.Request
                            dispatch (McpAnsweredMsg (call, answer, panels.Now ()))
                        }))
            | ClientEffect.Move move -> ports.Moves move
            | ClientEffect.Remember preference -> ports.Remember preference
            | ClientEffect.FetchKeyframe (terminal, seq) ->
                Async.StartImmediate (
                    async {
                        match! ports.Keyframe terminal seq with
                        | Some keyframe -> dispatch (TerminalKeyframeMsg (terminal, keyframe))
                        | None -> ()
                    })
            | ClientEffect.FetchContentText file ->
                Async.StartImmediate (
                    async {
                        let! text = ports.ContentText file
                        dispatch (ContentTextMsg (file, text))
                    })
            | ClientEffect.Copy (box, text) ->
                Async.StartImmediate (
                    async {
                        // Only a write that HAPPENED is confirmed. A refused clipboard leaves the
                        // box showing the value, which is what a person falls back to reading —
                        // a "copied" over an empty clipboard would send them to the other tab
                        // with nothing to paste.
                        let! written = ports.Clipboard text
                        if written then dispatch (CopiedMsg (Some box))
                    })
            | ClientEffect.RetryNow -> ports.Retry ()
            | ClientEffect.Upload (id, name, into) ->
                ports.Uploads
                |> Option.iter (fun uploads ->
                    Async.StartImmediate (
                        async {
                            let! answer = uploads.Send id name into (fun sent -> dispatch (UploadProgressMsg (id, sent)))
                            dispatch (UploadAnsweredMsg (id, answer))
                        }))
            | ClientEffect.ForgetUpload id -> ports.Uploads |> Option.iter (fun uploads -> uploads.Forget id)
            | ClientEffect.GitHubPoll (round, scope) ->
                ports.Panels
                |> Option.iter (fun panels ->
                    Async.StartImmediate (
                        async {
                            let! answer = panels.GitHubPoll scope
                            dispatch (GitHubPolledMsg (round, answer))
                        }))

    /// The client Elmish program for a given Yjs doc: the pure `ClientModel.update`
    /// under `Program.withYlmish`, so local draft edits flow out as CRDT deltas and
    /// remote transactions fold back in as ordinary `Set` messages. The view is supplied
    /// by `Program.withSetState` (the browser renders `View.view` with Lit; the headless
    /// test harness captures the model), so the program itself carries a unit view.
    /// `initial` is usually `ClientModel.init peer`. What a message asks of the world
    /// (`ClientEffect`) is carried out against `ports`, after the model it came with.
    let makeProgram (ports: Ports) (doc: Y.Doc) (initial: ClientModel) =
        let commandOf (effects: ClientEffect list) : Cmd<ClientMsg> =
            effects |> List.map (fun effect -> Cmd.ofEffect (fun dispatch -> Ports.perform ports dispatch effect)) |> Cmd.batch
        Program.mkProgram
            (fun () -> initial, Cmd.none)
            (fun msg model ->
                let model, effects = ClientModel.update msg model
                model, commandOf effects)
            (fun _ _ -> ())
        |> Ylmish.Program.withYlmish
            { Doc = doc
              Create = fun (m: ClientModel) -> SyncedStateSync.create m.Synced
              Update = fun a m -> SyncedStateSync.update a m.Synced
              // Rich bodies are NOT encoded here — they are sibling `Y.XmlFragment` roots the
              // app manages directly (Collab/Bodies.fs), so the sync boundary carries only structure.
              Encode = SyncedStateSync.encode
              Decode = decodeModel
              OnError = Ylmish.Program.OnError.log }

    /// The platform's HTTP GET, as a TOTAL function: the body, the status it refused with,
    /// or the transport error it never got past. Totality is the whole point — the old port
    /// threw, and a thrown fetch was indistinguishable from "the log has nothing new".
    type HttpFailure =
        | HttpStatus of status: int
        | HttpUnreachable of detail: string

    /// What a GET actually returned: the bytes, and the address they came back FROM.
    ///
    /// Those are two different things now that the event log is read by cursor: the caller
    /// asks `events/after/41` and the answer arrives from `events/42-136`, which is the
    /// address whose bytes never change and therefore the only one worth keeping (Plan 20).
    /// A port that returned bytes alone made the client invent that address, which is the
    /// one thing this design exists to stop it doing.
    type HttpAnswer =
        { Url  : string
          Body : string }

    type HttpGet = string -> Async<Result<HttpAnswer, HttpFailure>>

    /// A client's own copy of the answers it has been given. The browser backs this with the
    /// Cache API — whole responses, keyed by the address they came from, enumerable and
    /// persistable — but nothing above this type knows that.
    ///
    /// Total, like the feed: a store that cannot be opened reads empty, and the client is
    /// exactly the client it is today, asking the network from its cursor.
    ///
    /// The port exists so the store can be swapped, and there is exactly one thing that may
    /// trigger a swap: measurement that the Cache API is not holding what a client was given.
    /// Then an IndexedDB store keyed by offset goes behind this same port and the Cache API one
    /// is deleted — a replacement, never an addition beside it. An insecure context is
    /// explicitly not a trigger: a store only that deployment exercises is the spare that rots
    /// unverified, and its real remedy is one flag on the operator's side.
    [<RequireQualifiedAccess>]
    type HistoryCache =
        { /// Every address kept, in NO promised order — a bag, not a queue. The Cache API's
          /// `put` of an address already held deletes and re-appends it, so an answer two tabs
          /// both fetched moves to the end of the enumeration long after it was first kept.
          /// The replay orders by what the answers hold; nothing may order by this.
          Stored : unit -> Async<string list>
          /// One kept answer's body, or `None` when it is no longer there.
          Read   : string -> Async<string option>
          /// Keep this answer under the address it came back from.
          Write  : string -> string -> Async<unit> }

    module HistoryCache =

        /// The client that keeps nothing: every replay is empty and every write is dropped.
        /// What an insecure context gets (`window.caches` needs one), and what every
        /// non-browser peer gets, without either having to care.
        let none : HistoryCache =
            { Stored = fun () -> async.Return []
              Read = fun _ -> async.Return None
              Write = fun _ _ -> async.Return () }

    /// One terminal's kept answers (Plan 22). `HistoryCache` with one field more, and that
    /// field is the whole difference between the two feeds: an event envelope carries its own
    /// offset, so the event store never has to be told where an answer starts. A transcript
    /// line cannot — the file is an asciicast and a private index field in it would stop it
    /// being one — so the seq is kept BESIDE the bytes, taken from what the client asked for
    /// rather than parsed back out of the address it was given.
    [<RequireQualifiedAccess>]
    type TranscriptCache =
        { /// Every address kept, in NO promised order — see `HistoryCache.Stored`. The line an
          /// answer starts on is what a walk goes by, and it rides beside the bytes.
          Stored : unit -> Async<string list>
          /// One kept answer: the line its first line is, and the bytes.
          Read   : string -> Async<(int * string) option>
          /// Keep this answer under the address it came back from, at the line it starts on.
          Write  : string -> int -> string -> Async<unit> }

    /// Every terminal's store, one per terminal.
    ///
    /// Not one store with everything in it, and the reason is the replay. A walk orders one
    /// terminal's answers by the line each starts on, which says nothing about WHOSE they are:
    /// two terminals' answers in one store would interleave, and telling them apart means
    /// parsing an address — the one thing this client is never allowed to read meaning out of.
    /// The store's own name answers it instead, before the walk starts.
    type TranscriptCaches =
        { /// The store for one terminal.
          For  : TerminalId -> Async<TranscriptCache>
          /// Every terminal this client has kept anything for, read from the stores' own
          /// names — never from the model, which this same startup path has only just filled.
          Kept : unit -> Async<TerminalId list> }

    module TranscriptCache =

        let none : TranscriptCache =
            { Stored = fun () -> async.Return []
              Read = fun _ -> async.Return None
              Write = fun _ _ _ -> async.Return () }

    module TranscriptCaches =

        /// The client that keeps nothing: every replay is empty and every write is dropped.
        let none : TranscriptCaches =
            { For = fun _ -> async.Return TranscriptCache.none
              Kept = fun () -> async.Return [] }

    /// Keep an answer without making its reader wait for the store.
    ///
    /// The answer belongs to this page the moment it arrives. Keeping it is for the NEXT open,
    /// so nothing this page shows may wait on it. Both feeds used to: an event range was
    /// handed back only once its `put` had settled, and a transcript answer only once its
    /// terminal's store had opened and written. Measured on a phone-class cold open (4x CPU
    /// slowdown, 23 ranges): every range was fetched within 0.3s, then each Cache API `put`
    /// took about 4.5s with the CPU idle, and nothing was folded until the last of them had
    /// settled. Opening a terminal's store queued behind those writes as well. Five seconds of
    /// a twelve-second open were spent waiting on a store the page itself never reads.
    ///
    /// Nothing reads a store back while the page that wrote it is open: the replay runs once,
    /// at boot (`LocalOpen.run`), before the first network read. An answer still being kept
    /// when the page goes is missing from the next open, and that open notices the hole and
    /// asks the network for it, as it does for an entry the browser evicted.
    ///
    /// A write that fails costs this device its copy of the answer and nothing else. That is
    /// the rule the browser's store already follows (`cacheWrite`): there is no caller to
    /// tell, and the page already has what was being kept. A store that throws rather than
    /// rejects is held to the same rule here, which is why `keeping` is a function: a throw
    /// while it builds the write is caught with the rest.
    let private keepUnawaited (keeping: unit -> Async<unit>) : unit =
        Async.StartImmediate (async.Delay keeping |> Async.Catch |> Async.Ignore)

    /// Why an event-feed read failed. The cases exist to be classified: a refused
    /// connection may well come back, an unauthorized read needs a fresh login, and a chunk
    /// that does not decode is corruption. Retrying helps exactly one of those.
    type FeedFault =
        | FeedUnreachable of detail: string
        | FeedRefused of status: int
        | FeedCorrupt of detail: string

    module FeedFault =

        /// Is retrying capable of helping, and how soon? Nothing here can say "not before
        /// t": this feed is the session's own process, which names no window — a 429 from it
        /// is congestion the policy's own backoff answers.
        let verdict : FeedFault -> Resilience.Verdict =
            function
            | FeedUnreachable _ -> Resilience.Http.verdict Resilience.Http.Unreached
            // No window is ever passed: this feed's provider is the session's own process,
            // which names none — a 429 from it is congestion the policy's backoff answers.
            | FeedRefused status -> Resilience.Http.verdict (Resilience.Http.Answered (status, None))
            // Not an HTTP fault at all: the answer arrived and does not decode.
            | FeedCorrupt _ -> Resilience.Fatal

        /// A short reason, for the degraded feed's line in the UI.
        let describe =
            function
            | FeedUnreachable detail -> if detail = "" then "unreachable" else detail
            | FeedRefused status when status = 401 || status = 403 -> "not authorized"
            | FeedRefused status -> sprintf "HTTP %d" status
            | FeedCorrupt detail -> sprintf "corrupt chunk: %s" detail

    /// Reading event pages over something other than frames: the browser's HTTP chunk feed.
    /// Failure is in the type, so the read loop can tell a dead feed from an empty one — and
    /// so a resilience policy can be composed onto it without either end knowing.
    type EventFeed = EventOffset option -> Async<Result<EventPage<SessionEvent>, FeedFault>>

    /// Reading a terminal's transcript over HTTP — the history leg of the terminal feed
    /// (Plan 13), read by cursor since Plan 22 and a deliberate copy of `EventFetch`'s shape
    /// because it is the same problem: a position in, an answer whose bounds never move back,
    /// and a store the client keeps it in.
    ///
    /// One difference from the event feed, and it is the reason this is a separate module
    /// rather than a reuse: a transcript's first line is its asciicast header, not a
    /// record. The first answer therefore yields one fewer record than it has lines, and
    /// every record's sequence number is its LINE index — which is what keeps a fetched
    /// answer and a live frame talking about the same thing.
    module TranscriptFetch =

        type TranscriptFeed = TerminalId -> int -> Async<Result<TranscriptPage, FeedFault>>

        /// Build a feed over the platform's HTTP GET, resolving routes with `urlOf` (the
        /// browser passes `SessionRoute.relative` and lets `<base href>` do the rest).
        /// The lines of one answer, numbered from `first` — the seq of its first line.
        ///
        /// ONE decoder, used by the network read and by the replay of what was kept, for the
        /// reason `EventFetch.decodeLines` is one: what is kept IS what the network returned,
        /// verbatim, and a store holding anything else would be a second wire format.
        ///
        /// A line that will not decode fails the whole answer: a partially decoded transcript
        /// is not history, it is a guess.
        let decodeLines (first: int) (body: string) : Result<TranscriptPage, FeedFault> =
            let lines = body.Split '\n' |> Array.filter (fun l -> l.Trim().Length > 0)
            let rec decode i acc header =
                if i >= lines.Length then Ok (List.rev acc, header)
                else
                    match Codec.fromString Transcripts.line lines.[i] with
                    | Ok (TranscriptRecordLine record) -> decode (i + 1) ((first + i, record) :: acc) header
                    // The header is line 0 and carries no output, so it is no record — but
                    // it is KEPT, because a replay needs it.
                    | Ok (TranscriptHeaderLine h) -> decode (i + 1) acc (Some h)
                    | Error e -> Error (FeedCorrupt e)
            match decode 0 [] None with
            | Error fault -> Error fault
            | Ok (records, header) ->
                Ok
                    { Records = records
                      Header = header
                      NextSeq = first + lines.Length
                      IsEnd = lines.Length < TranscriptChunk.size }

        /// Build a feed over the platform's HTTP GET, resolving routes with `urlOf` (the
        /// browser passes `SessionRoute.relative` and lets `<base href>` do the rest).
        ///
        /// The cursor, and nothing else: the line this client has folded through, sent as-is.
        /// The server picks the bounds of the answer and redirects to them, so no arithmetic
        /// here can address the wrong lines — there is none to get wrong.
        ///
        /// The ONE number this computes is where the answer starts, and it comes from what it
        /// ASKED rather than from where the answer lives: the answer to `after n` begins at
        /// line `n + 1`. A transcript line cannot carry its own index — the file is an
        /// asciicast and a private index field in it would stop it being one — so the cursor
        /// contract is what numbering rests on, and it has a test of its own (Plan 22).
        /// `caches` is where a settled answer is kept — `TranscriptCaches.none` for a client
        /// with no store, which is then exactly today's client, asking the network from its
        /// cursor.
        ///
        /// Keeping happens HERE rather than in a wrapper around the GET, as the event feed's
        /// does, because the two things that have to be written down together are known in
        /// two different places: the address comes back with the answer, and the line it
        /// starts on is what this call asked for. A wrapper around the GET can see only one
        /// of them.
        let overHttp
            (caches: TranscriptCaches)
            (get: HttpGet)
            (urlOf: SessionRoute -> string)
            (token: string option)
            : TranscriptFeed =
            fun terminal fromSeq ->
                async {
                    let first = max 0 fromSeq
                    let after = if first = 0 then None else Some (first - 1)
                    let tokenSuffix =
                        token
                        |> Option.map (fun t -> sprintf "?token=%s" (System.Uri.EscapeDataString t))
                        |> Option.defaultValue ""
                    let url = urlOf (TerminalTranscriptAfter (TerminalId.value terminal, after)) + tokenSuffix
                    match! get url with
                    | Error (HttpUnreachable detail) -> return Error (FeedUnreachable detail)
                    | Error (HttpStatus status) -> return Error (FeedRefused status)
                    | Ok answer ->
                        match decodeLines first answer.Body with
                        | Error fault -> return Error fault
                        | Ok page ->
                            // An answer with no lines is the `204` — the caller is current.
                            // There is nothing to keep, and keeping it would put an empty
                            // entry in the store under the CURSOR's address (no redirect
                            // happened, so that is where this came back from), which the
                            // replay would then read as a hole in the recording.
                            //
                            // The store is opened and written to without this read waiting
                            // for either (`keepUnawaited`).
                            if answer.Body.Trim().Length > 0 then
                                keepUnawaited (fun () ->
                                    async {
                                        let! cache = caches.For terminal
                                        do! cache.Write answer.Url first answer.Body
                                    })
                            return Ok page
                }

        /// The contiguous run in one terminal's kept answers, from line 0: its records, the
        /// header if it was among them, and one past the last line folded (`0` for none).
        ///
        /// Outside `replay`'s `async` for the reason `EventFetch.contiguous` gives: a `for` in
        /// an `async` block is one nested `Bind` per element, and a long transcript was enough
        /// of them to overflow iOS Safari's stack.
        let private contiguous (kept: ResizeArray<int * string>) =
            let ordered = kept |> Seq.sortBy fst |> List.ofSeq
            // One past the last line folded. `0` before anything, because line 0 is
            // the header and a first answer always carries it.
            let mutable expected = 0
            let mutable stop = false
            // The whole contiguous run, as ONE page — see `TerminalPageMsg` for why a
            // message per record froze a phone. Per kept ANSWER is not enough: a
            // terminal somebody watched live keeps one answer per record (each live
            // record fetches from the read position, and the answer is that one
            // line under its own address), so a walk that folded per answer was the
            // same storm under another name — measured at 402 pages for 404 records.
            let records = ResizeArray<int * TranscriptRecord> ()
            let mutable header = None
            for (first, body) in ordered do
                if not stop then
                    if first > expected then stop <- true
                    else
                        match decodeLines first body with
                        // A recording that will not decode is not history, it is
                        // a guess — and unlike the event log there is no feed
                        // health to report it on, because a terminal's history
                        // failing costs that terminal and nothing else.
                        | Error _ -> stop <- true
                        | Ok page ->
                            records.AddRange page.Records
                            header <- (match page.Header with Some h -> Some h | None -> header)
                            expected <- max expected page.NextSeq
            List.ofSeq records, header, expected

        /// Fold what this client has already been given for every terminal it kept anything
        /// for, oldest first, before anything asks the network.
        ///
        /// Runs AFTER the event replay, never beside it: a terminal exists because an event
        /// said so, and records folded before that event has been folded have nowhere to
        /// land.
        ///
        /// **The order comes from the answers, never from the store** — the event replay's
        /// rule, for the same reason: a Cache API `put` of an address already kept deletes and
        /// re-appends it, so two tabs fetching one range moves the earliest answer to the end
        /// and a walk that trusted the store's order would call everything before it a hole.
        /// Here the line an answer starts on rides beside the bytes already (`TranscriptCache`),
        /// so the ordering costs nothing but the sort.
        ///
        /// **A gap stops that terminal's walk, and is noticed in the SEQUENCE rather than in
        /// the addresses.** An entry evicted from the middle leaves the rest in the store, so
        /// the walk reaches an answer whose first line is not one past the last folded. The
        /// walk stops there because `ReadThrough` is both "shown through" and "resume from",
        /// and advancing it over unread lines would skip them for ever — but only for THAT
        /// terminal, which is the other thing one store per terminal buys.
        let replay (caches: TranscriptCaches) (dispatch: ClientMsg -> unit) : Async<unit> =
            async {
                let! terminals = caches.Kept ()
                for terminal in terminals do
                    let! cache = caches.For terminal
                    let! stored = cache.Stored ()
                    // What this terminal kept, in transcript order. An address the store listed
                    // and then could not answer simply is not here, and the walk below notices
                    // it as the hole it is.
                    let kept = ResizeArray<int * string> ()
                    for url in stored do
                        match! cache.Read url with
                        | None -> ()
                        | Some answer -> kept.Add answer
                    let records, header, expected = contiguous kept
                    if expected > 0 then
                        dispatch (TerminalPageMsg (terminal, records, header, expected))
            }

    /// How a connection consumes the event log (Step 07).
    type ConnectOptions =
        { /// Events per `ReadEventsAfter` request.
          PageSize : int
          /// When given, event pages are fetched through this feed instead of
          /// `ReadEventsAfter` frames — the browser passes its cursor-addressed HTTP
          /// fetcher here, and serves history out of its OWN store of the ranges it was
          /// given (the HTTP cache keeps none of it; every response is `no-store`); pure
          /// data-channel peers leave it `None` and read over frames.
          FetchEvents : EventFeed option
          /// When given, terminal history is fetched through this feed (Plan 13). `None`
          /// leaves a client with only what arrives live — which is correct for a peer
          /// that has no HTTP leg, and is why this is optional rather than required.
          FetchTranscripts : TranscriptFetch.TranscriptFeed option
          /// What to do with a terminal's screen when the Session sends one (Plan
          /// 14, stage 6). The browser seeds its emulator; a client with none — a headless
          /// peer, a test — ignores it and loses nothing, because the transcript is the
          /// record and this is only the view.
          OnTerminalSnapshot : TerminalId -> TranscriptKeyframe -> unit }

    module ConnectOptions =
        let defaults : ConnectOptions =
            { PageSize = 100
              FetchEvents = None
              FetchTranscripts = None
              OnTerminalSnapshot = fun _ _ -> () }

    /// The HTTP event feed for `ConnectOptions.FetchEvents`: sends "events after offset X"
    /// as exactly that — a cursor (`/events/after/{n}`) — and decodes the JSONL envelopes
    /// of whatever the server redirects it to. The address it lands on names its own
    /// bounds and so never changes its bytes, which is what lets a client keep the answer
    /// (Plan 20); this function does not keep anything itself. Also home to the
    /// shipped resilience policy for that feed — the policy is a value here so the
    /// composition site is one line and the TEST runs the same policy that ships.
    module EventFetch =

        /// The envelope lines of one answer, or the first one that would not decode.
        ///
        /// ONE decoder, used by the network read and by the replay of what was kept, because
        /// what is kept IS what the network returned — verbatim. A store holding anything
        /// else would be a second wire format only this client can write and only this client
        /// can read.
        ///
        /// A line that will not decode fails the whole answer: a partially decoded page is
        /// not history, it is a guess.
        let decodeLines (body: string) : Result<EventEnvelope<SessionEvent> list, FeedFault> =
            let lines = body.Split '\n' |> Array.filter (fun l -> l.Trim().Length > 0)
            let rec decode remaining acc =
                match remaining with
                | [] -> Ok (List.rev acc)
                | line :: rest ->
                    match Codec.fromString Events.sessionEventEnvelope line with
                    | Ok envelope -> decode rest (envelope :: acc)
                    | Error e -> Error (FeedCorrupt e)
            decode (List.ofArray lines) []

        /// Keep every settled answer under the address it came back from.
        ///
        /// Composed around the GET rather than around the feed, because by the time an answer
        /// is an `EventPage` the address it arrived from is gone — and that address, which the
        /// server chose and whose bounds never move, is the only thing worth keying by. Only
        /// successes are kept, so a retried fetch stores once.
        ///
        /// The write is started and the answer handed back at once (`keepUnawaited`): a page
        /// folds what it was given without waiting for the store to keep it.
        let storing (cache: HistoryCache) (get: HttpGet) : HttpGet =
            fun url ->
                async {
                    match! get url with
                    | Ok answer ->
                        keepUnawaited (fun () -> cache.Write answer.Url answer.Body)
                        return Ok answer
                    | Error failure -> return Error failure
                }

        /// Build a feed over the platform's HTTP GET. `urlOf` resolves a route for this
        /// platform: a browser passes `SessionRoute.relative` and lets `<base href>` do the
        /// rest, a Node client prefixes the session's absolute address. `token` = a
        /// session-minted peer token appended as `?token=` — the cookie-less path (Node
        /// clients); the browser passes None and rides its same-origin auth cookie.
        ///
        /// Every failure is a `FeedFault`, never a fabricated page and never an exception:
        /// a transport error is `FeedUnreachable`, a refusal keeps its status (so 401 and
        /// 503 can be told apart), and a line that will not decode is `FeedCorrupt`. This
        /// function does not retry — `Resilience.Policy.guard` does, wrapped around it.
        let overHttp (get: HttpGet) (urlOf: SessionRoute -> string) (token: string option) : EventFeed =
            fun after ->
                async {
                    let tokenSuffix =
                        token
                        |> Option.map (fun t -> sprintf "?token=%s" (System.Uri.EscapeDataString t))
                        |> Option.defaultValue ""
                    // The cursor, and nothing else: the offset this client has folded
                    // through, sent as-is. The server picks the bounds of the answer and
                    // redirects to them, so no arithmetic here can address the wrong
                    // events — there is none to get wrong.
                    let url = urlOf (EventsAfter after) + tokenSuffix
                    match! get url with
                    | Error (HttpUnreachable detail) -> return Error (FeedUnreachable detail)
                    | Error (HttpStatus status) -> return Error (FeedRefused status)
                    | Ok answer ->
                        match decodeLines answer.Body with
                        | Error fault -> return Error fault
                        | Ok envelopes ->
                            let fresh =
                                envelopes
                                |> List.filter (fun e ->
                                    match after with
                                    | Some o -> EventOffset.value e.Offset > EventOffset.value o
                                    | None -> true)
                            return
                                Ok
                                    { Events = fresh
                                      LastOffset = fresh |> List.tryLast |> Option.map (fun e -> e.Offset)
                                      // A capped answer means the server had more to give;
                                      // anything shorter — a `204` included, which arrives
                                      // here as no lines at all — is the log's current tail.
                                      IsEnd = List.length envelopes < EventChunk.size }
                }

        /// A feed that asks what is AHEAD of its cursor and fetches those answers at once.
        ///
        /// The cursor alone is a LINKED LIST: the next address is knowable only from the last
        /// answer, because the tiling begins wherever the reader did (`after/137` answers
        /// `138-237`), so no client can run two reads at once or compute one ahead. Measured
        /// on a session of 20,650 events over a 30ms link, that was 416 requests and 15.6
        /// seconds of a cold open spent waiting; the same ranges fetched together take 1.5s.
        /// Six at a time is as quick as twenty-four — the browser's per-origin cap is already
        /// more concurrency than the saving needs — so nothing here sets a width. It asks for
        /// one plan's worth and lets the browser schedule them.
        ///
        /// It still names no address. `GET /events/ahead/{n}` answers with the addresses, and
        /// each is fetched and kept exactly as given — which is what the cursor always
        /// promised, said about several addresses instead of one.
        ///
        /// **A plan is not kept and a range is.** The decorator goes on the RANGE fetch here
        /// rather than around the whole feed at the composition root, because which of the
        /// two is immutable is this function's own knowledge: a plan is a question about now,
        /// and a kept one would put an answer in the history store that holds no history.
        ///
        /// **One page per turn of the event loop.** A plan's worth of answers arrives
        /// together, and handing all sixty-four back without yielding would fold six thousand
        /// events in one task — the read loop calls straight back for the next page, so
        /// nothing between them would let a frame paint. That is the stall that bigger pages
        /// bought and this is written to avoid: measured, one 1,000-event page cost a 687ms
        /// frozen frame where a hundred cost 215ms. So a queued page is handed back after a
        /// yield, and the shape the renderer sees is the shape it saw before.
        let aheadOf (cache: HistoryCache) (get: HttpGet) (urlOf: SessionRoute -> string) (token: string option) : EventFeed =
            let fetchRange = storing cache get
            let withToken (url: string) =
                match token with
                | Some t -> url + (if url.Contains "?" then "&" else "?") + "token=" + System.Uri.EscapeDataString t
                | None -> url
            // What has been fetched and not yet handed back, in log order. Keyed by nothing:
            // the head is always the page for the cursor the loop will ask with next, and a
            // cursor that does not match it is a reader who has moved (a gap repaired, a
            // position restored), which drops the queue and asks for a plan again.
            // The BODIES, undecoded, in log order. Decoding is the other half of the stall
            // the yield below exists for: a plan's worth is six thousand envelopes, and
            // parsing them all at the moment they arrive freezes a frame just as surely as
            // folding them all would (measured: a 1,047ms gap, which is what sent this from
            // decoding at refill to decoding at serve).
            let mutable queued : string list = []

            let pageOf (envelopes: EventEnvelope<SessionEvent> list) : EventPage<SessionEvent> =
                { Events = envelopes
                  LastOffset = envelopes |> List.tryLast |> Option.map (fun e -> e.Offset)
                  // The same reading a cursor's answer gets: a capped answer means the server
                  // had more to give, and anything shorter is the log's current tail. Derived
                  // from the answer rather than from the plan's length, so this feed and the
                  // cursor tell the read loop the same story.
                  IsEnd = List.length envelopes < EventChunk.size }

            /// Ask what is ahead, fetch all of it, and queue the pages in log order. A plan
            /// with nothing in it is a caller who is current, which arrives as no lines.
            let refill (after: EventOffset option) : Async<Result<unit, FeedFault>> =
                async {
                    match! get (withToken (urlOf (EventsAhead after))) with
                    | Error (HttpUnreachable detail) -> return Error (FeedUnreachable detail)
                    | Error (HttpStatus status) -> return Error (FeedRefused status)
                    | Ok plan ->
                        let addresses =
                            plan.Body.Split '\n'
                            |> Array.map (fun l -> l.Trim ())
                            |> Array.filter (fun l -> l.Length > 0)
                        if addresses.Length = 0 then
                            queued <- []
                            return Ok ()
                        else
                            // All of them at once. `Async.Parallel` starts every child before
                            // awaiting any, which is the whole point of having asked.
                            let! answers = addresses |> Array.map fetchRange |> Async.Parallel
                            let faulted =
                                answers
                                |> Array.tryPick (function
                                    | Error (HttpUnreachable detail) -> Some (FeedUnreachable detail)
                                    | Error (HttpStatus status) -> Some (FeedRefused status)
                                    | Ok _ -> None)
                            match faulted with
                            // One bad answer fails the refill rather than leaving a hole in
                            // the queue: a page missing from the middle is a gap the fold
                            // would walk straight past, and the policy around this feed is
                            // what decides whether to try again.
                            | Some fault -> return Error fault
                            | None ->
                                queued <-
                                    answers
                                    |> Array.toList
                                    |> List.choose (function
                                        | Ok answer -> Some answer.Body
                                        | Error _ -> None)
                                return Ok ()
                }

            fun after ->
                async {
                    let wanted =
                        match after with
                        | Some o -> EventOffset.value o + 1L
                        | None -> 0L
                    // The queue serves only the reader it was filled for. Anything else —
                    // a cursor that went backwards to repair a gap, a position restored from
                    // a store — asks again rather than being answered from somebody else's
                    // place in the log.
                    // Whether the head of the queue is the page this cursor is asking for.
                    // Read off the answer's FIRST OFFSET rather than off a count the feed
                    // kept, because the answer is the only thing that knows what is in it.
                    // ONE envelope, not the whole answer: this runs on every call and the
                    // answer is decoded again when it is served, so decoding a hundred here
                    // would double the parsing the yield above exists to spread out.
                    let headStartsAt () =
                        match queued with
                        | body :: _ ->
                            match body.Split '\n' |> Array.tryFind (fun l -> l.Trim().Length > 0) with
                            | Some line ->
                                match Codec.fromString Events.sessionEventEnvelope line with
                                | Ok envelope -> Some (EventOffset.value envelope.Offset)
                                | Error _ -> None
                            | None -> None
                        | [] -> None
                    let usable = headStartsAt () = Some wanted
                    let! refilled =
                        if usable then async { return Ok () }
                        else
                            async {
                                queued <- []
                                return! refill after
                            }
                    match refilled with
                    | Error fault -> return Error fault
                    | Ok () ->
                        match queued with
                        | [] ->
                            // Nothing ahead: the caller is current, which is what the
                            // cursor's `204` says and what an empty page with `IsEnd` means
                            // to the loop.
                            return Ok { Events = []; LastOffset = None; IsEnd = true }
                        | body :: rest ->
                            queued <- rest
                            match decodeLines body with
                            | Error fault -> return Error fault
                            | Ok envelopes ->
                                let page = pageOf envelopes
                                // `IsEnd` is "the loop may stop asking", and with a queue
                                // behind this page that is simply false — whatever the
                                // page's own length says. Derived from what the feed KNOWS
                                // rather than inferred from the answer's size, which is the
                                // only reading a cursor had available to it and is wrong
                                // here the moment a range is short for any reason other
                                // than being the last one.
                                let page = if List.isEmpty rest then page else { page with IsEnd = false }
                                // The yield. See the note above: without it a plan's worth
                                // of pages decodes and folds as one task and no frame paints
                                // through it.
                                if not (List.isEmpty rest) then do! Async.Sleep 0
                                return Ok page
                }

        /// The contiguous run in what was kept, each event once, from offset 0: its events, the
        /// last offset folded, and where the kept history resumes past a gap, if it does.
        ///
        /// Outside `replay`'s `async` on purpose. A `for` written inside an `async` block is
        /// the builder's `For`, one `Bind` per element, and a body that never waits completes
        /// each one on the stack of the last: thousands of kept events were thousands of
        /// nested frames, which overflowed iOS Safari's stack before Fable's trampoline (every
        /// 2000 binds) reset it, and the page stopped at "Connecting". Here it is a loop.
        let private contiguous (kept: ResizeArray<int64 * EventEnvelope<SessionEvent> list>) =
            let ordered = kept |> Seq.sortBy fst |> List.ofSeq
            // The run, each event once: two answers that overlap (two tabs fetching one
            // range) both hold the events where they meet, and a page that carried an
            // event twice would fold it twice.
            let page = ResizeArray<EventEnvelope<SessionEvent>> ()
            let mutable folded : EventOffset option = None
            let mutable gap : EventOffset option = None
            for (first, envelopes) in ordered do
                if gap.IsNone then
                    let expected =
                        match folded with
                        | Some o -> EventOffset.value o + 1L
                        | None -> 0L
                    if first > expected then
                        // Where the kept history resumes. Everything between the cursor —
                        // which is `expected - 1`, exactly where the fill has to start —
                        // and this offset is not on this device.
                        gap <- Some (List.head envelopes).Offset
                    else
                        for envelope in envelopes do
                            let fresh =
                                match folded with
                                | Some o -> EventOffset.value envelope.Offset > EventOffset.value o
                                | None -> true
                            if fresh then
                                page.Add envelope
                                folded <- Some envelope.Offset
            List.ofSeq page, folded, gap

        /// Fold what this client has already been given, oldest first, before anything asks
        /// the network — and before the client even knows whether it may connect.
        ///
        /// This is not part of the read loop and must not become part of it: that loop chases
        /// a moving remote end, and a replay has no remote end to chase. It is a pure drain of
        /// what is already here, which is why it can run with no transport, no session, and no
        /// answer from `/me`.
        ///
        /// **The order comes from the events, never from the store.** `Stored` answers in
        /// whatever order the store happens to hold, and that order is not ascending: the
        /// Cache API's `put` of an address already kept DELETES the entry and appends the new
        /// one, so the first time two tabs of one session fetch the same range — both at the
        /// same cursor, one storing what the other already had — the earliest answer moves to
        /// the END. A walk that trusted the store's order then read a later answer first and
        /// called every event before it missing, on a client whose store held them all. So the
        /// answers are read, asked where they START, and walked in that order.
        ///
        /// **A gap stops the fold, and is noticed in the events rather than in the
        /// addresses.** An entry evicted from the middle leaves the rest in the store, so the
        /// walk reaches an answer whose first offset is not one past the last folded. That
        /// discontinuity is the detection; nothing parses an address to find it. The fold stops
        /// there because `LastProcessedOffset` is both "shown through" and "resume from", and
        /// advancing it over unread offsets would skip them for ever — but the gap is
        /// REPORTED, and the cursor is left sitting exactly where the fill has to start, so the
        /// next ordinary request repairs it.
        ///
        /// A gap is reported as what it is — history this DEVICE does not hold — and never as
        /// the feed's health. Nothing has been read from the network at this point, so a stall
        /// here says the read loop gave up before it had started, which is how a cold open
        /// flashed a red "history paused" at everyone whose store was out of order.
        ///
        /// **The whole contiguous run is ONE page**, whatever it was kept as — the transcript
        /// replay's rule (`TranscriptFetch.replay`), for the same reason: every message is a
        /// full render, and a session somebody watched live keeps one answer per poll, each
        /// holding the few events that arrived since. Measured on a session of 97 items: 179
        /// kept answers, so 179 renders in one task — 1.15s on a laptop, three seconds on a
        /// phone, spent showing an empty conversation under a "not connected" banner. The
        /// bench's `open.renders` is what this number is now.
        let replay (cache: HistoryCache) (dispatch: ClientMsg -> unit) : Async<unit> =
            async {
                let! stored = cache.Stored ()
                // What each kept answer holds, in log order. An address the store listed and
                // then could not answer, an empty body, and a body that will not decode are
                // all the same thing here — an answer this walk does not have — and each
                // leaves a hole the offsets below notice, rather than a special case up here.
                let kept = ResizeArray<int64 * EventEnvelope<SessionEvent> list> ()
                for url in stored do
                    match! cache.Read url with
                    | None -> ()
                    | Some body ->
                        match decodeLines body with
                        | Error _ | Ok [] -> ()
                        | Ok envelopes -> kept.Add (EventOffset.value (List.head envelopes).Offset, envelopes)
                let page, folded, gap = contiguous kept
                // One answer, whatever the store held — nothing included, because that the
                // store has answered is itself what a page with nothing kept is waiting on.
                dispatch (
                    LocalHistoryMsg (
                        { Events = page
                          LastOffset = folded
                          // The end of what is KEPT, never a claim about the log: the cursor
                          // decides that, and it has not been asked yet.
                          IsEnd = true },
                        gap
                    )
                )
            }

        /// The shipped resilience policy for the HTTP feed: five retries, exponentially
        /// backed off from 250ms with a 10s ceiling, jittered by up to half so a Session
        /// restart does not bring every peer back in lockstep, and applied only to
        /// faults retrying can fix. `sleep` and `random` are parameters so the policy a test
        /// drives is the policy that ships — the schedule is fixed here, the clock is not.
        let policy
            (sleep: System.TimeSpan -> Async<unit>)
            (random: unit -> float)
            (observe: Resilience.Attempt<FeedFault> -> unit)
            : Resilience.Policy<FeedFault> =
            { Schedule =
                Resilience.Schedule.exponential
                    (System.TimeSpan.FromMilliseconds 250.0)
                    2.0
                    (System.TimeSpan.FromSeconds 10.0)
                    5
                |> Resilience.Schedule.jittered 0.5 random
              Classify = FeedFault.verdict
              Sleep = sleep
              Observe = observe }

        /// The failure a failed attempt reports WHILE the policy is still trying. A final
        /// failure is deliberately absent here: that reaches the model from the read loop,
        /// the one place that knows the read is over — so the two never race to describe the
        /// same fact. Composition site: `policy … (retrying >> Option.iter (ReadRetryingMsg >> dispatch))`.
        let retrying (attempt: Resilience.Attempt<FeedFault>) : Failure option =
            attempt.Retrying
            |> Option.map (fun _ -> { Reason = FeedFault.describe attempt.Error; Count = attempt.Number })

    /// What a client does with what it already holds, before the network has answered — the
    /// local-first half of opening a session, and everything a page shows between its first
    /// paint and its connection.
    ///
    /// One function rather than three calls in the browser's boot, because this sequence is
    /// what a person WATCHES on a phone: `Connecting` said first, then the kept history
    /// folded, then the kept transcripts folded after it (a terminal exists because an event
    /// said so). The harness runs this same function over fixture stores and counts what the
    /// page did, so the order here and the messages it dispatches are measured, not just
    /// read.
    ///
    /// `Connecting` FIRST. The model used to start disconnected, which rendered as "not
    /// connected" with no reason and nothing to press, and that is what a page wore from its
    /// first paint until the network was asked — which used to be after the replay, so a
    /// phone opening a long session wore it for seconds (measured: three, on 97 items) and
    /// then watched the banner leave. The interval the client is about to connect in starts
    /// at the first paint, not at the probe, and `Connecting` is its truth throughout: it is
    /// what the first attempt at the channel wears, and the probe's deadline is what bounds
    /// it.
    module LocalOpen =

        let replay (history: HistoryCache) (transcripts: TranscriptCaches) (dispatch: ClientMsg -> unit) : Async<unit> =
            async {
                dispatch ConnectingMsg
                do! EventFetch.replay history dispatch
                do! TranscriptFetch.replay transcripts dispatch
            }

        /// How long one step of the local open may take before the page goes on without it.
        ///
        /// Every step reads this device's own storage, which answers in milliseconds or not
        /// at all: an IndexedDB open that fails never settles y-indexeddb's `synced`, and
        /// iOS can leave a store wedged after the page was suspended. The probe goes while
        /// the open runs, but the transport is opened only once the open has settled
        /// (`SessionLifecycle.Ports.Ready`), so a step that never settled was a page at
        /// "Connecting" for good. Five seconds is past a long replay on a phone and short
        /// of a person giving up on the page.
        let limit = System.TimeSpan.FromSeconds 5.0

        /// The steps of the local open, as the platform performs them. A browser opens
        /// IndexedDB and the Cache API; a test passes steps that hang or throw.
        type Steps =
            { /// The saved collaborative document, loaded into the live one.
              Doc : Async<unit>
              History : Async<HistoryCache>
              Transcripts : Async<TranscriptCaches> }

        /// The stores the page goes on with. A store whose step failed is the one that keeps
        /// nothing, so a wedged store is never asked again in this page load: every answer the
        /// network gave would be written into it, and each write would hang where the open did,
        /// holding the answer it was handed for as long as the page is open.
        type Opened = { History : HistoryCache; Transcripts : TranscriptCaches }

        /// The errors a browser's own storage raises, by their `DOMException` name: what
        /// IndexedDB and the Cache API throw or reject with when the store is closed, lost,
        /// full, refused or gone. iOS Safari's "Connection to Indexed Database server lost" is
        /// an `UnknownError`; a store its connection closed under is `InvalidStateError`; a
        /// store with no room is `QuotaExceededError`; storage the browser will not give this
        /// page (private browsing, blocked site data) is `SecurityError`.
        let storageErrors : Set<string> =
            set
                [ "AbortError"
                  "InvalidStateError"
                  "NotFoundError"
                  "QuotaExceededError"
                  "SecurityError"
                  "TransactionInactiveError"
                  "UnknownError"
                  "VersionError" ]

        /// The reason a step of the local open gives for `error`, when `error` is one a store
        /// raises (`storageErrors`); `None` for anything else. `nameOf` reads an error's
        /// `DOMException` name, which only the platform can.
        let expected (nameOf: exn -> string option) (error: exn) : string option =
            nameOf error
            |> Option.filter storageErrors.Contains
            |> Option.map (fun name -> sprintf "%s: %s" name error.Message)

        let private bounded
            (sleep: System.TimeSpan -> Async<unit>)
            (limit: System.TimeSpan)
            (expected: exn -> string option)
            (what: string)
            (step: Async<'a>)
            : Async<Result<'a, string>> =
            let attempt () = async { let! value = step in return Ok value }
            Resilience.Policy.deadline
                sleep
                limit
                (sprintf "%s did not answer in %g seconds" what limit.TotalSeconds)
                (expected >> Option.map (sprintf "%s failed: %s" what))
                attempt
                ()

        /// Open this client's own store and replay what it kept, each step bounded by
        /// `limit` (`Resilience.Policy.deadline`). A step that runs over, or throws what a
        /// store throws (`expected`), is not retried: a store that did not answer once will
        /// not answer sooner for being asked again. The page goes on without that store,
        /// says why (`LocalStoreFaultMsg`), and returns to what it does with or without one:
        /// connecting to the session it has been asking meanwhile. A step that throws
        /// anything else is a defect in the page, not a fault in the store, and is raised on,
        /// to whatever reports errors nothing handled.
        let run
            (sleep: System.TimeSpan -> Async<unit>)
            (limit: System.TimeSpan)
            (expected: exn -> string option)
            (steps: Steps)
            (dispatch: ClientMsg -> unit)
            : Async<Opened> =
            let bounded what step = bounded sleep limit expected what step
            async {
                let faults = ResizeArray<string> ()
                let settled (fallback: 'a) (outcome: Result<'a, string>) : 'a =
                    match outcome with
                    | Ok value -> value
                    | Error fault ->
                        faults.Add fault
                        fallback
                let! doc = bounded "the saved document" steps.Doc
                settled () doc
                let! history = bounded "the saved history" steps.History
                let history = settled HistoryCache.none history
                let! transcripts = bounded "the saved terminals" steps.Transcripts
                let transcripts = settled TranscriptCaches.none transcripts
                dispatch ConnectingMsg
                let! events = bounded "replaying the saved history" (EventFetch.replay history dispatch)
                let history = events |> Result.map (fun () -> history) |> settled HistoryCache.none
                let! screens = bounded "replaying the saved terminals" (TranscriptFetch.replay transcripts dispatch)
                let transcripts = screens |> Result.map (fun () -> transcripts) |> settled TranscriptCaches.none
                if faults.Count > 0 then dispatch (LocalStoreFaultMsg (String.concat ". " faults))
                return { History = history; Transcripts = transcripts }
            }

    /// Opening the session transport. The browser's WebRTC handshake is a promise that used
    /// to settle ONLY on success, so a session that never answered left the shell in
    /// `Connecting` forever — the same silent dead end the event feed had, one leg over. As a
    /// total function it either yields a channel or says why not.
    type ChannelFault =
        | ChannelUnreachable of detail: string
        /// The session answered, and no address either side offered reached the other. Not
        /// silence: the remedy is the network between them, never the session.
        | ChannelUnrouted
        | ChannelTimedOut
        /// A channel opened and closed again before the session took this page or refused
        /// it. Not a refusal: the session says a refusal (`PeerRejected`), so this is a link
        /// lost on the way in, and the remedy is to try again.
        | ChannelLostUnanswered

    module ChannelFault =

        let describe =
            function
            | ChannelUnreachable detail -> if detail = "" then "session unreachable" else detail
            | ChannelUnrouted -> "the session answered. No network route reached it."
            | ChannelTimedOut -> "the session did not answer"
            | ChannelLostUnanswered -> "the link closed before the session answered"

    /// When the browser's offer goes. The handshake is non-trickle — ONE complete SDP, posted
    /// once, answered once — so the offer has to wait for the candidates it carries, and the
    /// question is how long. Gathering announces its own end (`complete`, or the null
    /// candidate), but headless Chromium and real browsers alike can leave it reporting
    /// `gathering` indefinitely, so the end has to be inferred as well as heard.
    module Gathering =

        /// How long the candidates must fall quiet before the offer goes without waiting for
        /// gathering to say it is done.
        ///
        /// This is a number about HOST candidates and nothing else, and it is only safe while
        /// the browser asks no STUN or TURN server (its `RTCConfiguration` names none). Host
        /// candidates are local work: Chromium gathers UDP on every interface in one phase, so
        /// they arrive in a burst a few milliseconds long, and a hundred is a margin of an
        /// order of magnitude over it. A server-reflexive or relay candidate costs a round trip
        /// to a server, which can be longer than this — so the day this client asks a server,
        /// this window has to grow or give way to waiting for that candidate.
        ///
        /// A host candidate that misses the window does not cost the connection: the session's
        /// answer carries every one of ITS candidates, the browser's checks go to those, and an
        /// address the offer left out is learned from the check that arrives from it.
        let quiet = System.TimeSpan.FromMilliseconds 100.0

        /// The offer goes this long after negotiation started whatever has been heard — no
        /// candidate at all, and no end of gathering either. Without it a handshake waits on
        /// events that may never come and can only ever time out.
        let cap = System.TimeSpan.FromMilliseconds 1500.0

    module Probe =

        /// How long the auth probe (`/me`) may go unanswered before it is answered FOR: the
        /// session is not there. A probe settles four ways — a token, a refusal, some other
        /// status, a thrown fetch — and each has a remedy; the fifth, never, had none. A
        /// phone whose tunnel is not yet up after a resume gets a TCP connect the kernel
        /// retries for a minute before it fails; a proxy whose upstream accepted and stalled
        /// holds the request open for as long as the upstream likes; a page suspended with
        /// the fetch in flight can come back to a promise that never settles. In every case
        /// the model wore the state it started in, which reads as "not connected" with no
        /// reason and nothing to press, for as long as that took.
        ///
        /// Ten seconds: past a session's cold boot behind a front door (a few seconds) and a
        /// tailnet's first handshake, short of a person concluding the app is dead. Past it
        /// the probe reports unreachable with the timeout as its reason, is asked again on the
        /// lifecycle's schedule (`SessionLifecycle.reach`), and the reopen offer and the retry
        /// are on the screen meanwhile — the two things that can change the answer sooner.
        let deadline = System.TimeSpan.FromSeconds 10.0

    /// Wire a connected channel to the client's doc and the event log: locally-originated
    /// doc updates (the Ylmish binding's writes) are sent as `State` frames, inbound
    /// `State` payloads are applied to the doc, command responses are correlated back to
    /// their drafts, and the handshake/lifecycle frames drive `dispatch`. The doc listener is
    /// registered before the pump starts so no local update can be missed.
    ///
    /// The reads of the event log and of each terminal's transcript are carried out here
    /// (`ReadEvents`, `ReadTranscript`) and DECIDED nowhere here: when to read, from where, and
    /// what an answer settles are the model's (`ClientModel.reads`), which asks for each read
    /// as an effect and is handed every answer back as a message. This keeps no read state of
    /// its own beyond pairing a frame's request id with the read it carries.
    ///
    /// `carets` is the page's, not the channel's: a caret reported before this channel came
    /// up still stands when it is accepted, and is what the restate sends; and everyone
    /// else's presence frames are taken in there (`Carets.Receive`).
    let connect
        (options: ConnectOptions)
        (doc: Y.Doc)
        (registry: BodyRegistry)
        (texts: TextRegistry)
        (carets: Carets)
        (hello: PeerHelloPayload)
        (dispatch: ClientMsg -> unit)
        (channel: FrameChannel<string>)
        : Connection =
        // Registered here and released by `Run`, which is why the two are one verb rather
        // than a disposer for the caller to remember: this listener belongs to the CHANNEL,
        // not to the doc, and the doc outlives every channel that ever spoke over it. A
        // client that reconnects — routine now that the link notices its own death — would
        // otherwise leave one behind per attempt, each still sending into a shut channel,
        // and every local update would walk all of them.
        let stopSending =
            DocSync.onLocalUpdate doc (fun payload ->
                Async.StartImmediate (channel.Send (State (StateSync payload))))

        // A response is folded into the model, which knows what each request asked for
        // (`Ask` told it): the launch's answer is the launch card's, a refusal of anything
        // else is the notice, and an acceptance adds nothing to the events that follow it.
        let onResponse (requestId: RequestId) (result: SessionCommandResult) =
            dispatch (CommandAnsweredMsg (requestId, result))

        // The event reads asked over frames, by the request id each went out under. A frame
        // carries a fresh id — minting one is this side's job, not the model's — and its
        // answer comes back carrying only that, so this is what says which read it answers.
        let mutable framesAsked : Map<RequestId, int> = Map.empty

        let onEventsPage (requestId: RequestId) (page: EventPage<SessionEvent>) =
            match Map.tryFind requestId framesAsked with
            | Some read ->
                framesAsked <- Map.remove requestId framesAsked
                dispatch (EventsReadMsg (read, Ok page))
            // Nothing this connection asked: folded, and nothing is settled by it.
            | None -> dispatch (EventsPageMsg page)

        let dispatchAndPush (msg: ClientMsg) =
            match msg with
            | ConnectedMsg _ ->
                // The client's half of the initial full-state exchange: state restored
                // from local persistence (Step 20) — or carried across a reconnect —
                // predates the update listener, so push it explicitly. Full-state
                // updates are idempotent, so this is always safe. Ahead of the dispatch, so
                // it still leaves ahead of the read the acceptance asks for.
                Async.StartImmediate (channel.Send (State (StateSync (DocSync.fullState doc))))
            | _ -> ()
            dispatch msg

        { Run =
            async {
                try
                    do!
                        Connection.run
                            hello
                            dispatchAndPush
                            (DocSync.applyRemote doc)
                            onResponse
                            onEventsPage
                            options.OnTerminalSnapshot
                            (carets.Receive dispatchAndPush)
                            channel
                // However the pump ends — the channel closing, a fault, cancellation — the
                // doc stops feeding it.
                finally stopSending ()
            }
          SendDraft =
            fun peerId ->
                // Enqueue under the key the draft has carried since it was published, read from
                // the slot rather than minted here: that is what makes two co-editors sending at
                // once ONE queue entry instead of the same message twice.
                // Carry the rich body over: seed the queue entry's body root AND create the entry
                // in ONE Yjs transaction, so the send is a SINGLE doc update — exactly as the old
                // nested-body design was. Two reasons this must be atomic:
                //   1. the Session drains on the entry's arrival, so an entry that arrives
                //      without its body would be snapshotted as an empty durable message; and
                //   2. splitting it into multiple interleaved State frames shifts the relay timing
                //      so a `withYlmish` Set (from applying the drain's queue removal) can clobber
                //      the SENDER's just-consumed conversation/offset — a Set replaces every
                //      non-synced model field with a decode-time snapshot.
                // Body roots are `getXmlFragment` (idempotent), so writing the body inside the
                // same transaction that creates the entry is safe.
                match SyncedStateSync.draftQueueId doc peerId with
                | Some queueId ->
                    let draftBody = registry.Fragment (BodyKey.draft peerId)
                    let md = Markdown.ofFragment draftBody
                    doc.transact ((fun _ ->
                        if md <> "" then Markdown.intoFragment md (registry.Fragment (BodyKey.queued queueId))
                        dispatch (SendDraftMsg peerId)
                        // The composer empties in the SAME transaction: the body root is durable
                        // (it is not removed with the slot), so it must be cleared explicitly —
                        // and clearing it separately would publish an update where the body still
                        // has content but the slot is gone, which `DraftSlot` answers by
                        // republishing the very slot the send just removed.
                        Markdown.intoFragment "" draftBody), null)
                // No slot means nothing published to send: an untouched composer, or a draft a
                // co-editor sent a moment ago. Both are no-ops, not errors.
                | None -> ()
          Ask =
            fun command ->
                let request = RequestId.fresh ()
                // Recorded BEFORE it leaves, so no answer can arrive ahead of the record of
                // what it answers.
                dispatch (CommandSentMsg (request, command))
                Async.StartImmediate (channel.Send (Command (Request (request, command))))
                request
          SendPresence =
            fun viewing ->
                // Presence carries who is editing so collaborators can label and colour the
                // caret; the Session relays it to everyone else. A browser is always a peer —
                // the one party that is not is the Process itself.
                Async.StartImmediate (
                    channel.Send (
                        Presence
                            { Who = ActorRef.PeerRef hello.PeerId
                              DisplayName = hello.DisplayName
                              Focus = carets.Own
                              Viewing = viewing }))
          TypeIntoTerminal =
            fun terminalId data ->
                Async.StartImmediate (channel.Send (Terminal (TerminalInput (terminalId, data))))
          ResizeTerminal =
            fun terminalId cols rows ->
                Async.StartImmediate (channel.Send (Terminal (TerminalResize (terminalId, cols, rows))))
          SendTerminalDraft =
            fun terminal author ->
                // Enqueue under the key the slot has carried since publication — read from
                // the doc, never minted here, so two co-editors sending at once produce ONE
                // entry rather than running the command twice.
                //
                // Command text copied over, the model updated, and the composer emptied all
                // in ONE transaction, for the same two reasons the message send is atomic:
                // the Session drains on the entry's arrival (an entry without its
                // command would run as an empty one), and a split update lets a `withYlmish`
                // Set from the drain's removal clobber non-synced model fields.
                match SyncedStateSync.terminalDraftQueueId doc terminal author with
                | Some queueId ->
                    TerminalText.moveInto
                        doc
                        texts
                        (BodyKey.terminalDraft terminal author)
                        (BodyKey.terminalQueued queueId)
                        (fun () -> dispatch (SendTerminalDraftMsg (terminal, author)))
                // No slot means nothing published to send: an untouched composer, or one a
                // co-editor sent a moment ago. Both are no-ops.
                | None -> ()
          DiscardTerminalDraft =
            fun terminal author ->
                // Emptying the command line IS the discard — the publication rule retracts
                // the slot the moment it goes empty, exactly as typing published it.
                doc.transact ((fun _ ->
                    TerminalText.clear texts (BodyKey.terminalDraft terminal author)
                    dispatch (DiscardTerminalDraftMsg (terminal, author))), null)
          ReadEvents =
            fun read after ->
                match options.FetchEvents with
                | Some fetch ->
                    Async.StartImmediate (
                        async {
                            let! answer = fetch after
                            dispatch (EventsReadMsg (read, answer |> Result.mapError FeedFault.describe))
                        })
                | None ->
                    let requestId = RequestId.fresh ()
                    framesAsked <- Map.add requestId read framesAsked
                    Async.StartImmediate (channel.Send (EventLog (ReadEventsAfter (requestId, after, options.PageSize))))
          ReadTranscript =
            fun terminal read fromSeq ->
                match options.FetchTranscripts with
                | Some fetch ->
                    Async.StartImmediate (
                        async {
                            // Answered however the read ends, a throw included: an answer
                            // that never comes is a read the model believes is out until
                            // the connection does.
                            let! answer = fetch terminal fromSeq |> Async.Catch
                            let page =
                                match answer with
                                | Choice1Of2 (Ok page) -> Some page
                                | Choice1Of2 (Error _) | Choice2Of2 _ -> None
                            dispatch (TranscriptReadMsg (terminal, read, page))
                        })
                // A client with no HTTP leg has only what arrives live, and says so at once:
                // a read nobody can answer is one that failed, which settles it — rather than
                // one the model would believe was out until the connection ended.
                | None -> dispatch (TranscriptReadMsg (terminal, read, None)) }

    /// The session leg's lifecycle: open a transport, serve one session over it, and decide
    /// whether to come back. The outermost layer of the client, and the last one that was only
    /// reachable through a browser — its rules are extracted here so the browser supplies
    /// WebRTC and Lit, tests supply in-memory channels, and the RULES live in one place either
    /// can drive.
    module SessionLifecycle =

        /// Everything the lifecycle needs from outside itself. Functions, the page's own open,
        /// and no state of its own — deliberately NOT the model: reading `Connection` the
        /// instant `Serve` returns races the driver's own `DisconnectedMsg`, so the lifecycle
        /// watches the messages it routes instead of the state they will eventually produce.
        type Ports<'ready, 'channel> =
            { /// Acquire a transport. Already wrapped in a resilience policy at the composition
              /// site, so an `Error` here is SETTLED — the lifecycle's job is to report it,
              /// never to try again in a little while.
              Open : unit -> Async<Result<'channel, ChannelFault>>
              /// What the first transport waits for: the page's own open (`LocalOpen.run`),
              /// which loads the saved doc, folds the kept history and settles the stores the
              /// feed keeps its answers in. Awaited once, before anything is opened, and what
              /// it answers is handed to every `Serve`.
              ///
              /// A handshake is round trips on the network and could run beside the replay.
              /// It waits because of what opening one costs on this device: the first peer
              /// connection a browser process makes blocks its main thread (0.3 to 1.1 s
              /// measured at phone pace). Opened during the replay, it would land before the
              /// kept copy paints, and the kept copy on the screen is what ends the wait a
              /// person sees. Serving needs the open in any case: a channel served before it
              /// would push a doc still loading, and read events from a position the replay
              /// has not reached.
              ///
              /// The probe does not wait (`reach`). It is the page's to ask while its open
              /// runs: one round trip, and little work on this device.
              Ready : Async<'ready>
              /// Run one session to completion over the channel, routing every message
              /// through the supplied dispatch. Returns when the channel closes. Where event
              /// consumption resumes is the model's to say (`connect`), not the lifecycle's.
              Serve : 'ready -> (ClientMsg -> unit) -> 'channel -> Async<unit>
              /// Wait before the next attempt, and say whether to make one.
              ///
              /// `Some delay` is the supervised schedule. `None` is "wait to be asked" — the
              /// park a REFUSED peer gets, because no schedule can help it: the same token
              /// would be refused again, and only a person (a fresh login, a button) can
              /// change the answer.
              ///
              /// Returning early is how a trigger shortens a wait — the network came back,
              /// someone pressed retry — WITHOUT becoming a second schedule. `false` ends the
              /// lifecycle, which is how a page that is going away stops it.
              WaitBeforeRetry : System.TimeSpan option -> Async<bool>
              /// The lifecycle's own reporting.
              Dispatch : ClientMsg -> unit }

        /// How long to wait before trying to open a transport again, after the attempt that
        /// just failed.
        ///
        /// It never runs out, and that is the point: a session that is not there YET may still
        /// come back — a laptop closed on a train, a Process restarting, a tunnel dropping —
        /// and the client that gave up after four seconds made "reload the tab" the only cure.
        /// The one outcome that earns no further attempt is a refusal, and it parks rather
        /// than backing off, because waiting longer cannot fix a token.
        ///
        /// Jittered for the reason the feed's policy is: a Process restart drops every peer at
        /// the same instant, and an unjittered backoff brings them all back in lockstep.
        let supervision (random: unit -> float) : Resilience.Schedule =
            Resilience.Schedule.exponential
                (System.TimeSpan.FromSeconds 1.0)
                2.0
                (System.TimeSpan.FromMinutes 1.0)
                System.Int32.MaxValue
            |> Resilience.Schedule.jittered 0.5 random

        /// Ask until the session answers. The probe that comes before the transport (`/me`)
        /// settles three ways and only one of them means "not yet": a session that could not
        /// be reached may still come back, exactly as one the transport lost may, so it is
        /// reported as `Retrying` — the reason and the count — and asked again on the same
        /// schedule. It used to settle on the first failure, so a page opened while its
        /// session was down said "session stopped" and never tried again: reloading was the
        /// only cure, for a session that might have been back a second later.
        ///
        /// `None` is the page stopping the wait; every answer that WAS heard, refusal
        /// included, is the caller's to act on.
        let reach
            (supervision: Resilience.Schedule)
            (ask: unit -> Async<Result<'answer, string>>)
            (waitBeforeRetry: System.TimeSpan option -> Async<bool>)
            (dispatch: ClientMsg -> unit)
            : Async<'answer option> =
            let rec attempt (failures: int) =
                async {
                    match! ask () with
                    | Ok answer -> return Some answer
                    | Error reason ->
                        let failures = failures + 1
                        dispatch (RetryingMsg (reason, failures))
                        match! waitBeforeRetry (supervision failures) with
                        | true -> return! attempt failures
                        | false -> return None
                }
            attempt 0

        /// Drive the session leg to a settled state and keep it there. Nothing is opened before
        /// the page's own open has settled (`Ready` says why).
        ///
        /// Three outcomes, and each earns a different next move:
        ///
        /// * **Accepted, then the channel closed** — an ended session (a Process restart, a
        ///   sleeping laptop, a network blip). Come straight back, resuming consumption from
        ///   where the read position got to.
        /// * **Never opened** — the session is not reachable. Say so at once, as `Retrying`
        ///   with the reason and how many attempts have failed, and keep trying on
        ///   `supervision`, which never runs out. One loop: there used to be a second, inner
        ///   one at the composition site that spent five attempts before this one heard of
        ///   any, so a session that was not there wore "connecting", saying nothing, for the
        ///   best part of a minute. A failure is news the moment it happens, and the person
        ///   watching should see that the client is still at it rather than that it broke.
        /// * **Opened but refused** — a stale token. No schedule can help, because the same
        ///   token would be refused again, so PARK: wait to be asked, and let a person supply
        ///   the one thing that can change the answer.
        ///
        /// A channel that closes before the session accepted or refused the page is the second
        /// case, not the third (`ChannelLostUnanswered`). A refusal is a frame the session
        /// sends, so a channel that closed without one is a link lost on the way in. Parked
        /// as a refusal is, it left a page at "reconnecting" until somebody pressed a button.
        ///
        /// That is also why this cannot spin. Every path either succeeds, backs off, or waits
        /// for a human, and the only unbounded one is bounded by a minute.
        let run (supervision: Resilience.Schedule) (ports: Ports<'ready, 'channel>) : Async<unit> =
            let rec attempt (ready: 'ready) (announce: bool) (failures: int) =
                async {
                    // Announce an attempt that follows a park: until a channel exists the model
                    // would read `Disconnected`, and opening one costs a handshake. Neither a
                    // reconnect after an ACCEPTED session nor a retry after a failure is
                    // announced — `Reconnecting` and `Retrying` are already the truer words, and
                    // the driver says `Connecting` itself the moment a channel is up.
                    if announce then ports.Dispatch ConnectingMsg
                    match! ports.Open () with
                    | Error fault -> return! retry ready fault failures
                    | Ok channel ->
                        // The session's answer is learned from the message that carries it, as
                        // it passes.
                        let mutable accepted = false
                        let mutable refused = false
                        let observing msg =
                            match msg with
                            | ConnectedMsg _ -> accepted <- true
                            | RejectedMsg _ -> refused <- true
                            | _ -> ()
                            ports.Dispatch msg
                        do! ports.Serve ready observing channel
                        if accepted then
                            // A session that worked resets the backoff: the next failure is
                            // this client's first, not the continuation of an old streak.
                            return! attempt ready false 0
                        elif refused then
                            match! ports.WaitBeforeRetry None with
                            | true -> return! attempt ready true 0
                            | false -> return ()
                        else return! retry ready ChannelLostUnanswered failures
                }
            and retry (ready: 'ready) (fault: ChannelFault) (failures: int) =
                async {
                    let attempts = failures + 1
                    ports.Dispatch (RetryingMsg (ChannelFault.describe fault, attempts))
                    match! ports.WaitBeforeRetry (supervision attempts) with
                    | true -> return! attempt ready false attempts
                    | false -> return ()
                }
            async {
                let! ready = ports.Ready
                return! attempt ready true 0
            }
