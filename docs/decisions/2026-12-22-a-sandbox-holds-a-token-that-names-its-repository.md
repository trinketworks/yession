# A sandbox holds a token that names its repository

> Decided 2026-12-22 · Related: `ResourceLeaf.Identity` in `src/Yession.Domain/Resources.fs`,
> `IdentityTokens` in `app/IdentityTokens.fs`, `ManagerOidc.MintWorkload`,
> `WorkloadAudience.check` in `src/Yession.Oidc/Provider.fs`,
> [the issuer can be public](2026-12-22-the-managers-issuer-can-be-public.md)

## Context

A sandbox that calls a cloud account needs a credential. A long-lived key in a resource
works for anyone who reads it, for as long as nobody removes it. GitHub Actions gives a job
a token from its own OIDC issuer instead. The cloud trusts the issuer, and exchanges the
token for credentials that expire. AWS, GCP, Entra and Vault all do this.

The Manager is an OIDC issuer, and since the issuer can be public, a cloud can trust it.
Yession must not know any one cloud, as it does not know Tailscale. It gives a standard
mechanism, and a short guide for each service.

## Decision

- **An eleventh leaf, `identity: { audience }`.** Only the operator writes it, as every
  leaf. It asks nobody: the token speaks for the repository, not for the session's user.
- **`${identity.token-file}`** names the file that holds the token, as the sandbox sees it.
  A cloud's SDK reads a token from a file, and reads the file again at each refresh. A
  reference takes no argument, so the audience is in the leaf, and a sandbox that reads the
  file holds one identity.
- **`sub` is `repo:<owner>/<repo>`.** A trust rule names a repository, the thing that the
  operator decides to trust. The token also carries `repository`, `repository_owner`,
  `session_id` and `sandbox`, for a service that maps any claim.
- **The session asks, and the Manager signs.** `POST /control/identity/token` names the
  sandbox, the repository and the audience. The Manager names the session from the control
  channel. It refuses an audience that starts with `session:` or that is the issuer, so a
  workload token and a sign-in token never share an audience.
- **The session keeps the file.** It mints before the sandbox starts, and a failure refuses
  the start. It mints again every five minutes, and a token lives fifteen. The file is in
  the session's data directory, outside the sandbox's home and workspace. Docker binds the
  directory read-only, because a bind of one file keeps the old inode when a rename
  replaces it.

## Consequences

- An operator gives a repository a cloud account with one resource and the cloud's own
  trust rule ([resources/aws.md](../deployment/resources/aws.md)).
- Each command in the sandbox can read the token and what it buys
  ([GAPS.md](../GAPS.md#security--trust)). A later plan keeps a cloud's credentials out of
  the sandbox: the credential proxy signs each request.
- The Manager signs the repository that the session names. The Manager does not clone the
  repository itself, so this is the trust that it already gives the session.
- A session's own sandbox names no repository, and holds no token.
