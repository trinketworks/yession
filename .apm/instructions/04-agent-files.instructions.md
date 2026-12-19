---
description: "Agent files: what apm generates, and where to edit"
applyTo: "**"
---

## Agent files

apm generates every agent file here from `.apm/` and `apm.yml`. Edit the source, never the copy:

- Instructions: `.apm/instructions/*.instructions.md`. They compile into each `AGENTS.md` and
  `.claude/rules/`.
- Skills: `.apm/skills/`, and the packages `apm.yml` names. They deploy into `.agents/skills/` and
  `.claude/skills/`.

Then run `agents --install` and commit the source and its copies. The PR gate runs `agents`,
which fails when a copy differs from its source. Links in instructions are paths from the
repository root.
