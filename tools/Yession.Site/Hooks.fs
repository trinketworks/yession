module Yession.Site.Hooks

// The names the landing page and its program agree on: each attribute the program finds
// something by, and each class it puts on the root. This file is compiled into both
// projects, the page's (`Yession.Site.fsproj`) and the program's
// (`browser/Yession.Site.Browser.fsproj`), so the program never spells a name of its own.
//
// The page cannot use these values where it writes the attributes: a Lit template takes no
// hole in an attribute's NAME (`TemplateHoles`). So `Page.fs` spells each one out, and the
// suite checks that every name in `all` is on the rendered page.

/// On the story: the element whose `--p` the program writes.
let story = "data-story"

/// A person on their way to the roster. Its value pairs it with the `slot` of the same value.
let fly = "data-fly"

/// Where a person starts: their place in one of the four chats.
let slot = "data-slot"

/// A prompt of one of the four chats, which gathers into the shared draft.
let gather = "data-gather"

/// Where the prompts gather to: the start of the shared draft's text.
let draft = "data-draft"

/// A control that copies the prompt beside it.
let copy = "data-copy"

/// The text a copy control copies.
let prompt = "data-prompt"

/// On a copy control: what it says once it has copied.
let copied = "data-copied"

/// The hero's question. Its value-carrying sibling `first` is the word its author types
/// before the editor replaces it.
let question = "data-question"
let first = "data-first"

/// The pieces of the question the program writes: the text before the word, the word, the
/// text after it, the editor's caret and the author's.
let before = "data-before"
let word = "data-word"
let after = "data-after"
let theirs = "data-theirs"
let mine = "data-mine"

/// On the word, while a caret has it selected.
let selected = "data-selected"

/// What arrives once the question is written.
let arrive = "data-arrive"

/// The hero: the element whose `--h` the program writes.
let hero = "data-hero"

/// On everything the story moves. Its window of the story is in `from` and `span`.
let moves = "data-m"

/// On each of the story's captions. The beat from which it is the one shown is in `from`.
let caption = "data-caption"

/// On a caption while it is the one shown, on the one that has just stopped being it, and on
/// both when the reader went back to an earlier one. The program sets them, so they are on
/// no element at rest.
let shown = "data-shown"
let leaving = "data-leaving"
let back = "data-back"

/// Every hook, for the check that the page carries each one.
let all =
    [ story; fly; slot; gather; draft; copy; prompt; copied; question; first
      before; word; after; theirs; mine; selected; arrive; hero; moves; caption ]

/// On the root while the page moves: the stylesheet's motion rules all start from it.
let moving = "moving"

/// On the root once the question is written: what waits for it may arrive.
let written = "written"

/// On the root while the program measures: it stops every animation, so that a measured
/// place is where the element rests and not where it is on its way.
let measuring = "measuring"

/// The custom property the program writes on the root: a hundredth of the screen's height,
/// held still while the reader scrolls (`site.css`, `--vh`).
let screen = "--vh"

/// The custom properties the program reads: on the story, how many beats long it is, and on
/// a thing that moves, the beat its window starts on and how many beats the window lasts.
let beats = "--beats"
let from = "--from"
let span = "--span"

/// The custom property the program writes on the hero: how far it has left the screen.
let left = "--h"

/// The custom properties the program writes on a thing that flies or gathers: how far it is
/// from where it starts or ends.
let dx = "--dx"
let dy = "--dy"
