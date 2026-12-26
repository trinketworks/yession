namespace Yession.Domain.Chat

open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Repos
open Yession.Domain.Sandboxes
open Yession.Domain.Files
open Yession.Domain.Artifacts
open Yession.Domain.Content
open Yession.Domain.Terminals
open Yession.Domain.Tools
open Yession.Domain.Prs
open Yession.Domain.Watching

/// Something a party DID on the timeline, as the FACTS of it — the event's own record, and
/// not a sentence made from one.
///
/// The fold used to build the sentence: it matched the event, `sprintf`'d a headline and a
/// detail, and stored those strings on the item. Two readers then read the strings — the
/// agent's prompt, which wants prose, and the screen, which wanted the parts and had to be
/// handed them separately (`SandboxStarted`, a per-act escape hatch on the item) whenever it
/// wanted to lay one out rather than print it. A string is the one shape that has already
/// decided how it will be read.
///
/// So an act carries its event, and the two readers are two functions over it: `phrase` and
/// `particulars` say it (the words live beside each event, in its facts file — `Act` only
/// dispatches), and the screen matches the case it knows how to arrange and phrases the
/// rest. Both fold from the same facts; neither parses the other. And the sentence stays
/// available to a person on the screen too — behind a disclosure, as what the agent was
/// told — which is the promise this shape keeps: the human can always see what the agent
/// read, and is not made to read it by default.
///
/// One case per event that is an act. Adding one is adding a case here, a `phrase` beside
/// the event, and a fold arm — and the compiler names every reader that has an opinion.
[<RequireQualifiedAccess>]
type Act =
    | RepoAdded of RepoAdded
    | RepoCloned of RepoCloned
    | RepoCloneFailed of RepoCloneFailed
    | RepoRemoved of RepoRemoved
    | RepoBranchSwitched of RepoBranchSwitched
    | RepoCapabilitiesChanged of RepoCapabilitiesChanged
    | RepoSkillsChanged of RepoSkillsChanged
    | RepoCapabilitiesApproved of RepoCapabilitiesApproved
    | RepoTrustAsked of RepoTrustAsked
    | RepoTrusted of RepoTrusted
    | RepoAwaitsPerson of RepoAwaitsPerson
    | RepoConfigRefused of RepoConfigRefused
    | RepoConfigWarned of RepoConfigWarned
    | RepoSandboxOutdated of RepoSandboxOutdated
    | SandboxStarting of WorkSandboxStarting
    | SandboxStarted of WorkSandboxStarted
    | SandboxStartFailed of WorkSandboxStartFailed
    | SandboxStopped of WorkSandboxStopped
    | SandboxSetupQueued of SandboxSetupQueued
    | ShellProfileSet of ShellProfileSet
    | FileChanged of FileChanged
    | ArtifactShared of ArtifactShared
    | SurfaceActionTaken of Surfaces.SurfaceActionTaken
    | SurfaceDismissed of Surfaces.SurfaceDismissed
    | OfflineAccessAsked of Away.OfflineAccessAsked
    | OfflineAccessSettled of Away.OfflineAccessSettled
    | CommandRefused of CommandRefused
    | GatedCommandFailed of GatedCommandFailed
    | CredentialSpent of GitCredentialSpent
    | McpServerAvailable of McpServerNoted
    | McpServerUnavailable of McpServerNoted
    | PrWatched of PrWatched
    | PrUnwatched of PrUnwatched
    | PrCreated of PrCreated
    | PrTransitioned of PrTransitioned
    /// The runner summarised its own working context in the middle of a turn.
    | ContextCompacted of AgentContextCompacted
    /// The session writes an account of the older part of the conversation for the agent, and
    /// the two ways that ends (`Compaction`).
    | ConversationCompacting of ConversationCompactionStarted
    | ConversationCompacted of ConversationCompacted
    | ConversationCompactionFailed of ConversationCompactionFailed
    /// Any act that reports a watched thing changing (`WatchChanged`), noticed well after it
    /// happened at the source. A wrapper rather than a field on every act, because lateness
    /// is not any one act's fact: it is how far the session's own record trails the world,
    /// and every kind of watch has it the same way. Everything below reads through it to
    /// the act inside, and only the headline adds the words.
    | Noticed of late: System.TimeSpan * Act
    /// The session came back after a stretch with nothing running. With when it came back,
    /// which is half of the gap it states and lives on the envelope rather than the record.
    | SessionResumed of SessionResumed * at: System.DateTimeOffset
    /// The session began: the first process over an empty log. With when, for the same
    /// reason its pair carries it — the envelope holds the moment, the record does not.
    | SessionStarted of SessionStarted * at: System.DateTimeOffset

module Act =

    /// What was done, without who it was done for — the headline's first half. Dispatch
    /// only — the words are beside each event.
    let rec deed (act: Act) : Phrase =
        match act with
        | Act.Noticed (_, inner) -> deed inner
        | Act.RepoAdded r -> RepoAdded.phrase r
        | Act.RepoCloned r -> RepoCloned.phrase r
        | Act.RepoCloneFailed r -> RepoCloneFailed.phrase r
        | Act.RepoRemoved r -> RepoRemoved.phrase r
        | Act.RepoBranchSwitched r -> RepoBranchSwitched.phrase r
        | Act.RepoCapabilitiesChanged c -> RepoCapabilitiesChanged.phrase c
        | Act.RepoSkillsChanged c -> RepoSkillsChanged.phrase c
        | Act.RepoCapabilitiesApproved a -> RepoCapabilitiesApproved.phrase a
        | Act.RepoTrustAsked a -> RepoTrustAsked.phrase a
        | Act.RepoTrusted t -> RepoTrusted.phrase t
        | Act.RepoAwaitsPerson a -> RepoAwaitsPerson.phrase a
        | Act.RepoConfigRefused r -> RepoConfigRefused.phrase r
        | Act.RepoConfigWarned w -> RepoConfigWarned.phrase w
        | Act.RepoSandboxOutdated o -> RepoSandboxOutdated.phrase o
        | Act.SandboxStarting s -> WorkSandboxStarting.phrase s
        | Act.SandboxStarted s -> WorkSandboxStarted.phrase s
        | Act.SandboxStartFailed s -> WorkSandboxStartFailed.phrase s
        | Act.SandboxStopped s -> WorkSandboxStopped.phrase s
        | Act.SandboxSetupQueued q -> SandboxSetupQueued.phrase q
        | Act.ShellProfileSet p -> ShellProfileSet.phrase p
        | Act.FileChanged f -> FileChanged.phrase f
        | Act.ArtifactShared a -> ArtifactShared.phrase a
        | Act.SurfaceActionTaken a -> Surfaces.SurfaceActionTaken.phrase a
        | Act.SurfaceDismissed d -> Surfaces.SurfaceDismissed.phrase d
        | Act.OfflineAccessAsked a -> Away.OfflineAccessAsked.phrase a
        | Act.OfflineAccessSettled s -> Away.OfflineAccessSettled.phrase s
        | Act.CommandRefused c -> CommandRefused.phrase c
        | Act.GatedCommandFailed c -> GatedCommandFailed.phrase c
        | Act.CredentialSpent g -> GitCredentialSpent.deed g
        | Act.McpServerAvailable m -> McpServerNoted.available m
        | Act.McpServerUnavailable m -> McpServerNoted.unavailable m
        | Act.PrWatched p -> PrWatched.phrase p
        | Act.PrUnwatched p -> PrUnwatched.phrase p
        | Act.PrCreated p -> PrCreated.phrase p
        | Act.PrTransitioned p -> PrTransitioned.phrase p
        | Act.ContextCompacted _ -> AgentContextCompacted.phrase
        | Act.ConversationCompacting _ -> ConversationCompactionStarted.phrase
        | Act.ConversationCompacted _ -> ConversationCompacted.phrase
        | Act.ConversationCompactionFailed _ -> ConversationCompactionFailed.phrase
        | Act.SessionResumed (r, at) -> SessionResumed.phrase at r
        | Act.SessionStarted _ -> SessionStarted.phrase

    /// Who the act was done for, when that is not its author: " for Ada" after the deed —
    /// the person behind the agent or a repo's file, or whose credential a push spent. Empty
    /// when the author acted for themselves. Its own clause, so a narrow screen can put it
    /// on a line of its own.
    let rec forWhom (act: Act) : Phrase =
        let person (principal: Principal option) =
            match principal with
            | Some p -> [ Segment.Text " for "; Segment.Ref (EntityRef.Actor (Principal.toActor p)) ]
            | None -> []
        match act with
        | Act.Noticed (_, inner) -> forWhom inner
        | Act.SandboxStarting s -> person s.OnBehalfOf
        | Act.SandboxStarted s -> person s.OnBehalfOf
        | Act.SandboxStartFailed s -> person s.OnBehalfOf
        | Act.ShellProfileSet p -> person p.OnBehalfOf
        | Act.CredentialSpent g -> GitCredentialSpent.forWhom g
        | Act.RepoAdded _
        | Act.RepoCloned _
        | Act.RepoCloneFailed _
        | Act.RepoRemoved _
        | Act.RepoBranchSwitched _
        | Act.RepoCapabilitiesChanged _
        | Act.RepoSkillsChanged _
        | Act.RepoCapabilitiesApproved _
        | Act.RepoTrustAsked _
        | Act.RepoTrusted _
        | Act.RepoAwaitsPerson _
        | Act.RepoConfigRefused _
        | Act.RepoConfigWarned _
        | Act.RepoSandboxOutdated _
        | Act.SandboxStopped _
        | Act.SandboxSetupQueued _
        | Act.FileChanged _
        | Act.ArtifactShared _
        | Act.SurfaceActionTaken _
        | Act.SurfaceDismissed _
        | Act.OfflineAccessAsked _
        | Act.OfflineAccessSettled _
        | Act.CommandRefused _
        | Act.GatedCommandFailed _
        | Act.McpServerAvailable _
        | Act.McpServerUnavailable _
        | Act.PrWatched _
        | Act.PrUnwatched _
        | Act.PrCreated _
        | Act.PrTransitioned _
        | Act.ContextCompacted _
        | Act.ConversationCompacting _
        | Act.ConversationCompacted _
        | Act.ConversationCompactionFailed _
        | Act.SessionResumed _
        | Act.SessionStarted _ -> []

    /// The person `forWhom` names, when it names one — for a reader that has to know WHO,
    /// not how to say it.
    let rec onBehalfOf (act: Act) : Principal option =
        match act with
        | Act.Noticed (_, inner) -> onBehalfOf inner
        | Act.SandboxStarting s -> s.OnBehalfOf
        | Act.SandboxStarted s -> s.OnBehalfOf
        | Act.SandboxStartFailed s -> s.OnBehalfOf
        | Act.ShellProfileSet p -> p.OnBehalfOf
        | Act.CredentialSpent g -> CredentialFor.person g.Owner
        | _ -> None

    /// The person whose WATCH noticed this, when the act is a watched thing that changed.
    ///
    /// Nobody in the session did such an act, and the log records it as `ActorRef.System`. The
    /// conversation files it under this person, because it is their news. So a reader that
    /// takes an author for the one who acted or spoke has to ask this first
    /// (`AgentReading.whole`).
    let rec noticedFor (act: Act) : Principal option =
        match act with
        | Act.Noticed (_, inner) -> noticedFor inner
        | Act.PrTransitioned p -> Some p.Watcher
        | _ -> None

    /// The headline: the one sentence a reader lands on — the deed, then who it was for.
    ///
    /// A change noticed late says so at the end of it, so the sentence a reader lands on —
    /// the screen's and the agent's alike — carries when it happened as well as that it did.
    let phrase (act: Act) : Phrase =
        match act with
        | Act.Noticed (late, inner) -> deed inner @ forWhom inner @ Lateness.phrase late
        | _ -> deed act @ forWhom act

    /// What the headline holds back, one phrase per fact. Empty is an act that is already
    /// one clause — most are: "removed repo octo/hello" has no second half to withhold, and
    /// inventing one would pad every short line into looking like a long one.
    let rec particulars (act: Act) : Phrase list =
        match act with
        | Act.Noticed (_, inner) -> particulars inner
        | Act.RepoAdded r -> RepoAdded.particulars r
        | Act.RepoCloned r -> RepoCloned.particulars r
        | Act.RepoCloneFailed r -> RepoCloneFailed.particulars r
        | Act.RepoCapabilitiesChanged c -> RepoCapabilitiesChanged.particulars c
        | Act.RepoSkillsChanged c -> RepoSkillsChanged.particulars c
        | Act.RepoConfigRefused r -> RepoConfigRefused.particulars r
        | Act.RepoConfigWarned w -> RepoConfigWarned.particulars w
        | Act.RepoSandboxOutdated o -> RepoSandboxOutdated.particulars o
        | Act.SandboxStarting s -> WorkSandboxStarting.particulars s
        | Act.SandboxStarted s -> WorkSandboxStarted.particulars s
        | Act.SandboxStartFailed s -> WorkSandboxStartFailed.particulars s
        | Act.SandboxSetupQueued q -> SandboxSetupQueued.particulars q
        | Act.CommandRefused c -> CommandRefused.particulars c
        | Act.GatedCommandFailed c -> GatedCommandFailed.particulars c
        | Act.PrWatched p -> PrWatched.particulars p
        | Act.PrCreated p -> PrCreated.particulars p
        | Act.CredentialSpent g -> GitCredentialSpent.particulars g
        | Act.ArtifactShared a -> ArtifactShared.particulars a
        | Act.SurfaceActionTaken a -> Surfaces.SurfaceActionTaken.particulars a
        | Act.SurfaceDismissed d -> Surfaces.SurfaceDismissed.particulars d
        | Act.OfflineAccessAsked a -> Away.OfflineAccessAsked.particulars a
        | Act.OfflineAccessSettled _ -> []
        | Act.ShellProfileSet p -> ShellProfileSet.particulars p
        | Act.ContextCompacted c -> AgentContextCompacted.particulars c
        | Act.ConversationCompacted c -> ConversationCompacted.particulars c
        | Act.ConversationCompactionFailed f -> ConversationCompactionFailed.particulars f
        | Act.ConversationCompacting _
        | Act.RepoRemoved _
        | Act.RepoBranchSwitched _
        | Act.RepoCapabilitiesApproved _
        | Act.RepoTrustAsked _
        | Act.RepoTrusted _
        | Act.RepoAwaitsPerson _
        | Act.SandboxStopped _
        // The diff is not a phrase: a screen draws it as lines, and the agent already holds
        // the texts it sent. The headline's counts are the whole of what prose says.
        | Act.FileChanged _
        | Act.McpServerAvailable _
        | Act.McpServerUnavailable _
        | Act.PrUnwatched _
        | Act.PrTransitioned _
        | Act.SessionResumed _
        | Act.SessionStarted _ -> []

    /// The whole account as ONE sentence: headline, then the particulars in parentheses,
    /// semicolon-joined. This is the composition every reader that is not a screen gets
    /// (`ConversationItem.said`), and the one a screen shows a person who asks what the
    /// agent was told — the same phrase, so the two cannot drift by a character. The seam
    /// is drawn here, once, rather than by each reader hunting for a punctuation mark.
    let sentence (act: Act) : Phrase =
        match particulars act with
        | [] -> phrase act
        | particulars ->
            let joined =
                particulars
                |> List.mapi (fun i p -> if i = 0 then p else Segment.Text "; " :: p)
                |> List.concat
            phrase act @ (Segment.Text " (" :: joined) @ [ Segment.Text ")" ]

    /// How a run of work counts this act: the verb, and the noun once and many times over —
    /// "edited 1 file", "edited 3 files". A run that holds tool calls and acts together
    /// says what it holds by kind (`WorkRun.summary`), and the kind is the act's to name:
    /// a file edited and a file written are two counts, because a reader asks about them
    /// separately, while every sandbox start is one.
    let rec counted (act: Act) : string * string * string =
        match act with
        | Act.Noticed (_, inner) -> counted inner
        | Act.RepoAdded _
        | Act.RepoCloned _ -> "added", "repo", "repos"
        | Act.RepoCloneFailed _ -> "failed to clone", "repo", "repos"
        | Act.RepoRemoved _ -> "removed", "repo", "repos"
        | Act.RepoBranchSwitched _ -> "switched", "branch", "branches"
        | Act.RepoCapabilitiesChanged _ -> "changed", "repo's capabilities", "repos' capabilities"
        | Act.RepoSkillsChanged _ -> "found", "repo's skills", "repos' skills"
        | Act.RepoCapabilitiesApproved _ -> "approved", "repo's capabilities", "repos' capabilities"
        | Act.RepoTrustAsked _ -> "waited for trust", "repo", "repos"
        | Act.RepoTrusted _ -> "trusted", "repo", "repos"
        | Act.RepoAwaitsPerson _ -> "waited for somebody", "repo", "repos"
        | Act.RepoConfigRefused _ -> "refused", "repo config", "repo configs"
        | Act.RepoConfigWarned _ -> "noted", "repo config", "repo configs"
        | Act.RepoSandboxOutdated _ -> "outdated", "sandbox", "sandboxes"
        | Act.SandboxStarting _
        | Act.SandboxStarted _ -> "started", "sandbox", "sandboxes"
        | Act.SandboxStartFailed _ -> "failed to start", "sandbox", "sandboxes"
        | Act.SandboxStopped _ -> "stopped", "sandbox", "sandboxes"
        | Act.SandboxSetupQueued _ -> "queued", "setup", "setups"
        | Act.ShellProfileSet _ -> "set", "shell profile", "shell profiles"
        | Act.FileChanged { Change = FileChange.Edited _ } -> "edited", "file", "files"
        | Act.FileChanged { Change = FileChange.Written _ } -> "wrote", "file", "files"
        // Two counts off one event, like a file edited and a file written: a run that shared
        // three artifacts and a run that revised one three times are different stories, and a
        // reader asks about them separately.
        | Act.ArtifactShared a -> ArtifactShared.verb a, "artifact", "artifacts"
        | Act.SurfaceActionTaken _ -> "answered", "surface", "surfaces"
        | Act.SurfaceDismissed _ -> "dismissed", "surface", "surfaces"
        | Act.OfflineAccessAsked _ -> "asked for", "offline access", "offline access"
        | Act.OfflineAccessSettled s when s.Outcome = Away.OfflineAccessOutcome.Dismissed -> "dismissed", "offline ask", "offline asks"
        | Act.OfflineAccessSettled _ -> "allowed", "offline access", "offline access"
        | Act.CommandRefused _ -> "refused", "command", "commands"
        | Act.GatedCommandFailed _ -> "failed", "command", "commands"
        | Act.CredentialSpent _ -> "spent", "credential", "credentials"
        | Act.McpServerAvailable _ -> "shared", "server", "servers"
        | Act.McpServerUnavailable _ -> "withdrew", "server", "servers"
        | Act.PrWatched _ -> "watched", "pull request", "pull requests"
        | Act.PrUnwatched _ -> "unwatched", "pull request", "pull requests"
        | Act.PrCreated _ -> "opened", "pull request", "pull requests"
        | Act.PrTransitioned _ -> "noted", "pull request", "pull requests"
        | Act.ContextCompacted _ -> "summarised", "turn's work", "turns' work"
        | Act.ConversationCompacting _
        | Act.ConversationCompacted _ -> "summarised", "conversation", "conversations"
        | Act.ConversationCompactionFailed _ -> "failed to summarise", "conversation", "conversations"
        | Act.SessionResumed _ -> "resumed", "session", "sessions"
        | Act.SessionStarted _ -> "started", "session", "sessions"

