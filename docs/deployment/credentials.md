# Credentials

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

Unknown names fail the boot, as for `--auth` ([authorizing.md](authorizing.md)).

The trust rule decides who owns a connected credential
([authorizing.md](authorizing.md#what-the-trust-rule-decides-about-credentials)).

Durable secrets are one AES-256-GCM file in the data directory, `secrets.json`. The key comes from
the macOS Keychain, the Windows Credential Manager, or the Linux Secret Service. There is no key
file and no key variable. The same file lists the MCP servers people connect: the name and
address of each, in cleartext, because an address is configuration. Its key or sign-in is sealed
like any credential. Beside it, `records.json` holds what sessions keep for a person across
their sessions, sealed under the same key
([ADR](../decisions/2026-11-01-records-are-a-third-family-of-the-store.md)). A Manager that cannot
read `records.json` (a newer build wrote it, or another key sealed it) says so at boot as
`yession.secrets.records_refused`, leaves it as it is, and opens the credentials without it.

**Roll back only with the file you had.** The file has a schema version. A Manager refuses a
`secrets.json` that a newer build wrote, and says so. A Manager from before the version 2
schema (generic secrets and connection credentials kept apart,
[ADR](../decisions/2026-10-26-secrets-and-connections-are-two-families.md)) cannot: it reads the
newer file and, at its first write, drops every connected credential. Before an upgrade, copy
`secrets.json` and `records.json` out of the data directory. If you roll back (one `nix`
command), put those copies back in the same step. The Manager makes no copy itself: a copy would
outlive Disconnect. A Manager from before records does not read `records.json` and does not
change it.

## Upgrading past v14.4.1-beta.1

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

## Your own key store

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
