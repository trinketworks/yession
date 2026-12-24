namespace Yession.Domain.Chat

open System
open Yession.Domain

/// What a text costs a model to read, as an ESTIMATE in tokens.
///
/// A count needs the provider's tokenizer: a request for each text, and a different answer for
/// each model. What reads this number decides when a conversation is too long for a turn. That
/// decision must have one answer on every replica, and in a test with no network. So the
/// estimate is arithmetic: four characters to a token, rounded up. Prose in English costs a
/// little less than that and code a little more, and a budget that reads this number keeps
/// room for the difference.
module TokenEstimate =

    [<Literal>]
    let CharsPerToken = 4

    /// The estimate for a text of this many characters.
    let ofLength (chars: int) : int = (chars + CharsPerToken - 1) / CharsPerToken

    let ofText (text: string) : int = ofLength text.Length

/// The conversation as the AGENT reads it: which items a turn is told, and each one as the
/// line it is told in.
///
/// It is here and not in the prompt that prints it, because the prompt is not its only
/// reader. The session measures what a turn reads (`tokens`), and a measure of a different
/// rendering is a number about a text that no model was sent.
module AgentReading =

    /// A person by the name everybody here sees them under, so "@swift-heron" in a message
    /// names someone the agent can find in the transcript; the id only for somebody the log
    /// never named. Never the agent's own name: a person who joined under it would otherwise
    /// put lines in the transcript the model reads as its own.
    let label (people: Attribution.State) (author: ActorRef) : string =
        let agent = Addressed.agentName
        match Attribution.nameOf people author, author with
        | Some name, _ when not (name.Trim().Equals (agent, StringComparison.OrdinalIgnoreCase)) -> name
        | _, ActorRef.Agent -> agent
        | _, UserRef u -> UserId.value u
        | _, PeerRef p -> PeerId.value p
        | _, ActorRef.Session -> "session-process"
        | _, ActorRef.System -> "system"
        | _, ActorRef.Configured repo -> RepoRef.value repo

    /// Whether a turn is told this item: each item that is complete, and each act that is
    /// still under way.
    ///
    /// An act under way is in because the agent acts on it. A repo's sandbox takes some time to
    /// start. Without its line, an agent asked for work in that sandbox saw no sandbox at all.
    /// It ran its commands in the default sandbox, which does not have the toolchain of the
    /// repo. A message that is still streaming stays out: its words are not final.
    ///
    /// A stop stays out too. It is the process's account of how a turn ended, filed under the
    /// agent's name because it is the agent's turn. Read back under that name it would be the
    /// agent saying "interrupted by ada": words nobody said.
    ///
    /// The notes of a compaction stay out as well. What a compaction did is told to a turn as
    /// the account itself (`AgentConversation.Earlier`), and a line that says an account was
    /// written adds nothing to it.
    let reads (item: ConversationItem) : bool =
        let ofCompaction (act: Act) =
            match act with
            | Act.ConversationCompacting _
            | Act.ConversationCompacted _
            | Act.ConversationCompactionFailed _ -> true
            | _ -> false
        match item.Status, item.Content with
        | _, ItemContent.Stopped _ -> false
        | _, ItemContent.Act act when ofCompaction act -> false
        // A request to the session was not said to the agent (`CompactionRequest`).
        | _, ItemContent.Message body when ConversationItem.personal item && Option.isSome (CompactionRequest.ofBody body) -> false
        | Complete, (ItemContent.Message _ | ItemContent.Act _) -> true
        | Running, ItemContent.Act _ -> true
        | Running, ItemContent.Message _
        | Streaming, _
        | Failed, _ -> false

    /// One item as its line. `said`, never `Body`: an act note's body is its headline, and a
    /// transcript built from headlines would tell the agent a sandbox started without telling
    /// it whose credential went in.
    let line (people: Attribution.State) (item: ConversationItem) : string =
        let said = sprintf "%s: %s" (label people item.Author) (ConversationItem.said item)
        match item.Status with
        | Running -> said + " (still under way)"
        | Complete
        | Streaming
        | Failed -> said

    /// The lines a turn is told, oldest first.
    let lines (people: Attribution.State) (items: ConversationItem list) : string list =
        items |> List.filter reads |> List.map (line people)

    /// What those lines cost the turn (`TokenEstimate`), each with the line break that ends it.
    let tokens (people: Attribution.State) (items: ConversationItem list) : int =
        lines people items |> List.sumBy (fun said -> said.Length + 1) |> TokenEstimate.ofLength
