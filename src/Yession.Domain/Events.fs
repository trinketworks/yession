namespace Yession.Domain

open System
open Yession.Domain.Terminals
open Yession.Domain.Agent
open Yession.Domain.Chat
open Yession.Domain.Sandboxes
open Yession.Domain.Files
open Yession.Domain.Artifacts
open Yession.Domain.Tools
open Yession.Domain.Link
open Yession.Domain.Repos
open Yession.Domain.Prs

/// The generic envelope wrapping every persisted event. The wire format is a boundary
/// concern handled by the codecs (Yession.Codecs); this is the in-memory domain shape.
/// See docs/technical-design.md §6.
type EventEnvelope<'event> =
    { EventId   : EventId
      SessionId : SessionId
      Offset    : EventOffset
      Actor     : ActorRef
      Timestamp : DateTimeOffset
      Event     : 'event }

/// The single, append-only session event type. New cases are added per delivery step.
type SessionEvent =
    /// This log's first process found nothing in it: the session is beginning. Its pair is
    /// `SessionResumed`, and exactly one of the two is written at every boot.
    | SessionStarted of SessionStarted
    // Control/presence facts appended by the Session on connect/disconnect (Step 03).
    | PeerJoined of PeerJoined
    | PeerLeft of PeerLeft
    | PersonArrived of PersonArrived
    // A message consumed off the queue: the body snapshotted at drain time by the Session.
    // Immutable — later edits never touch it. Drafts themselves are ephemeral WIP
    // in the synced state and are never durable facts (only their send is).
    | MessageSent of MessageSent
    // What the session decided something should be called (Plan 25). Appended by the Session
    // when it asks a model for a few words, whether or not the answer changed
    // anything — a pass that considered a subject and kept the name it had is the fact that
    // stops the next pass asking the same question of the same material.
    | SessionNamed of SessionNamed
    // Agent turn lifecycle (Step 08): the agent's response is represented entirely as
    // events — streamed deltas project as a Streaming conversation item; completion or
    // failure flips it. Appended only by the Session.
    | AgentTurnStarted of AgentTurnStarted
    | AgentContextBuilt of AgentContextBuilt
    | AgentMessageStarted of AgentMessageStarted
    | AgentMessageDelta of AgentMessageDelta
    | AgentThought of AgentThought
    // The runner summarised its own working context in the middle of a turn. A note in the
    // timeline, because it explains a turn that lost a detail.
    | AgentContextCompacted of AgentContextCompacted
    // The window that the runner held the turn's model to: what the budget of the
    // conversation follows (`Compaction.windowOf`).
    | AgentWindowReported of AgentWindowReported
    | AgentMessageCompleted of AgentMessageCompleted
    | AgentTurnFailed of AgentTurnFailed
    // An explicit interrupt (Phase 3, Step 17): the turn's terminal event when a peer
    // cancels it. The partial response streamed so far is kept.
    | AgentTurnInterrupted of AgentTurnInterrupted
    // Plan mode: the agent's own switch between planning and changing things. It outlives a
    // turn, so a plan discussed over several turns stays a plan until the agent leaves it.
    | PlanningChanged of PlanningChanged
    // The agent's task list: one batch of operations it made, applied whole (`TaskList`).
    // Appended only as the agent.
    | TasksChanged of Tasks.TasksChanged
    // Environment lifecycle (Step 12): environments start lazily — a need is identified
    // (usually by the agent), then the Session starts one through its scoped
    // capability. Every transition is a durable fact.
    | EnvironmentNeedIdentified of EnvironmentNeedIdentified
    | EnvironmentStartRequested of EnvironmentStartRequested
    | EnvironmentStarted of EnvironmentStarted
    | EnvironmentStartFailed of EnvironmentStartFailed
    | EnvironmentStopRequested of EnvironmentStopRequested
    | EnvironmentStopped of EnvironmentStopped
    // Command lifecycle, retired. Nothing appends these any more: agent commands became
    // terminal blocks, whose output belongs in the transcript sidecar rather than in the
    // log a second time (`Environment.fs`, `Transcript.fs`). The cases stay because a
    // persisted log written before that change still contains them — deleting them would
    // make an existing session unreadable, not tidy the union.
    | CommandRequested of CommandRequested
    | CommandStarted of CommandStarted
    | CommandOutputReceived of CommandOutputReceived
    | CommandCompleted of CommandCompleted
    // Terminals (Plan 13): durable FACTS about a terminal — never its raw output, which
    // lives in the per-terminal transcript sidecar (`Transcript.fs`). A terminal that
    // printed a gigabyte adds four events here, not a gigabyte, so the log every client
    // folds stays the size of what happened rather than the size of what was printed.
    // The block events bracket the transcript range they produced (`FromSeq`/`ToSeq`),
    // which is how "who ran this, and which bytes are its output" is answerable from the
    // log and the transcript together.
    | TerminalOpened of TerminalOpened
    | TerminalClosed of TerminalClosed
    | TerminalLeaseTaken of TerminalLeaseTaken
    | TerminalLeaseReleased of TerminalLeaseReleased
    | TerminalBlockStarted of TerminalBlockStarted
    | TerminalBlockCompleted of TerminalBlockCompleted
    | TerminalBlockInterrupted of TerminalBlockInterrupted
    | TerminalCommandRejected of TerminalCommandRejected
    | TerminalIntegrationLost of TerminalIntegrationLost
    | TerminalIntegrationRestored of TerminalIntegrationRestored
    | TerminalMarkedLate of TerminalMarkedLate
    | TerminalTranscriptTruncated of TerminalTranscriptTruncated
    // Repos (Plan 14): durable facts about the session's repos directory — who brought
    // which repo in, removed it, or moved its checkout to another branch. The agent's
    // verbs and the settings panel are two interfaces over one function, and these
    // events are that function's record; they also project into the conversation
    // timeline (each carries the Process-minted MessageId its timeline note folds
    // under), so humans and the agent's context both see the history.
    | RepoAdded of RepoAdded
    | RepoCloned of RepoCloned
    | RepoCloneFailed of RepoCloneFailed
    | RepoRemoved of RepoRemoved
    | RepoBranchSwitched of RepoBranchSwitched
    // Named WorkSandboxes (Plan 15, stage 2). A session used to have exactly one
    // environment, whose lifecycle is the `Environment*` events above — those stay, and
    // stay the record of what the SANDBOX did. These record what a PARTY asked for: an
    // act, attributed, with its own MessageId so it reads in the timeline beside the repo
    // notes it is a sibling of.
    // A sandbox coming up, and the two ways that ends. `Starting` opens a RUNNING act the
    // moment the work begins; `Started` / `StartFailed` resolve that same act in place, keyed
    // by a shared MessageId — which is what makes a slow act (a sandbox coming up) a task with
    // a running state, rather than a fact that only appears once it is already over.
    | WorkSandboxStarting of WorkSandboxStarting
    | WorkSandboxStarted of WorkSandboxStarted
    | WorkSandboxStartFailed of WorkSandboxStartFailed
    | SandboxSetupQueued of SandboxSetupQueued
    // A push from a block spent somebody's credential: the end of the chain from a person's
    // message to a request at github.com, and the one hop nothing above records.
    | GitCredentialSpent of GitCredentialSpent
    | WorkSandboxStopped of WorkSandboxStopped
    // An entry: a command that a program on the host runs in a sandbox, through the door of
    // the session. The start and the end are durable, as a terminal's are. The bytes of the
    // command are not recorded.
    | SandboxEntered of SandboxEntered
    | SandboxLeft of SandboxLeft
    // A way into a sandbox that a deployment offers through the door of the session: the
    // address that a person uses, which only the deployment knows. Durable, so each page
    // shows the same address. A session that starts withdraws each way that its log holds.
    | SandboxWayOffered of SandboxWayOffered
    | SandboxWayWithdrawn of SandboxWayWithdrawn
    // A declaration that did NOT become a sandbox (Plan 27). The sibling above announces the
    // starts; until this, only the starts were announced — so a file with a typo in it read
    // on the timeline exactly like a file nobody had written.
    | RepoConfigRefused of RepoConfigRefused
    // A declaration that WAS honoured, and that an analyzer has something to say about
    // (`ConfigAnalysis`): legal, and almost certainly not what its author meant.
    | RepoConfigWarned of RepoConfigWarned
    // A declaration that changed under a sandbox that runs. Not a refusal: the sandbox is up
    // on what it started from, and a stop and a start apply the file.
    | RepoSandboxOutdated of RepoSandboxOutdated
    // What a repo's file asks for, said when it CHANGES. A capability set is authored by
    // whoever can push to the checkout, so a `uses:` line added in a pull request takes
    // effect the next time anybody touches a repo — and did so silently.
    | RepoCapabilitiesChanged of RepoCapabilitiesChanged
    // The skills that a checkout holds, said when the list CHANGES. The session reads the
    // list from the checkout before each turn, so a process in a sandbox can change it. This
    // record is how a person sees that it did.
    | RepoSkillsChanged of RepoSkillsChanged
    | RepoHeadMoved of RepoHeadMoved
    // A person said yes to it. RETIRED (consent is trust now, below): the case stays so a log
    // written before then still loads.
    | RepoCapabilitiesApproved of RepoCapabilitiesApproved
    // A repo's sandboxes wait for somebody here to trust it with their GitHub, and somebody
    // does. Trust is the person's own record; that this session runs the repo on it is here.
    | RepoTrustAsked of RepoTrustAsked
    | RepoTrusted of RepoTrusted
    // A repo's sandboxes wait for the person they run with to be signed in here.
    | RepoAwaitsPerson of RepoAwaitsPerson
    // The shell profile (Plan 25): where a shell opened in one sandbox starts. One event
    // for set and for clear, because "what does a new terminal do" has one answer at a
    // time — a second verb would let the two disagree about which was last.
    | ShellProfileSet of ShellProfileSet
    // A file changed through `edit_file` or `write_file` (the file verbs): which file, how
    // much, and for an edit the change itself. Recorded after the write landed.
    | FileChanged of FileChanged
    // An artifact version shared into the session: what the pane can show and a message can
    // link to. One event for the share and the update, because the version number already
    // distinguishes them (`ArtifactShared`) and the bytes are immutable once written — so there
    // is no later event about this version to reconcile with this one.
    | ArtifactShared of ArtifactShared
    // Artifacts put into a named gallery, or taken out of one. Like a tab, it is a thing laid
    // out for the readers and not a thing said, so it folds into the timeline's gallery
    // state and not into the conversation the agent is fed (`Galleries`).
    | GalleryEdited of GalleryEdited
    // What the agent put in front of the people here, and took back (Plan 20). The log rather
    // than the sync doc, because this is a thing that HAPPENED and the log is what every
    // client already folds: a tab opened before somebody arrived is in their strip when they
    // do, for the same reason a message sent before they arrived is in their chat.
    | TabOpened of TabOpened
    | TabClosed of TabClosed
    // Somebody answered a surface the agent showed, by pressing its button. A turn is owed
    // for it (`AgentWake`): the agent asked, and this is the reply.
    | SurfaceActionTaken of Surfaces.SurfaceActionTaken
    // Somebody took a surface down without answering it. Owed a turn like an answer.
    | SurfaceDismissed of Surfaces.SurfaceDismissed
    // The agent asked the person whose turn it was to let this session use their own
    // connection while they are away, and how that ended: allowed (seen on the Manager's
    // status stream) or dismissed by them. The settlement owes the agent a turn.
    | OfflineAccessAsked of Away.OfflineAccessAsked
    | OfflineAccessSettled of Away.OfflineAccessSettled
    // The approval gate's refusal (Plan 15, stage 3). Only the refusal: an approval is
    // recorded on the event of the command it released.
    | CommandRefused of CommandRefused
    // Its sibling: released, run, and failed — recorded only for an author that has no tool
    // result to read the failure from.
    | GatedCommandFailed of GatedCommandFailed
    // Tool use (Plan 16, part C): every call the agent makes, recorded. Two events rather
    // than one, and for the same reason a block has two — a call that takes four minutes
    // must hold its place in the chat WHILE it is the only thing happening, so the start
    // anchors it and the finish moves what it says without touching where it sits.
    //
    // These fold into the TIMELINE and deliberately not into `ConversationProjection`: the
    // agent made the call and already has the result in its own transcript, so feeding it
    // back would double-feed the model. That is the same rule terminals follow, and the
    // opposite of the one repos follow — the question is not "did the agent do it" but
    // "does a future turn need to be told?".
    | ToolUseStarted of ToolUseStarted
    | ToolUseFinished of ToolUseFinished
    // The MCP servers this session was given (Plan 17). With no attach step there is no
    // human act to record — but the SESSION still gains and loses whole namespaces of
    // tools while it runs, and a turn that suddenly has four serial tools it did not have
    // before needs to know why. So the question part C asked applies: not "did the agent
    // do it" but "does a future turn need to be told?".
    | McpServerAvailable of McpServerNoted
    // The session process started over a log a previous one wrote: the session was away, and
    // for how long. Written first thing at boot by the process itself.
    | SessionResumed of SessionResumed
    // The session wrote an account of the older part of the conversation, to send to each
    // turn in place of that part (`Compaction`). A start, and the two ways that it ends.
    | ConversationCompactionStarted of ConversationCompactionStarted
    | ConversationCompacted of ConversationCompacted
    | ConversationCompactionFailed of ConversationCompactionFailed
    | McpServerUnavailable of McpServerNoted
    // Watched pull requests: durable facts about PRs this session keeps an eye on. The
    // watch is an attributed act like a repo add; a transition is the session observing
    // on the watcher's behalf (envelope actor System, watcher on the payload). The
    // watch's Initial snapshot plus the recorded transitions ARE the detection baseline
    // (`PrWatches.fs`), which is what keeps a restart from re-announcing old news.
    | PrWatched of PrWatched
    | PrUnwatched of PrUnwatched
    /// A pull request somebody here opened — an attributed act, like a watch.
    | PrCreated of PrCreated
    | PrTransitioned of PrTransitioned
    | PrWatchReadability of PrWatchReadability



















and CommandRequested =
    { CommandId : CommandId
      Executable : string
      Arguments : string list }

and CommandStarted =
    { CommandId : CommandId }

and CommandOutputReceived =
    { CommandId : CommandId
      Stream : OutputStream
      Text : string }

and CommandCompleted =
    { CommandId : CommandId
      Result : CommandResult }





















