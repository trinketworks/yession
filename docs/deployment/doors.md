# The door of a session

A session can have a **door**: a UNIX socket on the host. A program on the host that dials the
door runs one command in one sandbox of the session, with the bytes of the command connected
([decision](../decisions/2026-11-22-a-sandbox-has-a-door-on-a-socket.md)). A deployment uses the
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
  ([the registry stream](addressing.md#the-registry-stream)).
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

The session does not record the bytes of an entry ([GAPS.md](../GAPS.md)).

## Who may enter: grants in the claims

```sh
YESSION_SESSION_GRANT_CLAIM=example.com/cap/yession yession-manager …
```

With this variable, a session admits an entry only by a grant in its claims
([decision](../decisions/2026-12-11-an-entry-is-admitted-by-a-grant-in-its-claims.md)). The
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

[`examples/ssh`](../../examples/ssh/) composes the door, the `sandbox` announcement and `sshd -i`
into SSH access to a sandbox. It has a follower that keeps one process for each announcement,
which a deployment can use for other kinds too. [tailscale.md](tailscale.md#ssh-into-a-sandbox)
runs them across a tailnet.
