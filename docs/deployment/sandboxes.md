# Sandbox backends

A session runs three sandbox families, and each has its own backend variable. A fourth
variable names the backend for a repo's `host:` sandbox. The session parses each at boot and
fails closed: a value that it does not know stops the session.

| variable | runs | values | default |
|---|---|---|---|
| `YESSION_SESSION_WORK_BACKEND` | the agent's terminals, blocks and `setup:` | `host`, `srt`, `seatbelt`, `docker` | `srt` |
| `YESSION_SESSION_AGENT_BACKEND` | the `claude` CLI | `host`, `srt` | `host` |
| `YESSION_SESSION_GIT_BACKEND` | the session's own git verbs: clone, fetch, switch, status, log, diff | `host`, `srt`, `seatbelt` | `srt` |
| `YESSION_SESSION_REPO_BACKEND` | a repo's `host:` sandbox | `seatbelt`, `srt` | none |

## Seatbelt, on a Mac

`seatbelt` is a Mac's backend. It confines with macOS's Seatbelt under a profile that Yession
writes. By default it keeps srt only as the proxy that filters egress. It opens no terminal yet, so a
terminal there runs each block as its own process ([GAPS.md](../GAPS.md) lists the rest). A session on
any other platform refuses to start with it.

[seatbelt.md](seatbelt.md) is the page for a host that runs sandboxes under it.

`YESSION_SESSION_SEATBELT_EGRESS` selects the proxy that holds the allowlist of a seatbelt
sandbox. `srt`, the default, starts srt's filtering proxy for each sandbox. `yession` uses the
session's credential proxy instead, and starts no srt. The proxy reads the allowlist as srt
reads it, and it checks each resolved address as srt checks it. A value that the session does
not know stops the session.

## Docker

A docker sandbox with a `build:` builds its image with `docker buildx build`, on the daemon's
own BuildKit. The session runs the docker CLI that `YESSION_BIN_DOCKER` names, else `docker` on
`PATH`, and that CLI needs the buildx plugin. The Nix package names a CLI that has it. The
build has no memory ceiling, because buildx ignores `--memory`.

## A repo's `host:` sandbox

`YESSION_SESSION_REPO_BACKEND` lets a repository run a sandbox on this host's own userland.
A repo's `yession.yaml` asks for that with a `host:` block. When you do not set the variable,
the session refuses such a sandbox, and each repo's sandbox must be a container. Set it to
`seatbelt` on a Mac, or to `srt` on Linux. `host` and `docker` are not values for it. A
`host:` sandbox has no memory limit and no process limit, so it is less than a container.
Select it for a repository that cannot build in a Linux container.

A `host:` block can name a `prepare:` command, for example the repository's `setup.sh`. The
session runs that command in the sandbox each time the sandbox starts, before any work. The
command holds what the sandbox's resources give it, and nothing more. So offer the resources
that such a script needs: a nix on `PATH`, and the hosts that it fetches from, for example.

## The git verbs

The git verbs work on checkouts that every work sandbox can write, `.git/config` included. Under
`srt` a program that config names runs with the git sandbox's reach: the repos directory, and
the git gateway as its only egress. `YESSION_SESSION_GIT_BACKEND=host` runs the verbs as you,
unconfined, so a work sandbox can then run a program as you through a checkout's
`filter.<driver>.smudge` ([GAPS.md](../GAPS.md)). Choose it only where srt cannot run.

On a Mac, `YESSION_SESSION_GIT_BACKEND=seatbelt` gives the verbs the same reach under the
profile that Yession writes. srt refuses some names of a work tree anywhere on the disk, such as
`.vscode` and `.mcp.json`. So under `srt` the clone runs with the filesystem unconfined, and its
egress stays the git gateway's route. Seatbelt refuses no name in the repos directory, so its
clone is confined like the other verbs.
