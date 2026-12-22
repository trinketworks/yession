# The resources profile

`YESSION_SESSION_RESOURCES` names a **resources profile**. The profile holds named resources
that a repo's `yession.yaml` selects by name, so a repo cannot exceed what the operator
declared. `resources:` is what the host can offer. `always:` is what every sandbox holds
without asking: no repo has to name it and none can decline it. A resource that the profile
declares, and does not list under `always:`, is available and not granted.

## MCP servers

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

## Seatbelt rules

A resource can hold rules for a Seatbelt profile, under `seatbelt:`.
[seatbelt.md](seatbelt.md#rules-in-a-resource) gives their form, and what a rule can open.

## Devices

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

## Capabilities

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

## Tokens for other services

A resource can give a sandbox a token from the Manager's issuer, under `identity:`. The token
names the sandbox's repository. A service that trusts the issuer exchanges the token for its
own short credentials, so the sandbox holds no long key. AWS, GCP, Entra and Vault each do
this. [resources/aws.md](resources/aws.md) shows AWS.

```yaml
resources:
  aws-read:
    identity: { audience: sts.amazonaws.com }
    env:
      AWS_WEB_IDENTITY_TOKEN_FILE: ${identity.token-file}
```

- `audience` is the token's `aud`, the name that the service gives itself. Yession refuses
  an audience that starts with `session:`, because those are the audiences of sign-in tokens.
- `${identity.token-file}` is the path of the file that holds the token, as the sandbox sees
  it. The session mints the first token before the sandbox starts, and a failure refuses the
  start. Then it mints a new one every five minutes. Each token lives fifteen minutes.
- The token's `sub` is `repo:<owner>/<repo>`. It also carries `repository`,
  `repository_owner`, `session_id` and `sandbox`.

The service must reach the issuer's discovery document and keys, so the issuer must be
public ([addressing.md](addressing.md#the-issuer)). Only a repository's sandbox holds a
token, because a session's own sandbox names no repository. A sandbox that reads the file
holds one identity. Docker binds the file's directory read-only at `/run/yession/identity`.
Seatbelt grants the read of it. srt refuses it.

## Keeping the warm store bounded

In the profile of [nix.md](nix.md), `nix-container-store` is one volume that every sandbox
writes to, so what one session builds, the next starts with. Nothing in Yession collects it. Only a sandbox can say what it uses, so
the volume carries one **lease** per sandbox, written from inside it
([ADR](../decisions/2026-09-30-a-sandbox-leases-what-it-uses-of-a-shared-volume.md)).

Declare `maintain: { pin, every }` on the volume. Each session then runs `pin` in every sandbox
that holds the volume: at start, every `every`, and once more before it removes the sandbox.
The argument is that sandbox's lease directory, `/nix/.yession/leases/<sandbox>`. Collecting is
yours, on your schedule. [examples/nix-store](../../examples/nix-store/README.md) has the `pin` and
`sweep` scripts for a Nix store, the profile entry, and how to install and run them.

## Sandboxes

The profile may declare `sandboxes:` in the form a repo's `yession.yaml` uses
(`ConfigFile.parseSandboxes` in `src/Yession.Domain/Config.fs`). Boot prints the notes of
`ConfigAnalysis.fs` on what is legal but likely unmeant.

Each sandbox in the file exists in every session on this host from boot, on the session's
sandbox backend. These are ALL of a session's own sandboxes (`WorkSandboxes.create`). Yession
has no built-in sandbox. `default` is where a terminal that names no sandbox opens, and it
exists only if you declare it. Without it, a session has nowhere to run a command until a
repo's sandbox starts. Declare it with what it should hold: `wants: [ github ]` for `git push`
from a terminal.

## Container limits

The profile may bound every container on this host, under `container:`, in compose's
spelling: `mem_limit`, `pids_limit` and `cgroup_parent`. A repo's `mem_limit` and
`pids_limit` may be lower than yours, never higher. A higher one refuses the sandbox, and the
refusal names both values. A repo that names none gets yours. Only you name `cgroup_parent`.
A repo that writes it is refused ([technical-design.md
§4](../technical-design.md#container-limits)).

## The agent

The profile carries what you say about the agent, under `agent`. `agent.guidance` is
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
