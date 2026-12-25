namespace Yession.Domain.Chat

open Yession.Domain

/// Whether the account of a stretch of the conversation stands, or is written again when the
/// work that it tells of has settled.
[<RequireQualifiedAccess>]
type SealKind =
    /// The work can still change: a check fails, a review asks for more, or somebody gives it
    /// up. The account is written again, from the words in the log, when it settles.
    | Provisional
    /// The work is settled, or the account was written because the conversation was too long.
    /// Nothing writes it again until the conversation is too long.
    | Final

module SealKind =

    /// The word for each on the wire.
    let name (kind: SealKind) : string =
        match kind with
        | SealKind.Provisional -> "provisional"
        | SealKind.Final -> "final"

    let parse (raw: string) : Result<SealKind, string> =
        match raw with
        | "provisional" -> Ok SealKind.Provisional
        | "final" -> Ok SealKind.Final
        | other -> Error (sprintf "'%s' is not a kind of account" other)

/// The facts a conversation records — a message drained from the queue and sent, and a command the gate refused.
///
/// These sit BELOW `SessionEvent`, because the union names them, while the
/// projections that fold that union sit above it — so Chat spans the event
/// spine rather than living on one side of it.
type MessageSent =
    { MessageId : MessageId
      /// The queue entry this message was consumed from (Phase 3): the durable link
      /// from doc-world to event-world, and the drain's exactly-once dedup key.
      /// `None` for messages that predate the queue.
      QueueId : QueueId option
      /// Who said it. A `Principal`, because a message is drained from the queue a peer
      /// wrote to and every peer is one — and because the turn a message starts runs on its
      /// author's credential, which the type then guarantees is somebody's.
      Author : Principal
      Body : string }
/// A command refused at its gate (Plan 15, stage 3; Plan 23: the gate is the classifier).
/// The mirror of `TerminalCommandRejected`, and it exists for that event's reason: a refusal
/// that simply vanishes is indistinguishable from a bug — to anyone reading the record and
/// to the model, which will otherwise try the same thing another way.

and CommandRefused =
    { MessageId : MessageId
      /// The pending act's id — the handle the agent was given, so the refusal it reads
      /// back joins the request it made.
      QueueId : QueueId
      /// The MCP tool name, which is both what the model called and what the gate was
      /// configured against.
      Tool : string
      /// The arguments as they were shown to the person who refused them. Rendered, not
      /// raw: what the log should record is what was on the screen.
      Summary : string
      /// Who proposed it. Always the agent today (commands are agent-only), and carried
      /// anyway because `yession.yaml` will propose them too.
      Author : ActorRef
      RejectedBy : ActorRef
      Reason : string option }

/// A command its gate released that then RAN AND FAILED, for an author with no other way to
/// hear so. The agent reads a failure back in its tool result and everyone else sees it on
/// the `ToolUseFinished` line, which is why the gate records nothing for its commands; a
/// person's command has no tool result, so without this its failure went nowhere — the
/// launch surface's clone that could not reach the repo would simply not have happened.
/// `CommandRefused`'s sibling, and distinct from it on purpose: refused is somebody saying
/// no, failed is the act itself not succeeding, and a reader of the record acts differently
/// on each.
and GatedCommandFailed =
    { MessageId : MessageId
      Tool : string
      /// The arguments as a person read them (`add_repo octo/hello`), the same rendering the
      /// refusal records.
      Summary : string
      Author : ActorRef
      Reason : string }

/// What a naming pass is about (Plan 25). One case today; the session title is the other one
/// coming, and it is a case here rather than a second feature because the question — is what
/// this is called still the best short name for it — is the same question about both.
and [<RequireQualifiedAccess>] NamingSubject =
    | Chapter of MessageId
    /// What the whole session is called. The same question as a chapter's, asked of
    /// everything rather than of a stretch — which is why it is a case here and not a
    /// second feature with a second set of rules to keep in step.
    | Title

/// What the session settled a subject's name to, and how much it had read to settle it.
///
/// A durable fact rather than a set held in memory, because the two questions the next pass
/// asks are both about the past: may this still be written over, and has enough been said
/// since to be worth asking again. A process that kept those in a field would forget both on
/// restart — and forgetting the first is the dangerous half, since it is the only thing
/// standing between a model and a name somebody wrote themselves.
and SessionNamed =
    { Subject : NamingSubject
      /// The name that stands after this pass: what was written, or what was already there
      /// when the write lost its race or the answer was unusable. It is exactly what the
      /// session may write over next time — anything else the doc holds is somebody's own
      /// words, and those end the matter for good.
      Name : string
      /// How many conversation items the ask read. What makes the next pass a re-reading
      /// rather than a repetition: the material has to have DOUBLED before it is worth
      /// asking again, so a long session costs a handful of calls rather than one a message,
      /// and the second message of a session that opened with "run tests" still counts.
      Read : int
      /// Whose authority it ran on — the session's creator, or nobody on an unattributed
      /// deployment. `Authority.AgentFor` cannot say "nobody", and that is the honest gap
      /// rather than a case to invent: an unattributed launch has no person behind it.
      OnBehalfOf : Principal option }

/// A session beginning: the first process to boot over this log, which found nothing in it.
/// Written by the process itself, so the log's account of its own life starts with the one
/// thing that always happened rather than being inferred from whatever event came first.
///
/// It names no session. The log IS one session's log and every event in it is that session's,
/// so an id in here would be a copy of the thing holding it — and a copy is a second place
/// for the answer to be wrong.
and SessionStarted =
    { MessageId : MessageId }

/// The session process started over a log a previous one wrote: after an idle stop, a
/// restart, a crash, an outage. Recorded by the new process first thing, so the timeline and
/// the agent both know there was a stretch in which nothing was running — and how long, which
/// is the distance between this event's envelope and `LastHeardAt`. What happened out in the
/// world meanwhile arrives as its own facts (a watched change says when it really happened);
/// this is the session's own half: that it was away.
and SessionResumed =
    { MessageId : MessageId
      /// When the previous process was last heard from: the timestamp of the last event it
      /// wrote. As close as the log can come to when it stopped.
      LastHeardAt : System.DateTimeOffset }

/// The session began to write an account of the older part of the conversation, to send to
/// each turn in place of that part (`Compaction`).
///
/// Nothing leaves the log, and nothing changes for a person who reads the conversation. What
/// changes is what a TURN is sent: a turn is sent the conversation whole each time, so a long
/// one costs more at every turn, and in the end it does not fit the model.
///
/// A fact of its own, and the first of two, because the account takes a model some time to
/// write. The note that this opens says so while that time passes, and the fact that ends it
/// (`ConversationCompacted` or `ConversationCompactionFailed`) carries the same id.
and ConversationCompactionStarted =
    { MessageId : MessageId
      /// The last event that the account will cover: every item of the conversation at or
      /// before it.
      Through : EventOffset
      /// What caused it, when the record says. `None` when the session decided to compact,
      /// which is the only way that one starts now. A record from
      /// the time when a person could ask for one with a message names that message, and
      /// the conversation still draws its note under it.
      CausedBy : Cause option }

/// The account is written. From here, a turn is sent this account in place of the items of the
/// stretch that it covers: after `After`, and at or before `Through`.
///
/// It takes the place of each account that covers a part of the same stretch, and the others
/// stand (`Compaction.apply`).
///
/// The account is on the record because it is what the agent is told. A person can read
/// what the agent read, as for every act.
and ConversationCompacted =
    { MessageId : MessageId
      /// The place in the log just before the stretch. `None` is an account of the
      /// conversation from its start, as every account was that was written before a stretch
      /// could start anywhere else.
      After : EventOffset option
      Through : EventOffset
      /// Whether it stands. An account from before there were two kinds does.
      Kind : SealKind
      /// The account, as a model wrote it.
      Summary : string
      /// What the conversation cost a turn before (`TokenEstimate`), and after.
      TokensBefore : int
      TokensAfter : int }

/// The account could not be written, and why. Turns are sent the conversation as they were
/// before. The session tries again, after a wait when failures follow one another
/// (`CompactionPolicy.RetryAfter`).
and ConversationCompactionFailed =
    { MessageId : MessageId
      Reason : string }

// --- What each chat act SAYS (see RepoFacts.fs for why the prose lives beside the event) ---

module SessionStarted =

    let phrase : Phrase = [ Segment.Text "session "; Segment.Verb "started" ]

module SessionResumed =

    /// Said with the gap, which only the envelope's time can give: this record holds one end.
    let phrase (resumedAt: System.DateTimeOffset) (r: SessionResumed) : Phrase =
        [ Segment.Text "session "
          Segment.Verb "resumed"
          Segment.Text (sprintf " after being stopped for %s" (Elapsed.describe (resumedAt - r.LastHeardAt))) ]

module ConversationCompactionStarted =

    let phrase : Phrase = Phrase.deed "summarising" (Phrase.text "the earlier conversation for the agent")

module ConversationCompacted =

    let phrase : Phrase = Phrase.deed "summarised" (Phrase.text "the earlier conversation for the agent")

    let particulars (c: ConversationCompacted) : Phrase list =
        [ Phrase.text (TokenCount.beforeAndAfter c.TokensBefore c.TokensAfter) ]

module ConversationCompactionFailed =

    let phrase : Phrase = [ Segment.Verb "could not summarise"; Segment.Text " the earlier conversation for the agent" ]

    let particulars (f: ConversationCompactionFailed) : Phrase list = [ Phrase.text f.Reason ]

module CommandRefused =

    let phrase (c: CommandRefused) : Phrase = Phrase.deed "refused" (Phrase.text c.Summary)

    let particulars (c: CommandRefused) : Phrase list = c.Reason |> Option.map Phrase.text |> Option.toList

module GatedCommandFailed =

    let phrase (c: GatedCommandFailed) : Phrase = Phrase.deed "failed" (Phrase.text c.Summary)

    let particulars (c: GatedCommandFailed) : Phrase list = [ Phrase.text c.Reason ]
