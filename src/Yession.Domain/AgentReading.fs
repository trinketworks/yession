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
        | Complete, (ItemContent.Message _ | ItemContent.Act _) -> true
        | Running, ItemContent.Act _ -> true
        | Running, ItemContent.Message _
        | Streaming, _
        | Failed, _ -> false

    /// One item, WHOLE, as its line. `said`, never `Body`: an act note's body is its headline,
    /// and a transcript built from headlines would tell the agent a sandbox started without
    /// telling it whose credential went in.
    ///
    /// A watched thing that changed is a line of the SESSION, which says whose watch saw it. On
    /// a screen it stands under that person, because it is their news. A model takes the name
    /// at the start of a line for the one who speaks: an account quoted "PR octo/hello#1
    /// merged" as the latest message of a person who had said no such thing.
    let whole (people: Attribution.State) (item: ConversationItem) : string =
        let watcher =
            match item.Content with
            | ItemContent.Act act -> Act.noticedFor act
            | ItemContent.Message _
            | ItemContent.Stopped _ -> None
        let said =
            match watcher with
            | Some person ->
                sprintf
                    "%s: %s (watched for %s)"
                    (label people ActorRef.Session)
                    (ConversationItem.said item)
                    (label people (Principal.toActor person))
            | None -> sprintf "%s: %s" (label people item.Author) (ConversationItem.said item)
        match item.Status with
        | Running -> said + " (still under way)"
        | Complete
        | Streaming
        | Failed -> said

    /// The most characters of ONE item that a turn is sent: about 2,000 tokens. A pasted log
    /// or a very long answer is sent again at every turn while it is in the conversation, and
    /// no compaction cuts inside an exchange, so one such item could be most of the budget.
    [<Literal>]
    let ItemChars = 8000

    /// The most characters of a REPLY of the agent that a turn is sent beside an account: about
    /// 300 tokens. The reply is there so that what a person said next can be understood ("1",
    /// "build it"), and the account already covers what the work came to.
    [<Literal>]
    let ReplyChars = 1200

    /// One item in no more than `most` characters and a mark: whole, unless it is longer. Then
    /// its start and its end are sent, on each side of a mark that says how much is left out
    /// and how to read it. The start says what the item is and the end says where it came
    /// to, and the record still has all of it (`ConversationRecord`).
    ///
    /// The mark names the item by its place in the log, which is the item's own and so is the
    /// same in every turn.
    ///
    /// Whole too where the mark is longer than what it would stand in place of.
    let private within (most: int) (people: Attribution.State) (item: ConversationItem) : string =
        let said = whole people item
        if said.Length <= most then said
        else
            let start = most * 3 / 4
            let finish = most - start
            let cut =
                String.concat
                    "\n"
                    [ said.Substring (0, start)
                      sprintf
                          "[%d characters of this item are left out here. To read the whole item, use %s with item = %d.]"
                          (said.Length - most)
                          Yession.Domain.Tools.SessionTool.ReadConversation
                          (EventOffset.value item.Offset)
                      said.Substring (said.Length - finish) ]
            if cut.Length < said.Length then cut else said

    /// One item as the line a turn is SENT.
    let line (people: Attribution.State) (item: ConversationItem) : string = within ItemChars people item

    /// A reply of the agent as the line a turn is sent beside an account.
    let reply (people: Attribution.State) (item: ConversationItem) : string = within ReplyChars people item

    /// What lines cost a turn (`TokenEstimate`), each with the line break that ends it.
    let cost (lines: string list) : int =
        lines |> List.sumBy (fun said -> said.Length + 1) |> TokenEstimate.ofLength

    /// The lines a turn is told, oldest first.
    let lines (people: Attribution.State) (items: ConversationItem list) : string list =
        items |> List.filter reads |> List.map (line people)

    /// What those lines cost the turn.
    let tokens (people: Attribution.State) (items: ConversationItem list) : int = lines people items |> cost

/// What the agent asks of the RECORD of the conversation (`read_conversation`): its items word
/// for word, as the log has them. A turn is sent an account in place of the older ones
/// (`Compaction`), and an account loses detail. The record is where the detail still is.
[<RequireQualifiedAccess>]
type ConversationQuery =
    /// The newest items that fit in one answer. `search` is words to find: only the items
    /// that hold them are answered, and case does not matter. `before` is a place in the
    /// log, which an earlier answer gave: only the items before it are answered.
    | Items of search: string option * before: int64 option
    /// One item, whole, by its place in the log. An item longer than one answer comes in
    /// parts, and `part` says which, from 1.
    | Item of place: int64 * part: int

module ConversationRecord =

    /// The most characters that one answer holds: about 6,000 tokens. An answer is read by a
    /// turn that is at work, so it must not be the conversation again.
    [<Literal>]
    let AnswerChars = 24000

    let private placeOf (item: ConversationItem) : int64 = EventOffset.value item.Offset

    /// One item as a list of items answers it: its place in the log, and then its line,
    /// whole. The place is the item's own, so it is the same in every answer, and it is what
    /// the next question names.
    ///
    /// An item longer than a whole answer is cut, and says how to read all of it.
    let private entry (people: Attribution.State) (item: ConversationItem) : string =
        let said = sprintf "#%d %s" (placeOf item) (AgentReading.whole people item)
        if said.Length <= AnswerChars then said
        else
            sprintf
                "%s\n[This item goes on for %d more characters. To read all of it, ask with item = %d.]"
                (said.Substring (0, AnswerChars))
                (said.Length - AnswerChars)
                (placeOf item)

    let private items
        (people: Attribution.State)
        (readable: ConversationItem list)
        (search: string option)
        (before: int64 option)
        : string =
        let inReach =
            readable
            |> List.filter (fun item ->
                match before with
                | Some place -> placeOf item < place
                | None -> true)
        let wanted =
            match search with
            | Some words ->
                inReach
                |> List.filter (fun item ->
                    (AgentReading.whole people item).IndexOf (words, StringComparison.OrdinalIgnoreCase) >= 0)
            | None -> inReach
        // Newest first while it is decided what fits. The newest item is always answered.
        let rec fit (room: int) (taken: (ConversationItem * string) list) (rest: ConversationItem list) =
            match rest with
            | [] -> taken, []
            | item :: older ->
                let said = entry people item
                if List.isEmpty taken || said.Length + 1 <= room then fit (room - said.Length - 1) ((item, said) :: taken) older
                else taken, rest
        let answered, earlier = fit AnswerChars [] (List.rev wanted)
        let reach =
            match before with
            | Some place -> sprintf " before #%d" place
            | None -> ""
        match answered, search with
        | [], Some words -> sprintf "No item of the conversation%s holds \"%s\"." reach words
        | [], None -> sprintf "The conversation has no item%s." reach
        | (oldest, _) :: _, _ ->
            let heading =
                match search with
                | Some words -> sprintf "The items of the conversation%s that hold \"%s\", word for word, oldest first." reach words
                | None -> sprintf "The items of the conversation%s, word for word, oldest first." reach
            let goOn =
                match earlier with
                | [] -> []
                | _ ->
                    [ sprintf
                          "%d earlier items are not shown. To read them, ask again with before = %d."
                          (List.length earlier)
                          (placeOf oldest) ]
            String.concat
                "\n"
                ([ heading; "The number before each item is its place in the record." ]
                 @ goOn
                 @ (answered |> List.map snd))

    let private item (people: Attribution.State) (readable: ConversationItem list) (place: int64) (part: int) : string =
        match readable |> List.tryFind (fun candidate -> placeOf candidate = place) with
        | None -> sprintf "The conversation has no item #%d." place
        | Some found ->
            let said = AgentReading.whole people found
            let parts = max 1 ((said.Length + AnswerChars - 1) / AnswerChars)
            if part < 1 || part > parts then
                sprintf "Item #%d has %d %s. There is no part %d." place parts (if parts = 1 then "part" else "parts") part
            else
                let from = (part - 1) * AnswerChars
                let text = said.Substring (from, min AnswerChars (said.Length - from))
                if parts = 1 then sprintf "Item #%d, whole:\n%s" place text
                elif part < parts then
                    sprintf "Item #%d, part %d of %d. To read the next part, ask again with part = %d.\n%s" place part parts (part + 1) text
                else sprintf "Item #%d, part %d of %d, the last.\n%s" place part parts text

    /// The answer to a question, as the text the agent reads. `conversation` is the whole
    /// conversation, oldest first.
    ///
    /// Only what a turn can be told is here (`AgentReading.reads`): the record is the
    /// conversation in full, not a second view with more in it. A list of items answers the
    /// newest that fit, oldest first, and says where to go on when there are more.
    let read (people: Attribution.State) (conversation: ConversationItem list) (query: ConversationQuery) : string =
        let readable = conversation |> List.filter AgentReading.reads
        match query with
        | ConversationQuery.Items (search, before) -> items people readable search before
        | ConversationQuery.Item (place, part) -> item people readable place part
