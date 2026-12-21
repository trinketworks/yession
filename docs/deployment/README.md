# Deployment

A deployment settles three things on the Manager:

- **who** the humans are
- **where** the Manager and its sessions answer
- **how long** connected credentials live

Sessions inherit all three through the environment. This page compares the deployments that
this repository describes, and says what each one costs. Each deployment has a page of its
own. The [reference](#reference) pages give the rules that each deployment follows. Read a
reference page when a deployment page sends you to it.

## Choose a deployment

| | [Try](../try.md) | [Tailscale](tailscale.md) | [Your own](custom.md) |
|---|---|---|---|
| For | one person, for a first look | a team on one tailnet | a team behind a proxy of your own |
| Who the humans are | one subject, `local`, for each visitor | each login of the tailnet | each user that your proxy asserts |
| Where it answers | loopback, on this machine | one HTTPS origin on the tailnet | the origin that you name |
| Claude and GitHub | one account serves each visitor | each person connects their own | each person connects their own |
| Commands | run as you, not confined | in the sandbox backends that you choose | in the sandbox backends that you choose |
| Credentials | in memory, until the Manager stops | in the credential manager of the host | in the credential manager of the host, or in a key store of yours |
| What it needs, with Node | `curl` and `tar` | `tailscaled`, Caddy, and root one time | a proxy that authenticates people and sets headers |

### Try

[try.md](../try.md) is a procedure that a coding agent follows. A person can also do each step
by hand. It starts the Manager on one machine, for a first look. It installs into one
directory, and it installs no global command.

Choose it to see a session before you decide anything else. It costs this:

- No other machine can connect. Under `--auth localhost`, each request on loopback is the
  one subject `local`, so one Claude account serves each visitor.
- Commands are not confined. Try sets two sandbox backends to `host`, so a command runs as
  you, with your files and your network.
- A sign-in stays in memory, and ends when the Manager stops.

To keep a deployment on one machine, install a release ([install.md](install.md)). Then keep
the credentials in the credential manager of the host ([credentials.md](credentials.md)), and
choose backends that confine ([sandboxes.md](sandboxes.md)).

### Tailscale

[tailscale.md](tailscale.md) puts the Manager and each session on one HTTPS origin of a
tailnet. `tailscale serve` proves who each person is, and a Caddy proxy of yours turns that
into the headers that the Manager reads. Each person connects their own Claude account, and a
turn runs on the account of the person who asked. This project runs this deployment.
[nix.md](nix.md) has it as one home-manager module, under nix-darwin.

Choose it for a team whose people are on one tailnet. It costs this:

- Each member can open and drive each session
  ([authorizing.md](authorizing.md#what-a-member-can-do)). One deployment is for one team
  that shares its work.
- The Tailscale app for macOS cannot dial a socket. A Mac runs the open-source `tailscaled`,
  or an experimental Caddy plugin ([tailscale.md](tailscale.md#authorizing)).
- The mapping from `serve` to a socket needs root, one time.
- A person on a different machine needs a network that routes directly to this host. A
  tailnet does.

### Your own

[custom.md](custom.md) is for a deployment that is neither of the two: for example, a
different proxy that authenticates people, or a different network. It lists what Yession asks
of the parts around it. It links each part to its exact rules, and to the part of the
Tailscale deployment that does the same work.

Choose it when your team signs in through an identity-aware proxy already. It costs this:

- The Manager believes what your proxy asserts. A mistake in the proxy can let one person act
  as another person.
- This repository tests no part of yours. Each pull request tests the Caddy half of the
  Tailscale deployment ([tailscale.md](tailscale.md#authorizing)).

## Reference

| Page | Read it to |
|---|---|
| [install.md](install.md) | check a release and install it |
| [nix.md](nix.md) | install Yession from its flake, and run the Tailscale deployment from a home-manager module |
| [configuration.md](configuration.md) | learn which settings are options and which are variables, and see what the Manager resolved |
| [sandboxes.md](sandboxes.md) | choose what confines the commands of a session |
| [seatbelt.md](seatbelt.md) | run sandboxes under Seatbelt on a Mac |
| [resources.md](resources.md) | write the resources profile: the resources, MCP servers, sandboxes, container limits and the agent |
| [authorizing.md](authorizing.md) | choose a trust rule, and give the Manager a door that it can believe |
| [credentials.md](credentials.md) | choose how long a connected credential lives, and where its key is |
| [addressing.md](addressing.md) | give the Manager and its sessions their addresses, and route each session |
| [lifetime.md](lifetime.md) | stop the sessions that nobody uses, and move sessions to a new build |
| [doors.md](doors.md) | let a program on the host run a command in a sandbox, for example for SSH |
| [github.md](github.md) | register the GitHub App that a person signs in with |
| [webhooks.md](webhooks.md) | send signed deliveries to the sessions that asked for them |
