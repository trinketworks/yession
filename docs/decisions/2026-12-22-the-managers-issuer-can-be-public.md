# The Manager's issuer can be public

> Decided 2026-12-22 · Related: `ManagerOidc.create` and `TryHandlePublic` in
> `app/ManagerOidc.fs`, `PublishedIssuer` in `app/ProcessManager.fs`, `IssuerOrigin` in
> `src/Yession.Domain/PublicAccess.fs`, `Wire.signingAlgorithm` in `src/Yession.Oidc/Wire.fs`,
> `RegisteredClient.prefix` in `src/Yession.Oidc/Provider.fs`

## Context

The Manager is an OIDC issuer. It signs people into sessions, and each session is a relying
party on the tailnet. A sandbox is to hold a token from the same issuer, so that a cloud
such as AWS can trust the sandbox's repository and give it short credentials. The sandbox
then needs no long-lived key.

Three things kept a cloud from trusting the issuer:

1. The issuer signed with EdDSA. AWS STS accepts RS and ES only. Entra accepts RS256 only.
2. The discovery document and the keys were on the tailnet. A cloud fetches them from the
   internet.
3. A session's client id was its session id, and that id is the `aud` of the session's ID
   tokens. A person chooses a session's id. A session named `sts.amazonaws.com` got ID tokens
   that AWS would accept.

A second issuer would solve 1 and 2 too. It would also be a second key, a second discovery
document and a second set of rules for one Manager.

## Decision

The Manager keeps one issuer, and changes it so that it can be public.

- **RS256.** It is the one algorithm that AWS, GCP, Entra, Vault and Kubernetes all accept.
  The key stays per boot and non-extractable. Its id is its RFC 7638 thumbprint. STS fetches
  the key set again for an id that it has not seen, so a new key at each start needs no step.
  Discovery lists `claims_supported` and the `id_token` response type, because AWS's list
  of required fields names both.
- **The Manager serves a published issuer apart.** `--issuer` names the issuer's https origin.
  `--issuer-socket` is a second listener that serves the discovery document and the keys,
  and nothing else. It reads no header. A public front maps it. The Manager's own door keeps
  every route that trusts a header, and people still sign in there.
- **A client id is `session:<id>`.** A workload audience may not start with `session:`, so
  no person's token passes as a workload's.

## Consequences

- An operator who wants a cloud to trust the issuer runs a public front for one socket. On
  a tailnet, that is Funnel on port 443 ([tailscale.md](../deployment/tailscale.md#a-public-issuer)).
- The deployment shows its public key and the Manager's address to the internet
  ([GAPS.md](../GAPS.md#security--trust)).
- **Post-quantum signing comes later.** RFC 9964 (May 2026) puts ML-DSA in JOSE, and the
  Node and jose that yession runs can sign with it. No cloud token service accepts it yet. A
  key type that a verifier does not know can break that verifier's whole key set, so the
  issuer publishes no ML-DSA key until a relying party uses one. Then an algorithm becomes a
  choice per audience. Each token still carries one signature.
