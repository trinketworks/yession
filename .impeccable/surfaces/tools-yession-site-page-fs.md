---
version: 1
slug: "tools-yession-site-page-fs"
primary_target: "tools/Yession.Site/Page.fs"
related_targets: []
---

# yession.dev landing page

Scope: the one page at yession.dev, rendered by `tools/Yession.Site`. Mode: Persuade.

Audience: an engineer on a product team who uses Claude Code alone today.

Job: decide in under a minute to copy one prompt into their own agent. The prompt points at
`docs/deployment/try.md`.

Proof: the product itself, drawn: four private chats become one session, and the session
shows four things it does. The picture answers no pointer, and no caption calls it a demo.
The subscription is told in a sentence under the story, not shown. No testimonials, logos or
prices.

Constraints: the visual world is the product's (`docs/visual-design.md`, `app/tokens.css`).
WCAG 2.0 AA. The page is complete with JavaScript off. Claims stay inside `docs/GAPS.md`.

Must not read as: an enterprise suite, or a README with a logo. The subhead names Claude Code
on purpose (the owner's words), so the sentence under it carries "your whole team".

## Direction contract

**THESIS:** The page opens on a question a team asks too late, written as a draft by two
people, and answered in the agent's voice. Then four private chats become one session in front
of the reader. It refuses the developer-tool default: a centred claim over a screenshot and a
row of equal cards.

**OWN-WORLD:** Black ground, grey steps for nesting, hairlines. Noto Sans light is the machine,
Source Serif 4 is what a person wrote, Monaspace Neon is the terminal. Blue is the agent and
the one filled control. Green and the seat colours are people, on square avatars. Sharp
rectangles, round points, no shadows. One blue-to-green edge, on the draft. One rail for every
line of text, with marks hung in the gutter left of it.

**STORY:** The visitor recognises the question and reads the answer. They copy the prompt, or
they scroll: four chats with four plans become one session with one shared draft, and the
session then shows four things it does, one at a time. What is said in the session stays in
it: the conversation grows, and its pane shows whole messages only, so a message that no
longer fits above the newer ones leaves whole and no line is ever cut or faded. A sentence says
whose plan pays for it. A band of facts says what works today and what does not yet: the
agent, where it runs, what it is, where it is at (the owner's words: "you can make 'claude
code' as the supported agent, and 'tailscale' the supported hosting with things like codex
coming soon for agents"). The prompt is there again at the end.

**FIRST VIEWPORT:** A band with the mark in the gutter, the wordmark on the rail and three
links. A draft box from the gutter's edge across all twelve columns, with the blue-to-green
edge. In it, on the rail, "Are we building the same thing?" in the serif at display size, on
two lines, with bright-tern's caret and selection. Under the box the answer, "Multiplayer
Claude Code.", in the light sans, as wide as a line of the question, with the agent's turning
cube in the gutter. Then one sentence, and the prompt with the one blue fill, Copy prompt. All
of them end on the eighth column. The mark, drawn in lines, fills the last four columns at
the bottom right. On a short screen the display size follows the height, so the prompt and
its control stay in the first screen. On a screen with no free columns the mark is not drawn.

**FORM:** seed: none (pinned). The owner pinned it after the first roll's sketches
(seed:e5dd5341f609d8dd), in these words: "'Are we building the same thing?' As a draft Is a
good hero, 'multiplayer Claude Code' should be the subhead, like the answer to it." "I don't
think we should have the sidebar in the hero. Not so sure about the super wide layout. I like
the idea of the four separate conversations coming together into a sidebar with a shared
draft, so we're showing the product. Animate, think Apple quality." "Features could be named
one by one after that, transitioning the page to show it." "No author byline on the hero. Use
columns and align logo and body text. Be an excellent typographer. Line up baselines. Balance
hero and subhead. Use the animated agent icon for the left of the subhead. Maybe a very subtle
very huge version of the logo animation can be in the background bottom right to balance the
text. Laser edge lines instead of filled, subtler movement." "'A demo, drawn from the
product' is ham-fisted. Cut copy like that. I don't think we need to show the connect to
Claude, describing it is fine." "Double check alignments. Draw column lines and make sure
things look slick."

The grid inside the stage: a name, a message and a command each start on a column line, and
an avatar hangs left of its line. The roster is on the rail and ends on the second column.
The session's title and its conversation are on the fourth, from the session's first frame.
The terminal takes the last four, with its lines on the ninth, and comes into columns that
were empty. Narrower than the full measure, the session stacks: roster, conversation,
terminal. A display line that starts with a stem or a bowl is pulled back by its side
bearing, so its first letter stands on the rail.

After the page went live the owner wrote, of the prompt and its Copy control, "this doesnt
look great"; of the story, "the transitions on this scroll thing are a bit off. timing: first
one is a bit too long before it move. think of the linger time"; of the status, "beta, ready
for trying out as a team"; and of the sentence under the answer, "more about 'designing
together' rather than agreeing on a plan. bringing people back together".

So the prompt is one surface, as an agent's own input draws one: a `>` hanging in the gutter,
a sentence to a line on the rail, and the Copy control inside it, level with the words. And
the story keeps one clock (`Page.clock`): every scene holds still for the same time once it
has changed, and the four chats, which the reader has watched come up the screen, for half
of it. The words say "design together", never "agree on the plan".

Then: "instead of blurring text in that story section, think more zune animations to transition
the header text", and "the hero animation is a bit fast. work out average reading spead, pace
it out so it's paced like a good joke". So no text in the story blurs. A caption changes as a
Zune panorama's header does, in time and not with the scroll: the old one leaves fast to the
left, then the new one slides in from the right and slows as it lands, its line behind its
title and travelling further; going back turns the directions round. The hero's question is
paced for a reader at about 240 words a minute: the setup typed just behind the eye, a beat
for it to land, the second caret (named "teammate", the owner's word) holding the word, the
punchline typed slower, and a beat before the answer (`Client.pace`).

From an iPhone 12 mini: "Scrolling back up when passed the story makes the page jump down";
"Spacing on the right margin on mobile is off. I think it should be roughly centred but things
like 'today' are too far right"; and the agent-asks line "should be like asking the expert,
like each person brings their own expertise". So the page holds the screen's height still
(`--vh`, taken once and again only when the width changes): a toolbar that comes and goes
no longer changes the length of the six-screen story above the reader. On a phone the text
keeps the gutter's width as its margin on both sides, and a surface reaches past it equally
on both.

Then a screenshot at about 690 px with the first avatar circled against the session's left
border, and the slack on its right circled: a mark hung 8 px inside its surface. So on a phone
the rail is half a rem and the gutter two and a half: the text stays 3 rem from each edge, a
surface reaches to half a rem from it, every mark hanging inside a surface stands a rem in
from the border, and a mark on the page itself a rem from the screen's edge. A question card
reaches as far right of its words as its bar does left of them.

**FINISH:** "unreviewed and undocumented is unfinished; this build ends with the finish review, the verdict, DESIGN.md, and every shipping raster carrying its provenance"

This surface writes no `DESIGN.md`: its world is the product's, which `docs/visual-design.md`
and `app/tokens.css` own. What is new here (the gutter and the twelve columns, three display
steps, the story's one number) is written where it is used, at the head of
`tools/Yession.Site/site.css`. The page ships no raster of its own making: the mark and the
icons are the product's files.

Signature interaction: the story. One number, how far the reader has scrolled through it,
drives four chats into one session and then each feature in turn.
Motion grammar: the product's. Things arrive by sliding a little and fading in, eased out. A
caret blinks in steps. Reduced motion, and no script, show the finished state.
