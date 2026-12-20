# Deployment

Before Yession is reachable from another machine, settle three things on the Manager:

- **who** the humans are
- **where** the Manager and its sessions answer
- **how long** connected credentials live

Sessions inherit all three through the environment. The interfaces are what Yession asks of
whatever sits in front of it. The integrations are worked examples that satisfy them.

---

## Checking a release

Each GitHub release carries `SHA256SUMS` beside its assets. The tarball and `SHA256SUMS` also
carry signed build provenance: which workflow, on which commit of this repository, made them.
Download the assets into one directory, then check them before you install the tarball:

```sh
sha256sum -c --ignore-missing SHA256SUMS
gh attestation verify yession-<version>.tgz --repo trinketworks/yession
gh attestation verify SHA256SUMS --repo trinketworks/yession
```

`sha256sum -c` proves that the downloads match the list. `gh attestation verify` proves that
this repository's release workflow made them. If either fails, do not install the tarball.

---

## Installing a release

The npm package is a release asset, `yession-<version>.tgz`. It carries `npm-shrinkwrap.json`,
which pins every production dependency to the version the release was tested with. Install it
like this:

```sh
mkdir -p ~/.local/share/yession
tar -xzf yession-<version>.tgz --strip-components=1 -C ~/.local/share/yession
(cd ~/.local/share/yession && npm ci --omit=dev)
npm i -g ~/.local/share/yession
```

The directory is the install. `npm i -g` links the commands to it, so do not delete the
directory. To upgrade, delete the directory, then run the same steps with the new tarball.

Do not run `npm i -g yession-<version>.tgz`. npm honours a dependency's shrinkwrap only when
the package came from a registry, so an install by path or URL resolves the version ranges
again and gets dependency versions no release was tested with. `npm ci` in the extracted
directory reads the shrinkwrap as its own lockfile.

A fix in a dependency therefore reaches you in a Yession release, not by reinstalling.

---

## Options and variables

The Manager takes what it **decides** as an option. What it **passes down** stays in the
environment, which a child inherits. So the Manager refuses a mistyped decision, and `--help`
is the list.

```sh
yession-manager --help                # what it accepts
yession-manager --check               # what it resolved to, then stop
yession-manager --check --detailed    # the same, plus what each setting and state means
```

`--check` launches nothing and binds no port (`checkOption` in `app/ManagerCli.fs`). Each
line says where its value came from: `set`, `default`, or `off` (the feature is not enabled).
Use it while you configure a deployment. Its last section lists every `YESSION_*` variable in
the environment, which is what a session sees. An unrecognised one is not refused, because the
examples use the prefix too (`YESSION_PROXY_PORT`, `YESSION_SERIAL_PORT`).

| shape | who sets it | example |
|---|---|---|
| an option | you, the operator, for this Manager | `--port`, `--idle-timeout`, `--data-dir` |
| `YESSION_MANAGER_URL` / `YESSION_SESSION_URL` | you, and every session reads them too | see §Addressing |
| `YESSION_BIN_*` | you or the package. It names an executable a session runs | `YESSION_BIN_GIT`, `YESSION_BIN_BWRAP` |
| `YESSION_SESSION_*` | you. It is per-session policy, today set once per host | `YESSION_SESSION_WORK_BACKEND`, `YESSION_SESSION_GIT_BACKEND`, `YESSION_SESSION_RESOURCES`, `YESSION_SESSION_DOORS`, `YESSION_SESSION_GRANT_CLAIM` |
| `YESSION_LAUNCH` | nobody — the Manager mints it per launch | — |

The Manager **refuses** a variable that moved onto the command line. The boot stops and names
the option to write instead. `app/Retirements.fs` lists the retired names and says why.

A session runs three sandbox families, and each has its own backend variable. A fourth
variable names the backend for a repo's `host:` sandbox. The session parses each at boot and
fails closed: a value that it does not know stops the session.

| variable | runs | values | default |
|---|---|---|---|
| `YESSION_SESSION_WORK_BACKEND` | the agent's terminals, blocks and `setup:` | `host`, `srt`, `seatbelt`, `docker` | `srt` |
| `YESSION_SESSION_AGENT_BACKEND` | the `claude` CLI | `host`, `srt` | `host` |
| `YESSION_SESSION_GIT_BACKEND` | the session's own git verbs: clone, fetch, switch, status, log, diff | `host`, `srt` | `srt` |
| `YESSION_SESSION_REPO_BACKEND` | a repo's `host:` sandbox | `seatbelt`, `srt` | none |

`seatbelt` is a Mac's backend. It confines with macOS's Seatbelt under a profile that Yession
writes. By default it keeps srt only as the proxy that filters egress. It opens no terminal yet, so a
terminal there runs each block as its own process (docs/GAPS.md lists the rest). A session on
any other platform refuses to start with it.

`YESSION_SESSION_SEATBELT_EGRESS` selects the proxy that holds the allowlist of a seatbelt
sandbox. `srt`, the default, starts srt's filtering proxy for each sandbox. `yession` uses the
session's credential proxy instead, and starts no srt. The proxy reads the allowlist as srt
reads it, and it checks each resolved address as srt checks it. A value that the session does
not know stops the session.

A docker sandbox with a `build:` builds its image with `docker buildx build`, on the daemon's
own BuildKit. The session runs the docker CLI that `YESSION_BIN_DOCKER` names, else `docker` on
`PATH`, and that CLI needs the buildx plugin. The Nix package names a CLI that has it. The
build has no memory ceiling, because buildx ignores `--memory`.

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

Under `seatbelt`, a sandbox lists each directory above the directory where it works, and
above each directory that the session gave it (its home, for example). Tools such as nix and
Fable list them. The sandbox gets the entry names of each one, and nothing that is in one. From `--data-dir` down, a directory is Yession's own. Above `--data-dir`, the sandbox
lists a directory only when every account on the host can list it. When one of them is
closed to some accounts, the sandbox does not start, and the refusal names the directory
([the decision record](decisions/2026-11-14-a-sandbox-lists-the-directories-above-its-tree.md)).

A home on macOS is closed to other accounts. So keep `--data-dir` out of a home on a host
that runs a sandbox under `seatbelt`: `/Users/Shared/yession`, for example. Then do these:

- Close the data directory to other accounts (mode 700). The Manager writes its files with
  the default mode. In a home, the home kept them private.
- Restart the Manager on a build that has this rule before you close the directory. A
  session learns the data directory from its Manager, and a session under an older Manager
  judges the data directory as one of the host's.
- Add the new place to the mounts of a docker daemon that runs in a VM. Colima mounts the
  home by default, and a `--mount` flag replaces that default. So name the home and the new
  place (`colima start --mount`). Without the mount, a container finds its checkout empty.
- Repair each git worktree that a sandbox made. A move changes the path of each checkout,
  and git writes the two ends of a linked worktree as absolute paths. One is the `.git`
  file of the worktree. The other is `worktrees/<name>/gitdir` in the `.git` directory of
  its repository. After the move, git in that worktree stops with "not a git repository".
  Put the new path in the two files. `git worktree repair` writes the same two files, but
  it runs as you in a checkout that a work sandbox wrote (see the git verbs, below).
- Make a clean build where a build cache holds the old path. A Python virtual environment
  is an example.

The git verbs work on checkouts that every work sandbox can write, `.git/config` included. Under
`srt` a program that config names runs with the git sandbox's reach: the repos directory, and
the git gateway as its only egress. `YESSION_SESSION_GIT_BACKEND=host` runs the verbs as you,
unconfined, so a work sandbox can then run a program as you through a checkout's
`filter.<driver>.smudge` (docs/GAPS.md). Choose it only where srt cannot run.

`YESSION_LAUNCH` is the launch's control secret. It grants custody of the session's secrets
and the right to register as an OIDC client. Setting it by hand impersonates a session. It
never reaches a sandboxed command.

`YESSION_SESSION_RESOURCES` names a **resources profile**. The profile holds named resources
that a repo's `yession.yaml` selects by name, so a repo cannot exceed what the operator
declared. `resources:` is what the host can offer. `always:` is what every sandbox holds
without asking: no repo has to name it and none can decline it. A resource that the profile
declares, and does not list under `always:`, is available and not granted.

The profile also names the **MCP servers** that every session on the host connects to,
under `mcp:`. A key is the server's name, which prefixes its tools (`mcp__serial__…`). `url`
is an absolute `http` or `https` url, and `description` is optional:

```yaml
mcp:
  serial:
    url: http://127.0.0.1:7333/mcp
    description: The bench's serial ports
```

A session reads the profile when it starts, so a change reaches a session at its next start.
The server's address carries no credential: a server that needs one is not yet supported.

A person can also connect an MCP server of their own, with their own credential. Its tools
reach only the turns that person starts. A person names a public `https` server. A session
refuses a server whose address, or whose name's DNS answer, is on this host's own networks
(loopback, link-local, private), because otherwise a person could use the session to reach
what only this host can. `mcp-people:` lists the hosts a person may name anyway, over `http`
or `https`:

```yaml
mcp-people:
  hosts:
    - wiki.internal
    - 10.0.0.5
```

The session looks the name up once, checks every address in the answer, and then dials only
those addresses. It never looks the name up again, so a resolver cannot answer the check one
way and the dial another. The name is still the request's `Host` and the name the server's
certificate is checked against. A name that does not resolve is refused, unless
`mcp-people:` lists its host.

When `HTTPS_PROXY` or `HTTP_PROXY` sends the request through a proxy (and `NO_PROXY` does not
exempt the host), the proxy resolves the name, so the session sends the request as written. An
answer the session's own resolver gives is still checked. What the proxy can reach is the
proxy's to restrict, as srt's does.

A resource can hold rules for a Seatbelt profile, under `seatbelt:`:

```yaml
resources:
  process-list:
    seatbelt:
      - (allow mach-lookup (global-name "com.apple.sysmond"))
  loopback:
    seatbelt:
      - (allow network-bind (local ip "localhost:*"))
      - (allow network-inbound (local ip "localhost:*"))
      - (allow network-outbound (remote ip "localhost:*"))
```

Each entry is one `(allow ...)` form in Seatbelt's own language, on one line. Yession checks
the shape of an entry (`SeatbeltAllow.parse` in `src/Yession.Domain/Resources.fs`). It does
not read what the rule allows, so a rule can open more than its resource's name tells a
reader. The loopback of a Mac is the host's own: a sandbox that holds the third `loopback`
rule can dial each service that listens there. Write a path in a rule as the kernel sees it
(`/private/tmp`, not `/tmp`).

Each profile denies the arguments and the environment of a process outside the sandbox
(`SeatbeltProfile.head` in `src/Yession.Domain/Seatbelt.fs`). A command holds the loan of a
person in its environment, so that deny keeps a loan in its sandbox. A rule of yours comes
after those denies. Seatbelt chooses between two rules for one operation in this order:

1. A rule that names the operation wins over a rule that names a family with `*`.
2. Between two rules for one name, a rule with a filter wins over a rule without one.
3. In each other case, the later rule wins.

So two kinds of rule open the arguments and the environment again for each process of your
user:

- a rule that allows `process-info*`, or one of its operations, with no filter.
  `(allow process-info-pidinfo)` is enough. With the filter `(target pgrp)`, the rule opens
  each process in the process group of a command, and a process outside the sandbox can be
  one of them. The filters `(target self)`, `(target children)`, `(target same-sandbox)` and
  `(target others)` opened no process outside the sandbox when we measured them.
- a rule that allows `sysctl-read` with a filter that covers the names `kern.procargs`,
  for example `(sysctl-name-prefix "kern.proc")`

`(allow sysctl-read)` with no filter does not open them. The `process-list` rule above
gives a sandbox the arguments of each process of the host: `pgrep -f` shows them.

A profile is version 3 of Seatbelt's language, and `sandbox-exec` reads each rule of yours
as version 3. It stops at a word that only version 1 knows. The sandbox then does not start,
and the refusal shows the word. These are the words that we found, each with what to write
in its place:

| version 1 | version 3 |
|---|---|
| `ipc-posix-shm` | `ipc-posix-shm*` |
| `ipc-posix-sem` | `ipc-posix-sem*` |
| `iokit-open` | `iokit-open-user-client` |
| `file-unlink` | `file-write-unlink` |
| `file-issue-extension*` | `file-issue-extension` |
| `(local unix-socket (subpath "/p"))` | `(subpath "/p")` |
| `(remote unix-socket (subpath "/p"))` | `(subpath "/p")` |
| `ipc-posix-shm-read-metadata` | nothing: the word allowed no operation |
| `mach-per-user-lookup` | nothing: the word allowed no operation |

Each form in the right column also compiles in version 1.

Version 3 refuses more than version 1 did. A profile allows by name what each process needs
(`SeatbeltProfile.essentials` gives each line and its reason). A sandbox had these
operations under version 1, and no profile allows them now, because no workload that we
measured needs one: `darwin-notification-post`, `fs-quota*`, `fs-snapshot-mount`,
`iokit-get-properties`, `iokit-open-service`, `mach-bootstrap`, `mach-cross-domain-lookup`,
`necp-client-open`, `nvram*`, `socket-ioctl`, `system-memorystatus-control` and
`system-necp-client-action`. A profile also allows a call to a policy of the kernel
(`system-mac-syscall`) for three policies only: `AMFI`, `Sandbox` and `Quarantine`. When a
tool needs one of these, the system log names the operation that the kernel refused
(`log stream --predicate 'sender == "Sandbox"'`), and a rule of yours can allow it, for
example `(allow iokit-get-properties)`.

We measured a profile on macOS 26.5.2 only. Nobody measured macOS 13, 14 or 15, where
`(deny default)` can leave a different set of operations open. Each word that version 3
added to a profile is in Apple's own profiles of macOS 12, or stands behind a guard that
leaves it out where macOS does not know it (`SeatbeltProfile.head`). When `sandbox-exec`
cannot read a profile, the sandbox does not start, and its refusal ends with the words of
`sandbox-exec`: `seatbelt sandbox failed: the supervisor of this sandbox ended with code 65
before it was ready. It said: sandbox-exec: ...`.

Only a sandbox under the `seatbelt` backend takes a rule. Each other confining backend
withholds it. A sandbox that `uses:` the resource then refuses to start, and a sandbox that
`wants:` it starts without the rule. So do not list such a resource under `always:` on a host
that also runs sandboxes under `srt` or `docker`. A rule with a word that Seatbelt does not
know stops the start of its sandbox, and the refusal shows what `sandbox-exec` said. A rule
that lets a signal out of the sandbox (`(allow signal)`) also stops the start: the stop of
such a sandbox would end processes of the host.

A resource can pass a device of the host into a container, under `device:`. Write one path
under `/dev`, or a list of them:

```yaml
resources:
  kvm:
    device: /dev/kvm
```

The container gets the device at the same path, and can read and write it. It gets no
capability for it: root in the container opens the node as it opens a file. A device reaches
the host's kernel, and each sandbox that holds it shares it, so only you grant one. A
repository selects it by name, and its user is not asked. Only the docker backend passes a
device through. A sandbox on another backend that `uses:` the resource refuses to start, and
one that `wants:` it starts without the device. `/dev/kvm` lets a repository's tests boot a
VM. On a virtual machine, the host has `/dev/kvm` only when its hypervisor offers nested
virtualization.

A resource can add capabilities of the Linux kernel to a container, under `capability:`. Write
one name, or a list of them. Write each name as docker does, without the prefix `CAP_`:

```yaml
resources:
  remote-ssh:
    capability: [ SETUID, SETGID, SYS_CHROOT ]
```

A container starts with three capabilities only: `CHOWN`, `FOWNER` and `DAC_OVERRIDE`. Yession
adds each name in the resource to those three. Yession still drops each other capability, and
`no-new-privileges` stays. A capability changes what root in the container can ask of the
kernel of the host, so only you grant one. A file of a repository cannot name a capability. A
repository selects the resource by name, and its user is not asked.

Yession checks the shape of a name when it reads the profile. It refuses a name with the
prefix `CAP_`, a name with a character that is not an upper case letter, a digit or `_`, and
the name `ALL`. Yession keeps no list of the names of the kernel. The daemon refuses a name
that its kernel does not have, and the sandbox then does not start. The refusal shows what
the daemon said.

Only the docker backend adds a capability. A sandbox on another backend that `uses:` the
resource refuses to start, and one that `wants:` it starts without the capability. So do not
list such a resource under `always:` on a host that also runs sandboxes on another backend.

The example above is what an `sshd` that runs as root needs. We measured OpenSSH 10.3 in the
`nixos/nix` image. With the three usual capabilities, `sshd` stops at
`chroot("/var/empty"): Operation not permitted`. With `SETGID` and `SYS_CHROOT` added, it
stops at `setresuid 74: Operation not permitted`. With all three names added, `sshd` reaches
the login. An `sshd` that runs as a different user than root needs none of them.

The same file may declare `sandboxes:` in the form a repo's `yession.yaml` uses
(`ConfigFile.parseSandboxes` in `src/Yession.Domain/Config.fs`). Boot prints the notes of
`ConfigAnalysis.fs` on what is legal but likely unmeant.

Each sandbox in the file exists in every session on this host from boot, on the session's
sandbox backend. These are ALL of a session's own sandboxes (`WorkSandboxes.create`). Yession
has no built-in sandbox. `default` is where a terminal that names no sandbox opens, and it
exists only if you declare it. Without it, a session has nowhere to run a command until a
repo's sandbox starts. Declare it with what it should hold: `wants: [ github ]` for `git push`
from a terminal.

The same file may bound every container on this host, under `container:`, in compose's
spelling: `mem_limit`, `pids_limit` and `cgroup_parent`. A repo's `mem_limit` and
`pids_limit` may be lower than yours, never higher. A higher one refuses the sandbox, and the
refusal names both values. A repo that names none gets yours. Only you name `cgroup_parent`.
A repo that writes it is refused ([technical-design.md
§4](technical-design.md#container-limits)).

The same file carries what you say about the agent, under `agent`. `agent.guidance` is
appended after the product's own system prompt on every turn, as the operator's words. It never
replaces that prompt, which already describes the build's tools and sandboxes. Write only what
this host knows: its conventions, what is slow here, and what must never be pushed where.

`agent.prompt` picks the strategy that assembles that prompt, from the strategies the build
has:

- `static`, the default: the product's sections and your guidance as one system prompt, and
  the turn's context (the time, the conversation, terminal activity, repo notes) as one
  message.
- `claude-code-like`: Claude Code's layout. The product's sections come first and are the
  same on every host. They include one more section from Claude Code: look at a UI change in
  a headless browser before you call it done, or say that you did not look. Your guidance, and
  a note on tools from other MCP servers, follow the SDK's dynamic boundary. The turn's
  context arrives as `<system-reminder>` blocks beside the message the turn answers.

`agent.network.allow` lists every host the agent's CLI may reach under srt
(`YESSION_SESSION_AGENT_BACKEND=srt`). It replaces the default list whole, so name the API
hosts in it too:

```yaml
agent:
  network:
    allow: [ api.anthropic.com, console.anthropic.com, claude.ai, docs.rs, "*.python.org" ]
  web-fetch: true
```

Without the block, the CLI reaches `api.anthropic.com`, `console.anthropic.com` and
`claude.ai`. An entry is a host (`docs.rs`), or `*.` and a domain for every subdomain of it at
any depth (`*.python.org`), either with an optional `:port`. Yession refuses anything else when
it reads the file: a scheme, a path, `**.`, an address range, `*.` over a top-level domain, and
an empty list. srt also refuses a host that resolves to a loopback, link-local or cloud
metadata address.

`*` alone allows every host: `allow: [ "*" ]`. srt refuses it, so a session with the agent
CLI under srt refuses to start with it. Under `host` the CLI is not confined, so it reaches
every host this machine reaches whatever the list says, and the session says so on its stderr
at boot. `agent.network.allow` replaces `YESSION_SESSION_AGENT_NET`, and a session that finds the
variable set refuses to start.

`agent.web-search: true` gives the agent Claude Code's `WebSearch` tool. The provider runs the
search, so the CLI reaches no new host. Turn it on only where your provider offers server-side
web search: the Anthropic API does, and a Bedrock or Vertex deployment may not.

`agent.web-fetch: true` gives the agent Claude Code's `WebFetch` tool. The CLI fetches the page
itself. Under srt, `agent.network.allow` is the whole of what it may read, and a fetch to
another host fails. Under `host`, a fetch reaches whatever this machine reaches: its loopback,
the Manager's port and every network the host is on. Both tools are off by default, and every other Claude Code
built-in (`Bash`, `Read` and the rest) stays out.

A session reads the file at boot and reports on its stderr which strategy it chose, whether
web search and web fetch are on, and the agent's network list. To say nothing about the agent, leave the block out. Yession refuses a block that says nothing. It
also refuses a strategy that the build does not have.

---

## Interfaces

### Authorizing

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

#### Where the Manager listens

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
list there, [GAPS.md](GAPS.md#security--trust)), and it runs as the Manager's uid, which the
socket's mode admits. A grant that names the socket's directory, or a directory above it,
hands that sandbox the Manager. The data directory is not such a place by construction: an
operator's profile can name any path, the data directory included. The module below keeps
the socket under `~/.local/state/yession`, apart from the data directory.

`--socket` needs the public origin ([§Addressing](#addressing)), because no browser dials a
socket. A session dials the socket for its control channel (`ControlEndpoint.Socket` in
`YESSION_LAUNCH`), and the public origin for OIDC discovery. A socket path is at most 104
bytes on macOS and 108 on Linux.

#### What the trust rule decides about credentials

The rule also decides who **owns** a Claude or GitHub account connected for "all my sessions":

| `--auth` | "All my sessions" means |
|---|---|
| `trusted-headers` | That user. Nobody else's turn runs on it. |
| `localhost` | This deployment. One connection serves every visitor, browser, and device. |

Before you choose `localhost`, read [what it costs](#what---auth-localhost-costs-here)
([ADR](decisions/2026-08-10-local-scope.md)).

### Credentials

At start, choose once how long a connected credential lives:

```sh
yession-manager --secrets ephemeral   # dies with this Manager
yession-manager --secrets durable     # persistence required, or refuse to boot
```

| `--secrets` | Behaviour |
|---|---|
| *(absent)* | Durable where the OS credential manager answers. In-memory, with a warning, where none does. |
| `durable` | A host with no usable credential manager refuses the boot rather than run a store that dies. |
| `ephemeral` | In-memory even where a credential manager exists. The Manager leaves an existing `secrets.json` unread. |

Unknown names fail the boot, as for `--auth`.

Durable secrets are one AES-256-GCM file in the data directory, `secrets.json`. The key comes from
the macOS Keychain, the Windows Credential Manager, or the Linux Secret Service. There is no key
file and no key variable. The same file lists the MCP servers people connect: the name and
address of each, in cleartext, because an address is configuration. Its key or sign-in is sealed
like any credential. Beside it, `records.json` holds what sessions keep for a person across
their sessions, sealed under the same key
([ADR](decisions/2026-11-01-records-are-a-third-family-of-the-store.md)). A Manager that cannot
read `records.json` (a newer build wrote it, or another key sealed it) says so at boot as
`yession.secrets.records_refused`, leaves it as it is, and opens the credentials without it.

**Roll back only with the file you had.** The file has a schema version. A Manager refuses a
`secrets.json` that a newer build wrote, and says so. A Manager from before the version 2
schema (generic secrets and connection credentials kept apart,
[ADR](decisions/2026-10-26-secrets-and-connections-are-two-families.md)) cannot: it reads the
newer file and, at its first write, drops every connected credential. Before an upgrade, copy
`secrets.json` and `records.json` out of the data directory. If you roll back (one `nix`
command), put those copies back in the same step. The Manager makes no copy itself: a copy would
outlive Disconnect. A Manager from before records does not read `records.json` and does not
change it.

#### Upgrading past v14.4.1-beta.1

v14.4.1-beta.1 is the first build with the version 2 store. At its first start, the Manager
converts a version 1 `secrets.json` itself and writes it back once. You convert nothing by hand.
Under `--secrets ephemeral` there is no file, so only step 2 applies.

1. Stop the Manager, and copy `secrets.json` out of the data directory.
2. Find every `{ secret: <name> }` in the `yession.yaml` files your sessions use
   (`rg -n 'secret:' --glob yession.yaml`). Since v14.4.1-beta.0 a reference reads only that
   session's own secrets. Fix each one whose value came from somewhere else:

   | The value came from | Now |
   |---|---|
   | the Manager's environment, or a user's secret | the agent writes it with `set_secret` in the session |
   | a connection (`github`, `claude-code`) | select the connection under `uses:` or `wants:`, and use `${github.token}` |

3. Deploy and start. The boot log has an `audit` line `yession.secrets.store_open` and no
   `store_open_failed`.
4. Check that `secrets.json` says `"version": 2`, and that the GitHub and Claude panels still show
   their connections.
5. A sandbox that refuses to start names the secret it is missing. Fix that reference as in step 2.

#### Your own key store

A headless server has no credential manager. It has something else: a cloud KMS, a Vault, a
TPM through `systemd-creds`. Name a helper, and the Manager keeps its key through that instead:

```sh
yession-manager --secrets durable --keystore exec:/usr/local/bin/yession-keystore
```

The Manager runs the helper once per operation, with the operation as its one argument. The
protocol is the one git and Docker credential helpers use:

| Call | Contract |
|---|---|
| `<helper> get` | Print the stored payload to stdout, or nothing when there is none yet. Exit 0. Exit non-zero when the backend failed, and say why on stderr. |
| `<helper> set` | Read the payload from stdin and store it. Exit 0 only once it is durable. |

The payload is opaque text, a few hundred bytes. It travels on stdin and stdout and nowhere
else: never as an argument, never in a variable. The helper inherits the Manager's environment
and runs as its user, so an instance role or a Vault token the Manager's process has, the
helper has. A helper that exits non-zero does not fail the boot. The Manager retries every 30
seconds and says so, the way it waits out a locked keychain, so a role whose credentials arrive
after the service starts is fine. A helper that answers something that is not a payload, or that
has not answered in 30 seconds, fails the open.

A twelve-line helper over AWS KMS: `set` runs `aws kms encrypt` on stdin and writes the
ciphertext to a file beside the data directory, `get` runs `aws kms decrypt` on that file. The
key at rest is then ciphertext under a key that never leaves KMS, every unwrap is in CloudTrail,
and disabling the KMS key makes every stored credential unreadable at once. What a helper does
not change: the raw key is in the Manager's memory between `get` and its import, as it is
between the credential manager's answer and the same import.

`--keystore keyring` is the default. `--keystore` with `--secrets ephemeral` is refused: a key
store nobody opens is a setting that silently did nothing.

#### The header scheme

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
([§Who may enter](#who-may-enter-grants-in-the-claims)). On the HTTP door it is only recorded.

### Session lifetime

```sh
yession-manager --idle-timeout 30m       # or 90s, 2h; absent means never
```

The Manager stops sessions that nobody uses. A session reports busy or idle over its control
channel (a connected peer, a running turn, a command, a non-empty queue, an open entry through
[its door](#the-door-of-a-session)). The Manager reaps on
**silence**, so no single report has to arrive. Two costs:

- A reaped launch loses its OAuth client registration and user bindings, so the next visitor
  signs in again: invisible under `localhost`, a repeat redirect under `trusted-headers`.
- A session that wedges after readiness is stopped as `NeverReported`, not diagnosed.

A reap is not the end of a watched pull request where hooks are declared
([§Webhooks](#webhooks)). The session leaves a doorbell for each watch, and a delivery about the
pull request starts the session again while it is stopped, if its watcher's offline grant covers
it. An operator's stop or archive takes the doorbells away.

Reaping also gives rolling upgrades. Point `--spawn-bin` at a path that floats with your builds,
and sessions upgrade as they idle out, without the Manager restart that evicts everybody. A
[MAJOR](../AGENTS.md#versioning) version difference refuses the launch, since the control
protocol may disagree. The refusal drains the running set and hands you that moment.

### The door of a session

A session can have a **door**: a UNIX socket on the host. A program on the host that dials the
door runs one command in one sandbox of the session, with the bytes of the command connected
([decision](decisions/2026-11-22-a-sandbox-has-a-door-on-a-socket.md)). A deployment uses the
door to give a person a way into a sandbox that Yession does not know, for example SSH.

```sh
YESSION_SESSION_DOORS=/run/yession/doors yession-manager …
```

- Each session listens at `<directory>/<session id>.sock`, with mode 0660. The session makes
  the socket when it starts and removes it when it ends. You make the directory.
- With no variable, a session has no door.
- The owner and the mode of the directory are the trust of the door. A process that can dial
  the socket can run a command in each sandbox of the session, with the environment of that
  sandbox. Give the directory to the account that runs the Manager and to nobody else.
- Keep the directory out of `--data-dir` and out of each path that a resource grants. A sandbox
  that can see the socket can dial it. A session refuses to start with a directory in the data
  directory.
- Keep the path short. A socket path has 103 bytes at most on macOS and 107 on Linux, and a
  session id has 26 characters. A session refuses to start with a longer path.
- The Manager reads its environment when it starts. A change of the variable needs a Manager
  restart.

`yession-enter` dials the door:

```sh
yession-enter --door <socket> --as <subject> [--claims <json>] --via <label> [--bare] <sandbox> -- <command> [argument ...]
yession-enter --door <socket> --as <subject> --via <label> --offer <address> <sandbox>
```

- `<socket>` is the `door` field of the sandbox's announcement
  ([§The registry stream](#the-registry-stream)).
- `<sandbox>` is the name of the announcement: `default`, or `owner/repo:dev`.
- The input, the output and the error output of `yession-enter` are those of the command. No
  byte changes. The command runs behind the entrypoint of the sandbox, in its directory, with
  its environment.
- `--as` names who enters, and `--via` says how they came (`ssh`, for example). The session
  records the two words (`sandboxEntered` and `sandboxLeft` in its log) and does not check
  them. Take the subject from a source that the sandbox cannot write.
- `--claims` is a JSON object that the authenticator of the deployment asserts about the
  subject, the same object as `x-yession-user-claims`. The session records it in
  `sandboxEntered`. With `YESSION_SESSION_GRANT_CLAIM` set, one key of it decides the entry
  (below). `yession-enter` refuses claims that are not a JSON object (exit 2). A session of a
  build before this option ignores it.
- `--bare` starts the command with no entrypoint before it. The command then has the
  environment of the sandbox and not what the entrypoint adds, for example the `PATH` of a
  development shell. Use it for a command that starts many times and finds its tools by
  their full paths. A session of a build before this option ignores it.
- The session refuses a sandbox that does not run. An entry does not start a sandbox.
- `--offer <address>` runs no command. It tells the session the address that a person uses
  to come this way, for example `ssh -p 22005 root@host`, and the page of the session shows
  that text on the sandbox. Give no `--` and no command. `yession-enter` stays until
  something ends it, and the session then takes the address off the page. One sandbox has
  one address for each `--via` label, and one session holds 16 addresses at most. The
  session shows the text and gives it no meaning.
- One session has 16 open entries at most.
- When `yession-enter` ends, the session ends the command.

| Exit code | Meaning |
| --- | --- |
| the code of the command | The command ended. |
| 2 | The command line is wrong. |
| 125 | `yession-enter` cannot reach the door, or the door closed before the command ended. |
| 126 | The session refused the entry. The error output has the reason. |
| 255 | The command ended with no exit code: a signal ended it, or it could not run. |

The session does not record the bytes of an entry (docs/GAPS.md).

#### Who may enter: grants in the claims

```sh
YESSION_SESSION_GRANT_CLAIM=example.com/cap/yession yession-manager …
```

With this variable, a session admits an entry only by a grant in its claims
([decision](decisions/2026-12-11-an-entry-is-admitted-by-a-grant-in-its-claims.md)). The
variable names the key of the claims object that holds the grants. Its value is a list of
grant objects:

```json
{ "example.com/cap/yession": [ { "enter": ["*"], "via": ["ssh"] },
                               { "enter": ["octo/hello:*", "default"] } ] }
```

- `enter` is a list of patterns: `*` names each sandbox, `owner/repo:*` each sandbox of that
  repo, and a name (`default`, `owner/repo:dev`) one sandbox. A star anywhere else is refused.
- `via` is optional. With it, the grant opens only these labels (`--via`). An empty list opens
  none.
- An entry is admitted when one grant names its sandbox and, if the grant has `via`, its label.
  The session records that grant in `sandboxEntered` (`allowedBy`).
- An entry with no claims, no grant at the key, or no grant that admits it, is refused: exit
  126, and the reason on the error output.
- A value at the key that is not a list of grants is refused, and so is the entry. So is a
  grant with no `enter`, a pattern of another form, or a field other than `enter` and `via`: a
  build that ignored such a field could admit more than the policy meant.
- `--offer` is not an entry, and needs no grant.
- Unset, nothing changes: the claims are recorded and decide nothing.

The grant is only as true as the claims, and the claims are only as true as the part of the
deployment that dials the door. The trust is still the permissions of the socket. With
Tailscale, the grant is an app capability in the tailnet policy, and the deployment passes the
peer's `CapMap` (`tailscale whois --json`) through as the claims.

[`examples/ssh`](../examples/ssh/) composes the door, the `sandbox` announcement and `sshd -i`
into SSH access to a sandbox. It has a follower that keeps one process for each announcement,
which a deployment can use for other kinds too.

#### Example: SSH into a sandbox across a tailnet

This deployment runs on one host that is a node of a tailnet. A person runs
`ssh -p 22005 root@host` and is in the sandbox. The person installs nothing. The three
programs are those of [`examples/ssh`](../examples/ssh/), and its README has each detail.

The operator offers one resource, and a repository selects it with `wants: [ remote-ssh ]`:

```yaml
# resources.yaml
resources:
  remote-ssh:
    mount: { from: /var/lib/yession-ssh/share, at: /run/yession-ssh, mode: read }
    capability: [ SETUID, SETGID, SYS_CHROOT ]   # only for a sandbox that runs as root
```

```
/var/lib/yession-ssh/share/
  serve                      # from examples/ssh. No keys: the tailnet policy is the list.
```

The Manager gives each session a door and names the key of the grants, and one service
follows the registry stream:

```sh
YESSION_SESSION_DOORS=/var/lib/yession/doors \
YESSION_SESSION_GRANT_CLAIM=example.com/cap/yession yession-manager …

node follow.mjs --manager unix:/var/lib/yession/manager.sock --as ssh-follow \
  --kind sandbox --where state=running --where resources~remote-ssh \
  --run /etc/yession-ssh/node
```

`/etc/yession-ssh/node` runs one time for each sandbox that selected the resource. It
chooses a port and keeps a listener on that port of the tailnet address of the host:

```sh
#!/bin/sh
set -eu
port=$(/etc/yession-ssh/port-for "$YESSION_SESSION_ID" "$YESSION_ANNOUNCEMENT_NAME")
exec node listen.mjs --listen "$(tailscale ip -4):$port" \
  --whois 'tailscale whois --json' --via ssh \
  --as ssh-prepare --claims '{"example.com/cap/yession":[{"enter":["*"],"via":["ssh"]}]}' \
  --address "ssh -p $port root@host" \
  --prepare '/run/yession-ssh/serve --prepare' --bare \
  -- /run/yession-ssh/serve --prepared --for '{subject}' --trusted
```

What each part gives:

- **The tailnet** decides who can reach a port, and proves the address of each peer. The
  listener is on the tailnet address and not on loopback, so no ingress is between the two
  and the system gives the listener the address of the peer.
- **The tailnet policy** is the access list. A grant gives a group the ports and an app
  capability that says which sandboxes it may enter:

  ```json
  { "src": ["group:platform"], "dst": ["tag:delivery-host"], "ip": ["tcp:22000-22015"],
    "app": { "example.com/cap/yession": [{ "enter": ["*"], "via": ["ssh"] }] } }
  ```

- **`listen.mjs`** asks `tailscale whois` for the login of that address. That login is the
  subject that the session records, and the `CapMap` of the same answer is the claims
  (`yession-enter --claims`). The session admits the entry only by a grant in them
  ([§Who may enter](#who-may-enter-grants-in-the-claims)). `--as` and `--claims` are the
  subject and the grant of the one entry of `--prepare`, which no peer makes. A peer that the tailnet does not know gets no entry. A
  peer on the host itself gets no entry: each process of the host has the addresses of the
  host, so such a peer proves no name.
- **`serve --for --trusted`** lets that login in with no key, because the host already
  proved the name. The policy of the tailnet for the ports is thus the full list of who can
  enter. `--trusted` needs a sandbox that runs as root, or a user whose password field in
  `/etc/passwd` the image left empty. With no `--trusted`, `serve --for` lets the login in
  only with a key from its own file. The keys are on a read-only mount, so the sandbox
  cannot add one.
- **The session** records `sandboxEntered` and `sandboxLeft` for each connection, and the
  list of places on its page says who is in a sandbox now.
- **`--address`** puts the command line on the page of the session, on the sandbox, so a
  person does not ask the operator for the port (`yession-enter --offer`).
- **`--prepare` and `--bare`** keep the entrypoint of the sandbox out of each connection. The
  entrypoint runs one time, and `serve --prepared` uses the `PATH` that it gave.

The limits of this example:

- A person on the host itself cannot use the address. That person has the host, and enters
  a sandbox with `yession-enter`.
- The listener stops when the host has no tailnet address at the start of the script.
- The set of ports is the limit on the number of sandboxes that have SSH at one time.

**Behind an ingress.** A listener on loopback behind `tailscale serve --tcp
--proxy-protocol=2` gets the address of the peer from a PROXY header
(`listen.mjs --proxy-protocol`). Each process on the host that can dial the loopback port
can write a header, and thus a login. Do not use `--trusted` there. With keys, such a
process cannot log in without the private key of that login, but it can make the session
record that the login entered. `tailscale serve` does not send the header to a UNIX socket,
so a socket in a private directory cannot replace the port.
- The page shows the address in its sidebar, under the environment. A person unfolds the
  sandbox there and copies the address. The address is the text that the deployment gave
  with `--address`, so the host name in it is the choice of the deployment.

### Addressing

A deployment is either **loopback** (nothing set, everything on `127.0.0.1`) or **fronted**
(both set, everything public). The Manager refuses a half-set pair at boot, because either half
alone points somebody at loopback. The header of `src/Yession.Domain/PublicAccess.fs` and the
[ADR](decisions/2026-08-28-deployment-fronts-everything-or-nothing.md) give both failures.

```sh
YESSION_MANAGER_URL=https://example.com          # the Manager: scheme + host, no path
YESSION_SESSION_URL=https://example.com/s/{id}   # sessions: a template
```

#### The Manager

Use scheme + host, with an optional port and **no path**. The Manager's routes are
origin-anchored and its issuer is a concatenation base, so it rejects a prefix. That is what
lets the Manager share an origin with its sessions: the Manager owns `/` and sessions own
`/s/*`.

The Manager is the OIDC issuer that sessions redirect users through, so browsers must reach
the origin. It must also resolve **from this host**. Every session runs OIDC discovery, JWKS,
and token requests against it at boot, and refuses to half-start if it cannot. Split-horizon
DNS or a proxy on an external interface only fails registration.

#### Sessions

The URL is a template over `{id}` (the session id) and `{port}` (its OS-assigned port), which
is what the registry stream publishes:

```sh
YESSION_SESSION_URL=https://example.com:{port}         # a port mirrored per session
YESSION_SESSION_URL=https://{id}.sessions.example.com  # a subdomain per session
YESSION_SESSION_URL=https://example.com/s/{id}         # a path per session
```

Yession refuses a template with no placeholder, since every session would share one address.
`{port}` may appear in the authority but never in the **path**: a session must know its mount
before it binds, because the mount fixes its `<base href>`, cookie `Path`, and stripped prefix.

#### Prefer `{id}`

A `{port}` template gives a session a new origin per launch, and the browser partitions
storage by origin, so what it wrote while the session was away is stranded. The shell then
emits `<meta name="yession-ephemeral-storage" content="1">`, and the client stops promising a
sync it cannot deliver. Under `{id}`, the promise holds. Everything already sent is on the
server either way.

#### The registry stream

The stream sends full snapshots, never deltas. A subscriber applies each frame whole, and a
missed frame costs nothing:

```sh
curl -sN http://127.0.0.1:8321/sessions/stream
# data: {"sessions":[{"id":"local-session","name":"…","port":57239,"pid":95225}]}
curl -sN --unix-socket /var/lib/yession/manager.sock \
  -H 'x-yession-user: tracker' http://yession/sessions/stream      # under trusted-headers
```

The trust rule gates the stream like every management route. Under `trusted-headers`, every
caller on the Manager's socket (a proxy binding, a health check, a tracker) asserts an
`x-yession-user` that names what it is, or gets 401s and no frames. Under `localhost`, nothing
reads the header.

The template is not on the wire. The deployment applies its own to `id` and `port`, so the
prefix has one home. [`examples/proxy/main.mjs`](../examples/proxy/)
is a reference reconciler. [§Tailscale](#tailscale) composes it.

##### Announcements

Each entry has an `announcements` list. An announcement is a fact that the session tells the
hosts of the deployment. The Manager relays it and does not read its `data`
([decision](decisions/2026-11-22-a-session-announces-and-the-manager-relays.md)):

```json
{ "id": "local-session", "name": "…", "port": 57239, "pid": 95225,
  "announcements": [
    { "kind": "sandbox", "name": "octo/hello:dev",
      "data": { "state": "running", "backend": "docker", "resources": ["ca", "github"] } } ] }
```

- `kind` says what the announcement is about. `name` says which one. One session has at most
  one announcement for each pair of `kind` and `name`.
- `data` is a JSON object. Its fields belong to the kind.
- The list is empty for a session that announced nothing. A Manager older than the field
  sends no list.

A session announces the kind `sandbox` for each sandbox that it has:

| Field of `data` | Value |
| --- | --- |
| `state` | `running`, or `not-running` for a sandbox that the session has and that does not run now. |
| `backend` | The backend of the sandbox, for example `docker` or `seatbelt`. |
| `resources` | The names of the operator's resources that the sandbox holds on this host. |
| `door` | The socket of the session's door, for `yession-enter --door`. Absent when the session has no door ([§The door of a session](#the-door-of-a-session)). |

A program that follows announcements obeys these rules:

1. Apply each frame whole. An announcement that is not in the newest frame is gone. A session
   that is not in the newest frame is gone, with each of its announcements.
2. Ignore a kind that you do not know.
3. Ignore a field of `data` that you do not know. A newer session can add a field.
4. Identify an announcement by the session `id`, the `kind` and the `name`.
5. Trust an announcement as much as you trust the session. The Manager checks the size of an
   announcement, and does not check that it is true.

---

## Integrations

### GitHub

A session clones over HTTPS and watches pull requests with a credential that a person signs in
for from inside the session. There is no default client id. Register your own GitHub App, or
the only way in is to paste a token.

Register an App (not an OAuth App), and:

- **Enable device flow** — the session runs it. The code exchange needs a client secret that
  the Manager's public-client broker cannot carry.
- **Set no callback URL that matters, generate no client secret** — Yession uses neither.
- **Install it on the repositories it should reach** — a device-flow token sees the
  intersection of the user's access and the App's installations. Nothing in Yession re-checks
  that.
- **Give it the repository permissions a session spends**, because a user-to-server token
  can do no more than the App can:
  - *Contents: read and write* — clone, fetch and push through the git gateway, and a merge.
  - *Pull requests: read and write* — watch, open (`create_pr`), and merge (`merge_pr`: auto
    merge, the merge queue, and a direct merge alike).
  - *Checks: read* — the check-runs rollup a watched pull request reports.
  - *Metadata: read* — granted to every App. The picker reads the repository listing.
  - *Email addresses: read* (an account permission), optionally. Without it, the commit
    identity from the profile carries the account's `noreply` address, not its public one.

  GitHub mints the token without a missing permission. The verb that needed it fails, and
  Yession passes GitHub's 403 or 404 through in words.
- **Leave user-token expiration on** — the Manager holds the refresh token and rotates it
  before each turn. With expiration off, the token is permanent, and nothing tells you which
  setting you registered.
- **Point its webhook at `<YESSION_MANAGER_URL>/hooks/github`** if you declared a hook
  endpoint ([§Webhooks](#webhooks)), with the secret the manager page shows, and subscribe it
  to the **Pull request**, **Pull request review**, **Pull request review comment** and
  **Check suite** events (Checks: read). Without the hook, polling still works. A hook
  advances its clock, and starts a reaped session whose pull request moved.

Then name the client id:

```
YESSION_GITHUB_CLIENT_ID=Iv1.0123456789abcdef
```

If you leave it unset, the sign-in surface says so and offers the paste path. A pasted
`github_pat_…` or `ghp_…` token works and **bypasses the installation rule** (recorded in
[GAPS.md](GAPS.md)). Where device flow exists, Yession refuses a pasted `ghu_…` or `gho_…`
token, since it expires in hours and cannot rotate.

`YESSION_GITHUB_DEVICE_URL`, `YESSION_GITHUB_TOKEN_URL`, `YESSION_GITHUB_USER_URL` and
`YESSION_GITHUB_API_URL` override the four endpoints, for the test suites.

### Webhooks

The Manager takes signed deliveries and hands them to the sessions that asked, without reading
them. A session declares a filter over paths, and the Manager matches it
([ADR](decisions/2026-08-29-the-manager-relays-hooks-it-cannot-read.md)). A session can also
leave a doorbell: a filter the Manager keeps after the session stops. A delivery that matches
one starts the session, at most four from one delivery
([ADR](decisions/2026-12-19-a-hook-delivery-can-start-a-stopped-session.md)).

```sh
yession-manager --webhook github --webhook 'linear=linear-signature:hex'
```

Linear signs in its own `linear-signature` header, in hex, with no prefix. Its endpoint
therefore carries a signature override (see below). GitHub uses the default.

The Manager serves each endpoint at `<YESSION_MANAGER_URL>/hooks/<name>`, so this needs a
fronted deployment. The manager page shows each endpoint's address and signing secret. The
Manager derives the secret from the credential manager's key, so it refuses endpoints under an
ephemeral store: a secret that changed at every restart would break deliveries silently.

To rotate, bump the counter. The Manager accepts the new secret and the one before it until
the next bump:

```sh
yession-manager --webhook github@1
```

The manager page shows each endpoint's declaration back to you, canonicalised. It is the only
place where the current rotation is visible.

Verification is HMAC-SHA256 over the raw body, in hex, in `X-Hub-Signature-256` behind
`sha256=` (the WebSub convention, which GitHub uses). For a sender with another header,
encoding or prefix, such as Shopify, add an override after an `=`:

```sh
yession-manager --webhook 'shopify=x-shopify-hmac-sha256:base64:'
```

The grammar is `name[@rotation][=header:encoding[:prefix]]`. A name is letters, digits, `-`,
and `_`. The signature part splits on its first two colons only, so a prefix may hold anything,
`sha256=` included. The option splits on its FIRST `=`.

Not supported: schemes that sign a timestamped string (Stripe `<t>.<body>`, Slack
`v0:<ts>:<body>`). `SignatureSpec` in `app/WebhookRelay.fs` says why.

### Tailscale

The deployment has one origin, behind one reverse proxy of your own. The Manager answers at `/`
and each session at `/s/<id>`:

```
browser ──tailnet──▶ tailscale serve ═════▶ your proxy ═════┬══▶ manager      /
                     TLS + identity   socket   one mapping    socket
                                                            └──▶ session i    /s/<id>
                                                                 TCP, loopback
```

`serve` holds one mapping: TLS on the tailnet, and who is calling. Routing, identity
translation, and stripping live in the proxy. Both hops that carry an identity are unix
sockets (`═`): `serve` to the proxy, and the proxy to the Manager. Nothing on a TCP port
believes its peer. The sessions' ports authenticate by cookie and token, not by peer. [`examples/proxy`](../examples/proxy/README.md)
has the pieces and how to run them
([ADR](decisions/2026-09-03-one-proxy-in-front.md)). This section describes what they
implement, for a deployment on another proxy.

#### Authorizing

**Use `--auth trusted-headers`.** `serve` asserts the calling tailnet user on every request and
**overwrites** any such header that a client sent. This makes the headers trustworthy:

```
Tailscale-User-Login        the user's login name
Tailscale-User-Name         display name
Tailscale-User-Profile-Pic  avatar URL (empty where the account has none)
```

With `--accept-app-caps=<name>[,<name>…]` (Tailscale 1.92 and later), `serve` also sends the
caller's app capabilities from the tailnet policy, as a JSON object of each named capability
that the caller holds:

```
Tailscale-App-Capabilities  {"example.com/cap/yession":[{"enter":["*"],"via":["ssh"]}]}
```

It deletes any such header that a client sent, and sends none for a caller that holds none of
the names. The value is RFC 2047 encoded when it has a character that is not ASCII.

`serve` does not touch `x-yession-*`, so a forged `x-yession-user` reaches the proxy intact.
The translation below is therefore also the strip. `serve` cannot rename headers, so the proxy
does it on the Manager's route. The Caddy form, with its reasons, is the `handle` block in
[`examples/proxy/caddy/Caddyfile`](../examples/proxy/caddy/Caddyfile):

| header | the proxy |
|---|---|
| `x-yession-user` | sets it from `Tailscale-User-Login` |
| `x-yession-user-name` | sets it from `Tailscale-User-Name` |
| `x-yession-user-picture` | sets it from `Tailscale-User-Profile-Pic` |
| `x-yession-user-claims` | sets it from `Tailscale-App-Capabilities` |
| `x-yession-user-email` | deletes it |
| `tailscale-*` | deletes it |

- **Set what `serve` asserts, delete what it does not** — a set replaces the client's value.
  Delete email by name, or a client chooses its own. The claims are `serve`'s or empty: with
  no `--accept-app-caps`, or a caller with none of the names, the header is empty. The
  Manager records the claims and does not enforce them
  ([§The header scheme](#the-header-scheme)).
- **Delete by name, not `-x-yession-*`** — Caddy applies deletions after sets, so the wildcard
  strips what was just asserted. The fronted browser case in `tests/Yession.Tests/Browser.fs`
  measures this.
- **Every door that carries an identity is a socket** — the proxy believes
  `Tailscale-User-Login` and the Manager believes `x-yession-user`, so each listens where
  only its asserter can dial. A TCP port on loopback is dialled by every local process and
  by a container that reaches the host loopback. The Manager refuses one under
  `trusted-headers` ([§Where the Manager listens](#where-the-manager-listens)). The proxy's
  is the Caddyfile's `bind`.

The mapping is a socket target, run as root:

```sh
sudo tailscale serve --bg --https=8321 unix:/var/lib/yession/proxy.sock
# with the claims: the app capabilities of the caller that the policy grants
sudo tailscale serve --bg --https=8321 --accept-app-caps=example.com/cap/yession \
  unix:/var/lib/yession/proxy.sock
```

Two constraints decide whether that works on a host:

- **Tailscale 1.98.9 or later runs a socket target only from a root `serve`** (security
  bulletin TS-2026-005). Run the command once with `sudo`. The mapping persists in
  tailscaled's state. On 1.102 every change to `serve` is a root action, TCP targets
  included: the CLI refuses an operator too, with `must be root, or be an operator and able to
  run 'sudo tailscale'`.
- **The sandboxed macOS app cannot dial a socket.** The Standalone and App Store builds fail at
  request time with `dial unix …: connect: operation not permitted` (tailscale/tailscale#21900,
  open on 1.104.1). Use the open-source `tailscaled` on macOS, which is not sandboxed. While
  either app also runs, the bare `tailscale` CLI talks to the app, not to `tailscaled`.
  `tailscale --socket /private/var/run/tailscaled.socket` reaches the daemon: the CLI looks
  for the app only when `--socket` is its default `/var/run/tailscaled.socket`, and on macOS
  the two paths are one file.

On a host that must keep the sandboxed app, the alternative is the `caddy-tailscale` plugin. It
makes the Caddy site its own tailnet node (`bind tailscale/<name>`), so no ingress sits between
the tailnet and the proxy. Its `tailscale_auth` directive takes the user from the connection
itself, through tailscaled, and not from a header: replace the three `header_up` sets with
`tailscale_auth` and set `x-yession-user` from `{http.auth.user.tailscale_login}`. The Manager's
socket stays. The plugin is experimental, and this repository neither packages nor tests it.

Session routes carry none of this. A session authenticates through the Manager as OIDC issuer,
never by header, so a proxy that can only forward still fronts sessions correctly.

Callers on the Manager's socket assert themselves
([§The registry stream](#the-registry-stream)), for example
`main.mjs --manager unix:<path> --as proxy-map`.

> Verified against a live tailnet, on macOS with HTTPS certificates. Over a TCP mapping, on
> Tailscale 1.102.3: the identity headers, the overwrite, the `x-yession-*` pass-through, the
> deletion ordering, and the composition below with a Manager and a session behind it. Over
> the socket mapping, on 2026-10-25, with the open-source tailscaled 1.102.4 under nix-darwin:
> the whole operator checklist of PR #1508, from the Manager refusing a TCP port under
> `trusted-headers` to a forged `x-yession-user` audited as the real tailnet login and a
> session's terminal reaching GitHub. Every pull request re-verifies the Caddy half over both
> sockets, against whichever Caddy the dev shell pins, with a TCP-to-socket relay standing in
> for `serve`.

##### What `--auth localhost` costs here

`serve` terminates on loopback, so every tailnet visitor becomes the one subject `local`.
Nothing errors. The audit trail says `local` for everyone, and any visitor's turn spends
against the deployment's Claude account. This is coherent on a personal tailnet and a silent
failure when a second person arrives.

Two bounds answer different questions:

- **`--secrets ephemeral`** — keep the sharing, lose the permanence: the credential dies with
  this Manager process.
- **`--auth trusted-headers`** — lose the sharing: each human owns their own credential.

##### What a tailnet member can do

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
implemented ([GAPS.md](GAPS.md#security--trust)).

#### Addressing

Make one `serve` mapping, once, to your proxy, and set both URLs to the tailnet origin
([§Addressing](#addressing)). The commands are in
[`examples/proxy`](../examples/proxy/README.md#running-it).

The proxy routes `/s/<id>` to the session's port **without stripping the mount**. A session
serves under its mount: it answers at `/s/<id>/…` and returns 404 at `/`. In Caddy, therefore,
use `handle`, never `handle_path`, with the bare port upstream.

Use `--https` where the tailnet issues certificates. Derive the scheme in both URLs from one
variable, or the Manager and its sessions become two origins. A browser also withholds the
Cache API and service workers outside a secure context, so over plain HTTP a session keeps no
history on the device and cannot open cold offline. Loopback is a secure context, so the
default is unaffected.

##### Keeping the session routes in step

A session's port is OS-assigned per launch, so a process writes its route.
[`examples/proxy`](../examples/proxy/README.md#running-it) has the reconciler and its command.
Any reconciler against the stream should keep three rules:

- **Render the whole set, every frame** — a frame is the running set, so a reaped-and-relaunched
  session (same path, new port) can never leave a route aimed at a dead port. Rewrite only on
  change, beside-then-rename, so the proxy never reads half a file.
- **Nothing persists between runs** — the file is the state and the next frame replaces it, so
  no restart needs a cleanup pass, unlike routes pushed into an ingress's own persisted state.
- **Which silence means what:**
  - A stream that ends is a Manager restart. Keep the map. The snapshot on reconnect heals it.
  - A connection refused means no Manager. Write the map empty, because sessions cannot
    outlive the Manager.
  - A 401 is a misconfigured header. Log it, keep the map, and retry. A misconfigured header
    must never unmap a deployment.

##### Rough edges

- **A bare `/s/<id>` has no canonicalising redirect** — the auth cookie's `Path` is `/s/<id>/`,
  so that one request carries no cookie. This is harmless because `<base href>` makes every
  sub-fetch absolute.
- **The session id is not percent-encoded into the path** — ids are Docker-safe by
  construction, so nothing can yet produce one that needs it.

### Nix

`packages.<system>.default` is `yession-manager`, `yession-session` and `yession-enter`
([`nix/packages.nix`](../nix/packages.nix)). The package wraps them with the native WebRTC
addon, which it builds from source, and defaults `YESSION_BIN_CLAUDE`, `YESSION_BIN_GIT` and
`YESSION_BIN_DOCKER` to store paths.

Pin the input and leave its nixpkgs alone, because the package builds the addon against that
pin:

```nix
inputs.yession.url = "github:trinketworks/yession";
# NOT `inputs.yession.inputs.nixpkgs.follows = "nixpkgs"`: that trades a cached,
# tested native build for an untested one.
```

The module below is the deployment the project itself runs: home-manager under nix-darwin.
Its three agents make up all of [§Tailscale](#tailscale), with the example's files as they ship:

```nix
{ config, pkgs, inputs, ... }:
let
  yession = inputs.yession.packages.${pkgs.stdenv.hostPlatform.system}.default;
  proxy = "${inputs.yession}/examples/proxy";   # the Caddyfile and the reconciler
  origin = "https://host.example.ts.net:8321";  # scheme + host once, feeding both URLs
  stateDir = "${config.home.homeDirectory}/.local/state/yession";
  # The two doors that carry an identity, both sockets (§Tailscale). The proxy's is what
  # `sudo tailscale serve --bg --https=8321 unix:<proxySocket>` targets, once, as root.
  managerSocket = "${stateDir}/manager.sock";
  proxySocket = "${stateDir}/proxy.sock";
  proxyDir = "${stateDir}/proxy";
  logDir = "${config.home.homeDirectory}/Library/Logs/yession";

  # Paths as the kernel sees them (/private/etc, not /etc): the profile refuses
  # symlinked spellings. This repository's yession.yaml `wants:` both
  # `nix-container-store` and `github`. `github` asks the session's user once per
  # repository, because it is spent as them. The volume does not ask: it is shared by
  # every session on this host, so whether a repository may write it is yours, here.
  resources = pkgs.writeText "yession-resources.yaml" ''
    version: 1
    resources:
      # `maintain:` keeps the shared store bounded (§Keeping the warm store bounded).
      nix-container-store:
        volume:
          name: yession-nix
          at: /nix
          # Required. `write` lets every repository that selects this change what
          # each other session builds from. `read` does not, and cannot be maintained.
          mode: write
          maintain: { pin: /nix/var/yession/pin, every: 10m }
      # For a repo's CONTAINER sandboxes: the gateway (its git goes through the credential
      # proxy, told so by the session; an image that sets GIT_SSL_CAINFO must name a bundle
      # that holds the proxy's authority), and the credential proxy's URL, trust bundle
      # (every root, so replacing the image's loses nothing) and a token lent per command.
      github:
        connection: { github: [ git, api ] }
        env:
          HTTPS_PROXY: ''${proxy.https}
          SSL_CERT_FILE: ''${proxy.ca-file}
          # git ignores SSL_CERT_FILE. git obeys GIT_SSL_CAINFO before the
          # `http.<url>.sslCAInfo` that the session tells it. The nixos/nix image sets
          # GIT_SSL_CAINFO to its own bundle. Without this line, git in that image
          # refuses github.com.
          GIT_SSL_CAINFO: ''${proxy.ca-file}
          GH_TOKEN: ''${github.token}
          GITHUB_TOKEN: ''${github.token}
      # For `default`, which runs under srt: srt takes a connection by git alone.
      github-git:
        connection: { github: [ git ] }
      ca:
        mount: { from: /private/etc/ssl/cert.pem, mode: read }
        env:
          NIX_SSL_CERT_FILE: /private/etc/ssl/cert.pem
    # The ceiling on every container on this host. A repo's `mem_limit` and
    # `pids_limit` may be lower, never higher. The pool: one cgroup that holds every
    # session's containers, with a limit below the VM's total, so an overrun of the sum
    # stays inside it and the daemon lives. yession does not make it. The Colima start
    # wrapper makes `/sys/fs/cgroup/yession` at every boot, with memory.max = VM RAM -
    # 768 MiB (~7 GiB of the 8 GiB VM) and pids.max = 32768. A bare name works under
    # both cgroup drivers: `/yession` under cgroupfs, `yession.slice` under systemd.
    container:
      cgroup_parent: yession
    sandboxes:
      default:
        uses: [ ca ]
        wants: [ github-git ]
    agent:
      guidance: |
        A fresh container's first terminal takes minutes to open while the
        devshell is assembled; wait for it rather than retrying. Push to
        feature branches only.
  '';
in
{
  launchd.agents.yession-manager = {
    enable = true;
    config = {
      ProgramArguments = [
        "${yession}/bin/yession-manager"
        "--auth" "trusted-headers"
        "--socket" managerSocket
        # The default data dir is RELATIVE (`.yession`) and launchd does not start in $HOME.
        "--data-dir" "${config.home.homeDirectory}/.yession"
        "--idle-timeout" "30m"
      ];
      RunAtLoad = true;
      KeepAlive = true;
      EnvironmentVariables = {
        HOME = config.home.homeDirectory;
        YESSION_SESSION_RESOURCES = "${resources}";
        YESSION_MANAGER_URL = origin;
        YESSION_SESSION_URL = "${origin}/s/{id}";
        PATH = "/usr/bin:/bin:/usr/sbin:/sbin";
      };
      StandardOutPath = "${logDir}/manager.out.log";
      StandardErrorPath = "${logDir}/manager.err.log";
    };
  };

  # The proxy, on its socket, re-reading the session map under --watch.
  launchd.agents.yession-proxy = {
    enable = true;
    config = {
      ProgramArguments = [
        "${pkgs.caddy}/bin/caddy" "run"
        "--config" "${proxy}/caddy/Caddyfile" "--adapter" "caddyfile" "--watch"
      ];
      RunAtLoad = true;
      KeepAlive = true;
      EnvironmentVariables = {
        HOME = config.home.homeDirectory;
        YESSION_PROXY_SOCKET = proxySocket;
        YESSION_PROXY_MANAGER = "unix/${managerSocket}";
        YESSION_PROXY_SESSIONS = "${proxyDir}/sessions*.caddy";
        XDG_DATA_HOME = "${proxyDir}/caddy";
        XDG_CONFIG_HOME = "${proxyDir}/caddy";
      };
      StandardOutPath = "${logDir}/proxy.out.log";
      StandardErrorPath = "${logDir}/proxy.err.log";
    };
  };

  # The session routes. KeepAlive: it holds the stream open for its whole life.
  launchd.agents.yession-proxy-map = {
    enable = true;
    config = {
      ProgramArguments = [
        "${pkgs.nodejs_24}/bin/node" "${proxy}/main.mjs"
        "--manager" "unix:${managerSocket}"
        "--as" "proxy-map"
        "--out" "${proxyDir}/sessions.caddy"
        "--empty" "# no running sessions"
        "--template" ''
          @s_{id} path /s/{id} /s/{id}/*
          handle @s_{id} {
            reverse_proxy 127.0.0.1:{port}
          }
        ''
      ];
      RunAtLoad = true;
      KeepAlive = true;
      EnvironmentVariables.HOME = config.home.homeDirectory;
      StandardOutPath = "${logDir}/proxy-map.out.log";
      StandardErrorPath = "${logDir}/proxy-map.err.log";
    };
  };
}
```

Four choices in it are deliberate:

- **User agents, not root LaunchDaemons** — durable secrets ride the login Keychain, which only
  a login session has.
- **The profile and the Caddyfile ride the store** — one switch moves policy and process
  together, and one rollback restores both.
- **The session map does not** — a process writes it per launch, under `.local/state`, and
  nothing else writes there.
- **A plist change restarts the Manager, and that evicts every session.** For frequent
  upgrades, point `--spawn-bin` at a symlink that you promote. Its path is constant, so
  `ProgramArguments` do not change with the input, and sessions roll onto new builds as they
  idle ([§Session lifetime](#session-lifetime)). The proxy and the map ride out a Manager
  restart: the map empties while the Manager is unreachable and refills on the next frame.

#### Keeping the warm store bounded

`nix-container-store` is one volume that every sandbox writes to, so what one session builds,
the next starts with. Nothing in Yession collects it. Only a sandbox can say what it uses, so
the volume carries one **lease** per sandbox, written from inside it
([ADR](decisions/2026-09-30-a-sandbox-leases-what-it-uses-of-a-shared-volume.md)).

Declare `maintain: { pin, every }` on the volume. Each session then runs `pin` in every sandbox
that holds the volume: at start, every `every`, and once more before it removes the sandbox.
The argument is that sandbox's lease directory, `/nix/.yession/leases/<sandbox>`. Collecting is
yours, on your schedule. [examples/nix-store](../examples/nix-store/README.md) has the `pin` and
`sweep` scripts for a Nix store, the profile entry, and how to install and run them.
