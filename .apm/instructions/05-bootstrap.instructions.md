---
description: "Bootstrap"
applyTo: "**"
---

## Bootstrap

`devenv.nix` declares the dev environment (Node 24 and .NET SDK 10), the tasks and the build
outputs. `devenv shell` puts them on PATH. Run a task with `devenv shell -- <task>`, or bare
inside the shell.

- **In a yession work sandbox** (when `YESSION_SANDBOX` has a value), the devshell exists. Run the
  tasks bare. Do NOT install devenv. Do NOT run `.claude/setup.sh`.
- **In a Claude Code container**, the SessionStart hook runs `.claude/setup.sh --hook`. Its
  comments own the rest.
- **Heavy verbs take a build slot.** A verb that prints `build slot: waiting for another
  session's build …` is waiting, not hung. Do not kill it or retry it. The comment above
  `withBuildSlot` in `tasks.fsx` owns the lock.

Never run `dotnet`, `fable` or `esbuild` directly. The tasks match tool versions and PATH to CI
(`.claude/direct-tool-hook.sh` enforces it).
