namespace Yession.Domain.Agent

open Yession.Domain
open Yession.Domain.Content
open Yession.Domain.Artifacts
open Yession.Domain.Prs
open Yession.Domain.Sandboxes

open Yession.Domain.Chat
open Yession.Domain.Terminals
open Yession.Domain.Tools
open Yession.Domain.Access
open Yession.Domain.Repos
open Yession.Domain.Tasks

/// The agent-turn capability vocabulary (Step 08). The Session runs an agent
/// turn against the *projection-derived* conversation — never Yjs/draft state — and the
/// response comes back as streamed chunks plus a final result, which the Process turns
/// into events. The runner is a capability so the real Claude Agent SDK adapter and a
/// deterministic scripted runner are interchangeable (docs/technical-design.md §5 "Capabilities
/// are scoped, not ambient", "Verification is automated end-to-end").

/// One resumption, both ends of the gap it names: when the session came back, and when the
/// process before it was last heard from. A pair rather than a span because the prompt says
/// all three numbers, and a span cannot be asked what it was measured between.
type Resumption =
    { At : System.DateTimeOffset
      LastHeardAt : System.DateTimeOffset }

/// What the log says about the session's own time: when it began, and when it last came back
/// after being stopped. The agent is told both, because an agent that does not know a night
/// passed reads "checks pending" from before it as if it were a minute old.
///
/// Both are read from the EVENT that states them, never from a position in the list. A log's
/// first envelope is the session's start only while every caller passes the whole log, which
/// is a habit and not an invariant — and this function cannot tell a log from a page of one,
/// so it would answer a window's beginning as a session's and no reader could tell. A named
/// event is found wherever it sits, and absent it the answer is `None` rather than a guess.
type SessionHistory =
    { StartedAt : System.DateTimeOffset option
      LastResumed : Resumption option }

module SessionHistory =

    let none : SessionHistory = { StartedAt = None; LastResumed = None }

    let ofEnvelopes (envelopes: EventEnvelope<SessionEvent> list) : SessionHistory =
        { StartedAt =
            envelopes
            |> List.tryPick (fun e ->
                match e.Event with
                | SessionStarted _ -> Some e.Timestamp
                | _ -> None)
          // The LAST resumption: a log holds one per boot, and what the agent is told is
          // where this process came in.
          LastResumed =
            envelopes
            |> List.rev
            |> List.tryPick (fun e ->
                match e.Event with
                | SessionResumed r -> Some { At = e.Timestamp; LastHeardAt = r.LastHeardAt }
                | _ -> None) }

/// Why a turn runs, as its prompt is told it: somebody said something, or work this agent
/// started reported back while it was not running (Plan 20, stage 2). One value rather than a
/// message and a wake reason side by side, so "both" and "neither" cannot be built.
[<RequireQualifiedAccess>]
type Occasion =
    /// What was just said: the item the turn answers.
    | Asked of ConversationItem
    /// Why a turn nobody asked for is running, so it can be told.
    | Woken of WakeReason

/// Everything the agent is given for one turn. Phase 1: no tools, no environment.
type AgentContextPack =
    { SessionId      : SessionId
      /// The conversation as this turn is sent it: the account of its older part, when the
      /// session has written one, and the items after that (`Compaction.sent`).
      Conversation   : AgentConversation
      /// Whose turn this is: the party whose credentials it runs on (Plan 08 — the agent is
      /// the acting party and has no scope of its own), stated rather than derived.
      ///
      /// It used to be read off the triggering message's author by everything that needed it, which
      /// was fine while every turn began with somebody speaking. A woken turn (Plan 20,
      /// stage 2) has nobody speaking and still has authority, so the thing three call sites
      /// actually wanted — WHOSE turn is this — says so itself.
      ///
      /// A `Principal`, not an actor: a turn runs on somebody's credential, and the type
      /// says there is a somebody. A wake that resolved its actor to the agent used to
      /// type-check and fail at dispatch, saying "sign in" to a person who was.
      TurnActor      : Principal
      /// Why this turn runs: what was just said, or, for a turn nothing asked for, why it was
      /// woken. What moved arrives through `Terminals` either way. The prompt used to say
      /// "work you started in the background finished" to every woken turn, true for one
      /// reason of five, so the reason is carried rather than assumed.
      Occasion       : Occasion
      /// What the session's terminals did since the previous turn (Plan 13, stage 3a).
      /// A SEPARATE field, deliberately: a command someone ran is not something someone
      /// said, so folding blocks into `Conversation` would make the chat log a place
      /// where machine output accumulates. The agent needs both; the conversation stays
      /// a conversation.
      Terminals      : BlockDigest list
      /// The session's repos, as of this turn's projection read -- carried alongside
      /// `Terminals` for the same reason: this is repo-authored (or empty), not
      /// something the operator or the product said, and `Prompting` treats it that way
      /// (its own quarantined section, never folded into the system prompt).
      Repos          : SessionRepo list
      /// Which model to run this turn on, when the session has picked one. `None` means
      /// "whatever the provider would have chosen", which is the honest default: no
      /// deployment here knows a provider's current pick, and inventing a fixed id would
      /// pin every session to a model that ages.
      ///
      /// It rides the context pack rather than the runner because it is a fact about THIS
      /// turn, re-read from the collaborative register each time — so a person changing it
      /// mid-session changes the next turn, with nothing to relaunch.
      Model          : ModelId option
      /// When this turn is running, on the session's clock — the timestamp its own start was
      /// written with.
      Now            : System.DateTimeOffset
      History        : SessionHistory
      /// Who is who here, folded from the same page as `Conversation` — so the transcript
      /// can call each person by the name everybody else sees them under, and a message
      /// that says "@swift-heron" names somebody the agent can find in it.
      People         : Attribution.State
      /// The turn person's own connections, and whether each works while they are away
      /// (`OwnConnection.ofStatuses`, over the status frame this session holds when the turn
      /// starts). Only `TurnActor`'s: a turn runs on their credential, and nobody else's
      /// grant is theirs to ask about.
      OwnConnections : OwnConnection list
      /// Whether the agent is in plan mode (`Planning.ofEvents`), folded from the same page
      /// as `Conversation`, so the turn that runs in plan mode is told so on every turn.
      Planning       : bool
      /// The agent's task list (`TaskLog.ofEvents`), folded from the same page as
      /// `Conversation`. Every turn is shown it with its ids, so a summary of the
      /// conversation cannot lose what the agent meant to do.
      Tasks          : TaskList }

/// What a runner streams, in the order it arrives. `Text` is the model speaking. A
/// `MessageBoundary` is the model having begun its next message — after a tool call, in
/// every case there is — which is where what it says next stops being a continuation of
/// what it said before. The boundary carries no text of its own and promises none: a
/// message that is only tool calls begins with one too, and says nothing after it.
///
/// `Thinking` is the model REASONING, and it is a separate case rather than more `Text` for
/// the reason a transcript exists: what an agent said is a thing it is answerable for, and
/// folding its reasoning into the same stream would put words in its mouth. It is recorded
/// and, for now, shown to nobody.
///
/// A whole THOUGHT, unlike `Text`, which is whatever arrived. The asymmetry is not an
/// oversight: a message is bracketed — started, delta'd, completed with a body — so a reader
/// can put its pieces back together and knows when it has them all. A thought is bracketed by
/// nothing, so a runner that forwarded its deltas would leave every reader reassembling by
/// adjacency, which is a rule nothing states and nothing can check. It shipped that way for
/// one build: seven thoughts arrived as twenty-eight events, split mid-word.
[<RequireQualifiedAccess>]
type AgentResponseChunk =
    | Text of string
    | Thinking of string
    | MessageBoundary
    /// The runner summarised its own working context in the middle of the turn: what that
    /// context cost before and after, in tokens, as the runner counted them. It carries no
    /// words of the model. The session records it (`AgentContextCompacted`).
    | ContextCompacted of before: int * after: int option
    /// The window that the runner held the turn's own model to, and that model's name, once
    /// the turn has ended and the runner has said it. It carries no words of the model. The
    /// session records it (`AgentWindowReported`).
    | WindowReported of model: string * tokens: int

/// What ONE model spent on this turn. The provider reports its spend keyed by model id
/// because a turn is usually one model and a fallback makes it two — so which one "the"
/// model was is a question it will not answer, and nothing here answers it on its behalf.
type ModelSpend =
    { Model               : string
      InputTokens         : int
      OutputTokens        : int
      CacheReadTokens     : int
      CacheCreationTokens : int
      /// How much one request to this model could hold on this turn, in tokens, as the RUNNER
      /// had it: the size it compacts its own context against. It is the runner's reading and
      /// not the provider's, and the two can differ. A runner that does not know a model's id
      /// gives it the smallest window there is, so a model that takes a million tokens ran at
      /// 200,000 and was compacted at about 170,000, and nothing said so. `None` when the
      /// runner reported no window.
      ContextWindow       : int option }

/// Token/cache usage the runner reports for one turn (Plan 04, Step 28). Telemetry only —
/// never a durable session fact and never written to the event log. `None` when the runner
/// reports no usage (scripted runners, or an SDK result with no usage block).
///
/// Carried by BOTH endings, because a turn that stopped still spent what it spent — and the
/// turn most worth costing is the long one that ran into something, not the short one that
/// finished. A failure that reported nothing left that spend uncounted.
type AgentUsage =
    { /// The turn's totals, which is what a budget spends.
      InputTokens         : int
      OutputTokens        : int
      CacheReadTokens     : int
      CacheCreationTokens : int
      /// Every model that ran, in the order the provider reported them. Empty when it said
      /// nothing — never a guess at which one it "probably" was, and never one model's name
      /// standing for a turn that ran two.
      Models              : ModelSpend list }

type AgentRunResult =
    | AgentCompleted of body: string * usage: AgentUsage option
    | AgentFailed of reason: string * usage: AgentUsage option

type EnsureEnvironmentResult =
    | EnvironmentAvailable
    | EnvironmentUnavailable of reason: string

/// Ask the Session to make sure an environment exists for the session (Step 12).
/// Lazy by design: calling this is the agent *signalling need*; a conversational answer
/// never calls it, so a one-shot never starts a container.
type EnsureEnvironment = string -> Async<EnsureEnvironmentResult>

/// Where a command the agent asked for has got to (Plan 13, stage 3b).
///
/// Every case NAMES its own state, and that is the point rather than a nicety. Telling a
/// model "queued" when it is actually blocked on a person has it conclude, after a silent
/// pause, that its command failed and try something else — which is how it routes around
/// whatever was holding it.
/// What a terminal that is not free is held by, as the caller needs to know it: each case has
/// a different way out, and a wait reported without its reason is a wait nobody can end.
type TerminalHeldBy =
    /// Another block is running there. Ends when it does; the terminal's owner can end it
    /// sooner by closing the terminal, and anyone can run beside it in a terminal of their own.
    | BehindBlock
    /// Other entries are queued ahead of this one. Ends as they run.
    | BehindQueue
    /// A person holds its stdin. Ends when they finish; not the caller's to hurry.
    | HeldByPerson
    /// Something typed straight into its shell is still running, so the shell is not at its
    /// prompt. Ends when that program does; whoever typed it ends it, not the caller.
    | HeldByProgram

type TerminalCommandStatus =
    /// It ran to an outcome. The ordinary answer.
    | TerminalCommandRan of CommandResult
    /// It is not running any more, and nothing on the record says how it went: its terminal
    /// closed under it with no completion (`BlockEnded`). Carries the close's reason. Not a
    /// `CommandResult`, for that case's reason: any result would be a guess.
    | TerminalCommandEnded of reason: string
    /// Still going when the deadline fell. A yield, not a cancellation: the block runs on and
    /// the handle resumes it.
    | TerminalCommandRunning
    /// Queued with `background: true`, so nobody waited (Plan 20, stage 2). Its own case
    /// rather than `TerminalCommandRunning` because the advice differs: told "still running —
    /// pass background: true" about a command that already had, an agent concluded the flag
    /// had been ignored and polled it instead (session NR5KB8B5).
    | TerminalCommandStarted
    /// Still running, and it has SAID what the caller was waiting for (`check_pending`'s
    /// `wait_for`): a server's ready line, a prompt. Carries how that was named. Its own case
    /// because it is the answer the caller asked for and `TerminalCommandRunning` is not —
    /// a wait that ended on a match and one that ended on its timeout must not read alike.
    | TerminalCommandSaid of waitedFor: string
    /// It took the whole screen and is waiting for a keystroke, and the terminal is yours
    /// (Plan 20, stage 6). Its own case because it is the one running block that will never
    /// finish on its own: burning the process deadline on it and then reporting
    /// `TerminalCommandRunning` says "be patient" about a thing that is waiting for the
    /// caller. Returned the moment detection hands the terminal over, deadline or no.
    | TerminalCommandInteractive
    /// The terminal is not free, and this says WHAT holds it — because the remedies differ,
    /// and an answer that could not tell them apart sent an agent four times, two minutes
    /// each, to a terminal a stuck command of its own was holding.
    | TerminalCommandAwaitingTerminal of TerminalHeldBy
    /// The classifier said no (Plan 23). An answer, not an error: it names who and why, so
    /// it is not retried another way.
    | TerminalCommandRefused of by: ActorRef * reason: string option

/// Which end of an over-long output an answer carries. Named rather than implied, because
/// "2000 characters of a 50,000-character file" is two completely different answers depending
/// on which 2000 they are, and a reader cannot tell from the text.
[<RequireQualifiedAccess>]
type OutputEnd =
    /// Nothing was cut.
    | Whole
    /// The FIRST of it. What a preview is: content is read from the front.
    | Head
    /// The first and the last, with the middle gone — a diagnosis needs the cause and the
    /// verdict, and they sit at opposite ends. Carries where the seam is, so the note about
    /// what went can be written INTO the gap rather than after the whole thing: a reader that
    /// meets the second half without warning reads it as continuous with the first.
    | BothEnds of headLength: int

/// What one `execute_command` answered with (Plan 13, stage 3b).
type TerminalCommandOutcome =
    { Terminal : TerminalId
      /// The handle that resumes this command, and it is the QUEUE entry's id rather than the
      /// block's — deliberately, because a block does not exist until the command runs, so a
      /// block-id handle could not be returned by the case that most needs one
      /// (`AwaitingTerminal`). The queue id names the REQUEST, which exists from the moment
      /// it is visible to everyone.
      Handle : QueueId
      /// The block, once there is one. `None` while the command is still only a request.
      Block : BlockId option
      Status : TerminalCommandStatus
      /// What it printed, capped. The transcript keeps all of it, and the block's range
      /// travels with the handle, so nothing here is the only copy.
      Output : string
      /// Which end of it this is (`Kept`), and how many characters went (`Elided`). Stated
      /// rather than silently elided: a model that cannot tell a short output from a truncated
      /// one will confidently describe the wrong thing.
      Kept : OutputEnd
      Elided : int
      /// The transcript line this command's output STARTS at, once there is a block. What
      /// makes the elision actionable rather than merely honest: `Elided` says something is
      /// missing and the tail says what the end looked like, and neither says where the
      /// beginning is. This does, in the one vocabulary that can fetch it — `read_terminal`'s
      /// `from`. Measured: told only that 48,707 characters were gone, an agent narrowed
      /// `sed -n` ranges ten times and never reached the part it wanted.
      From : int option
      /// How the block has been doing — how long it has run, how long since it printed —
      /// while it is still running. `None` for every other status, and before there is a
      /// block to measure.
      Activity : BlockActivity option }

module TerminalCommandOutcome =

    /// Characters of a command's OWN answer kept — deliberately not `Digest.tailCap`, and the
    /// difference is whose budget it spends. The digest is unsolicited, arrives every turn,
    /// and is multiplied by however many blocks ran; this is ONE block, asked for, with the
    /// caller waiting on exactly it. Sharing one number meant a bound sized for the first
    /// silently bounded the second, and nothing went red either way because nothing tested it.
    ///
    /// 32k because that is where every harness that bounds this sits — Claude Code 30k,
    /// OpenHands 30k, Cline 48k, Goose 50k — not because a file we cared about happened to fit
    /// under it. Sizing the bound to a document is how this bug comes back at twice the
    /// number; what stops that is `cut` below, which no longer hands back the wrong end.
    [<Literal>]
    let answerCap = 32768

    /// The cut, as one function rather than a subtraction at each call site: the rule lives
    /// with the record it governs, so the cheap tier reaches it without standing up a Host.
    ///
    /// WHICH end depends on how the command ended, and that is the whole of it. A command that
    /// SUCCEEDED answered with content somebody asked for, and content is read from the front
    /// — so the preview is the head. Anything else is being read for a diagnosis, where the
    /// cause is at the start and the verdict at the end, so both survive and the middle goes.
    ///
    /// Measured, on one 714-line file through the old tail-only cut: asked something answered
    /// at line 72, sessions took five to nine calls and several never arrived; asked something
    /// answered in the last 1,200 characters, one took two. Same file, same bound. The bound
    /// was never what was wrong.
    let cut (status: TerminalCommandStatus) (output: string) : string * OutputEnd * int =
        let elided = output.Length - answerCap
        if elided <= 0 then output, OutputEnd.Whole, 0
        else
            match status with
            | TerminalCommandRan (CommandSucceeded _) -> output.Substring (0, answerCap), OutputEnd.Head, elided
            | _ ->
                // Halved, so the two ends together spend the same budget the head would have.
                let side = answerCap / 2
                let head = output.Substring (0, side)
                let tail = output.Substring (output.Length - side)
                head + tail, OutputEnd.BothEnds head.Length, output.Length - head.Length - tail.Length

/// Run a command for the agent (Plan 13, stage 3b). ONE door: the agent has no private
/// execution path, so the classifier that gates this gates everything the agent runs.
///
/// `command` is a shell command LINE, not an executable plus argv. A terminal block is a line
/// a human reads in a queue and may edit before it runs, and an argv array is not that; the
/// quoting burden moves to the side that knows what it meant.
///
/// `TerminalId option`: `None` means the session's agent terminal, opened on first use.
///
/// It waits out the command timeout and yields a handle rather than blocking a turn on the
/// work. See `TerminalCommandWait` for the policy.
/// Where a command runs (Plan 15, stage 2). Before named sandboxes this was just "which
/// terminal, or the agent's own"; now "the agent's own" has to say WHICH sandbox's, because
/// a session has several and `execute_command` is still the only door into any of them.
type CommandTarget =
    /// A terminal that already exists — how a follow-up lands in the same shell, with the
    /// same working directory, as the command before it.
    | InTerminal of TerminalId
    /// A named WorkSandbox: the agent's terminal there, opened on first use. This is what
    /// makes a started sandbox usable rather than merely listed.
    | InSandbox of SandboxRef

/// One request to run a command (Plan 20). A record rather than positional arguments, because
/// this is the one door and every capability the agent gains arrives here — `background` came
/// in at stage 2, and a bare `None "npm test" false` at the call site was already the shape
/// nobody can read.
type CommandRequest =
    { /// The shell command line.
      Command : string
      /// Where to run it. `None` is the agent's own terminal in the default sandbox.
      Target : CommandTarget option
      /// Queue it and leave it running (Plan 20, stage 2): the call answers as soon as there
      /// is something to say rather than waiting out the process, and the completion becomes a
      /// wake instead of a returned outcome. It changes who WAITS and nothing else — a
      /// background command is queued, editable and refusable exactly as every other one is,
      /// and it runs through the same one door.
      Background : bool
      /// Whether the command should read the terminal's stdin (`BlockStdinPolicy`). False is
      /// end-of-file, and is what a command that names its files wants; true is for the one
      /// that prompts, which the agent then answers by typing into its block.
      Stdin : bool
      /// What the command is for, in a few words (`BlockDescription`) — the name its block
      /// wears on every surface. `None` when the agent said nothing, and the block is then
      /// called after its command.
      Description : string option
      /// The tool call asking for it, when one is (`ToolCall.ToolUseId`). Carried through the
      /// queue onto the block (`TerminalBlockStarted.ToolUseId`), so the chat can draw the
      /// call and the command as one chip from the moment the command starts.
      ToolUseId : ToolUseId option }

module CommandRequest =

    /// The plain case: a command, waited for, in the default sandbox's agent terminal.
    let ofCommand (command: string) : CommandRequest =
        { Command = command; Target = None; Background = false; Stdin = false; Description = None; ToolUseId = None }

type ExecuteCommand = CommandRequest -> Async<Result<TerminalCommandOutcome, string>>

/// Where a COMMAND the agent asked for has got to (Plan 15, stage 3b; Plan 23). The shapes
/// `TerminalCommandStatus` has, minus the ones that are about a process: a command has no
/// pty to be busy and no screen to take.
type CommandStatus =
    /// It ran, and this is what it said. The ordinary answer.
    | CommandRan of string
    /// STILL GOING when the deadline fell. `TerminalCommandRunning`'s counterpart: the
    /// deadline bounds waiting on the WORK, and an unfinished command is a yield, not a
    /// cancellation — the command runs on and the handle resumes it.
    | CommandRunning
    /// Somebody said no. Comes back to the model as an error rather than a silence, because
    /// a command that vanishes gets retried another way.
    | CommandRefusedBy of by: ActorRef * reason: string option

/// What one gated command answered with.
type CommandOutcome =
    { /// The handle that resumes it — the SAME `QueueId` a terminal command yields, which is
      /// what lets one `check_pending` serve both.
      Handle : QueueId option
      Tool : string
      Summary : string
      Status : CommandStatus }

/// One command, as its gate needs to know it.
type GatedCall =
    { /// Which command, by its MCP tool name: what the model calls, what the classifier
      /// reads, and what a refusal records. The dispatch table and every call site live in
      /// one file (`app/Commands.fs`), so the name is agreed where it is used.
      Tool : string
      /// The arguments, encoded. Opaque here: only the command's own dispatch entry reads it.
      Args : string
      /// The arguments as a human should READ them (`add_repo octo/hello`) — what the audit
      /// shows and what a refusal records, rendered once here rather than three times
      /// downstream.
      Summary : string
      /// Who is asking, and on whose authority (Plan 08: the agent acts, the turn human's
      /// credential is used). One value, so a call cannot be built with an author and no
      /// authority.
      Authority : Authority }

/// A command being carried out, as its dispatch entry sees it.
type GatedInvocation =
    { Args : string
      /// The acting parties. `Authority.principal` is what a dispatch entry asks for whose
      /// credential to run on.
      Authority : Authority }

/// How a command is actually carried out, by tool name. Built where the capabilities are
/// composed; read by the gate.
type CommandDispatch = Map<string, GatedInvocation -> Async<Result<string, string>>>

/// Run a command through its gate (Plan 15, stage 3b; Plan 23: the gate is the classifier).
/// A capability rather than a detail of the MCP adapter, so the declarative executor gets
/// the same gate the agent does instead of a second path around it.
type RunGatedCommand = GatedCall -> Async<Result<CommandOutcome, string>>

/// What a handle resolved to. One tool, two shapes — the alternative being an agent that has
/// to know, before it asks, which kind of thing it is waiting on.
type PendingOutcome =
    | PendingTerminal of TerminalCommandOutcome
    | PendingCommand of CommandOutcome


/// Type into a terminal whose source cannot be instrumented (Plan 19).
///
/// The agent's second hand, and it exists to keep the FIRST rule intact rather than to add a
/// second one. A device stream has no prompt to bootstrap, so it has no blocks — which means
/// `execute_command` has nothing to do there, and an agent that needs to talk to the thing on
/// the other end would otherwise have to use the provider's own write tool. That is a second
/// door onto one device, past the lease that arbitrates who is typing.
///
/// So this one takes the lease, exactly as a person does: the agent shows up in the holder
/// field a human shows up in, a human can steal it back mid-sentence, and every byte is in
/// the transcript everyone reads. Refused on an instrumented terminal, where the answer is
/// `execute_command` and the classifier that gates it.
type WriteTerminal = TerminalId -> string -> Async<Result<string, string>>

/// Keys by NAME, for the bytes nobody can type into a JSON string reliably.
///
/// `write_terminal` used to say `"\u0003" interrupts`, which is a spelling: whether a model's
/// tool call carries the byte or the six characters backslash-u-0-0-0-3 depends on how it
/// escapes JSON, and in session NR5KB8B5 it sent the six characters, twice, into a stuck wait
/// loop that printed them back and went on waiting. A name has one spelling. The table is the
/// whole mechanism: every hint that names a key is written from it, so no sentence can teach a
/// spelling again.
module TerminalKeys =

    let private control (letter: char) : string = string (char (int (System.Char.ToLowerInvariant letter) - int 'a' + 1))

    /// Every key a caller may name, and the bytes it sends.
    let named : (string * string) list =
        [ "enter", "\r"
          "tab", "\t"
          "esc", "\u001b"
          "backspace", "\u007f"
          "up", "\u001b[A"
          "down", "\u001b[B"
          "right", "\u001b[C"
          "left", "\u001b[D"
          "home", "\u001b[H"
          "end", "\u001b[F" ]
        @ ([ 'a' .. 'z' ] |> List.map (fun c -> sprintf "ctrl-%c" c, control c))

    /// The bytes for these names, in order; or the sentence naming the first unknown one and
    /// what there is.
    let bytesOf (names: string list) : Result<string, string> =
        let table = Map.ofList named
        names
        |> List.fold
            (fun acc name ->
                acc
                |> Result.bind (fun (typed: string) ->
                    match Map.tryFind ((name: string).Trim().ToLowerInvariant ()) table with
                    | Some bytes -> Ok (typed + bytes)
                    | None ->
                        Error (
                            sprintf
                                "no key named %s. The names are %s. The names ctrl-a to ctrl-z are also keys."
                                name
                                (named |> List.map fst |> List.filter (fun n -> not (n.StartsWith "ctrl-")) |> String.concat ", "))))
            (Ok "")

    /// What was typed, the way a person would say it: control bytes by their key name, text
    /// as text. The answer to a write says this, so a caller that sent `\u0003` as six
    /// characters reads "typed the text \u0003" and not "typed into the terminal".
    let describe (typed: string) : string =
        let byBytes = named |> List.map (fun (name, bytes) -> bytes, name) |> List.sortByDescending (fun (b, _) -> b.Length)
        let rec go (rest: string) (said: string list) =
            if rest = "" then List.rev said
            else
                match byBytes |> List.tryFind (fun (bytes, _) -> rest.StartsWith bytes) with
                | Some (bytes, name) -> go (rest.Substring bytes.Length) (name :: said)
                | None ->
                    let text = rest |> Seq.takeWhile (fun c -> not (System.Char.IsControl c)) |> System.String.Concat
                    if text = "" then go (rest.Substring 1) (sprintf "byte 0x%02x" (int rest.[0]) :: said)
                    else go (rest.Substring text.Length) (sprintf "the text \"%s\"" text :: said)
        go typed [] |> String.concat ", "

    /// Text that LOOKS like a key written out — `\u0003`, `\x03`, `^C` — which a terminal
    /// takes as the characters they are. Said back to the caller, because the terminal will
    /// print them and carry on, and nothing else will say what went wrong.
    let spelledOut (typed: string) : bool =
        System.Text.RegularExpressions.Regex.IsMatch (typed, @"\\u00[0-1][0-9a-fA-F]|\\x[0-1][0-9a-fA-F]|\^[A-Z@\[\]\\]")

/// Holding a read open until the device says a particular thing.
///
/// The missing half of `write_terminal`. A device is request/response with no framing: you
/// type `AT\r` and the answer arrives when it arrives, so a read taken immediately after
/// returns nothing and a read taken later is a guess about how much later. Polling burns
/// turns and still races the device.
/// What a wait is waiting for. A closed choice rather than two nullable fields, so "both at
/// once" is not a state anything downstream has to consider: the tool boundary refuses it,
/// and past there it cannot be said.
type TerminalMatch =
    /// Exactly these characters. The honest minimum, and what "wait for `login: `" wants.
    | MatchLiteral of string
    /// A pattern over the subset `Pattern` accepts — compiled at the boundary, so a
    /// pattern outside the subset is an answer to the tool call rather than a surprise in the
    /// middle of a wait.
    | MatchPattern of pattern: Pattern * source: string

module TerminalMatch =

    /// Does what a terminal said satisfy this — or, if the matcher could not answer, why.
    ///
    /// A literal always answers. A pattern answers unless the matcher exceeded its own step
    /// budget, which is a fault in this code rather than in the caller's pattern; it is
    /// carried rather than swallowed, because a wait that quietly reported "not yet" for a
    /// broken matcher would look exactly like a device that never spoke.
    let isMet (target: TerminalMatch) (text: string) : Result<bool, string> =
        match target with
        | MatchLiteral literal -> Ok (text.Contains literal)
        | MatchPattern (compiled, _) -> Pattern.matches compiled text

    /// How to name it when saying it never arrived.
    let describe (target: TerminalMatch) : string =
        match target with
        | MatchLiteral literal -> literal
        | MatchPattern (_, source) -> sprintf "the pattern %s" source

type TerminalWait =
    { /// What to wait for. Literal text or a pattern — see `TerminalMatch`.
      Until : TerminalMatch
      /// How long to hold before answering with what WAS said. Bounded here rather than by
      /// the caller: a tool call that could be asked to wait an hour is a turn somebody
      /// loses.
      TimeoutSeconds : float }

/// Resume a handle `ExecuteCommand` or a gated command yielded (Plan 13, stage 3b; Plan 15,
/// stage 3b): a long build, a held terminal, a program waiting on a keystroke. One verb,
/// because the handle type is one type.
///
/// With a `TerminalWait`, a running command is waited on until its output says that, it ends,
/// or the wait's own timeout passes — whichever is first, and the answer says which. A
/// command handle (no output to read) ignores it.
type CheckPending = QueueId -> TerminalWait option -> Async<Result<PendingOutcome, string>>

/// A window of what a terminal has said, and where in its recording that window sits.
///
/// It carries its own bounds because a reader that cannot say WHERE it read cannot read on.
/// The tail answers "what is it saying now"; everything else worth asking — what did this say
/// before I arrived, what did it say between these two lines — is the same question asked
/// from a different line, and `Through` is what makes asking it possible.
type TerminalTail =
    { Text : string
      /// Characters left out of the START of this window. Non-zero only on a TAIL, which is
      /// bounded by characters so it fits a context window and says what it dropped. A PAGE
      /// is bounded by where it STOPPED and says so with `Through` instead — a page that
      /// elided its own middle would hand back a cursor skipping lines nobody was told about.
      ///
      /// Stated rather than silently dropped, for `TerminalCommandOutcome`'s reason: a model
      /// that cannot tell a short output from a truncated one will confidently describe the
      /// wrong thing.
      Elided : int
      /// The first transcript line this window covers.
      From : int
      /// One past the last line it covers. Pass it back as `from` to read on.
      Through : int
      /// One past the last line the terminal has. `Through = Length` means this window
      /// reaches the live edge, and is the only way a reader can tell that it does.
      Length : int
      /// Whether what the caller was waiting for arrived. `None` when it was not waiting.
      /// `Some false` is a timeout, and the text is what WAS said — usually where the answer
      /// is, which is why a timeout is an answer here rather than an error.
      Matched : bool option }

/// Read what a terminal with no blocks has said (Plan 19).
///
/// `write_terminal`'s other half, and it exists because the two halves are not symmetrical.
/// A WRITE has to be arbitrated — the lease is the whole point — but a read is not a second
/// writer, so this takes nothing and blocks nobody: a person typing keeps the terminal while
/// the agent reads over their shoulder, which is what sharing a device means.
///
/// Refused on an instrumented terminal, where a command IS a block: what a block printed
/// comes back from `execute_command`, and every block since the last turn is already in the
/// context pack. A second way to read the same bytes would be a second answer to one
/// question.
///
/// `from` is a line a previous read handed back, or `None` for the tail. Reading an hour back
/// is not more of a claim on the device than reading the last line — it is the same read from
/// a different place, which is why it is an argument rather than a second verb.
///
/// `waitFor` is the same read held open until the device says something. See `TerminalWait`.
type ReadTerminal = TerminalId -> int option -> TerminalWait option -> Async<Result<TerminalTail, string>>

/// One terminal, as the AGENT is told about it (Plan 20, stage 3). What a person reads off a
/// row in the list, in the shape a model reads — the same facts, because they are looking at
/// the same thing.
type TerminalSummary =
    { Terminal : TerminalId
      /// What it is FOR. The agent names its own; a person's carries whatever they opened it
      /// as.
      Name : string
      /// Which WorkSandbox its shell lives in. `None` for a stream somebody else produces.
      Sandbox : SandboxRef option
      /// Whether the agent opened it. Not a permission — it is what the agent needs in order
      /// to know which of these are its own to close.
      Mine : bool
      /// Whether a command is running in it right now.
      Busy : bool }

/// Open a terminal for the agent's own use (Plan 20, stage 3): the same verb a person has,
/// over the same terminals. `name` is what it is for, and becomes the title everyone reads.
///
/// Refuses, with the limit named, when the sandbox already has as many as the agent may hold.
/// A refusal rather than a queue: the agent is the only party who can decide which of its own
/// terminals is finished with, so the answer has to reach it where it can act on it.
type OpenTerminal = string -> SandboxRef option -> Async<Result<TerminalId, string>>

/// Close one of the agent's own terminals. Refuses on a terminal a PERSON opened: a human
/// typing in their shell is not the agent's to end, and the list gives them the same verb over
/// the agent's if they want it.
type CloseTerminal = TerminalId -> Async<Result<unit, string>>

/// Every terminal this session has, so the agent knows what it can use rather than guessing
/// from whichever blocks happened to land in its last digest.
type ListTerminals = unit -> Async<Result<TerminalSummary list, string>>

/// The read-only repo verbs (Plan 14): clone-and-orient, NO mutation of history and NO
/// push — everything irreversible goes through `ExecuteCommand` in the WorkSandbox,
/// where the classifier and the transcript already are. Git runs confined beside the
/// agent (the agent backend's sandbox family), and the clone URL is constructed from
/// the validated `owner/repo`, so no verb can name an arbitrary remote.

/// Clone a repo into the session's repos directory (a no-op returning the current state
/// when it is already there). The checkout is visible to every peer and to the
/// WorkSandbox from the moment it lands.
/// Answers with a `CommandOutcome` rather than the listing, because every MUTATING command
/// goes through its gate (Plan 15, stage 3b) and a gate has more than one answer.
/// The rendering that used to live in the MCP adapter moved into the thunk the gate wraps —
/// which is where it has to be anyway, since what the gate carries is what the agent reads.
type AddRepo = RepoRef -> Async<Result<CommandOutcome, string>>

/// Delete a repo's checkout from the session, and record that it is gone (Plan 26).
///
/// `force` is the second decision: a checkout with uncommitted changes is REFUSED without
/// it, because that is the one thing here a re-clone cannot undo — it brings back the
/// commits and nothing else.
type RemoveRepo = RepoRef -> bool -> Async<Result<CommandOutcome, string>>

/// Switch a repo's checkout to a branch, optionally creating it. Local ref movement
/// only — never touches the remote.
type SwitchRepoBranch = RepoRef -> string -> bool -> Async<Result<CommandOutcome, string>>
/// Start watching a pull request, and stop. Verbs ON a repo, which is why they sit with the
/// repo capabilities rather than in a group of their own — a watch is named `owner/repo#n`
/// and spends the same credential a clone does.
type WatchPr = RepoRef -> int -> Async<Result<CommandOutcome, string>>
type UnwatchPr = RepoRef -> int -> Async<Result<CommandOutcome, string>>

/// Open a pull request on a repo. A verb ON a repo like the two above, spending the same
/// credential — and the one repo verb whose effect is OUTSIDE this session: what it makes is
/// visible to everybody who can see the repository, and no verb here can take it back.
///
/// It publishes nothing of its own: the commits are already on the branch the draft names,
/// pushed from a terminal like every other irreversible thing. What is left is the one act
/// that has no shell equivalent without a forge CLI nobody here has.
///
/// A whole `PrDraft` rather than six curried arguments, and the reason is the arguments:
/// two branches and two strings, all of type `string`, adjacent — a positional call that
/// swapped a pair would compile and open somebody the wrong pull request.
type CreatePr = PrDraft -> Async<Result<CommandOutcome, string>>

/// Merge a pull request on a repo — armed to merge when its checks pass, put in the merge
/// queue, or merged now, whichever the provider says the pull request's standing calls
/// for. The second repo verb whose effect is outside this session, and the further-reaching
/// one: what `CreatePr` makes can be closed, and what this makes lands on the base branch.
type MergePr = RepoRef -> int -> PrMergeMethod -> Async<Result<CommandOutcome, string>>

/// Take a pull request back off its way in — auto merge disarmed, or its queue entry
/// pulled. The undoing of `MergePr`, and the only one there is: what has landed has landed.
type UnmergePr = RepoRef -> int -> Async<Result<CommandOutcome, string>>

/// Mark a draft pull request ready for review — the undoing of `CreatePr`'s draft flag, and
/// the only one there is. Without it a draft is a one-way door: `MergePr` cannot take a draft,
/// and nothing else this session holds can turn one back into a pull request.
type ReadyPr = RepoRef -> int -> Async<Result<CommandOutcome, string>>

/// List a repo's pull requests as the provider has them now — any of them, watched or not,
/// on the turn human's credential. A READ, like `Status`: it changes nothing, so it takes no
/// gate, and what comes back is text.
type ListPrs = RepoRef -> PrQuery -> Async<Result<string, string>>

/// Turn an open pull request back into a draft — `ReadyPr` the other way: on the record,
/// and no longer asking for review.
type DraftPr = RepoRef -> int -> Async<Result<CommandOutcome, string>>

/// Fetch a repo's remote refs (prune, no submodules). The one network verb besides the
/// clone itself; runs on the same per-invocation credential.
type FetchRepo = RepoRef -> Async<Result<string, string>>

/// A read-only look at a checkout — status, log, or diff — rendered as text, capped.
type InspectRepo = RepoRef -> Async<Result<string, string>>

/// Persist a secret under the session's own scope (Plan 06). WRITE-ONLY from the
/// agent's side: there is no capability that returns a value — a stored secret is used
/// by referencing its name in an environment spec (`SecretRef`), resolved at sandbox
/// spawn straight into the sandbox env, never through the agent loop or the
/// transcript.
type SetSessionSecret = SecretName -> string -> Async<Result<SecretMetadata, string>>

/// List the session's secret METADATA — names and timestamps, never values (the type
/// cannot carry one).
type ListSessionSecrets = unit -> Async<Result<SecretMetadata list, string>>

/// Delete one of the session's secrets; false = it did not exist.
type DeleteSessionSecret = SecretName -> Async<Result<bool, string>>

/// Start (or get) one of the session's named WorkSandboxes (Plan 15, stage 2). ENSURE
/// semantics: the same name with the same declaration hands back the one already running
/// and records nothing, so folding a declarative file into these commands at every boot
/// converges instead of accumulating. The same name declared DIFFERENTLY is refused, naming
/// the difference — recreating would kill whatever is running inside it.
///
/// What it forwards is the connections its selection reaches (`ResourceLeaf.Connection`):
/// a route and a per-block loan each, never a value, and the event records which names.
///
/// A whole `SandboxDecl` rather than a name and a list, because the same verb is what
/// `yession.yaml` folds into and a file says more about a sandbox than a tool call does.
/// One shape means the declarative and the interactive route cannot diverge — which was
/// the point of making every mutating command ensure-shaped in the first place.
///
/// A DECLARATION and not a request: what a caller has is what a file could have written,
/// and turning one into the other needs the checkout, which is the session's to know. So
/// the resolution happens on the far side of the gate, and no caller can name a directory.
type StartWorkSandbox = SandboxRef -> SandboxDecl -> Async<Result<CommandOutcome, string>>

/// Stop one, taking whatever is running in it down. The way to change a sandbox's
/// forwarding, and stated as such wherever the change is refused.
type StopWorkSandbox = SandboxRef -> Async<Result<CommandOutcome, string>>

/// Set (or clear) where a shell opened in one sandbox starts (Plan 25). `None` clears it,
/// back to the sandbox's own default — one verb, because "what does a new terminal do" has
/// one answer at a time.
///
/// A DIRECTORY and not a script: each field of a profile is applied by the spawn, so this
/// can never become a second way to run something. See `ShellProfile`.
type SetShellProfile = SandboxRef -> string option -> Async<Result<CommandOutcome, string>>

/// Answer one of the session's registered queries (Plan 15). The agent reaches the SAME
/// registry the humans' settings surface streams from — that is the whole point of a
/// query being a declaration rather than a tool body: one declaration, two audiences, no
/// chance of the two being told different things.
type ReadQuery = QueryName -> Async<Result<QueryValue, string>>

/// The typed capabilities an agent turn may use. No raw Docker, no handles, no session
/// ids — everything is already scoped by the Session and, beneath it, the
/// Manager.
///
/// `EnsureEnvironment` retired with stage 3b: it existed to start the environment lazily
/// before a command, and opening a terminal already does that — so it had nothing left to do.
/// Its `reason` argument survives as the agent terminal's TITLE, which is a better answer to
/// "what is that terminal for" than the tool ever gave.
/// what a turn may do to the session's terminals.
type TerminalCapabilities =
      /// The agent's ONLY execution path — that is what makes the classifier's gate real.
    { Execute : ExecuteCommand
      /// Resume a handle `ExecuteCommand` yielded.
      CheckPending : CheckPending
      /// Type into a terminal that has no blocks to run a command in (Plan 19), under the
      /// same lease a person types under.
      Write : WriteTerminal
      /// Read what such a terminal has said. Takes no lease: a reader is not a writer.
      Read : ReadTerminal
      /// The terminal verbs a person already has (Plan 20, stage 3), so the agent can hold
      /// several things open at once and say what each is for. One implementation, two
      /// surfaces: these and the list's buttons reach the same manager.
      Open : OpenTerminal
      Close : CloseTerminal
      List : ListTerminals }

/// what a turn may do to the session's secrets.
type SecretCapabilities =
    { Set : SetSessionSecret
      List : ListSessionSecrets
      Delete : DeleteSessionSecret }

/// the read-only bootstrap: clone and orient. Commit and push stay behind
/// `Terminals.Execute`, which is what keeps the one-door invariant intact.
type RepoCapabilities =
      // The repo verbs (Plan 14): read-only bootstrap — clone and orient. Commit/push
      // stay behind ExecuteCommand, which is what keeps the one-door invariant intact.
    { Add : AddRepo
      /// The one repo verb that destroys something, and the reason `add_repo`'s advice about
      /// an unreadable checkout finally names a tool that exists.
      Remove : RemoveRepo
      SwitchBranch : SwitchRepoBranch
      Fetch : FetchRepo
      Status : InspectRepo
      Log : InspectRepo
      Diff : InspectRepo
      /// Watching a pull request on a repo. A COMMAND, not a read: it changes what the
      /// session does from now on (it polls, and announces), and everyone sees the watch
      /// begin in the timeline.
      WatchPr : WatchPr
      UnwatchPr : UnwatchPr
      /// Opening one. Beside the watch verbs because it is the same kind of act on the same
      /// kind of thing — and the answer it gives is what `WatchPr` takes.
      CreatePr : CreatePr
      /// Merging one — the act `WatchPr` then narrates the outcome of, as `queued` and
      /// `merged`.
      MergePr : MergePr
      UnmergePr : UnmergePr
      /// Undrafting one — what a draft `CreatePr` opened needs before `MergePr` can take it.
      ReadyPr : ReadyPr
      /// Any of a repo's pull requests, as they stand — the look `WatchPr` is not.
      ListPrs : ListPrs
      DraftPr : DraftPr
      /// Tools a provider adds beyond the generic verbs above -- GitHub's `create_pr`,
      /// `watch_pr`, `unwatch_pr` today, contributed by `app/GitHubPrs.fs` and nothing else
      /// in this list. The same seam `QueryCapabilities.Declared` already is for queries:
      /// the registry (`AgentTools.fs`) merges these in without knowing what provider, or
      /// how many, filled them in. Empty for a repo capability with no provider wired
      /// (`AgentCapabilities.none`), which is what makes it safe to add without breaking
      /// every other constructor of this record.
      ProviderTools : (ToolDescriptor * (string -> Async<Result<ToolAnswer, string>>)) list }

/// which named sandboxes exist, and where a shell opened in one starts.
/// NOT what runs in them — `Terminals.Execute` is still the one door into a sandbox.
type SandboxCapabilities =
      // Named WorkSandboxes (Plan 15, stage 2). Commands, so agent-only: a human asks,
      // and reads the act-line. `execute_command` is still the one door into a sandbox —
      // these decide which sandboxes exist, not what runs in them.
    { Start : StartWorkSandbox
      Stop : StopWorkSandbox
      /// Where terminals opened in a sandbox from now on start (Plan 25). A command like
      /// the two above: it changes what every future terminal does — the people's as much
      /// as the agent's — which is exactly the kind of act the gate exists for.
      SetShellProfile : SetShellProfile }

/// What reading a file gave back: its text, or — for a picture — the picture itself, which a
/// model can only take in as an image (`ToolImage`) and never as text it could read.
[<RequireQualifiedAccess>]
type FileContent =
    | Text of string
    | Image of ToolImage

module FileContent =

    /// Whether a path is NAMED as a picture a model can be shown. The name only picks how the
    /// file is read; what comes back is decided by its bytes (`ToolImage.ofBase64`).
    let namedAsPicture (path: string) : bool =
        let lower = path.ToLowerInvariant ()
        [ ".png"; ".jpg"; ".jpeg"; ".gif"; ".webp" ] |> List.exists lower.EndsWith

/// Read one file inside a sandbox, whole: its text as it stands, or why not. Whole rather
/// than a window, because the sandbox is asked ONCE and the file's length is part of every
/// answer (`FileSlice.render`); the window is cut afterwards, from the text, where a test can
/// reach the cut.
///
/// The path is in the sandbox's own vocabulary — as a terminal there would take it, relative
/// to where terminals in that sandbox start, or absolute — never a host path. A file tool
/// that took host paths would be the second door `execute_command` is the only one of.
type ReadFile = SandboxRef -> string -> Async<Result<FileContent, string>>

/// One exact-string edit to one file in one sandbox (`FileEdit.apply`'s arguments, with
/// the file they are about). A record rather than five positionals, because a bare
/// `"x" "y" true` at a call site is the shape nobody can read — and because it is what a
/// gated call encodes and decodes on its two sides.
[<RequireQualifiedAccess>]
type FileEditRequest =
    { Sandbox : SandboxRef
      Path : string
      OldText : string
      NewText : string
      ReplaceAll : bool }

/// Change a file: an edit, or a whole write. COMMANDS, like `set_shell_profile` — an act on
/// the checkout everyone here shares, so it passes the gate and answers with a
/// `CommandOutcome` a refusal can ride. A read is a look; these are the acts.
type EditFile = FileEditRequest -> Async<Result<CommandOutcome, string>>
type WriteFile = SandboxRef -> string -> string -> Async<Result<CommandOutcome, string>>

/// Search the files under a directory for a pattern (`grep -rn`): the sandbox, the pattern,
/// where to look (`None` is where terminals start) and which file names to look in (a glob,
/// `None` for all). Answers with the sandbox's own `path:line:text` lines, unbounded — the
/// tool cuts them (`FileHits`). Looks, like `Read`.
type SearchFiles = SandboxRef -> string -> string option -> string option -> Async<Result<string, string>>

/// The files under a directory whose names match a glob (`find`): the sandbox, the glob,
/// where to look. One path per line.
type FindFiles = SandboxRef -> string -> string option -> Async<Result<string, string>>

/// the files inside a sandbox, read and changed as text rather than through a shell line —
/// so the record says WHICH file was read or changed, as a fact, where a command line only
/// said `sed`.
[<RequireQualifiedAccess>]
type FileCapabilities =
    { Read : ReadFile
      Edit : EditFile
      Write : WriteFile
      Search : SearchFiles
      Find : FindFiles }

/// Share a file out of a sandbox into the session's artifacts, as a new version of a name
/// (the file's own name when none is given). A COMMAND, like the file verbs: it puts bytes
/// everyone here can see and a sentence on the timeline, so it passes the gate and answers
/// with a `CommandOutcome` a refusal can ride.
///
/// The agent never names a version. Which seq a share takes, and which peer's stamp breaks a
/// tie, is the store's to mint (`ArtifactRef`) — a caller that could propose an address could
/// propose one that already holds other bytes, and an artifact is immutable.
type ShareArtifact = SandboxRef -> string -> string option -> Async<Result<CommandOutcome, string>>

/// Read one artifact back, by the address everyone here already holds: its text, or — for a
/// picture — the picture, so an agent can LOOK at what it shared instead of describing it
/// from the name.
///
/// Separate from `ReadFile` rather than a path it could take, because they are two address
/// spaces: a sandbox path means whatever that sandbox's filesystem says, and an artifact
/// address means this session's store. One verb over both would have to guess which kind of
/// thing it had been handed, and would answer the wrong one for a repo that has an
/// `artifacts/` directory of its own.
///
/// The store resolves the address (`ArtifactAddress`), so a bare name is a legal argument and
/// means the latest — the caller never lists versions to read the one it just shared.
type ReadArtifact = ContentRef -> Async<Result<FileContent, string>>

/// Put artifacts into a named gallery, and take some out: the gallery, the items to add, the
/// items to remove. Not gated, for the reason a tab is not: it moves nothing but what the
/// people here are shown, and undoes with one more call.
type EditGallery = GalleryName -> ContentRef list -> ContentRef list -> Async<Result<unit, string>>

/// What a turn may do to the session's artifacts: share one, read one back, and arrange them
/// in galleries. LISTING them is the `artifacts` query — one declaration, two audiences, as
/// `list_repos` stopped being a tool to become one.
///
/// Sharing is a command and reading is not. A share puts bytes in front of everyone and a
/// sentence on the timeline, so it passes the gate; a read reaches only what has already been
/// shared, which is to say nothing the agent could not already have.
[<RequireQualifiedAccess>]
type ArtifactCapabilities =
    { Share : ShareArtifact
      Read : ReadArtifact
      Gallery : EditGallery }

/// Put something in front of the people here: it appears in the side pane, in reach. `focus`
/// is the one thing that moves a reader — it makes this the tab their pane is showing — and
/// is what a person asking to be shown something buys.
///
/// What it cannot do is anything about what somebody KEPT: which tabs are pinned, and the
/// order they sit in, live in each person's own browser and are theirs. That is a property of
/// the design and not of this signature, but it is why this signature has nothing else in it.
type OpenTab = ViewRef -> bool -> Async<Result<unit, string>>

/// Take back an `OpenTab`. Asking is all this does: a reader who pinned that tab keeps it,
/// decided in their own client, because a pin is not a thing this side can see.
type CloseTab = ViewRef -> Async<Result<unit, string>>

/// what a turn may do to what the people here are looking at.
[<RequireQualifiedAccess>]
type TabCapabilities =
    { Open : OpenTab
      Close : CloseTab }

/// the session's read-only queries, and how to answer one.
type QueryCapabilities =
      /// The session's read-only queries (Plan 15), declared once and surfaced to the
      /// agent as generated MCP tools. Data rather than a thunk: the runner needs the
      /// declarations to BUILD the tools, before any of them is called. `list_repos` used
      /// to sit above as its own capability and is now the `repos` query — one place, and
      /// the humans see the same answer without asking.
    { Declared : QueryDef list
      Read : ReadQuery }

/// Whether the agent is planning (`PlanningChanged`), folded from the log: the last change wins,
/// and a session that never changed it is not planning.
module Planning =

    let ofEvents (events: SessionEvent list) : bool =
        events
        |> List.fold
            (fun planning event ->
                match event with
                | SessionEvent.PlanningChanged changed -> changed.Planning
                | _ -> planning)
            false

/// The agent's task list, folded from the log.
module TaskLog =

    /// One event onto the list. Only an accepted batch is written (`TaskCapabilities`), so
    /// a batch the list refuses here is one this list never had, and it changes nothing.
    let applyEvent (list: TaskList) (event: SessionEvent) : TaskList =
        match event with
        | SessionEvent.TasksChanged changed -> TaskList.apply changed.Operations list |> Result.defaultValue list
        | _ -> list

    let ofEvents (events: SessionEvent list) : TaskList = events |> List.fold applyEvent TaskList.empty

/// What a turn may do to its task list: apply a batch. The answer is the list after it, or
/// why the batch was refused and the list as it stands. It reads the log at the call, so a
/// change earlier in the same turn holds for the next.
[<RequireQualifiedAccess>]
type TaskCapabilities = { Update : TaskOperation list -> Async<Result<TaskList, string * TaskList>> }

/// What a turn may do about plan mode: switch it, and ask whether it is on. Not gated: it
/// changes nothing but what the agent itself may do next, and the agent alone switches it.
/// The ask reads the log at the call, so a switch earlier in the same turn holds for the call.
[<RequireQualifiedAccess>]
type PlanningCapabilities =
    { Set : bool -> Async<Result<unit, string>>
      IsOn : unit -> Async<bool> }

/// What a turn may read of the conversation's own record: every item, word for word, as the
/// log has it at the call, and who is who in it. A turn is sent an account in place of the
/// older items (`Compaction`), and this is how it reads what the account left out.
///
/// Read-only, and of nothing that the people here cannot read on the screen.
[<RequireQualifiedAccess>]
type ConversationCapabilities =
    { Read : unit -> Async<Attribution.State * ConversationItem list> }

/// where a turn's tool calls are recorded, and whose tools it also has.
type ToolCapabilities =
      /// Where every tool call this turn makes is recorded (Plan 16, part C). ONE seam,
      /// bound to the turn by whoever built these capabilities, and wrapped around the
      /// WHOLE registry rather than around each tool — so a provider added later cannot
      /// arrive with its own logging, or with none.
      ///
      /// It is a capability like the rest for the usual reason: a turn that must not be
      /// recorded is given a log that records nothing, rather than a flag somebody has to
      /// remember to check.
    { Record : ToolUseLog
      /// The tools of the MCP servers this session was given (Plan 17), one registry per
      /// connected server, ready to merge with the session's own.
      ///
      /// A LIST rather than a merged registry, because the merge belongs where the audit
      /// wrap does — around the whole, once. And a value rather than a thunk for the reason
      /// the whole record is resolved per turn: the turn holds a SNAPSHOT, so a set change
      /// mid-turn lands on the next turn and the model's tool list never shifts underneath
      /// it. A server that is down contributes nothing here and fails nothing.
      Foreign : ToolRegistry list
      /// Tools of the session's own namespace whose body reaches what the domain cannot name:
      /// `show_surface` writes A2UI surfaces into the session's doc, and the domain references
      /// neither A2UI nor Yjs (`DomainReferences`). The same seam `Repos.ProviderTools` is for
      /// GitHub's verbs. Empty where no doc is wired (`AgentCapabilities.none`).
      Contributed : (ToolDescriptor * (string -> Async<Result<ToolAnswer, string>>)) list }

/// Everything the agent is permitted to do this turn, one record per feature.
///
/// Grouped rather than flat because the flat form had twenty-five fields whose only
/// organisation was the comments between them, and a caller building one had no way to
/// hand a turn the terminals but not the repos except by naming every field of both.
/// `RunGated` stays at the top because it is not a feature — it is the gate the
/// feature verbs above answer to.
type AgentCapabilities =
    { Terminals : TerminalCapabilities
      Secrets : SecretCapabilities
      Repos : RepoCapabilities
      Sandboxes : SandboxCapabilities
      Files : FileCapabilities
      Artifacts : ArtifactCapabilities
      Tabs : TabCapabilities
      Planning : PlanningCapabilities
      Tasks : TaskCapabilities
      Conversation : ConversationCapabilities
      Queries : QueryCapabilities
      Tools : ToolCapabilities
      RunGated : RunGatedCommand }

module AgentCapabilities =

    /// A turn with no environment authority at all (Phase 1 behaviour).
    let none : AgentCapabilities =
        { Terminals =
            { Execute = fun _ -> async { return Error "no terminal capability" }
              CheckPending = fun _ _ -> async { return Error "no terminal capability" }
              Write = fun _ _ -> async { return Error "no terminal capability" }
              Read = fun _ _ _ -> async { return Error "no terminal capability" }
              Open = fun _ _ -> async { return Error "no terminal capability" }
              Close = fun _ -> async { return Error "no terminal capability" }
              List = fun () -> async { return Error "no terminal capability" } }
          Secrets =
            { Set = fun _ _ -> async { return Error "no secrets capability" }
              List = fun () -> async { return Error "no secrets capability" }
              Delete = fun _ -> async { return Error "no secrets capability" } }
          Repos =
            { Add = fun _ -> async { return Error "no repos capability" }
              Remove = fun _ _ -> async { return Error "no repos capability" }
              SwitchBranch = fun _ _ _ -> async { return Error "no repos capability" }
              Fetch = fun _ -> async { return Error "no repos capability" }
              Status = fun _ -> async { return Error "no repos capability" }
              Log = fun _ -> async { return Error "no repos capability" }
              Diff = fun _ -> async { return Error "no repos capability" }
              WatchPr = fun _ _ -> async { return Error "no repos capability" }
              UnwatchPr = fun _ _ -> async { return Error "no repos capability" }
              CreatePr = fun _ -> async { return Error "no repos capability" }
              MergePr = fun _ _ _ -> async { return Error "no repos capability" }
              UnmergePr = fun _ _ -> async { return Error "no repos capability" }
              ReadyPr = fun _ _ -> async { return Error "no repos capability" }
              ListPrs = fun _ _ -> async { return Error "no repos capability" }
              DraftPr = fun _ _ -> async { return Error "no repos capability" }
              ProviderTools = [] }
          Sandboxes =
            { Start = fun _ _ -> async { return Error "no sandbox capability" }
              Stop = fun _ -> async { return Error "no sandbox capability" }
              SetShellProfile = fun _ _ -> async { return Error "no terminal capability" } }
          Files =
            { FileCapabilities.Read = fun _ _ -> async { return Error "no file capability" }
              FileCapabilities.Edit = fun _ -> async { return Error "no file capability" }
              FileCapabilities.Write = fun _ _ _ -> async { return Error "no file capability" }
              FileCapabilities.Search = fun _ _ _ _ -> async { return Error "no file capability" }
              FileCapabilities.Find = fun _ _ _ -> async { return Error "no file capability" } }
          Artifacts =
            { ArtifactCapabilities.Share = fun _ _ _ -> async { return Error "no artifact capability" }
              ArtifactCapabilities.Read = fun _ -> async { return Error "no artifact capability" }
              ArtifactCapabilities.Gallery = fun _ _ _ -> async { return Error "no artifact capability" } }
          Tabs =
            { TabCapabilities.Open = fun _ _ -> async { return Error "no pane capability" }
              TabCapabilities.Close = fun _ -> async { return Error "no pane capability" } }
          Planning =
            { PlanningCapabilities.Set = fun _ -> async { return Error "no planning capability" }
              PlanningCapabilities.IsOn = fun () -> async { return false } }
          Tasks = { TaskCapabilities.Update = fun _ -> async { return Error ("no task capability", TaskList.empty) } }
          Conversation = { ConversationCapabilities.Read = fun () -> async { return Attribution.empty, [] } }
          Queries =
            { Declared = []
              Read = fun _ -> async { return Error "no query capability" } }
          Tools =
            { Record = ToolUseLog.none
              Foreign = []
              Contributed = [] }
          RunGated =
            fun call ->
                async { return Error (sprintf "no gate to run %s through in this session" call.Tool) } }

/// The abort seam (Phase 3, Step 17): how an interrupt reaches a running turn. The
/// Session owns the signal; the runner observes it — poll `IsAborted` at
/// yield points and/or register `OnAbort` to cancel promptly (e.g. an SDK
/// AbortController). Once aborted, the turn's result is ignored: the terminal fact is
/// the `AgentTurnInterrupted` event the Process already appended.
type AgentAbortSignal =
    { IsAborted : unit -> bool
      /// Register a callback fired when the turn is interrupted; fired immediately if
      /// it already was.
      OnAbort : (unit -> unit) -> unit }

module AgentAbortSignal =

    /// A signal that never aborts — for turns nothing can interrupt (tests, one-shots).
    let none : AgentAbortSignal =
        { IsAborted = (fun () -> false)
          OnAbort = ignore }

/// Run one agent turn: `onChunk` is invoked with each streamed chunk in order, and the
/// async resolves with the final result once the stream ends. Implementations must not
/// throw for agent-level errors — failures are values (`AgentFailed`), because the
/// Session represents them as events, not exceptions. The abort signal may end
/// the turn early; a well-behaved runner returns promptly once it fires.
type RunAgent = AgentContextPack -> AgentCapabilities -> AgentAbortSignal -> (AgentResponseChunk -> unit) -> Async<AgentRunResult>

/// Whether the agent is owed a turn nobody asked for (Plan 20, stage 2).
///
/// The wake is a MAILBOX ITEM, not a callback: work finishing does not reach into a running
/// turn, it makes a turn due, and the scheduler that already drains one queue reads this the
/// same way it reads that one. Which is the only shape that composes with the rest of this
/// design — a callback would have to exist somewhere while no turn does, and would die with
/// the process that held it.
///
/// It carries NO payload, and that is what makes it cheap: an agent turn's context is built
/// from a page read before the turn appends its own `AgentTurnStarted`, so
/// `Digest.window` already reports every block that started or completed since the
/// previous turn. The wake decides WHEN a turn runs; the digest is what it then reads.
///
/// There is deliberately no way to cancel a pending wake. The debt is DERIVED from the log
/// rather than stored, which is what buys the restart-safety above — so nothing client-local
/// could suppress it, and a cancellation would have to be a durable fact of its own. A person
/// can always interrupt the turn a wake starts.
module AgentWake =

    /// Due iff some BACKGROUND block completed at or after the last `AgentTurnStarted`.
    ///
    /// The digest's own window trick, applied to scheduling: resetting on every
    /// `AgentTurnStarted` in the page leaves exactly what moved since the previous one, so no
    /// cursor is stored anywhere and a process that died between the completion and the turn
    /// re-derives the same pending wake from the log at boot. Restart-safety for free, rather
    /// than as a mechanism.
    ///
    /// Coalescing is free for the same reason: five commands finishing over two minutes make
    /// ONE wake, and everything that landed before the turn starts is inside that turn's
    /// digest window. A wake is idempotent by construction, which is what makes it safe to
    /// compute on every drain rather than deliver exactly once.
    ///
    /// A block that completed and was never `Background` does not wake anything: somebody was
    /// already waiting on it, and their tool call is what carries the outcome back.
    /// The principal a woken turn would run AS, or `None` when nothing is owed.
    ///
    /// One fold answering both halves, because they are one question: a turn that is due but
    /// has nobody to run as is not due. Every turn resolves its repo credential, its sandbox
    /// credential and its Claude account from whoever it is FOR, and a woken turn has no
    /// triggering message to read that from — so it carries the principal of the turn that
    /// queued the work, which the block recorded as `OnBehalfOf`. That invents no authority:
    /// it continues the one the queuing turn already had. And it is a `Principal` by type: a
    /// wake cannot hand the scheduler an actor no credential resolves for.
    ///
    /// A background block with no recorded owner therefore wakes nothing. That is the same
    /// safe direction an unreadable owner already takes elsewhere — run on nothing rather
    /// than on somebody else's credential — and the alternative, picking whoever spoke most
    /// recently, would run one person's work as another.
    ///
    /// **Where a terminal-shaped reason finds its owner** (Plan 20, stage 5). A stream ending
    /// and an integration going missing are facts about a TERMINAL, and `TerminalOpened`
    /// records only who asked for it — which for the agent's own terminals is the agent, an
    /// actor with no credential of its own. So those reasons take the owner of the most recent
    /// agent-authored block in that terminal: the turn that last did work there is the turn
    /// this concerns. A terminal the agent has never run anything in wakes nothing, which is
    /// the same safe direction as an unreadable owner and, here, also the honest answer — a
    /// source ending under a terminal the agent never used is not the agent's news.
    ///
    /// **Precedence, when several reasons are owed at once.** They resolve to ONE turn, whose
    /// attribution is the most consequential of them; the rest are inside that turn's digest
    /// window regardless, exactly as several completions already coalesce. The order is how
    /// much each changes what the agent should do next: an integration loss means its queue is
    /// HELD and nothing further will arrive; a stream ending means a source it was reading is
    /// gone; a completion is ordinary news.
    ///
    /// A turn cut off outranks them all: the agent was in the middle of something, and every
    /// other reason is news ABOUT work — this one is the work. An answer to a surface comes
    /// next: a person replied to what the agent asked, and the turn should wear their name.
    let private rank =
        function
        | CutOff _ -> 0
        | SurfaceAnswered _
        | WakeReason.OfflineAccessSettled _ -> 1
        | IntegrationLost _ -> 2
        | StreamEnded _ -> 3
        | CommandFinished -> 4
        | PrChanged _ -> 5

    /// Whose an act a loss refused is, as a wake runs: the principal behind the AGENT's act,
    /// and nobody for anyone else's. A person's refused command is news to that person, who
    /// is looking at the banner saying so, not a turn for the agent.
    let private agentOwner (act: QueuedAct) : Principal option =
        match act.Authority with
        | Authority.AgentFor owner -> Some owner
        | Authority.Own _
        | Authority.ConfiguredBy _ -> None

    /// Why a turn is owed and who it would run as, or `None` when nothing is.
    let pendingReason (events: SessionEvent list) : (WakeReason * Principal) option =
        // Owed reasons are collected rather than short-circuited, because precedence is across
        // KINDS and the highest-ranked one can arrive last.
        let better (candidate: WakeReason * Principal) (best: (WakeReason * Principal) option) =
            match best with
            // Strictly better, so within one rank the FIRST owed still wins — the rest
            // coalesce into it, as they always have.
            | Some (kept, _) when rank (fst candidate) >= rank kept -> best
            | _ -> Some candidate
        // Which terminals take their bytes from a stream somebody else produces (Plan 16,
        // part D) — the only ones whose CLOSE is a source ending rather than a shell being
        // shut. A sandbox shell closing is somebody deciding, usually the agent itself
        // through `close_terminal`, and waking an agent to tell it what it just did would be
        // a loop with a delay in it.
        let attached =
            events
            |> List.choose (function
                | SessionEvent.TerminalOpened e when Option.isNone e.Sandbox -> Some (TerminalId.value e.TerminalId)
                | _ -> None)
            |> Set.ofList
        // Who said each message: the actor of a turn it triggered.
        let authors =
            events
            |> List.choose (function
                | MessageSent m -> Some (MessageId.value m.MessageId, m.Author)
                | _ -> None)
            |> Map.ofList
        // What the debts so far come to, as a wake would take them: the held background
        // completions folded in with their precedence. Asked at the END, and also at each
        // woken turn's start — which is how that turn's actor is known without recording it.
        let settled (pendingCommands: (string * Principal) list) owed =
            match pendingCommands with
            | (_, owner) :: _ -> better (CommandFinished, owner) owed
            | [] -> owed
        // Each turn's actor and cause, by turn id: what a cut-off turn resumes AS, and
        // whether it was itself a resumption (the loop guard).
        let turns : Map<string, Principal option * TurnCause> ref = ref Map.empty
        events
        |> List.fold
            (fun (background: Map<string, Principal * string>, lastAgent: Map<string, Principal>, pendingCommands: (string * Principal) list, owed) event ->
                match event with
                // A new turn takes everything before it: whatever those blocks did, that
                // turn's digest reported it. `lastAgent` is NOT reset — it is not a debt, it
                // is who the agent has been in that terminal, and that outlives the turn.
                | AgentTurnStarted started ->
                    let actor =
                        match started.Cause with
                        | TurnCause.TriggeredBy message -> Map.tryFind (MessageId.value message) authors
                        | TurnCause.Woke _ -> settled pendingCommands owed |> Option.map snd
                    turns.Value <- Map.add (AgentTurnId.value started.AgentTurnId) (actor, started.Cause) turns.Value
                    Map.empty, lastAgent, [], None
                // A turn the process ended under, found and failed at boot, is owed its
                // resumption as whoever it ran for — unless it was a resumption itself, which
                // is what stops a turn that takes the process down from looping. One that
                // failed on its own owes nothing: the failure is its answer.
                | AgentTurnFailed failed when Option.isSome failed.ProcessEnded ->
                    let owed =
                        match Map.tryFind (AgentTurnId.value failed.AgentTurnId) turns.Value with
                        | Some (_, TurnCause.Woke (CutOff _)) -> owed
                        | Some (Some actor, _) -> better (CutOff failed.AgentTurnId, actor) owed
                        | _ -> owed
                    background, lastAgent, pendingCommands, owed
                | SessionEvent.TerminalBlockStarted b ->
                    let lastAgent =
                        match Authority.onBehalfOf b.Authority with
                        | Some owner -> Map.add (TerminalId.value b.TerminalId) owner lastAgent
                        | None -> lastAgent
                    let background =
                        match b.Background, Authority.onBehalfOf b.Authority with
                        | true, Some owner -> Map.add (BlockId.value b.BlockId) (owner, TerminalId.value b.TerminalId) background
                        | _ -> background
                    background, lastAgent, pendingCommands, owed
                // A finished background command is a debt HELD, not owed yet: the same turn
                // that started it may still pick the outcome up itself. `check_pending`
                // delivers a completion by a `ToolUseFinished` naming the block (below), so
                // recording the debt here and retracting it there is what tells the two apart
                // — a completion the agent read in-turn from one it walked away from. The
                // debt is settled only in the digest window at the end, once every delivery
                // in the log has had its chance to retract it.
                | SessionEvent.TerminalBlockCompleted b ->
                    let pendingCommands =
                        match Map.tryFind (BlockId.value b.BlockId) background with
                        | Some (owner, _) -> pendingCommands @ [ BlockId.value b.BlockId, owner ]
                        | None -> pendingCommands
                    background, lastAgent, pendingCommands, owed
                // A tool call that became a block, reporting its outcome to the turn that made
                // it. If that block was a background command now owed, the agent has just been
                // told — so the debt is paid and no wake is owed for it. A `ToolUseFinished`
                // can only carry a completed block's outcome AFTER the completion, so a
                // still-running poll (which names the block too) reaches here before any debt
                // exists and retracts nothing; only the delivering call finds one to clear.
                | SessionEvent.ToolUseFinished e ->
                    let pendingCommands =
                        match e.Block with
                        | Some blk -> pendingCommands |> List.filter (fun (id, _) -> id <> BlockId.value blk)
                        | None -> pendingCommands
                    background, lastAgent, pendingCommands, owed
                // A terminal the agent has worked in, or one where the loss refused an act of
                // the agent's: the second is the agent's queued work refused in somebody
                // else's terminal, which nothing else would tell it — its turn may have ended
                // long before. The restore needs no turn: nothing it does is the agent's news,
                // because nothing the loss refused is run again.
                | SessionEvent.TerminalIntegrationLost e ->
                    let owner =
                        match Map.tryFind (TerminalId.value e.TerminalId) lastAgent with
                        | Some owner -> Some owner
                        | None -> e.Refused |> List.tryPick agentOwner
                    let owed =
                        match owner with
                        | Some owner -> better (IntegrationLost e.TerminalId, owner) owed
                        | None -> owed
                    background, lastAgent, pendingCommands, owed
                // The agent closing a terminal of its own ends whatever it left running there,
                // and it knows that — it is what closing did. A completion that close CAUSED is
                // therefore already delivered, by the agent to itself, and waking it to report
                // it is a turn spent saying "you did that" (session NR5KB8B5, which closed a
                // terminal its stuck wait loop held and was woken a minute later to be told
                // the loop had ended). A PERSON closing it is still news, and stays owed.
                | SessionEvent.TerminalClosed e when e.By = Some ActorRef.Agent ->
                    let closed = TerminalId.value e.TerminalId
                    let pendingCommands =
                        pendingCommands
                        |> List.filter (fun (block, _) ->
                            match Map.tryFind block background with
                            | Some (_, terminal) -> terminal <> closed
                            | None -> true)
                    background, lastAgent, pendingCommands, owed
                | SessionEvent.TerminalClosed e when Set.contains (TerminalId.value e.TerminalId) attached ->
                    let owed =
                        match Map.tryFind (TerminalId.value e.TerminalId) lastAgent with
                        | Some owner -> better (StreamEnded e.TerminalId, owner) owed
                        | None -> owed
                    background, lastAgent, pendingCommands, owed
                // A watched pull request moved. The owner is the WATCHER on the payload,
                // never the envelope's `System` and never the watch's AUTHOR: the wake runs
                // as whoever's credential the watch was looking with, which for a watch the
                // agent started is the person whose turn it started in.
                | SessionEvent.PrTransitioned p -> background, lastAgent, pendingCommands, better (PrChanged p.Pr, p.Watcher) owed
                // A person answered a surface. Owed as whoever pressed (`SurfaceAnswered`).
                | SessionEvent.SurfaceActionTaken a ->
                    background, lastAgent, pendingCommands, better (SurfaceAnswered a.SurfaceId, a.By) owed
                // Dismissing is a reply too: the agent learns its question will not be answered.
                | SessionEvent.SurfaceDismissed d ->
                    background, lastAgent, pendingCommands, better (SurfaceAnswered d.SurfaceId, d.By) owed
                // The person asked for offline access answered: allowed or dismissed. Owed as
                // them, as an answer to a surface is (`OfflineAccessSettled`).
                | SessionEvent.OfflineAccessSettled settled ->
                    background,
                    lastAgent,
                    pendingCommands,
                    better (WakeReason.OfflineAccessSettled settled.Connection, Principal.User settled.Person) owed
                // Unwatching clears what that pull request owed. A person who has just said
                // they no longer care must not get a turn about it a moment later.
                | SessionEvent.PrUnwatched p ->
                    let owed =
                        match owed with
                        | Some (PrChanged pr, _) when pr = p.Pr -> None
                        | _ -> owed
                    background, lastAgent, pendingCommands, owed
                | _ -> background, lastAgent, pendingCommands, owed)
            (Map.empty, Map.empty, [], None)
        // The background commands nobody retracted are the ones the agent walked away from:
        // fold them into `owed` now, with the same precedence and first-completed-wins
        // coalescing they had when they were owed the instant they completed.
        |> fun (_, _, pendingCommands, owed) -> settled pendingCommands owed

    /// The principal a woken turn would run AS, for the readers that do not need the reason.
    let pending (events: SessionEvent list) : Principal option = pendingReason events |> Option.map snd

    /// Whether a turn is owed at all. `pending` says who; this says whether, for the readers
    /// that only need the question answered.
    let due (events: SessionEvent list) : bool = pendingReason events |> Option.isSome

/// A surface somebody has answered, while the agent has not yet finished the turn that answer
/// owes it (`AgentWake`, `SurfaceAnswered`). Every peer reads the same log, so every peer sees
/// the same surface stand still under the same name — not only the one who pressed, whose
/// own `sending…` ends the moment the Session records the press.
[<RequireQualifiedAccess>]
type AwaitedAnswer =
    { Answer : Surfaces.SurfaceActionTaken
      /// Whether a turn has started since the press. The press is the agent's to act on from
      /// then, and the turn's end is the end of the wait: the surface is live again if the
      /// agent left it up.
      Taken : bool }

/// Which surfaces wait on the agent, as a fold over the log one event at a time (the App folds
/// what arrives; a test folds a list).
[<RequireQualifiedAccess>]
module SurfaceAnswers =

    let empty : Map<string, AwaitedAnswer> = Map.empty

    let apply (awaited: Map<string, AwaitedAnswer>) (event: SessionEvent) : Map<string, AwaitedAnswer> =
        match event with
        // A second press before the agent ran replaces the first: it is the one the turn reads.
        | SessionEvent.SurfaceActionTaken a -> Map.add a.SurfaceId { Answer = a; Taken = false } awaited
        // A dismissal takes the surface down, so nothing of it waits.
        | SessionEvent.SurfaceDismissed d -> Map.remove d.SurfaceId awaited
        | AgentTurnStarted _ -> awaited |> Map.map (fun _ answer -> { answer with Taken = true })
        // A press that lands during a turn is not that turn's: the turn after it is.
        | AgentMessageCompleted _
        | AgentTurnFailed _
        | AgentTurnInterrupted _ -> awaited |> Map.filter (fun _ answer -> not answer.Taken)
        | _ -> awaited

    let ofEvents (events: SessionEvent list) : Map<string, AwaitedAnswer> = List.fold apply empty events
