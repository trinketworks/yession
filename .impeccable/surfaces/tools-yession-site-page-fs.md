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
`docs/try.md`.

Proof: a replay of a session and a before/after timeline. No testimonials, logos or prices.

Constraints: the visual world is the product's (`docs/visual-design.md`, `app/tokens.css`).
WCAG 2.0 AA. The page is complete with JavaScript off. Claims stay inside `docs/GAPS.md`.

Must not read as: an enterprise suite, or a README with a logo. The subhead names Claude Code
on purpose, so the sentence under it carries "a room for your team".

## Direction contract

**THESIS:** The page is the first message of a session. The headline is a person's draft with
a teammate's caret in it, and the product answers under it in the agent's voice. It refuses the
developer-tool default: a centred claim over a screenshot and a row of equal cards.

**OWN-WORLD:** Black ground, grey steps for nesting, hairlines. Noto Sans light is the machine,
Source Serif 4 is what a person wrote, Monaspace Neon is the terminal. Blue is the agent and
the one filled control. Green and the seat colours are people, on square avatars. Sharp
rectangles, round points, no shadows. One blue-to-green edge, on the draft.

**STORY:** The visitor recognises a question their team asks too late. They watch a prompt
being written by two people and believe a plan can be agreed before the code exists. They copy
the prompt.

**FIRST VIEWPORT:** A 45px band with the mark, the wordmark and three links. A 280px session
sidebar: who is here, what it works with, how it is paid. In the main column, the draft box:
caps label "quiet-lynx's message", then "Are we building the same thing?" in the serif at
display size, with bright-tern's caret and selection. Under it the answer, "Multiplayer Claude
Code.", in the light sans beside the agent's mark. One sentence. Then the prompt and the one
blue fill, Copy prompt, with a link to read try.md first.

**FORM:** "The headline is a draft", third of seven in the ordered list. seed:e5dd5341f609d8dd

**FINISH:** "unreviewed and undocumented is unfinished; this build ends with the finish review, the verdict, DESIGN.md, and every shipping raster carrying its provenance"

Signature interaction: the co-written headline. On load, two carets write the draft once.
Motion grammar: the product's. Things arrive by sliding a little and fading in, eased out. A
caret blinks in steps. Reduced motion shows the finished state.
