namespace Yession.Domain.Agent

open Yession.Domain
open Yession.Domain.Prs

/// The facts an agent turn records — why it woke, what context it was given, what it said, and how it ended.
///
/// These sit BELOW `SessionEvent`, because the union names them, while the
/// projections that fold that union sit above it — so Agent spans the event
/// spine rather than living on one side of it.
type AgentTurnStarted =
    { AgentTurnId : AgentTurnId
      /// Why this turn exists — exactly one cause, the durable form of `TurnTrigger`, the
      /// runtime value the scheduler builds a turn from. A turn with no recorded cause is
      /// not a state this event can hold: the two options this replaced could both be `None`
      /// at once — an unauditable turn the type permitted and the emit never meant.
      Cause : TurnCause }

/// The one thing that started a turn: a message someone sent, or an event that fired while
/// nobody was speaking. Exactly the two arms of `TurnTrigger` (`Agent.fs`), kept durable —
/// so the event that records a turn is 1:1 with the value that raised it, rather than a
/// looser re-encoding of it.
///
/// `TriggeredBy` is the audit link from a turn back to what prompted it, and the ref a
/// reader follows to that message. `Woke` carries the reason and nothing else — durable
/// because an agent that acts unprompted must be able to SAY why on every surface that
/// shows what it did, an unexplained turn in a shared session reading as the agent deciding
/// on its own, which is the one thing it must never look like.
and TurnCause =
    | TriggeredBy of MessageId
    | Woke of WakeReason

/// Why a turn exists when nobody spoke (Plan 20, stage 2).
///
/// Attribution, never payload: the substance of what happened arrives through the same door
/// every turn's does — `BlockDigest` for terminal work, the tool roster for a roster
/// change — so a wake carries the REASON and nothing else. A reason that carried results
/// would be a second channel into the agent's context, free to disagree with the first.
///
/// A roster change is deliberately NOT one of these. Every reason here answers "whose work
/// finished" and takes its actor from the party who queued it — which is what makes a woken
/// turn a turn with credentials. A tool list changing queues nothing and belongs to nobody;
/// the session records it as `ActorRef.System`, and `System` is not a credential the agent can
/// call tools on. Borrowing the last turn's actor instead would make it the first wake whose
/// actor did not queue the work — the agent calling a newly-appeared tool on somebody's
/// credentials for something they never asked for. And the next turn rebuilds its roster
/// regardless, so the wake would buy promptness, not correctness.

and WakeReason =
    /// A command the agent asked to run in the background finished while it was not running.
    | CommandFinished
    /// A terminal whose bytes came from a stream somebody else produces (Plan 16, part D)
    /// closed. The agent was reading a source that is now gone, and no tool call it made is
    /// still open to tell it so.
    | StreamEnded of TerminalId
    /// A terminal's shell stopped answering our marks (Plan 13, stage 2f) while the agent had
    /// work there: a block open, or an act queued that the loss refused. This is the one wake
    /// that reports the agent's work NOT happening rather than something finishing: nothing
    /// will say how an open block ended, and a refused act runs only if the agent sends it
    /// again somewhere else.
    | IntegrationLost of TerminalId
    /// A pull request somebody here watches changed while the agent was not running.
    ///
    /// This is the one reason that is not "whose work finished", and it qualifies for the
    /// reason a roster change does not: a WATCH was started by an attributed party, and the
    /// poll that noticed spent that party's own credential. So the wake has an owner who
    /// asked for exactly this, which is what the paragraph above requires — where a roster
    /// change belongs to `System` and to nobody.
    ///
    /// Attribution, never payload, like the rest: what changed arrives as the timeline note
    /// the transition already folded into, so the reason names only which pull request.
    | PrChanged of PrRef
    /// Somebody replied to a surface the agent showed: pressed one of its buttons
    /// (`SurfaceActionTaken`) or dismissed it (`SurfaceDismissed`).
    ///
    /// Owned by whoever pressed it, which meets the rule above from the other side: nobody
    /// queued work, but a person here answered the agent's question, and an answer is that
    /// person asking for what follows from it — so the turn runs on their credential, as a
    /// turn their message started would.
    | SurfaceAnswered of surfaceId: string
    /// The person the agent asked for offline access (`OfflineAccessAsked`) answered: their
    /// connection now reads as allowed here, or they dismissed the card
    /// (`OfflineAccessSettled`).
    ///
    /// Owned by that person, for `SurfaceAnswered`'s reason: they answered the agent's
    /// question, and the turn that follows runs on their credential. What they chose arrives
    /// as the timeline note, so the reason names only which connection.
    | OfflineAccessSettled of Yession.Domain.Access.ConnectedService
    /// The agent's previous turn was cut off: the process running it ended — a crash, a
    /// deploy, the machine — and the next one found it in the log and failed it
    /// (`AgentTurnFailed.ProcessEnded`). Nothing the agent was in the middle of reported back
    /// to that turn, and nobody may be there to say "carry on", so the work would otherwise
    /// stop silently. Owned by whoever the cut-off turn ran as, which is who asked for it.
    ///
    /// Once per turn: a resumed turn that is itself cut off owes nothing further, so a turn
    /// that takes the process down with it cannot loop. That rule is `AgentWake`'s.
    | CutOff of AgentTurnId

and AgentContextBuilt =
    { AgentTurnId : AgentTurnId
      MessageCount : int
      /// What the conversation of this turn costs the model to read, as the session estimated
      /// it when it built the context (`AgentReading.tokens`). On the record because the
      /// session decides from this number when a conversation is too long for a turn, and a
      /// reader of the log must see the number that the session saw.
      ///
      /// `None` is a turn that a session recorded before it measured.
      ConversationTokens : int option }

and AgentMessageStarted =
    { AgentTurnId : AgentTurnId
      MessageId : MessageId
      /// The message this one follows within the same turn — what the turn said before it
      /// went off to call a tool. `None` for the turn's first message, whose cause is the
      /// turn itself and is on `AgentTurnStarted`.
      ///
      /// The link is also the CLOSE: a message that names an antecedent is the model having
      /// moved on, so the antecedent is complete at what it streamed. Nothing else says so —
      /// `AgentMessageCompleted` is the turn's last word and two state machines read it as
      /// the turn ending, so a mid-turn message cannot borrow it.
      Antecedent : MessageId option }

and AgentMessageDelta =
    { AgentTurnId : AgentTurnId
      MessageId : MessageId
      Delta : string }

/// What the model reasoned before it spoke or acted, as the provider summarised it.
///
/// Recorded because it was not, and its absence is what makes a turn's decisions
/// unfalsifiable: 629 turns on one machine left a signed, empty block apiece — proof that
/// something was thought and nothing about what, so every account of WHY a turn did what it
/// did was reconstructed from the outcome it produced.
///
/// A SUMMARY, never raw reasoning: the provider offers `summarized` or `omitted` and there is
/// no third choice to make here. Attributed to the turn rather than to a message, because
/// reasoning precedes the decision to speak at all — most of it belongs to turns whose next
/// act was a tool call.
and AgentThought =
    { AgentTurnId : AgentTurnId
      Thought : string }

and AgentMessageCompleted =
    { AgentTurnId : AgentTurnId
      MessageId : MessageId
      Body : string }

/// The runner's own conversation with the model outgrew the window of the model in the middle
/// of a turn, and the runner put a summary in place of the earlier part of it.
///
/// The runner does this by itself, and the session decides nothing about it. It is on the
/// record because of what it explains. After it, the agent works from a summary of what it
/// read and did earlier in the turn, so a detail that it had can be gone. A person who sees a
/// long turn lose its thread can see why.
///
/// It is not the compaction of the CONVERSATION, which is what the session sends to every
/// turn. This is the working context of one turn: its tool calls and their results.
///
/// It carries the id of the note that it shows as, like every act.
and AgentContextCompacted =
    { AgentTurnId : AgentTurnId
      MessageId : MessageId
      /// What the runner's conversation cost before the summary took its place, in tokens, as
      /// the runner counted them.
      TokensBefore : int
      /// The same after it. `None` when the runner did not say.
      TokensAfter : int option }

/// How much one request of this turn could hold, as the runner had it: the window that the
/// runner held the turn's own model to.
///
/// On the record because the session decides from it how long the conversation may get
/// (`CompactionPolicy.Budget`), and that decision must come out the same after a restart. Not
/// a note in the conversation: nothing happened that a person would want to hear of.
///
/// At the END of a turn, because that is when the runner says it. So the first turn on a
/// model runs on a budget for a window that nobody has reported.
and AgentWindowReported =
    { AgentTurnId : AgentTurnId
      /// What the session picked for this turn, or `None` for the provider's own choice. The
      /// next turn on the same choice is the one that this says something about.
      Chosen : ModelId option
      /// The model that answered, as the provider names it. For a reader of the log: it says
      /// which model a window that looks wrong belongs to.
      Model : string
      /// The window, in tokens as the provider counts them.
      Tokens : int }

and [<RequireQualifiedAccess>] AgentTurnFailed =
    { AgentTurnId : AgentTurnId
      Reason : string
      /// `Some` when the turn failed because the process running it ENDED under it, found
      /// and failed by the next one at boot, rather than failing on its own. Structured, so
      /// what reads it — the wake that resumes such a turn, the signpost that says how long
      /// the session was gone — never has to recognise a sentence.
      ProcessEnded : ProcessEnded option }

/// What is known about a process that ended mid-turn: when it was last heard from, which is
/// the timestamp of the last thing it wrote to the log. The gap between that and the failure
/// is how long nothing was running.
and ProcessEnded = { LastHeardAt : System.DateTimeOffset }

and AgentTurnInterrupted =
    { AgentTurnId : AgentTurnId
      RequestedBy : PeerId }

/// The agent turned plan mode on or off (`enter_plan_mode`, `exit_plan_mode`). One event for
/// both, as `ShellProfileSet` is one for set and clear: "is the agent planning" has one
/// answer at a time, and the last of these is it (`Planning.ofEvents`).
///
/// Its own fact rather than read off the tool-use records: a call that was refused or failed
/// is recorded there too, and the state must not depend on telling those apart.
and PlanningChanged = { Planning : bool }

module AgentContextCompacted =

    let phrase : Phrase = Phrase.deed "summarised" (Phrase.text "its work so far in this turn, to make room")

    /// The size before and after, as the runner counted them.
    let particulars (c: AgentContextCompacted) : Phrase list =
        match c.TokensAfter with
        | Some after -> [ Phrase.text (TokenCount.beforeAndAfter c.TokensBefore after) ]
        | None -> [ Phrase.text (sprintf "%s tokens before" (TokenCount.describe c.TokensBefore)) ]

module WakeReason =

    /// What a turn woken by an answer to `ask_offline_access` is told, in Simplified
    /// Technical English like the tool answers. Here rather than in the prompt, beside the
    /// case it explains, so the reason and its sentence change together.
    let offlineAccessSettled (connection: Yession.Domain.Access.ConnectedService) : string =
        sprintf
            "You are running because a person answered your ask_offline_access for their %s. The conversation above says who answered and what they chose. If they allowed it, continue the work that needed it. If they dismissed it, the grant did not change. Do not ask again unless they ask you to."
            (Yession.Domain.Access.ConnectedService.name connection)
