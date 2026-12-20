---
description: "Testing"
applyTo: "**"
---

## Testing

[tests/AGENTS.md](tests/AGENTS.md) owns testing: the capabilities, running a tier this box cannot
host, and the rules for writing tests. [analyzers/AGENTS.md](analyzers/AGENTS.md) owns the F#
analyzers that `lint` runs.

- Pass the capabilities THIS box has. `help` lists them. A Claude Code container has `Browser`,
  `Chromium` and `Native`.
- `check --only "<text>"` runs only the cases whose full name contains `<text>`.
- Any request for a visual change: ALWAYS take a `frames` screenshot of the result, read it, and
  `share_artifact` it with its `file:///artifacts/...` address in your message, before you say
  it is done. Do it for each state you changed, phone first. No screenshot, no claim that it works.
- To screenshot a UI change, use `frames --boot --still` (`--desktop` for 1280x800), never
  `chrome --headless --screenshot`. [ui-exploration](.apm/skills/ui-exploration/SKILL.md)
  owns the camera.
- As root, Chromium needs `--no-sandbox`. `frames` adds it (PR #1281).
- To script Playwright by hand, import `$PLAYWRIGHT_CORE/index.mjs` (the dev shell sets it to
  the build that matches its Chromium), and launch with `channel: "chromium"`.
