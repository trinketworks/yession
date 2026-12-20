module Yession.Site.Content

// What the landing page says: every word of it, as values, so that the page (`Page.fs`) is
// structure and this is copy. A sentence here is a claim about the product. docs/GAPS.md is
// the record of what is not built, and a claim that contradicts it is a bug in this file.
//
// The people are the names a first session really shows (`PeerName` gives each browser an
// adjective and an animal), so the demo on the page is what a person sees a minute after they
// follow docs/try.md. The work in the demo is invented, and the page says so.

/// Where the site answers.
let origin = "https://yession.dev"

/// The procedure the prompt points at, as a path of the site. `Output.files` copies
/// docs/try.md to it, so the prompt names a file the site holds.
let tryFile = "try.md"

let repository = "https://github.com/trinketworks/yession"

let deployment = repository + "/blob/master/docs/deployment.md"

let title = "Yession. Multiplayer Claude Code."

let description =
    "One session your whole team shares with the agent. Agree on the plan before the code exists."

/// A seat is a person's colour, in joining order (`--color-person-n` in app/tokens.css).
[<RequireQualifiedAccess>]
type Seat =
    | First
    | Second
    | Third
    | Fourth

type Person = { Name: string; Seat: Seat }

let quietLynx = { Name = "quiet-lynx"; Seat = Seat.First }
let brightTern = { Name = "bright-tern"; Seat = Seat.Second }
let calmHeron = { Name = "calm-heron"; Seat = Seat.Third }
let swiftWren = { Name = "swift-wren"; Seat = Seat.Fourth }

let people = [ quietLynx; brightTern; calmHeron; swiftWren ]

/// The prompt a visitor copies. `Care` is the half that is about the visitor, not the task,
/// and the page sets it quieter.
type Prompt = { Ask: string; Care: string }

let prompt =
    { Ask = sprintf "Read %s/%s and follow it." origin tryFile
      Care = "Ask me before you do anything that needs my credentials." }

/// The prompt as one line of text: what Copy puts on the clipboard.
let promptText = prompt.Ask + " " + prompt.Care

/// The hero's question, in the pieces two people write it in. The author types `First`, and a
/// second person selects that word and types `Second` over it.
///
/// The line break is part of the sentence, in `Before`. A break the browser chose would be
/// chosen again at every letter while the question is typed, and a word would change lines
/// under the reader.
type Question =
    { Author: Person
      Editor: Person
      Before: string
      First: string
      Second: string
      After: string }

let question =
    { Author = quietLynx
      Editor = brightTern
      Before = "Are we building\nthe "
      First = "right"
      Second = "same"
      After = " thing?" }

/// The question as one sentence, for a reader who hears the page.
let questionText = (question.Before + question.Second + question.After).Replace ("\n", " ")

let answer = "Multiplayer Claude Code."

let lede =
    "One session your whole team shares with the agent. Everyone sees the prompt while it's written, so you agree on the plan before the code exists."

let copyLabel = "Copy prompt"
let copiedLabel = "Copied"
let promptNote = "Paste it into your own agent. It starts Yession on your machine."
let readFirst = "Read try.md first"

/// One of the four private chats the story starts from: what the person asked their own
/// agent, and what that agent had already started to write.
type Solo =
    { Person: Person
      Ask: string
      Reply: string
      File: string
      Added: int }

let solos =
    [ { Person = quietLynx
        Ask = "Add CSV export to the reports page."
        Reply = "Adding an Export button to the toolbar. Every row."
        File = "reports/toolbar"
        Added = 84 }
      { Person = brightTern
        Ask = "Admins need to export reports."
        Reply = "Adding an admin job that emails a file."
        File = "jobs/export-report"
        Added = 132 }
      { Person = calmHeron
        Ask = "Put export in the overflow menu."
        Reply = "Adding a menu item. Current filter only."
        File = "reports/menu"
        Added = 41 }
      { Person = swiftWren
        Ask = "Reports export. Is CSV enough?"
        Reply = "Adding CSV and XLSX downloads."
        File = "reports/download"
        Added = 207 } ]

/// A title and the sentence under it: one beat of the story.
type Beat = { Title: string; Line: string }

/// The story's two opening beats: the four chats, then the one session.
let apart =
    { Title = "You each planned it with Claude."
      Line = "Four chats. Four plans. You find out in the pull request." }

let together =
    { Title = "Now plan it in one place."
      Line = "Same people, one session. One prompt, agreed before the agent reads it." }

/// The same two beats as one heading, for the page at rest.
let intro =
    { Title = apart.Title + " " + together.Title
      Line = "Four chats make four plans, and you find out in the pull request. One session makes one prompt, agreed before the agent reads it." }

let writeTogether =
    { Title = "Write the prompt together."
      Line = "You see a message while it's being written. Change it before the agent reads it." }

let talk =
    { Title = "Talk to each other, too."
      Line = "A message to a teammate starts no work. The agent still reads it." }

let asks =
    { Title = "The agent asks the room."
      Line = "Whoever knows the answer gives it. Everyone sees who did." }

let terminal =
    { Title = "One terminal. Everyone's in it."
      Line = "People and the agent run commands in the same place, and you all watch the output." }

let subscription =
    { Title = "Your subscription, not tokens."
      Line = "Each person connects the Claude plan they already pay for. An API key works too. On a team setup, a turn runs on the account of whoever asked." }

/// What the session does, in the order the story shows it.
let features = [ writeTogether; talk; asks; terminal; subscription ]

// --- The session on the stage ---------------------------------------------------------------

let sessionTitle = "reports export"
let sessionId = "local-session"
let roster = "In this session"
let agentName = "agent"
let writing = "WRITING"
let demoNote = "A demo, drawn from the product."

let stageLabel =
    "A demo of a Yession session: four separate chats become one session with a shared draft, a question the agent asks, and a shared terminal."

/// The shared draft: what its author wrote, then what two others add to it, word by word.
type Draft =
    { Author: Person
      Base: string
      /// The last word of `Base`: the first addition's comma sits against it.
      Last: string
      Additions: (Person * string list) list
      End: string }

let draft =
    { Author = quietLynx
      Base = "Add CSV export to the reports "
      Last = "page"
      Additions =
        [ brightTern, [ ", "; "for "; "admins "; "only" ]
          calmHeron, [ ", "; "in "; "the "; "overflow "; "menu" ] ]
      End = "." }

/// The draft as sent: every piece of it, in order.
let draftText =
    draft.Base + draft.Last + (draft.Additions |> List.collect snd |> String.concat "") + draft.End

/// A message one person addresses to another. The agent starts nothing for it.
type Note = { From: Person; To: Person; Text: string }

let notes =
    [ { From = swiftWren; To = brightTern; Text = "do admins need XLSX too, or is CSV enough?" }
      { From = brightTern; To = swiftWren; Text = "CSV is enough." } ]

/// The question the agent puts to the room, and who answered it.
type Ask =
    { Label: string
      Question: string
      Chosen: string
      Other: string
      By: Person
      Answered: string }

let ask =
    { Label = "agent asks"
      Question = "Which rows does the export include?"
      Chosen = "The current filter"
      Other = "Every row"
      By = calmHeron
      Answered = "answered" }

let placeholder = "write a message"

/// A line of a terminal's output: plain, or a passing case.
[<RequireQualifiedAccess>]
type Line =
    | Plain of string
    | Passed of string

let terminalName = "term 1"
let agentCommand = "$ npm test -- export"

let agentOutput =
    [ Line.Plain "reports export"
      Line.Passed "admins see Export in the menu"
      Line.Passed "members do not"
      Line.Passed "the file holds the current filter" ]

let personCommand = "$ git diff --stat"
let personOutput = " 3 files changed, 84 insertions(+)"

/// The product's own Connections sheet, in its words (`View.fs`).
type Connections =
    { Heading: string
      Line: string
      Provider: string
      Mine: string
      Everyone: string
      Connect: string
      Token: string }

let connections =
    { Heading = "Connections"
      Line = "Used in turns you start."
      Provider = "Claude"
      Mine = "All sessions"
      Everyone = "Everyone in this session"
      Connect = "Connect Claude"
      Token = "use a token instead" }

// --- The facts ------------------------------------------------------------------------------

/// Whether a thing works now.
[<RequireQualifiedAccess>]
type Standing =
    | Today
    | Soon
    | Later

type Support = { What: string; Standing: Standing }

let agents =
    [ { What = "Claude Code"; Standing = Standing.Today }
      { What = "Codex"; Standing = Standing.Soon } ]

let hosting =
    [ { What = "Your machine"; Standing = Standing.Today }
      { What = "Tailscale, for a team"; Standing = Standing.Today }
      { What = "More hosting"; Standing = Standing.Later } ]

let agentsHeading = "The agent"
let hostingHeading = "Where it runs"

let whatItIs =
    { Title = "What it is"
      Line = "Open source, MIT. You host it. No seats, and nothing between you and your Claude plan." }

let whereItIsAt =
    { Title = "Where it's at"
      Line = "Beta. Built for one team that shares its work: everyone on a deployment can open every session." }

let closing = "Try it with your own agent."
let closingNote = "It takes one directory and a few minutes."

let independence =
    "Yession is an independent open source project. It is not affiliated with Anthropic."

let notFound = { Title = "Nothing is here."; Line = "The page you asked for does not exist." }
let home = "Back to the start"
