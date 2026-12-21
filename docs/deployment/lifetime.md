# Session lifetime

```sh
yession-manager --idle-timeout 30m       # or 90s, 2h; absent means never
```

The Manager stops sessions that nobody uses. A session reports busy or idle over its control
channel (a connected peer, a running turn, a command, a non-empty queue, an open entry through
[its door](doors.md)). The Manager reaps on
**silence**, so no single report has to arrive. Two costs:

- A reaped launch loses its OAuth client registration and user bindings, so the next visitor
  signs in again: invisible under `localhost`, a repeat redirect under `trusted-headers`.
- A session that wedges after readiness is stopped as `NeverReported`, not diagnosed.

A reap is not the end of a watched pull request where hooks are declared
([webhooks.md](webhooks.md)). The session leaves a doorbell for each watch, and a delivery about the
pull request starts the session again while it is stopped, if its watcher's offline grant covers
it. An operator's stop or archive takes the doorbells away.

Reaping also gives rolling upgrades. Point `--spawn-bin` at a path that floats with your builds,
and sessions upgrade as they idle out, without the Manager restart that evicts everybody. A
[MAJOR](../../AGENTS.md#versioning) version difference refuses the launch, since the control
protocol may disagree. The refusal drains the running set and hands you that moment.
