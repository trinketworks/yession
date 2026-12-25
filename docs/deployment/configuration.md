# Options and variables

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
| `YESSION_MANAGER_URL` / `YESSION_SESSION_URL` | you, and every session reads them too | [addressing.md](addressing.md) |
| `YESSION_BIN_*` | you or the package. It names an executable a session runs | `YESSION_BIN_GIT`, `YESSION_BIN_BWRAP` |
| `YESSION_BIN_*_DEFAULT` | the Nix package. It records a default that the package filled in ([nix.md](nix.md)) | `YESSION_BIN_GIT_DEFAULT` |
| `YESSION_SESSION_*` | you. It is per-session policy, today set once per host | `YESSION_SESSION_WORK_BACKEND`, `YESSION_SESSION_GIT_BACKEND`, `YESSION_SESSION_RESOURCES`, `YESSION_SESSION_DOORS`, `YESSION_SESSION_GRANT_CLAIM` |
| `YESSION_LAUNCH` | nobody — the Manager mints it per launch | — |

The Manager **refuses** a variable that moved onto the command line. The boot stops and names
the option to write instead. `app/Retirements.fs` lists the retired names and says why.

Each part's variables are on the page of that part:

- the sandbox backends: [sandboxes.md](sandboxes.md)
- the resources profile, `YESSION_SESSION_RESOURCES`: [resources.md](resources.md)
- the door, `YESSION_SESSION_DOORS` and `YESSION_SESSION_GRANT_CLAIM`: [doors.md](doors.md)
- the addresses, `YESSION_MANAGER_URL` and `YESSION_SESSION_URL`: [addressing.md](addressing.md)
- the public issuer, `--issuer` and `--issuer-socket`: [addressing.md](addressing.md#the-issuer)
- the GitHub App, `YESSION_GITHUB_CLIENT_ID`: [github.md](github.md)

## The launch secret

`YESSION_LAUNCH` is the launch's control secret. It grants custody of the session's secrets
and the right to register as an OIDC client. Setting it by hand impersonates a session. It
never reaches a sandboxed command.
