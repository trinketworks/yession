# Authorizing

Yession authenticates nobody itself. At start, it takes one named **trust rule** that
establishes each request's subject:

```sh
yession-manager --auth localhost         # single machine
yession-manager --auth trusted-headers   # an authenticating proxy in front
```

| `--auth` | Behaviour |
|---|---|
| *(absent)* / `none` | Denies every request, so an exposed endpoint cannot fall back to an unintended rule. |
| `localhost` | Any loopback request is the single unattributed subject `local`. |
| `trusted-headers` | The proxy in front asserts the user in canonical `x-yession-*` headers, trusted verbatim. The Manager listens on a unix socket (`--socket <path>`), and refuses to boot on a TCP port. |

An unknown name or option fails the boot, because an ignored `--auth` would refuse everyone.
Every bin answers `--help`.

`trusted-headers` replaces `localhost`. The two never compose. Behind a proxy that terminates
on loopback, every request is loopback, so a header-less request would become `local`. That is
the bypass the proxy exists to prevent.

## Where the Manager listens

A trust rule believes something about the connection, so it decides the door
(`Listener.admits` in `app/ProcessManager.fs`):

| `--auth` | Listener |
|---|---|
| `localhost` | A TCP port on loopback (`--port`, default 8321). It reads the peer address, which only TCP has. |
| `trusted-headers` | A unix socket (`--socket <path>`). A TCP port is refused at boot. |
| `none` | Either. |

Under `trusted-headers` a header is the subject, so it is true only if nothing but the proxy
could send it. A TCP port on loopback cannot say that. Every process on the host dials it as
loopback. So does a container whose network reaches the host loopback, which Colima's and
Docker Desktop's do. A socket's permissions can say it. The Manager makes the socket `0660`.
Give the proxy the Manager's user or group, and no sandbox or container a path to it.

Put the socket in a directory that no sandbox grant names: not under `--data-dir`, and not
under any path the resources profile mounts, reads or writes. srt hides every path a policy
does not name, so a confined command cannot reach a socket it cannot see. But on Linux a
`Socket` grant lets a confined command dial every unix socket it can see (srt reads no path
list there, [GAPS.md](../GAPS.md#security--trust)), and it runs as the Manager's uid, which the
socket's mode admits. A grant that names the socket's directory, or a directory above it,
hands that sandbox the Manager. The data directory is not such a place by construction: an
operator's profile can name any path, the data directory included. The Nix module
([nix.md](nix.md)) keeps the socket under `~/.local/state/yession`, apart from the data
directory.

`--socket` needs the public origin ([addressing.md](addressing.md)), because no browser dials a
socket. A session dials the socket for its control channel (`ControlEndpoint.Socket` in
`YESSION_LAUNCH`), and the public origin for OIDC discovery. A socket path is at most 104
bytes on macOS and 108 on Linux.

`--issuer-socket` is a second door, for the public front of the issuer
([addressing.md](addressing.md#the-issuer)). It serves the two documents that a relying party
fetches, and nothing that reads a header. So a front may map it to the internet. Never map the
Manager's own door there.

## The header scheme

The proxy translates its authenticator's output into these headers. Values are UTF-8. Node
lowercases the names:

```
x-yession-user            REQUIRED — the subject, a stable unique user identifier.
                          Absent or blank ⇒ 401.
x-yession-user-name       optional display name
x-yession-user-email      optional email
x-yession-user-picture    optional avatar URL
x-yession-user-claims     optional JSON object of additional claims, carried opaquely
                          — recorded, not yet policy
```

The claims object is the same one that `yession-enter --claims` gives the door of a session.
There, one key of it can hold grants that the session enforces
([who may enter](doors.md#who-may-enter-grants-in-the-claims)). On the HTTP door it is only recorded.

## What the trust rule decides about credentials

The rule also decides who **owns** a Claude or GitHub account connected for "all my sessions":

| `--auth` | "All my sessions" means |
|---|---|
| `trusted-headers` | That user. Nobody else's turn runs on it. |
| `localhost` | This deployment. One connection serves every visitor, browser, and device. |

Before you choose `localhost`, read [what it costs](#what---auth-localhost-costs-behind-a-proxy)
([ADR](../decisions/2026-08-10-local-scope.md)).

## What `--auth localhost` costs behind a proxy

A proxy that terminates on loopback makes every visitor the one subject `local`, and
`tailscale serve` is such a proxy. Nothing errors. The audit trail says `local` for everyone,
and any visitor's turn spends against the deployment's Claude account. This is coherent for
one person and a silent failure when a second person arrives.

Two bounds answer different questions:

- **`--secrets ephemeral`** — keep the sharing, lose the permanence: the credential dies with
  this Manager process.
- **`--auth trusted-headers`** — lose the sharing: each human owns their own credential.

## What a member can do

A member is a person that the proxy authenticates: on Tailscale, a login of the tailnet.

Under `trusted-headers`, identity is per human and sessions are shared by every member. The
rule establishes who is calling. Nothing then decides what that person may do, so every
authenticated member is an operator of every session. A member can:

- create, launch, stop and archive any session,
- join any session, read its whole event log and its terminals, drive its agent, and type
  into its sandboxes.

What stays the member's own is their credential. A turn and a lent token run on the credential
of the person who acted, so no member's turn spends another's Claude or GitHub account.

Two places cross that boundary:

- **A repository's `setup:` block** runs under the authority of whoever triggered the fold
  that started its sandbox: the person who added the repository, approved what its
  `yession.yaml` asks for, or otherwise ran a repo verb (`Authority.configuredBy` in
  `RepoSandboxes.foldOnce`, built by `Commands.startWorkSandboxCall`).
- **A webhook delivery** reaches every session whose filter matches, so one member's session
  reads another member's pull-request traffic.

So the deployment is for one team that shares its work. A per-session owner is not
implemented ([GAPS.md](../GAPS.md#security--trust)).
