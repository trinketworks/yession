namespace Yession.Domain

open Yession.Domain.Content

/// What a sentence in this session can point AT, and the sentence that points.
///
/// An act on the timeline names things: the person whose credential a push went out on,
/// the repository it went to, the connection a sandbox forwards. Those used to be
/// `sprintf`'d into one string at the fold, and a string is the one shape in which a screen
/// cannot tell a name from the words around it — so the chat printed `user:ada` where every
/// other surface shows Ada's name and mark, and the "github" a sandbox forwards was a bare
/// word with nothing to say it was the same GitHub the sidebar's connection panel is about.
///
/// So a sentence is SEGMENTS: text, and references to entities. Two readers collapse it,
/// each with its own opinion — the agent's prompt into prose (`Phrase.said`), the screen
/// into text with each reference drawn as that entity is drawn everywhere else on it. The
/// fold builds neither; it says what happened and to whom, and the readers render.

/// A thing a sentence can point at. Closed and small on purpose: a case is added when a
/// family of acts needs to name that kind of thing, and every case has one prose spelling
/// (`EntityRef.said`) and one look on a screen.
[<RequireQualifiedAccess>]
type EntityRef =
    /// A party: a person, the agent, the process, the deployment, a repo's own file.
    | Actor of ActorRef
    /// A GitHub repository.
    | Repo of RepoRef
    /// An external-service connection somebody signed in to — the credential a sandbox
    /// forwards, named and never valued.
    | Connection of ConnectionName
    /// A work sandbox, scope included: the session's own `dev`, or a repo's `octo/hello:dev`.
    | Sandbox of SandboxRef
    /// A pull request, `owner/repo#12`.
    | Pr of PrRef
    /// A file under the session's content root — a thing the session can SHOW, and the first
    /// reference that leads somewhere INSIDE the session rather than out of it.
    ///
    /// A content path and not an `ArtifactRef`, because the two addresses a reader meets are
    /// both paths and only one of them is an artifact version: a fold names the pinned
    /// `artifacts/chart.png/0003-7f2a91`, a message body links the resolving
    /// `artifacts/chart.png`, and `repos/octo/hello/README.md` is the same chip the day
    /// something serves it. What each is CALLED is read back off the path (`Entity.name`).
    | Content of ContentRef
    /// An MCP server the session was given — what "shared serial tools" is about.
    | McpServer of McpServerName

module EntityRef =

    /// The ONE prose spelling of each kind of thing, for every reader that is not a screen:
    /// the agent's prompt, a digest, a log line, a test.
    ///
    /// An actor is its token (`user:ada`, `agent`), which is what the tools take and what
    /// the actor column already reads. A repo is `github:owner/repo` — the host said in
    /// prose because a screen says it with a mark, and `RepoRef.create` accepts the prefix
    /// so an agent quoting this spelling into `add_repo` is not refused by it. A
    /// connection is its name. A sandbox is `SandboxRef.render` — scope and all, because
    /// prose has no author line over it to say whose `dev` this is.
    let said (entity: EntityRef) : string =
        match entity with
        | EntityRef.Actor actor -> ActorRef.token actor
        | EntityRef.Repo repo -> "github:" + RepoRef.value repo
        | EntityRef.Connection name -> ConnectionName.value name
        | EntityRef.Sandbox sandbox -> SandboxRef.render sandbox
        // `owner/repo#12`, as the gates, queries and notes have always spelled one.
        | EntityRef.Pr pr -> PrRef.render pr
        // The `file:///` URL, which for an artifact a fold names is the PINNED version rather
        // than the name — so an agent quoting this back has said which bytes. It is the same
        // spelling a message body links to, which is what lets a link in prose and a reference
        // in a fold draw as one chip.
        | EntityRef.Content ref -> ContentRef.url ref
        // Its name, which is also the namespace its tools' wire names carry.
        | EntityRef.McpServer name -> McpServerName.value name

/// One piece of a sentence: words, the deed the words are about, or a thing they name.
[<RequireQualifiedAccess>]
type Segment =
    | Text of string
    /// What was done — "started", "ran", "shared". Its own segment so every headline's
    /// verb is drawn by one rule (`Entity.verb`), and the thing it was done to reads
    /// brighter beside it however either is styled next.
    | Verb of string
    | Ref of EntityRef

/// A sentence, as the fold hands it to its readers.
type Phrase = Segment list

module Phrase =

    /// A sentence that names nothing — the ordinary case, and how every act reads until its
    /// family is given references.
    let text (words: string) : Phrase = [ Segment.Text words ]

    /// A verb and what it was done to: "started sandbox dev", "shared serial tools".
    let deed (verb: string) (what: Phrase) : Phrase = Segment.Verb verb :: Segment.Text " " :: what

    /// The sentence as prose. Concatenation and nothing else: the fold has already put the
    /// spaces where they go, so this reader adds none and a screen rendering the same
    /// segments adds none either.
    let said (phrase: Phrase) : string =
        phrase
        |> List.map (fun segment ->
            match segment with
            | Segment.Text words
            | Segment.Verb words -> words
            | Segment.Ref entity -> EntityRef.said entity)
        |> String.concat ""

    /// Everything this sentence points at, in the order it points.
    let refs (phrase: Phrase) : EntityRef list =
        phrase
        |> List.choose (fun segment ->
            match segment with
            | Segment.Ref entity -> Some entity
            | Segment.Text _
            | Segment.Verb _ -> None)

/// A count of tokens as a reader is told it: to the nearest thousand, which is as exact as a
/// reader uses it. One spelling for every note that says what a context cost.
module TokenCount =

    let describe (tokens: int) : string =
        if tokens < 1000 then string tokens else sprintf "%dk" ((tokens + 500) / 1000)

    /// What something cost before and after, as one particular of a note.
    let beforeAndAfter (before: int) (after: int) : string =
        sprintf "%s tokens before, %s after" (describe before) (describe after)

/// A stretch of time as a person says it at a glance: the largest unit that fits. One
/// spelling for every sentence that says how long, so the gap a resumed session names and the
/// lateness a watched change carries read alike.
module Elapsed =

    /// Which unit a span is in, and how many of it: the count and the unit's SINGULAR name.
    /// One ladder, because the two spellings below must never disagree about whether a stretch
    /// is hours or days — the same break says "7 hours later" on screen and "7h" in a
    /// sentence, and a reader comparing them is entitled to see the same number.
    let private largest (span: System.TimeSpan) : int * string =
        if span.TotalDays >= 1.0 then int span.TotalDays, "day"
        elif span.TotalHours >= 1.0 then int span.TotalHours, "hour"
        // Never "0m": a stretch shorter than a minute still happened, and rounding it away
        // would have a resumed session claim it was never gone.
        else max 1 (int span.TotalMinutes), "minute"

    /// The terse form, for a sentence with other things to say: "8h", "25m", "3d".
    let describe (span: System.TimeSpan) : string =
        let n, unit = largest span
        sprintf "%d%s" n (unit.Substring (0, 1))

    /// The spelled-out form, for a label that is ONLY the duration: "7 hours", "1 hour",
    /// "25 minutes", "3 days". A break on the timeline has the room and nothing else to say.
    let inWords (span: System.TimeSpan) : string =
        let n, unit = largest span
        sprintf "%d %s%s" n unit (if n = 1 then "" else "s")

    /// How long ago, for a line that says when something happened: "4m ago", "7h ago",
    /// "3d ago" — and "just now" under a minute, where a count of minutes would round a
    /// moment up to one. A moment the reader's clock has not reached yet is "just now"
    /// too: two clocks a few seconds apart are not news.
    let ago (span: System.TimeSpan) : string =
        if span.TotalMinutes < 1.0 then "just now" else describe span + " ago"

/// One moment, spelled for a reader rather than for a machine. UTC and to the minute, written
/// out of the parts rather than through a format string, so every runtime this compiles to
/// produces the same characters — and so the time a person reads off the screen is the same
/// string the agent was given in its prompt, which is the whole point of having one of these.
module Moment =
    let stamp (at: System.DateTimeOffset) : string =
        let u = at.UtcDateTime
        sprintf "%04d-%02d-%02d %02d:%02d UTC" u.Year u.Month u.Day u.Hour u.Minute
