module Yession.Site.Page

// The landing page, as markup. Copy comes from `Content.fs` and file names from `Files.fs`.
// What is here is structure, and the clock of the story.
//
// The page is the product's own surfaces at rest, so it reads without a script. The page's
// program (`browser/Client.fs`) adds motion on top: it writes one number on the story, how
// far the reader has scrolled through it, and the stylesheet plays everything else from that.
// An element that moves says so here with `data-m` and three values:
//
//   --k      the keyframes it plays (declared in site.css)
//   --from   the beat of the story it starts on
//   --span   how many beats it takes
//
// A beat is the story's unit of scroll. `clock` below says on which beat each scene starts
// to change, and an element's numbers are counted from its scene's start, here beside the
// element they move, because a number in a stylesheet cannot say what it waits for.
//
// A hook the program reads is a `data-` attribute. `Hooks.fs` names each one for the program,
// and the suite checks that every name there is on the page: a template cannot take a hole in
// an attribute's name, so the page spells each hook out.

open Lit
open Yession.App
open Yession.Host
open Yession.Site.Content

// --- Small pieces -----------------------------------------------------------------------

let private seat (person: Person) : string =
    match person.Seat with
    | Seat.First -> "p1"
    | Seat.Second -> "p2"
    | Seat.Third -> "p3"
    | Seat.Fourth -> "p4"

/// A person's square avatar, in their seat's colour.
let private avatar (person: Person) : TemplateResult =
    html $"""<span class="av {seat person}"><i></i><i></i><i></i><i></i></span>"""

/// The agent's mark: its diamond on its own ground.
let private agentMark : TemplateResult = html $"""<span class="ag"><i></i></span>"""

/// A number as a stylesheet reads one. Fable prints a float as JavaScript does, which is
/// already that. This keeps two decimals, so a sum of steps does not print its rounding.
let private number (value: float) : string = string (System.Math.Round (value, 2))

/// What moves an element: its keyframes and its window of the story, as custom properties.
let private motion (keyframes: string) (from: float) (span: float) : string =
    sprintf "--k:%s;--from:%s;--span:%s" keyframes (number from) (number span)

/// Somebody else's caret in a draft, with their name on it.
let private flag (person: Person) (extra: string) (style: string) : TemplateResult =
    html $"""<span class="flag {seat person} {extra}" data-m style="{style}"><b>{person.Name}</b></span>"""

/// The class that pulls a display line's first letter onto the rail (`site.css`, `.o-stem`).
/// A letter that starts with a stem sits further in from the edge of its box than one that
/// starts with a bowl, and a diagonal or a bar sits on the edge.
let private optical (line: string) : string =
    match Seq.tryHead line with
    | Some letter when Seq.contains letter "BDEFHIKLMNPRU" -> "o-stem"
    | Some letter when Seq.contains letter "CGOQ" -> "o-bowl"
    | _ -> ""

let private promptBox : TemplateResult =
    html $"""<code class="prompt" data-prompt>{prompt.Ask} <span>{prompt.Care}</span></code>"""

let private copyControl : TemplateResult =
    html $"""<button class="copy caps" type="button" aria-live="polite" data-copy data-copied="{copiedLabel}">{copyLabel}</button>"""

let private links : TemplateResult =
    html $"""<a href="{tryFile}">try.md</a><a class="wide" href="{deployment}">deployment</a><a href="{repository}">github</a>"""

/// The band. The mark hangs in the gutter, so the wordmark starts on the page's rail.
let private band : TemplateResult =
    html $"""<header class="band"><div class="wrap"><img class="hang" src="{Files.mark}" width="34" height="34" alt=""><span class="word">yession</span><nav>{links}</nav></div></header>"""

/// The agent's own mark, turning: the cube the product draws while the agent thinks
/// (`Icon.cube`, `app/agent-think.css`). It stands in a line of text and takes its size from it.
let private thinking : TemplateResult = html $"""<span class="{Style.agentThinking}">{Icon.cube}</span>"""

/// The mark drawn in lines, behind the hero: the agent's cube and the two people's panels
/// (docs/brand/README.md). Each box is six faces. `site.css` places them and turns them.
let private laser : TemplateResult =
    let box (kind: string) : TemplateResult =
        html $"""<div class="laser-box {kind}"><i></i><i></i><i></i><i></i><i></i><i></i></div>"""
    html $"""<div class="laser" aria-hidden="true"><div class="laser-turn"><div class="laser-view">{box "cube"}{box "panel-z"}{box "panel-x"}</div></div></div>"""

// --- The hero ---------------------------------------------------------------------------

/// The question as a draft with a second person in it. At rest it is the finished sentence,
/// with the editor's word selected. The program writes it out from the start, once.
///
/// The answer is the agent's: its mark hangs in the gutter and its words are in its face. It
/// arrives once the question is written, and the sentence under it with it. The prompt does
/// not wait: the one thing the page asks of a visitor is there from the first frame.
let private hero : TemplateResult =
    let q = question
    html $"""
<section class="hero" data-hero>
  {laser}
  <div class="wrap">
    <div class="draft meet bleed">
      <h1 class="q" aria-label="{questionText}"><span aria-hidden="true" data-question data-first="{q.First}"><span data-before>{q.Before}</span><span class="{seat q.Editor}" data-word data-selected>{q.Second}</span><span class="flag {seat q.Editor}" data-theirs><b>{q.Editor.Name}</b></span><span data-after>{q.After}</span><span class="flag {seat q.Author}" data-mine hidden></span></span></h1>
    </div>
    <div class="answer" data-arrive><span class="hang" aria-hidden="true">{thinking}</span><h2 class="{optical answer}">{answer}</h2></div>
    <div class="cols">
      <p class="lede" data-arrive>{lede}</p>
      <div class="act">
        <div class="cta">{promptBox}{copyControl}</div>
        <p class="note">{promptNote} <a href="{tryFile}">{readFirst}</a></p>
      </div>
    </div>
  </div>
</section>"""

// --- The story --------------------------------------------------------------------------

/// How long the picture holds still once a scene has changed, in beats: long enough to read
/// it, and the same after every scene, so that no frame keeps the reader waiting longer than
/// the next.
let private linger = 0.5

/// The beat on which each scene starts to change, and the beat the story ends on. A scene is
/// its change, as long as its elements below take, then `linger`. The four chats are there
/// before the story pins, and the reader has seen them all the way up the screen, so they
/// hold for half as long.
type private Clock =
    { Together: float
      Write: float
      Talk: float
      Ask: float
      Terminal: float
      End: float }

let private clock : Clock =
    let after (start: float) (change: float) = start + change + linger
    let together = linger / 2.0
    let write = after together 0.7
    let talk = after write 0.6
    let ask = after talk 0.45
    let terminal = after ask 0.55
    { Together = together
      Write = write
      Talk = talk
      Ask = ask
      Terminal = terminal
      End = after terminal 0.75 }

/// How long a caption takes to come or go. The next caption comes as the last one goes, a
/// little before its scene starts to change, so the words say what is about to move.
let private fade = 0.17

let private captionAt (scene: float) : float = scene - 0.1

/// The caption of one scene, for the page that moves: it comes as its scene does, and goes as
/// the next one comes. The first is there when the story starts, and the last stays. Coming
/// and going are two elements, so each takes `fade` however long the caption stays.
let private caption (arrives: float option) (leaves: float option) (beat: Beat) : TemplateResult =
    let words = html $"""<h3 class="{optical beat.Title}">{beat.Title}</h3><p>{beat.Line}</p>"""
    let going =
        match leaves with
        | Some scene -> html $"""<div data-m style="{motion "capout" (captionAt scene) fade}">{words}</div>"""
        | None -> html $"""<div>{words}</div>"""
    match arrives with
    | Some scene -> html $"""<div class="cap" data-m style="{motion "capin" (captionAt scene) fade}">{going}</div>"""
    | None -> html $"""<div class="cap">{going}</div>"""

/// One caption for each scene, in order.
let private captions : TemplateResult list =
    [ caption None (Some clock.Together) apart
      caption (Some clock.Together) (Some clock.Write) together
      caption (Some clock.Write) (Some clock.Talk) writeTogether
      caption (Some clock.Talk) (Some clock.Ask) talk
      caption (Some clock.Ask) (Some clock.Terminal) asks
      caption (Some clock.Terminal) None terminal ]

/// One of the four chats. The person's name is a slot: on the page that moves, the person
/// drawn there is the roster's own row, away from home. The prompt gathers into the draft.
let private solo (index: int) (chat: Solo) : TemplateResult =
    html $"""
<div class="card"><i class="frame" data-m style="{motion "out" (clock.Together + 0.05) 0.3}"></i>
  <div class="who" data-slot="{string index}">{avatar chat.Person}{chat.Person.Name}</div>
  <p class="ask" data-m data-gather style="{motion "gather" (clock.Together + 0.1) 0.5}">{chat.Ask}</p>
  <div class="reply" data-m style="{motion "out" (clock.Together + 0.05) 0.25}">{agentMark}<span>{chat.Reply}<code>{chat.File} <b>+{chat.Added}</b></code></span></div>
</div>"""

/// The beat on which an addition to the draft starts: the second begins as the first ends.
let private additionStart (index: int) : float = clock.Write + 0.08 + 0.28 * float index

/// The beat on which the writers' carets and the roster's word for them go: just before the
/// next scene starts.
let private writingEnds : float = clock.Talk - 0.05

/// A caret in the story's draft, from the beat its writer comes to the end of the writing. Its
/// name leaves at `named`, when the next person starts to write, so that one name never covers
/// another. The caret stays.
let private storyCaret (person: Person) (from: float) (named: float) : TemplateResult =
    html $"""<span class="flag {seat person} only-moving" data-m style="{motion "during" from (writingEnds - from)}"><b data-m style="{motion "during" from (named - from)}">{person.Name}</b></span>"""

/// A person in the roster. `status` is what the row says beside the name, while it says it.
let private rosterRow (index: int) (person: Person) : TemplateResult =
    let status =
        draft.Additions
        |> List.tryFindIndex (fun (who, _) -> who = person)
        |> Option.map (fun addition ->
            let from = additionStart addition - 0.1
            html $"""<span class="st only-moving" data-m style="{motion "during" from (writingEnds - from)}">{writing}</span>""")
        |> Option.toList
    html $"""<li><span class="who ease" data-m data-fly="{string index}" style="{motion "fly" clock.Together 0.6}">{avatar person}{person.Name}</span>{status}</li>"""

/// A piece of the draft that was there before anybody else came: it clears as the draft does.
let private settled (text: string) : TemplateResult =
    html $"""<span data-m style="{motion "clear" (clock.Together + 0.45) 0.25}">{text}</span>"""

/// The shared draft's text. The author's sentence clears into view, and then each addition is
/// typed a word at a time, with its writer's caret after the last word they have typed.
///
/// A word is a box of its own, so a line breaks between words and never inside one. A comma
/// stays on the line of the word before it: `nb` holds the two together.
let private draftText : TemplateResult =
    let word (from: float) (text: string) : TemplateResult =
        html $"""<span class="add" data-m style="{motion "type" from 0.05}">{text}</span>"""
    let together (pieces: TemplateResult list) : TemplateResult = html $"""<span class="nb">{pieces}</span>"""
    /// `held` is what the next piece must stay on a line with: the last word so far, and the
    /// caret of whoever typed it.
    let folder (held: TemplateResult list, written: TemplateResult list) (index: int, (person: Person, words: string list)) =
        let start = additionStart index
        let step = 0.26 / float (max 1 (List.length words))
        let typed = words |> List.mapi (fun at text -> word (start + step * float at) text)
        let caret = storyCaret person (start - 0.05) (if index + 1 < List.length draft.Additions then additionStart (index + 1) else writingEnds)
        match typed with
        | [] -> held, written
        | [ only ] -> held @ [ only; caret ], written
        | first :: rest ->
            let middle = rest |> List.take (List.length rest - 1)
            [ List.last rest; caret ], written @ [ together (held @ [ first ]) ] @ middle
    let held, written =
        draft.Additions |> List.indexed |> List.fold folder ([ settled draft.Last ], [])
    html $"""<p class="text" data-m style="{motion "sent" clock.Ask 0.15}"><span data-m data-draft style="{motion "clear" (clock.Together + 0.45) 0.25}">{draft.Base}</span>{written}{together (held @ [ settled draft.End ])}</p>"""

/// A message from one person to another. It comes on its beat and stays: a session keeps what
/// was said, and what came first goes up under the head as the conversation grows.
let private note (from: float) (message: Note) : TemplateResult =
    html $"""
<div class="msg" data-m style="{motion "enter" from 0.15}">
  <div class="who">{avatar message.From}{message.From.Name}</div>
  <p><b class="{seat message.To}">@{message.To.Name}</b> {message.Text}</p>
</div>"""

let private terminalLine (index: int) (line: Line) : TemplateResult =
    let from = clock.Terminal + 0.4 + 0.05 * float index
    match line with
    | Line.Plain text -> html $"""<div class="out" data-m style="{motion "in" from 0.05}">{text}</div>"""
    | Line.Passed text -> html $"""<div class="out" data-m style="{motion "in" from 0.05}">  <span class="ok">ok</span> {text}</div>"""

/// The session the four chats become, with everything the story shows in it. At rest it is
/// the session after the story: the two messages between teammates, the prompt sent, the
/// question answered, the terminal open.
let private session : TemplateResult =
    let notes = notes |> List.mapi (fun index message -> note (clock.Talk + 0.06 + 0.22 * float index) message)
    /// A short screen lets the composer go once the draft is sent (`compose` in site.css):
    /// from the beat it rises on to the end of the send.
    let rises = clock.Together + 0.35
    let composing =
        sprintf "%s;--compose-from:%s;--compose-span:%s" (motion "rise" rises 0.25) (number rises) (number (clock.Ask + 0.15 - rises))
    html $"""
<div class="session">
  <i class="rim" data-m style="{motion "in" (clock.Together + 0.25) 0.3}"></i>
  <aside class="side">
    <i class="sidebg" data-m style="{motion "in" (clock.Together + 0.25) 0.3}"></i>
    <div class="roster">
      <span class="caps" data-m style="{motion "in" (clock.Together + 0.3) 0.25}">{roster}</span>
      <ul class="people">
        {people |> List.mapi rosterRow}
        <li class="agentrow" data-m style="{motion "in" (clock.Together + 0.4) 0.25}"><span class="who">{agentMark}{agentName}</span></li>
      </ul>
    </div>
  </aside>
  <div class="main">
    <div class="head" data-m style="{motion "in" (clock.Together + 0.3) 0.25}"><b>{sessionTitle}</b><code>{sessionId}</code></div>
    <div class="body">
      <div class="conv">
        <div class="msgs">
          {notes}
          <div class="msg" data-m style="{motion "enter" (clock.Ask + 0.05) 0.15}"><div class="who">{avatar draft.Author}{draft.Author.Name}</div><p>{Content.draftText}</p></div>
          <div class="msg" data-m style="{motion "enter" (clock.Ask + 0.15) 0.15}"><div class="who dim">{agentMark}{ask.Label}</div>
            <div class="asks"><p class="q2">{ask.Question}</p>
              <div class="opts"><span class="opt on" data-m style="{motion "pick" (clock.Ask + 0.43) 0.07}">{ask.Chosen}</span><span class="opt">{ask.Other}</span></div>
              <div class="by" data-m style="{motion "in" (clock.Ask + 0.47) 0.08}">{avatar ask.By}{ask.By.Name} {ask.Answered}</div></div></div>
        </div>
        <div class="draft" data-m style="{composing}">
          <span class="caps by0" data-m style="{motion "out" clock.Ask 0.15}">{draft.Author.Name}'s message</span>
          {draftText}
          <p class="ph" data-m style="{motion "in" (clock.Ask + 0.15) 0.15}">{placeholder}</p>
        </div>
      </div>
      <div class="term" data-m style="{motion "slidein" clock.Terminal 0.3}">
        <div class="tab">{terminalName}</div>
        <div class="blk"><div class="who dim" data-m style="{motion "in" (clock.Terminal + 0.32) 0.06}">{agentMark}{agentName}</div>
          <div data-m style="{motion "in" (clock.Terminal + 0.35) 0.05}">{agentCommand}</div>
          {agentOutput |> List.mapi terminalLine}</div>
        <div class="blk" data-m style="{motion "rise" (clock.Terminal + 0.64) 0.1}"><div class="who">{avatar draft.Author}{draft.Author.Name}</div>
          <div>{personCommand}</div><div class="out">{personOutput}</div></div>
      </div>
    </div>
  </div>
</div>"""

let private step (beat: Beat) : TemplateResult = html $"""<li><h3>{beat.Title}</h3><p>{beat.Line}</p></li>"""

/// The story. The captions are for the page that moves, and are hidden from a reader who
/// hears the page: the same words are in `intro` and `steps`, which stay.
let private story : TemplateResult =
    html $"""
<section class="story" data-story aria-label="{intro.Title}" style="{sprintf "--beats:%s" (number clock.End)}">
  <div class="pin wrap">
    <div class="intro"><h2 class="{optical intro.Title}">{intro.Title}</h2><p>{intro.Line}</p></div>
    <div class="captions" aria-hidden="true">{captions}</div>
    <figure class="stage" role="img" aria-label="{stageLabel}">
      <div class="box">
        <div class="before" aria-hidden="true">{solos |> List.mapi solo}</div>
        {session}
      </div>
    </figure>
    <ol class="steps">{features |> List.map step}</ol>
  </div>
</section>"""

// --- The facts and the close --------------------------------------------------------------

/// What it runs on: said, not shown.
let private claim : TemplateResult =
    html $"""
<section class="claim wrap cols">
  <h2 class="{optical subscription.Title}">{subscription.Title}</h2>
  <p>{subscription.Line}</p>
</section>"""

let private standing (support: Support) : TemplateResult =
    match support.Standing with
    | Standing.Today -> html $"""<li><span>{support.What}</span><span class="live">today</span></li>"""
    | Standing.Soon -> html $"""<li><span class="dim">{support.What}</span><span>soon</span></li>"""

let private facts : TemplateResult =
    html $"""
<section class="facts wrap cols">
  <div><h3>{agentsHeading}</h3><ul>{agents |> List.map standing}</ul></div>
  <div><h3>{hostingHeading}</h3><ul>{hosting |> List.map standing}</ul></div>
  <div><h3>{whatItIs.Title}</h3><p>{whatItIs.Line}</p></div>
  <div><h3>{whereItIsAt.Title}</h3><p>{whereItIsAt.Line}</p></div>
</section>"""

let private close : TemplateResult =
    html $"""
<section class="close wrap">
  <h2 class="{optical closing}">{closing}</h2>
  <div class="cols"><div class="act">
    <div class="cta">{promptBox}{copyControl}</div>
    <p class="note">{closingNote} <a href="{tryFile}">{readFirst}</a></p>
  </div></div>
</section>"""

let private foot : TemplateResult =
    html $"""<footer class="foot wrap"><span>{independence}</span><nav>{links}</nav></footer>"""

// --- The documents ------------------------------------------------------------------------

/// A whole document around a body. The head is written as a string, as the Manager's pages
/// are (`ManagerUi.page`): it holds no value from outside this build, and every string in it
/// still goes through the renderer's escapers.
let private document (pageTitle: string) (body: TemplateResult) (withProgram: bool) (atRoot: bool) : string =
    String.concat "" [
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">"
        // Before anything with an address, because it governs how each one resolves.
        (if atRoot then "<base href=\"/\">" else "")
        "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
        sprintf "<title>%s</title>" (Ssr.escapeText pageTitle)
        sprintf "<meta name=\"description\" content=\"%s\">" (Ssr.escapeAttr description)
        "<meta name=\"theme-color\" content=\"#000000\">"
        sprintf "<meta property=\"og:title\" content=\"%s\">" (Ssr.escapeAttr pageTitle)
        sprintf "<meta property=\"og:description\" content=\"%s\">" (Ssr.escapeAttr description)
        sprintf "<meta property=\"og:url\" content=\"%s/\">" (Ssr.escapeAttr origin)
        sprintf "<link rel=\"icon\" href=\"%s\">" (Ssr.escapeAttr Files.favicon)
        sprintf "<link rel=\"apple-touch-icon\" href=\"%s\">" (Ssr.escapeAttr Files.touchIcon)
        sprintf "<link rel=\"stylesheet\" href=\"%s\">" (Ssr.escapeAttr Files.styleSheet)
        "</head><body>"
        Ssr.render body
        (if withProgram then sprintf "<script type=\"module\" src=\"%s\"></script>" (Ssr.escapeAttr Files.program) else "")
        "</body></html>"
    ]

/// The landing page.
let index : string =
    document title (html $"""{band}<main>{hero}{story}{claim}{facts}{close}</main>{foot}""") true false

/// What the host serves for an address the site does not have. It is served AT that address,
/// whatever it was, so the document resolves its own addresses from the root.
let notFound : string =
    let body =
        html $"""{band}<main><section class="hero"><div class="wrap"><div class="answer"><span class="hang" aria-hidden="true">{thinking}</span><h2>{Content.notFound.Title}</h2></div><div class="cols"><p class="lede">{Content.notFound.Line} <a class="link" href="./">{home}</a></p></div></div></section></main>"""
    document Content.notFound.Title body false true
