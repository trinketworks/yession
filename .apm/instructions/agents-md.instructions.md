---
description: "Editing an AGENTS.md or a rule file"
applyTo: "**/AGENTS.md,.claude/rules/**"
---

An `AGENTS.md` and `.claude/rules/*` are generated. Edit the source in `.apm/instructions/`, then
run `agents --install` and commit the source with its copies. An edit to the copy alone fails the PR
gate.
