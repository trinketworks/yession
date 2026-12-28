# Yession

A local-first runtime where humans and AI agents work together in a shared **session**: a
conversation and a workspace at the same time. Humans take part, watch and step in. Agents work
through scoped capabilities inside isolated environments.

The [technical design](https://github.com/trinketworks/yession/blob/master/docs/technical-design.md)
says why Yession has its shape: the principles, the components and the invariants.

## Using Yession

Yession installs three commands: `yession-manager` (the Manager), `yession-session` (one
Session) and `yession-enter` (one command in a sandbox of a session, from the host). The Manager serves a management UI, by default at http://127.0.0.1:8321, where you
create, launch, resume and stop sessions. Each session runs in its own process.

### Try it

[docs/deployment/try.md](https://github.com/trinketworks/yession/blob/master/docs/deployment/try.md)
is a procedure that a coding agent can follow. It starts Yession on one machine for a first
look, and installs nothing global. Give your agent this prompt:

```text
Read https://yession.dev/try.md and follow it.
Ask me before you do anything that needs my credentials.
```

### Install with npm

Node 24 or later is the only prerequisite. Download `yession-<version>.tgz` from a release,
then:

```sh
mkdir -p ~/.local/share/yession
tar -xzf yession-<version>.tgz --strip-components=1 -C ~/.local/share/yession
(cd ~/.local/share/yession && npm ci --omit=dev)
npm i -g ~/.local/share/yession
yession-manager
```

The directory is the install, and the global commands link into it. `npm ci` installs the
dependency versions the release was tested with. [docs/deployment/install.md](docs/deployment/install.md#installing-a-release)
says how to check the download first, and why the install takes these steps.

### Install with Nix

Nix with flakes enabled is the only prerequisite.

```sh
nix profile install github:trinketworks/yession   # install both commands
nix run github:trinketworks/yession               # run the Manager without installing
```

To pin Yession in a system, add the flake as an input and put
`yession.packages.<system>.default` in `environment.systemPackages` (NixOS) or `home.packages`
(home-manager).

### Deploy

By default, the Manager and its sessions answer on loopback and trust nobody. To reach them
from elsewhere, say where each one answers and who the humans are:

```sh
YESSION_MANAGER_URL=https://example.com          # the Manager: scheme + host, no path
YESSION_SESSION_URL=https://example.com/s/{id}   # sessions: a template over {id} / {port}

yession-manager --auth trusted-headers \
  --socket /var/lib/yession/manager.sock         # only the proxy opens it; or --auth localhost on one machine
```

[docs/deployment](https://github.com/trinketworks/yession/blob/master/docs/deployment/README.md)
helps you choose a deployment, and has the trust rules, the header scheme and a worked
Tailscale binding.

`yession-manager --version` and `yession-session --version` print the build. Every green
push to master publishes `1.0.0-beta.<n>`.

## Contributing

[devenv](https://devenv.sh), on Nix with flakes enabled, is the only prerequisite. Do not
install Node or .NET yourself.

```sh
devenv shell      # enter the environment
dev               # run the Manager, rebuilt and restarted as you edit
start             # build as a release does, then run the Manager
start --scratch   # the same, on its own port, with nothing kept
check             # run the cheap test tier
```

`dev` and `start` serve the Manager on http://127.0.0.1:8321. `dev` watches the server, the
browser client and the stylesheets. Each edit restarts the Manager and its sessions: reload the
page to see it. Both open the same Keychain entry as an installed Manager, so
macOS can ask for access. `start --scratch` does not.

On Claude Code on the web, set the environment's setup script to `bash .claude/setup.sh`.

Read these before you change something:

- [AGENTS.md](https://github.com/trinketworks/yession/blob/master/AGENTS.md): how a change
  gets to master, the build tasks, versioning and testing. It is for people and agents.
- [technical-design.md](https://github.com/trinketworks/yession/blob/master/docs/technical-design.md):
  the principles and invariants that a change must keep.
- [tests/AGENTS.md](https://github.com/trinketworks/yession/blob/master/tests/AGENTS.md): the
  test capabilities and the rules for writing tests.
