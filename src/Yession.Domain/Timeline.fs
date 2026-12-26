namespace Yession.Domain.Chat

open System

open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Tools
open Yession.Domain.Terminals
open Yession.Domain.Chat

/// The chat as a PERSON reads it (Plan 14, stage 1): what was said and what was run, in the
/// order it happened.
///
/// This is a view-level merge, not a fold that competes with the two it merges.
/// `ConversationProjection` stays exactly what it was — it is the agent's context, and the
/// agent already gets block outcomes through `Digest` — and `Projection`
/// stays the terminals' own structure. Both are folds of the SAME ordered event log, which
/// is what makes combining them a sort by `EventOffset` rather than a reconciliation of two
/// clocks.
///
/// **The consequence, stated rather than discovered later:** the human's chat and the
/// agent's chat diverge. A person scrolling back sees twelve commands the agent's context
/// does not contain in that form. That is the trade — the digest gives the agent bounded
/// outcomes, the chat gives a person the shape of what happened — but "what is in the
/// conversation" now has two answers depending on who is asking.
///
/// **The unit is the block or the lease stretch, never the terminal.** Blocks exist only in
/// block mode and lease stretches only in live mode, so the two TILE a terminal's timeline:
/// no overlap, no gap, and therefore no "was this a long session?" threshold to tune. A
/// terminal that starts as a shell, becomes a `vim` session and returns to a prompt
/// contributes chips, then one stretch item, then more chips, and each of them is true.

/// One stretch of live mode: from the moment an actor took a terminal's stdin to the moment
/// that lease ended.
///
/// Assembled here rather than projected into `Projection` because it is not a fact
/// about a terminal's current state — a terminal has ONE lease and it is either held or not.
/// A stretch is a fact about the past, and it is the past that the chat shows.
type TerminalStretch =
    { /// The offset of the event that ENDED the stretch — where the item sits in the chat,
      /// and its identity. Leases are not minted with ids and one terminal has many
      /// stretches, so the anchoring offset is the only handle that is unique by
      /// construction and identical on every replica.
      Offset : EventOffset
      TerminalId : TerminalId
      /// The terminal's title as it stood, so the item can name the place rather than an id.
      Title : string
      /// Who held it.
      Holder : ActorRef
      /// How it ended. The four read differently on purpose — a release is a person
      /// finishing, a steal is another person taking over, a drop is nobody deciding
      /// anything, and an idle reclaim is a person who is still here and has stopped.
      End : TerminalLeaseEnd
      /// The transcript range the stretch produced, when there is one. `None` for a stretch
      /// whose events predate the range being recorded — an empty range and a range that
      /// happens to be empty are the same thing to a reader, and both mean "nothing to
      /// replay" rather than "replay from the top".
      Range : (int * int) option
      /// When the lease was taken and when it ended, from the log's envelope timestamps.
      /// The item says "for how long", and only the envelopes can answer that: the
      /// transcript's clock is per-terminal, relative to when that terminal opened.
      StartedAt : DateTimeOffset
      EndedAt : DateTimeOffset }

module TerminalStretch =

    /// How long the holder had the terminal.
    let duration (stretch: TerminalStretch) : TimeSpan = stretch.EndedAt - stretch.StartedAt

    /// A stable handle for one stretch, for a tab to be keyed by and a test to assert.
    ///
    /// Derived rather than minted, which is fine while it is only a tab key and a test's
    /// handle: both are recomputed from the same projection every time. It stops being fine
    /// the moment a stretch is addressable from outside — a link handed to somebody else turns
    /// "a stretch anchors at the offset it concluded at" into a wire contract nobody wrote
    /// down, and any reconsideration of the anchoring rule silently breaks every link already
    /// sent. The fix is to mint a `StretchId` on `TerminalLeaseReleased` and its
    /// idle/stolen/holder-gone siblings, the way `BlockId` and `ToolUseId` are minted; do that
    /// before deep links, not after.
    let key (stretch: TerminalStretch) : string =
        sprintf "%s@%d" (TerminalId.value stretch.TerminalId) (EventOffset.value stretch.Offset)

/// One thing in the chat, in the order it happened.
///
/// A block is carried by ID rather than by value, and that is the whole reason a chip
/// "mutates in place" for free: the timeline holds WHERE it goes, `Projection` holds
/// what it currently says, and a block that starts running and later exits 1 moves the
/// second without touching the first.
type TimelineItem =
    /// Something someone said.
    | TimelineMessage of ConversationItem
    /// A command someone ran, or one someone refused, at the offset it STARTED. Carried by
    /// id and resolved against `Projection`, which is why a chip mutates in place for
    /// free: the timeline holds where it goes, the projection holds what it currently says.
    | TimelineBlock of EventOffset * TerminalId * BlockId
    /// A stretch of live mode, at the offset it concluded.
    | TimelineStretch of TerminalStretch
    /// A tool the agent called, at the offset it STARTED (Plan 16, part C). It takes the
    /// block's anchoring rule rather than the stretch's, for the block's reason: a call that
    /// takes four minutes must be visible while it is the only thing happening.
    ///
    /// Carried by id, like a block, and resolved against `ToolUses` below — so the outcome
    /// arriving later moves what the chip says without moving where it sits.
    | TimelineToolUse of EventOffset * ToolUseId
    /// What the model reasoned before it acted, at the offset it was recorded.
    ///
    /// On the timeline and HIDDEN by default (`TimelineProjection.visible`), which is two
    /// decisions and not one. It is here because it belongs to the order things happened in,
    /// and a reader who wants to know why a turn did what it did wants it between the acts it
    /// explains, not in a separate list they have to align by eye. It is hidden because it was
    /// never said to anyone and nobody is answerable for it: shown beside speech, unasked, it
    /// would be taken for speech.
    ///
    /// Carried whole rather than by id — a thought resolves against nothing later, unlike a
    /// block or a call whose outcome arrives after it.
    | TimelineThought of EventOffset * AgentThought

module TimelineItem =

    /// Where this sits in the log — the single key everything here is ordered by.
    let offset =
        function
        | TimelineMessage item -> item.Offset
        | TimelineBlock (offset, _, _) -> offset
        | TimelineStretch stretch -> stretch.Offset
        | TimelineToolUse (offset, _) -> offset
        | TimelineThought (offset, _) -> offset

    /// What this item IS, as a string a screen can key it by: the id it was minted with (a
    /// message's, a block's, a call's), or for what has none, the offset it is anchored at.
    /// The same on every replica and for the item's whole life, so what is drawn for it can
    /// follow it when items arrive above it. A prefix per kind, so two kinds sharing an id
    /// are still two keys.
    let key =
        function
        | TimelineMessage item -> "message:" + MessageId.value item.MessageId
        | TimelineBlock (_, _, blockId) -> "block:" + BlockId.value blockId
        | TimelineStretch stretch -> "stretch:" + TerminalStretch.key stretch
        | TimelineToolUse (_, id) -> "tool:" + ToolUseId.value id
        | TimelineThought (offset, _) -> "thought:" + string (EventOffset.value offset)

/// What a task card says about one of its commands — coarser than `BlockStatus`, and
/// coarser on purpose. A card is read at a glance to answer three questions: is anything
/// wrong, is anything still going, is it finished. The exact exit code is on the line itself
/// and in the block behind it; a card that counted `exit 2` separately from `timed out` would
/// be a longer summary saying less.
///
/// A refusal counts as a failure. It is red on every other surface for the same reason: a
/// command the agent proposed and did not get to run is the thing a person scanning for
/// trouble is scanning for.
type TaskState =
    | TaskFailed
    | TaskRunning
    | TaskDone

/// A burst counted by state — the card's summary line, as a value.
type TaskTally =
    { Commands : int
      Failed : int
      Running : int
      Done : int }

module TaskCard =

    /// How one block reads on a card.
    let stateOf =
        function
        | BlockRunning -> TaskRunning
        | BlockFinished (CommandSucceeded _) -> TaskDone
        // Over, and nothing says it went wrong: a card counting it failed would be the
        // guess `BlockEnded` exists to refuse — and an outcome nobody knows is the same guess.
        | BlockFinished (CommandOutcomeUnknown _) -> TaskDone
        | BlockFinished _ -> TaskFailed
        | BlockRejected _ -> TaskFailed
        | BlockEnded _ -> TaskDone

    /// What the summary line counts. Blocks whose status this client cannot resolve yet are
    /// simply not passed in: a card at a page boundary says less rather than guessing.
    let tally (states: TaskState list) : TaskTally =
        let count state = states |> List.filter ((=) state) |> List.length
        { Commands = List.length states
          Failed = count TaskFailed
          Running = count TaskRunning
          Done = count TaskDone }

    /// The order a card's lines are read in: what went wrong, then what is still going, then
    /// what is done. Red is what a person scans for, and a burst of twenty commands with one
    /// failure buried at line fourteen makes them scan for it.
    ///
    /// Chronological WITHIN each group, so the only thing a finishing command changes is
    /// which group it is in — the line itself never jumps a place inside one.
    let ordered (lines: ('line * TaskState) list) : ('line * TaskState) list =
        let inState state = lines |> List.filter (fun (_, s) -> s = state)
        inState TaskFailed @ inState TaskRunning @ inState TaskDone

/// One tool call, as the chat currently knows it. `Outcome = None` is a call still running:
/// it already holds its place, and says so, rather than appearing out of nowhere when it
/// finishes.
type ToolUse =
    { ToolUseId : ToolUseId
      /// The turn that made the call — what lets a chatty turn group into one line.
      AgentTurnId : AgentTurnId
      Namespace : string
      Name : string
      /// As recorded: secrets already gone, `None` for a tool whose schema we did not write.
      Arguments : string option
      Outcome : ToolOutcome option
      Block : BlockId option
      /// What the call answered, capped, for the chip to disclose — `None` while it runs, and
      /// `None` when it finished with nothing to show here (a block, a foreign tool, a
      /// failure). See `ToolUseFinished.Result`.
      Result : string option
      /// What the call did with a command, for the one tool that runs one. See
      /// `ToolUseFinished.Queueing`.
      Queueing : ToolQueueing option }

/// Where a call that runs a command (`execute_command`) has got to while it is not yet the
/// block it becomes, or when it never will be.
///
/// The chat draws such a call AS its command, from the moment the call starts: the same chip,
/// in the same place, that the block will fill when it starts. So these are the states that
/// chip has before there is a block to read a status from.
type CommandCall =
    /// The call is under way and no command has started: a terminal opening, a shell
    /// starting, a command queued behind another.
    | CommandStarting
    /// The call answered, and the command it queued has not started yet: one sent to the
    /// background, or one that outlasted the wait behind a busy terminal.
    | CommandWaiting
    /// No command ran, and none will: the call failed, or it queued nothing. The reason is
    /// what the call answered, when it answered anything.
    | CommandDidNotStart of reason: string option

module ToolUse =

    /// Where a reader is sent, and what a link carries: `<namespace>/<name>` names the tool
    /// and the minted id names the call.
    let label (use': ToolUse) : string = sprintf "%s/%s" use'.Namespace use'.Name

    /// Whether this is a call that runs a command: the one tool the chat draws as the
    /// command it becomes rather than as a tool.
    let runsCommand (use': ToolUse) : bool =
        use'.Namespace = SessionTool.Namespace && use'.Name = SessionTool.ExecuteCommand

    /// Where a command call has got to, while it is not (yet) a block. `None` for any other
    /// tool, for a call whose block is known, and for a call recorded before calls said what
    /// they queued. That one answered and named no block, which then meant either "still
    /// queued" or "never ran", so it is drawn as the tool it was rather than guessed at.
    let commandCall (use': ToolUse) : CommandCall option =
        if not (runsCommand use') || Option.isSome use'.Block then None
        else
            match use'.Outcome, use'.Queueing with
            | None, _ -> Some CommandStarting
            | Some (ToolCallFailed reason), _ -> Some (CommandDidNotStart (Some reason))
            | Some ToolCallOk, Some (CommandQueued _) -> Some CommandWaiting
            | Some ToolCallOk, Some NothingQueued -> Some (CommandDidNotStart use'.Result)
            | Some ToolCallOk, None -> None

/// One DRAWN row of the chat. A row is usually one item; a run of consecutive WORK from one
/// turn — its tool calls, and the acts it did between them — is one row holding several, so
/// the chat costs a line per turn rather than a line per call. A burst of commands from one
/// turn groups the same way, into a task card.
type TimelineRow =
    | RowItem of TimelineItem
    /// A turn's work, in the order it happened: `TimelineToolUse`s of the turn and the
    /// agent's act notes among them. Two or more, always — one item is a row of its own.
    | RowWorkRun of AgentTurnId * TimelineItem list
    /// One agent burst: consecutive blocks the same turn started, across whichever of the
    /// agent's terminals they ran in (Plan 20, stage 4). Never one block — a card around a
    /// single chip is a disclosure over nothing — and never a human's, because grouping is
    /// for work nobody is hand-driving.
    | RowTaskCard of AgentTurnId * TimelineItem list
    /// Rows drawn together under one fold of their own: a stretch of the chat that reads as
    /// one thing. It holds finished rows, groups included, in order, so the rule that makes
    /// a group lives in `rows` and nothing at draw time has to rediscover it.
    | RowGroup of RowGroup * TimelineRow list

/// What a `RowGroup` is a group OF. One case per kind of stretch; each is a rule in
/// `TimelineProjection.rows`.
and RowGroup =
    /// Everything before the first message a person or peer wrote: the session starting, a
    /// repo added and trusted, the sandbox up. Setup, read once and then skipped.
    | StartupGroup

/// A run of work, said in one line: "used 2 tools, edited 1 file, wrote 1 file".
module WorkRun =

    /// What one item counts as: a verb, and its noun once and many times over.
    let private counted (commandCall: ToolUseId -> bool) (item: TimelineItem) : (string * string * string) option =
        match item with
        | TimelineToolUse (_, id) when commandCall id -> Some ("ran", "command", "commands")
        | TimelineToolUse _ -> Some ("used", "tool", "tools")
        | TimelineBlock _ -> Some ("ran", "command", "commands")
        | TimelineMessage { Content = ItemContent.Act act } -> Some (Act.counted act)
        | _ -> None

    /// Each kind counted, in the order it FIRST appeared — so as a turn works, a count
    /// grows where it stands and a new kind joins at the end, and nothing on the line moves
    /// under a reader watching it. "used 2 tools, edited 1 file" stays "used 3 tools, edited
    /// 1 file, wrote 1 file", never "wrote 1 file, used 3 tools, …".
    ///
    /// `commandCall` says which calls are drawn as the command they ask for: they count as
    /// commands, like the blocks beside them, not as tools.
    let summary (commandCall: ToolUseId -> bool) (items: TimelineItem list) : string =
        items
        |> List.choose (counted commandCall)
        |> List.fold
            (fun (tally: ((string * string * string) * int) list) kind ->
                if tally |> List.exists (fun (k, _) -> k = kind) then
                    tally |> List.map (fun (k, n) -> if k = kind then k, n + 1 else k, n)
                else tally @ [ kind, 1 ])
            []
        |> List.map (fun ((verb, one, many), n) -> sprintf "%s %d %s" verb n (if n = 1 then one else many))
        |> String.concat ", "

module TimelineRow =

    /// What this row IS (`TimelineItem.key`): a lone item by its own key, and a run or a card
    /// by its FIRST member's, which is what it keeps while members join it. Prefixed, so a
    /// call that becomes the head of a run is a different row from the call drawn alone.
    let rec key =
        function
        | RowItem item -> TimelineItem.key item
        | RowGroup (kind, rows) ->
            "group:" + (match kind with StartupGroup -> "startup") + ":" + (rows |> List.tryHead |> Option.map key |> Option.defaultValue "")
        | RowWorkRun (turn, items) ->
            "run:" + (items |> List.tryHead |> Option.map TimelineItem.key |> Option.defaultValue (AgentTurnId.value turn))
        | RowTaskCard (turn, items) ->
            "card:" + (items |> List.tryHead |> Option.map TimelineItem.key |> Option.defaultValue (AgentTurnId.value turn))

    let rec offset =
        function
        | RowItem item -> TimelineItem.offset item
        | RowGroup (_, rows) -> rows |> List.tryHead |> Option.map offset |> Option.defaultValue EventOffset.zero
        | RowWorkRun (_, items)
        | RowTaskCard (_, items) ->
            items |> List.tryHead |> Option.map TimelineItem.offset |> Option.defaultValue EventOffset.zero

    /// Every item the row draws, in order, through any groups.
    let rec items =
        function
        | RowItem item -> [ item ]
        | RowGroup (_, rows) -> rows |> List.collect items
        | RowWorkRun (_, members)
        | RowTaskCard (_, members) -> members

    /// The rows from the outermost group down to the row that directly holds an item
    /// `holds` accepts: the folds a reader opens to see it. `None` when no row holds one.
    let rec pathTo (holds: TimelineItem -> bool) (row: TimelineRow) : TimelineRow list option =
        match row with
        | RowGroup (_, rows) -> rows |> List.tryPick (pathTo holds) |> Option.map (fun path -> row :: path)
        | RowItem _
        | RowWorkRun _
        | RowTaskCard _ -> if items row |> List.exists holds then Some [ row ] else None

/// The terminal side of the timeline, folded from the log. Conversation items are not
/// folded again here — they are merged in by `items`, from the projection that already has
/// them.
type TimelineProjection =
    { /// Terminal-derived items in the order they were anchored, newest last.
      TerminalItems : TimelineItem list
      /// Leases currently open, by terminal — projection-internal bookkeeping, so a release
      /// can be paired with the take it ends. A take with no release yet is NOT an item: a
      /// stretch appears when it concluded, which is the whole difference between it and a
      /// chip.
      OpenLeases : Map<string, ActorRef * int * DateTimeOffset>
      /// Each terminal's title as `TerminalOpened` gave it, so a stretch can name the place
      /// without the merge having to carry a second projection in.
      Titles : Map<string, string>
      /// What each tool call currently says, by its minted id. Held HERE rather than in a
      /// projection of its own because this is already the chat's fold and the two would
      /// have to be applied in lockstep anyway — `OpenLeases` is the same kind of
      /// bookkeeping.
      ToolUses : Map<string, ToolUse>
      /// The turn the fold is inside, from the last `AgentTurnStarted` it saw.
      /// Projection-internal bookkeeping, exactly like `OpenLeases`: it exists so a block
      /// can be attributed to the turn that started it.
      CurrentTurn : AgentTurnId option
      /// Which turn started each of the AGENT's blocks — the grouping key a task card is
      /// built on (Plan 20, stage 4).
      ///
      /// Recorded at the block's START rather than joined from `ToolUseFinished`'s `Block`,
      /// which names the same pair. The tool call finishes when the COMMAND does, so that
      /// join arrives too late to group a running block — and a card whose lines appear only
      /// once they are done is a card that is empty for exactly as long as it matters.
      ///
      /// A block that names its call (`TerminalBlockStarted.ToolUseId`) takes the CALL's
      /// turn, not the one running when it started. A background command can start after its
      /// turn has ended, and it is still the work of the turn that asked for it.
      BlockTurns : Map<string, AgentTurnId>
      /// The visits that are open now (`VisitProjection`): who is in which sandbox through
      /// the door of the session. The fold needs it to know which entry starts a visit and
      /// which one ends it, and a surface reads it to say who is in a sandbox.
      Visits : Yession.Domain.Sandboxes.VisitProjection
      /// The ways into the sandboxes that a deployment offers now (`WayProjection`). A
      /// surface reads it to tell a person how to come into a sandbox.
      Ways : Yession.Domain.Sandboxes.WayProjection }

module TimelineProjection =

    let empty : TimelineProjection =
        { TerminalItems = []
          OpenLeases = Map.empty
          Titles = Map.empty
          ToolUses = Map.empty
          CurrentTurn = None
          BlockTurns = Map.empty
          Visits = Yession.Domain.Sandboxes.VisitProjection.empty
          Ways = Yession.Domain.Sandboxes.WayProjection.empty }

    /// The turn that started this block, when the agent started it. `None` for a human's
    /// command, for one the Session ran on its own behalf, and for any block whose
    /// start this fold has not seen — all three mean the same thing to a card: not mine.
    let blockTurn (id: BlockId) (proj: TimelineProjection) : AgentTurnId option =
        Map.tryFind (BlockId.value id) proj.BlockTurns

    /// What one tool-use item currently says.
    let toolUse (id: ToolUseId) (proj: TimelineProjection) : ToolUse option =
        Map.tryFind (ToolUseId.value id) proj.ToolUses

    /// Does this call draw a chip of its own?
    ///
    /// Not when it became a block: the block chip already says who ran what and how it went,
    /// and a second item beside it would be two renderings of one fact, free to disagree.
    /// The RECORD still exists — the audit wants every call — it simply does not draw twice.
    let drawsChip (id: ToolUseId) (proj: TimelineProjection) : bool =
        match toolUse id proj with
        | Some use' -> Option.isNone use'.Block
        | None -> false

    /// A command call's block takes the call's place in the chat. The item anchored at the
    /// call's START becomes the block, and nothing is added where the block started.
    ///
    /// The call's slot rather than the block's, because the call's chip is the one a reader
    /// has already seen. Anything can land between the two: the terminal opening, a message,
    /// a person taking a lease. A chip that moved down past them as its command started would
    /// be a line jumping under a reader watching it. In the call's slot, the swap changes what
    /// the chip SAYS and nothing about where it is.
    ///
    /// `None` when the block cannot claim one: no call named, a call this fold has not seen
    /// (a page boundary), a call that is not a command call or already has its block, or a
    /// block somebody other than the agent wrote. The last because the name rides a doc entry
    /// any peer can write (`PendingAct.ToolUseId`), and the agent's calls are the agent's.
    let private claim
        (toolUseId: ToolUseId option)
        (author: ActorRef)
        (terminal: TerminalId)
        (block: BlockId)
        (proj: TimelineProjection)
        : TimelineProjection option =
        match toolUseId |> Option.bind (fun id -> toolUse id proj), author with
        | Some use', ActorRef.Agent when ToolUse.runsCommand use' && Option.isNone use'.Block ->
            proj.TerminalItems
            |> List.tryPick (function
                | TimelineToolUse (offset, id) when id = use'.ToolUseId -> Some offset
                | _ -> None)
            |> Option.map (fun offset ->
                { proj with
                    TerminalItems =
                        proj.TerminalItems
                        |> List.map (function
                            | TimelineToolUse (_, id) when id = use'.ToolUseId -> TimelineBlock (offset, terminal, block)
                            | item -> item)
                    ToolUses = Map.add (ToolUseId.value use'.ToolUseId) { use' with Block = Some block } proj.ToolUses
                    BlockTurns = Map.add (BlockId.value block) use'.AgentTurnId proj.BlockTurns })
        | _ -> None

    /// A range is `None` unless it holds at least one line. `[from, to)` with `to <= from`
    /// is what a rejected command carries and what a pre-Plan-14 lease event decodes to;
    /// both mean the same thing to a reader, so they get the same answer.
    let private rangeOf (fromSeq: int) (toSeq: int) : (int * int) option =
        if toSeq > fromSeq then Some (fromSeq, toSeq) else None

    let private applyEvent (proj: TimelineProjection) (envelope: EventEnvelope<SessionEvent>) : TimelineProjection =
        let append item = { proj with TerminalItems = proj.TerminalItems @ [ item ] }
        // Attribute a block to the turn running when it started, and only when the AGENT
        // wrote it. A person's command typed while a turn happens to be open is theirs — the
        // clock says "during", and only the authority says "whose".
        let attributed (author: ActorRef) (id: BlockId) (proj: TimelineProjection) =
            match author, proj.CurrentTurn with
            | ActorRef.Agent, Some turn -> { proj with BlockTurns = Map.add (BlockId.value id) turn proj.BlockTurns }
            | _ -> proj
        match envelope.Event with
        | SessionEvent.TerminalOpened e ->
            { proj with Titles = Map.add (TerminalId.value e.TerminalId) (TerminalTitle.named e.Sandbox e.Title) proj.Titles }
        | SessionEvent.AgentTurnStarted e -> { proj with CurrentTurn = Some e.AgentTurnId }
        | SessionEvent.TerminalBlockStarted e ->
            // Anchored at the START, and it mutates in place as it finishes — so a
            // four-minute build's result lands above messages sent while it ran. The
            // alternative, appearing only on completion, makes long work invisible while it
            // is the only thing happening. A command an agent's call asked for starts where
            // the call did (`claim`), which is earlier still.
            match claim e.ToolUseId (Authority.author e.Authority) e.TerminalId e.BlockId proj with
            | Some claimed -> claimed
            | None ->
                append (TimelineBlock (envelope.Offset, e.TerminalId, e.BlockId))
                |> attributed (Authority.author e.Authority) e.BlockId
        | SessionEvent.TerminalCommandRejected e ->
            // A refusal gets a chip too. "The agent proposed this and a human said no" is
            // the more interesting half of the two, and a rejection that appears nowhere is
            // indistinguishable from a bug. A refused call reads as refused where it asked.
            match claim e.ToolUseId (Authority.author e.Authority) e.TerminalId e.BlockId proj with
            | Some claimed -> claimed
            | None ->
                append (TimelineBlock (envelope.Offset, e.TerminalId, e.BlockId))
                |> attributed (Authority.author e.Authority) e.BlockId
        | SessionEvent.TerminalLeaseTaken e ->
            { proj with
                OpenLeases =
                    Map.add (TerminalId.value e.TerminalId) (e.By, e.FromSeq, envelope.Timestamp) proj.OpenLeases }
        | SessionEvent.TerminalLeaseReleased e ->
            let key = TerminalId.value e.TerminalId
            match Map.tryFind key proj.OpenLeases with
            // Only the holder this release names. A steal is two events — the old lease
            // ending and the new one starting — and this is the same guard the terminal fold
            // applies, for the same reason: a release naming someone who no longer holds it
            // is stale, and acting on it would close the stretch the take beside it opened.
            | Some (holder, fromSeq, startedAt) when holder = e.Was ->
                let stretch =
                    { Offset = envelope.Offset
                      TerminalId = e.TerminalId
                      Title = Map.tryFind key proj.Titles |> Option.defaultValue (TerminalId.value e.TerminalId)
                      Holder = holder
                      End = e.Reason
                      Range = rangeOf fromSeq e.ToSeq
                      StartedAt = startedAt
                      EndedAt = envelope.Timestamp }
                { proj with
                    TerminalItems = proj.TerminalItems @ [ TimelineStretch stretch ]
                    OpenLeases = Map.remove key proj.OpenLeases }
            | _ -> proj
        // Recorded in the order it happened, so a reader who asks for it meets it between the
        // acts it explains. `rows` drops it — this fold is about facts, that one about what a
        // screen shows, which is the same split the three rules there already make.
        | SessionEvent.AgentThought e ->
            { proj with TerminalItems = proj.TerminalItems @ [ TimelineThought (envelope.Offset, e) ] }
        | SessionEvent.ToolUseStarted e ->
            let use' =
                { ToolUseId = e.ToolUseId
                  AgentTurnId = e.AgentTurnId
                  Namespace = e.Namespace
                  Name = e.Name
                  Arguments = e.Arguments
                  Outcome = None
                  Block = None
                  Result = None
                  Queueing = None }
            { proj with
                TerminalItems = proj.TerminalItems @ [ TimelineToolUse (envelope.Offset, e.ToolUseId) ]
                ToolUses = Map.add (ToolUseId.value e.ToolUseId) use' proj.ToolUses }
        | SessionEvent.ToolUseFinished e ->
            // No new item: the call already has its place. Only what it SAYS changes.
            match Map.tryFind (ToolUseId.value e.ToolUseId) proj.ToolUses with
            | Some use' ->
                // A log from before blocks named their call: the finish is the first this
                // fold hears of the pair, so the block moves into the call's place now. One
                // chip from here on, where a log written today would have drawn it.
                let unclaimed =
                    match e.Block with
                    | Some block when Option.isNone use'.Block ->
                        proj.TerminalItems
                        |> List.tryPick (function
                            | TimelineBlock (_, terminal, id) when id = block -> Some (terminal, block)
                            | _ -> None)
                    | _ -> None
                let joined =
                    match unclaimed with
                    | Some (terminal, block) ->
                        let withoutBlock =
                            { proj with
                                TerminalItems =
                                    proj.TerminalItems
                                    |> List.filter (function
                                        | TimelineBlock (_, _, id) -> id <> block
                                        | _ -> true) }
                        claim (Some use'.ToolUseId) ActorRef.Agent terminal block withoutBlock
                        |> Option.defaultValue proj
                    | None -> proj
                { joined with
                    ToolUses =
                        Map.add
                            (ToolUseId.value e.ToolUseId)
                            { use' with
                                Outcome = Some e.Outcome
                                // A block the start already joined stays joined: the finish
                                // names the same one, or (a log from before it said so) none.
                                Block = Option.orElse e.Block use'.Block
                                Result = e.Result
                                Queueing = e.Queueing }
                            joined.ToolUses }
            | None -> proj
        // An entry through the door of the session. It gives no item: who is in a sandbox is
        // a fact of the sandbox, which its row shows, and not a thing that happened in the
        // conversation. A person who comes and goes many times does not fill the conversation.
        | SessionEvent.SandboxEntered _
        | SessionEvent.SandboxLeft _ ->
            let visits, _ =
                Yession.Domain.Sandboxes.VisitProjection.applyEvent proj.Visits envelope.Offset envelope.Timestamp envelope.Event
            { proj with Visits = visits }
        // A way into a sandbox. It gives no item: the address is a fact of the sandbox, which
        // its row shows, and not a thing that happened in the conversation.
        | SessionEvent.SandboxWayOffered _
        | SessionEvent.SandboxWayWithdrawn _ ->
            { proj with Ways = Yession.Domain.Sandboxes.WayProjection.applyEvent proj.Ways envelope.Event }
        | SessionEvent.TerminalClosed e ->
            // The lease goes with the terminal, and WITHOUT a release event — that is the
            // Process's rule, so the stretch has to be closed here or it would never appear.
            // Read as `LeaseHolderGone`: nobody decided anything, the terminal went away.
            let key = TerminalId.value e.TerminalId
            match Map.tryFind key proj.OpenLeases with
            | Some (holder, fromSeq, startedAt) ->
                let stretch =
                    { Offset = envelope.Offset
                      TerminalId = e.TerminalId
                      Title = Map.tryFind key proj.Titles |> Option.defaultValue (TerminalId.value e.TerminalId)
                      Holder = holder
                      End = LeaseHolderGone
                      // A terminal that closed under a live holder has no recorded end, and
                      // inventing one from the transcript's current length would be a guess
                      // this fold cannot check. Nothing to replay is the honest answer.
                      Range = None
                      StartedAt = startedAt
                      EndedAt = envelope.Timestamp }
                { proj with
                    TerminalItems = proj.TerminalItems @ [ TimelineStretch stretch ]
                    OpenLeases = Map.remove key proj.OpenLeases }
            | None -> proj
        | _ -> proj

    /// Fold ordered event envelopes in. Offset-gated exactly as the other projections are,
    /// so re-applying an overlapping page is idempotent.
    let applyEvents
        (appliedThrough: EventOffset option)
        (events: EventEnvelope<SessionEvent> list)
        (projection: TimelineProjection)
        : TimelineProjection * EventOffset option =
        events
        |> List.fold
            (fun (proj, highWater) envelope ->
                let beyondApplied =
                    match highWater with
                    | Some o -> EventOffset.value envelope.Offset > EventOffset.value o
                    | None -> true
                if beyondApplied then applyEvent proj envelope, Some envelope.Offset
                else proj, highWater)
            (projection, appliedThrough)

    /// The chat, in order: conversation items and terminal items merged by offset.
    ///
    /// A stable sort on the offset alone. Two items can never share one — the log assigns a
    /// distinct offset per event and every item here is anchored at exactly one event — so
    /// there is no tie to break and no second key to invent.
    let items (conversation: ConversationProjection) (proj: TimelineProjection) : TimelineItem list =
        let said = conversation.Items |> List.map TimelineMessage
        said @ proj.TerminalItems
        |> List.sortBy (TimelineItem.offset >> EventOffset.value)

    /// The chat as it is DRAWN, which is not quite the chat as it happened.
    ///
    /// Three rules apply here rather than in the fold, because all three are about rendering
    /// and the fold is about facts: a call that became a block is dropped (its block already
    /// draws), consecutive calls from ONE turn collapse into a run, and consecutive BLOCKS
    /// from one turn collapse into a task card. The events already carry the turn, and a
    /// chatty turn should cost one line rather than twenty — tool use is the first item a
    /// single turn can emit a dozen of, and an agent working across several terminals is the
    /// second.
    ///
    /// Both groupings take the same shape and stop at the same boundary: only CONSECUTIVE
    /// items group, so anything said in the middle splits the row. That is not a shared
    /// implementation detail, it is the rule — a card that swallowed the message between two
    /// commands would tell a reader the wrong story about the order.
    ///
    /// A fourth rule, and the only one about a whole KIND: reasoning is dropped. It is on the
    /// timeline because it belongs to the order things happened in, and off the screen because
    /// it was never said to anyone and nobody is answerable for it — beside speech, unasked, a
    /// reader would take it for speech. `items` carries it for whoever asks, which is what
    /// makes showing it later a change to this line rather than to the fold.
    let rows (conversation: ConversationProjection) (proj: TimelineProjection) : TimelineRow list =
        // A command call is a COMMAND here, not a tool: it is drawn as the command it becomes,
        // so it groups as one from the start. Grouped as a tool, it would sit in the turn's
        // run until its command started and then leave it for a card, moving everything
        // under it.
        let commandOf item =
            match item with
            | TimelineToolUse (_, id) ->
                toolUse id proj |> Option.filter (ToolUse.commandCall >> Option.isSome)
            | _ -> None
        let turnOf item =
            match item with
            | TimelineToolUse (_, id) when Option.isNone (commandOf item) ->
                toolUse id proj |> Option.map (fun u -> u.AgentTurnId)
            | _ -> None
        // An act the AGENT did carries no turn of its own, but one that lands while a turn's
        // run is open is that turn's work — the write a `write_file` call made, the sandbox
        // a `start_work_sandbox` started — and belongs in the run beside the call, in
        // order. It joins a run; it never starts one, because alone it cannot say whose it
        // is. Anything said, and anything a person did, ends the run.
        let agentAct item =
            match item with
            | TimelineMessage { Content = ItemContent.Act _; Author = ActorRef.Agent } -> true
            | _ -> false
        let burstOf item =
            match item with
            | TimelineBlock (_, _, id) -> blockTurn id proj
            | TimelineToolUse _ -> commandOf item |> Option.map (fun u -> u.AgentTurnId)
            | _ -> None
        items conversation proj
        |> List.filter (fun item ->
            match item with
            | TimelineToolUse (_, id) -> drawsChip id proj
            | TimelineThought _ -> false
            | _ -> true)
        // A run's or a card's members are gathered NEWEST FIRST and put in order once, at the
        // end: appending to the end of an immutable list copies all of it, and a busy turn's
        // run is the longest list here.
        |> List.fold
            (fun rows item ->
                match turnOf item, burstOf item, rows with
                | Some turn, _, RowWorkRun (previous, later) :: rest when previous = turn ->
                    RowWorkRun (turn, item :: later) :: rest
                // The run forms on the SECOND item, like the card: one call from a turn is
                // its own row, and a run around it would be a fold over a fold.
                | Some turn, _, RowItem (TimelineToolUse _ as first) :: rest when turnOf first = Some turn ->
                    RowWorkRun (turn, [ item; first ]) :: rest
                | Some _, _, _ -> RowItem item :: rows
                | None, _, RowWorkRun (turn, later) :: rest when agentAct item ->
                    RowWorkRun (turn, item :: later) :: rest
                | None, _, RowItem (TimelineToolUse _ as first) :: rest when agentAct item ->
                    match turnOf first with
                    | Some turn -> RowWorkRun (turn, [ item; first ]) :: rest
                    | None -> RowItem item :: rows
                | _, Some turn, RowTaskCard (previous, later) :: rest when previous = turn ->
                    RowTaskCard (turn, item :: later) :: rest
                // The card forms on the SECOND command, not the first: one command from a
                // turn is a chip, and wrapping it in a disclosure would hide the only thing
                // the row has to say behind a click.
                | _, Some turn, RowItem first :: rest when burstOf first = Some turn ->
                    RowTaskCard (turn, [ item; first ]) :: rest
                | _, _, _ -> RowItem item :: rows)
            []
        |> List.rev
        |> List.map (fun row ->
            match row with
            | RowWorkRun (turn, members) -> RowWorkRun (turn, List.rev members)
            | RowTaskCard (turn, members) -> RowTaskCard (turn, List.rev members)
            | RowItem _
            | RowGroup _ -> row)
        |> fun built ->
            let membersOf = TimelineRow.items
            // The turn a row is work of, and whether it holds tools and commands. An agent's
            // act is neither: it joins whichever run it is in.
            let workOf row =
                let members = membersOf row
                let turn =
                    members |> List.tryPick (fun item -> match turnOf item, burstOf item with
                                                         | Some turn, _ | None, Some turn -> Some turn
                                                         | None, None -> None)
                let hasTool = members |> List.exists (fun item -> Option.isSome (turnOf item))
                let hasCommand = members |> List.exists (fun item -> Option.isSome (burstOf item))
                turn |> Option.map (fun turn -> turn, hasTool, hasCommand)
            // A turn's tools and its commands, side by side, are ONE run: a command is work
            // like any other, and a card between two tool runs split "used 3 tools" in two
            // around every command. Only a mix merges. Commands alone stay a card and tools
            // alone stay a run, which is what both already were.
            let merge (done': TimelineRow list) (row: TimelineRow) : TimelineRow list =
                match workOf row, done' with
                | Some (turn, tool, command), previous :: rest ->
                    match workOf previous with
                    | Some (before, previousTool, previousCommand) when before = turn && (tool || previousTool) && (command || previousCommand) ->
                        RowWorkRun (turn, membersOf previous @ membersOf row) :: rest
                    | _ -> row :: done'
                | _ -> row :: done'
            built |> List.fold merge [] |> List.rev
        // The startup: whatever happened before a person or peer first spoke. It is setup,
        // read once and then skipped, so it is one group rather than a screenful above the
        // conversation. With nobody having spoken yet there is no "before", so nothing
        // groups: a session still starting up shows its news until someone speaks.
        |> fun drawn ->
            let spoken =
                function
                | RowItem (TimelineMessage { Content = ItemContent.Message _; Author = (UserRef _ | PeerRef _) }) -> true
                | _ -> false
            match List.tryFindIndex spoken drawn with
            | Some at when at > 0 ->
                let before, after = List.splitAt at drawn
                RowGroup (StartupGroup, before) :: after
            | _ -> drawn

    /// The one place that answers "is this timeline item a task the session is doing RIGHT
    /// NOW, and how is it going" — so a task view (a live queue, a running count) is a FILTER
    /// over this rather than a rule re-derived per surface. `Some TaskRunning` is work under
    /// way; `Some TaskFailed` is work that stopped badly and still wants a person's eye;
    /// `None` is everything that is not live work — a message, a thought, a lease stretch, and
    /// a unit of work that finished cleanly. A finished task leaves the queue: counting done
    /// work is the retrospective `TaskCard`'s job (`stateOf` keeps `TaskDone`), never this
    /// one's, which is why `TaskDone` maps to `None` here.
    ///
    /// The three kinds of work carry their state in three places, and this is where they are
    /// read as one: a terminal block through the caller's block resolver, a tool call through
    /// this projection's `ToolUses`, and an ACT through its item's status — the last only
    /// possible now that a slow act (a sandbox coming up) opens `Running` and resolves.
    let taskState
        (blockStatus: BlockId -> BlockStatus option)
        (proj: TimelineProjection)
        (item: TimelineItem)
        : TaskState option =
        let live =
            function
            | TaskRunning -> Some TaskRunning
            | TaskFailed -> Some TaskFailed
            | TaskDone -> None
        match item with
        | TimelineMessage item ->
            match item.Content with
            | ItemContent.Act _ ->
                match item.Status with
                | ConversationItemStatus.Running -> Some TaskRunning
                | ConversationItemStatus.Failed -> Some TaskFailed
                | ConversationItemStatus.Complete
                | ConversationItemStatus.Streaming -> None
            // A stop is the turn's ending, not a task of the turn's: a card counts what the
            // turn did, and this is where it stopped doing it.
            | ItemContent.Message _
            | ItemContent.Stopped _ -> None
        | TimelineBlock (_, _, blockId) -> blockStatus blockId |> Option.map TaskCard.stateOf |> Option.bind live
        | TimelineToolUse (_, id) ->
            match toolUse id proj with
            | Some use' ->
                // A command call is live until its command starts, whether or not the call
                // has answered — and a command that never ran is a failure however the call
                // ended.
                match ToolUse.commandCall use', use'.Outcome with
                | Some (CommandStarting | CommandWaiting), _ -> Some TaskRunning
                | Some (CommandDidNotStart _), _ -> Some TaskFailed
                | None, None -> Some TaskRunning
                | None, Some ToolCallOk -> None
                | None, Some (ToolCallFailed _) -> Some TaskFailed
            | None -> None
        | TimelineStretch _
        | TimelineThought _ -> None
