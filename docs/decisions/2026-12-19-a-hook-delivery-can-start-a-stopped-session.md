# A hook delivery can start a stopped session

> Decided 2026-12-19 · Related:
> [2026-08-29-the-manager-relays-hooks-it-cannot-read.md](2026-08-29-the-manager-relays-hooks-it-cannot-read.md),
> [2026-11-05-a-connection-can-be-used-while-its-owner-is-away.md](2026-11-05-a-connection-can-be-used-while-its-owner-is-away.md),
> [src/Yession.Manager/HookWake.fs](../../src/Yession.Manager/HookWake.fs) — the doorbell and its rules,
> [app/GitHubPrs.fs](../../app/GitHubPrs.fs) — the doorbells a pull request watch leaves.

## Context

A watched pull request wakes the agent while the session process runs. Under `--idle-timeout`
the Manager reaps a session that nobody uses, and a watch does not count as use. The reap drops
the launch's hook subscriptions with its control secret, so the session hears nothing more until
somebody opens it. The offline grant ADR recorded this: a reaped session stays stopped.

What is missing is only the start. A session that boots already catches up: its first look
compares every watch with what its log last recorded, and a change found there wakes a turn.

## Decision

**A session can leave a doorbell with the Manager**: a hook subscription with a wake marker,
`SubscribeHook { filter, wake: { as } }`. The Manager keeps it on the session's record
(`SessionRecord.Wakes`), so it outlives the launch. A verified delivery that matches it starts
the session while it is stopped.

- **A ring carries nothing.** The delivery is not kept and not forwarded. The session catches up
  by itself, so a ring that repeats, arrives late, or stands for several changes costs a launch
  and loses nothing. The relay's own reasoning holds: a delivery says look, not what to think.
- **The Manager checks the person when the bell rings.** `as` is the session's word, as every
  subscription is. A ring starts the session only for a member of it whose offline grant covers
  it, read from the Manager's own records when the delivery arrives. A grant withdrawn stops the
  bell at once.
- **A launch that is up replaces the set.** An operator's stop or archive clears it. A reap, a
  crash and a Manager restart keep it, because those are the stops a doorbell is for.
- **The Manager bounds what one delivery does.** An empty wake filter is refused, and one
  delivery starts at most `HookWake.launchesPerDelivery` stopped sessions.
- **A pull request watch leaves two doorbells**, as the watcher: the repo and the pull request
  number (every pull request, review and review comment event), and, while it is open, the repo
  and its head commit (`check_suite`). The filter is narrower than the repo-wide subscription a
  running launch holds, because a start costs more than a look.

The Manager still learns nothing about GitHub. The paths are data in `GitHubPrs.fs`.

## Alternatives rejected

**Counting a watch with work under way as use, so the reaper keeps the session.** It holds a
process for hours of CI, and the session misses rolling upgrades while it waits.

**Forwarding the delivery to the launch it starts.** The poll is what produces every fact. A
second path that reads the body would be a second mechanism for one requirement.

**A Manager timer that starts sessions to look.** It covers deployments without hooks, but each
look is a launch. Recorded as a gap instead.

## Consequences

- Only a deployment with a hook endpoint pointed at by the provider gets this. A polling-only
  deployment's reaped session still sleeps until somebody opens it.
- A start runs the session's looks on the watcher's offline grant. The agent's turn also needs
  the person's Claude offline. Without it, the start records the change on the timeline and the
  roster, and the turn waits until somebody opens the session.
- The webhook secret now starts processes, not only notifies running ones. It was already the
  one credential `/hooks/` checks, and a replayed delivery is bounded: one start per idle window
  per session, and a turn only if the pull request did change.
