# The credential proxy can be the egress of a seatbelt sandbox

> Decided 2026-12-21 · Supersedes in part: "seatbelt takes a connection by git alone" in
> `forwardApi`, and the reach of a seatbelt sandbox in
> [2026-11-29](2026-11-29-a-seatbelt-sandbox-reaches-github-git-through-the-credential-proxy.md) ·
> Related: `EgressPolicy`, `Carriage.Confined`, `Proxy.Intercept` and `forwardApi` in
> `app/CredentialProxy.fs`, `SeatbeltSandbox.createWith` in `app/Sandboxes.fs`

## Context

A seatbelt sandbox had two proxies. srt's filtering proxy held its allowlist, and the
credential proxy carried its git to github.com. The credential proxy refused it each other
host, because its egress was srt's policy.

So a seatbelt sandbox had no api route. `forwardApi` refused it for srt's reasons. Under srt,
`gh` failed each request on macOS, because srt blocks the trust service that Go asks. A repo
whose dev sandbox is a seatbelt sandbox, such as saifety-agent, could not use `gh`.

yession is to depend less on srt. A sandbox on Linux is to confine without srt later. Both
need a proxy that holds the policy and is not srt's.

## Decision

The credential proxy can hold the policy of a sandbox and be its one way out. The operator
selects it for seatbelt with `YESSION_SESSION_SEATBELT_EGRESS=yession`. The default stays
`srt`.

- **A confined sandbox (`Carriage.Confined`).** The door carries the sandbox to the hosts
  that its allowlist allows, and refuses each other host in words. It tunnels an allowed host
  and does not read it. It carries plain HTTP in absolute form by the same policy.
- **srt's meaning.** `EgressPolicy` reads an entry as srt reads `allowedDomains`. It checks
  each address that an allowed name resolves to as srt does. A name cannot resolve to
  loopback, link-local, multicast, the broadcast address, a cloud metadata address or an
  address of this host. An entry for that address and port lets it. Private ranges stay open
  to a name. The proxy resolves the name once and dials an address that it judged.
- **The seatbelt sandbox.** The session confines the sandbox when it starts
  (`ProxyProvider.Confine`). The sandbox's clients dial the door on loopback, and its profile
  holds a rule for that port alone. No srt process starts for it.
- **The api route.** `forwardApi` gives a seatbelt sandbox the route when the proxy is its
  egress. A sandbox that asks for `${proxy.ca-file}` trusts the authority
  (`Proxy.Intercept`). For it, the door terminates a route's host and swaps the stand-in, as
  for a container. The route is the grant, so the allowlist does not have to name the host.

## Why

- **One proxy, one policy.** The policy is data that the session gives, not a property of a
  backend. A backend only has to make the door the one way out: a loopback rule under
  Seatbelt, or a socket or a route in a namespace on Linux.
- **No new reach for a sandbox without the route.** A sandbox that does not trust the
  authority has a route's host tunnelled by its policy, as before. Its client completes its
  own handshake.
- **The same reach as a container for a sandbox with the route.** The stand-in reaches the
  route's hosts and nothing else.

## The checks made before building

Each check used a seatbelt profile from yession's `head` and `essentials`, with no
`com.apple.trustd.agent`, and a local proxy that terminated TLS with a test authority. No
check reached github.com.

1. gh 2.103.3 from nixpkgs, with `HTTPS_PROXY` at the proxy and `SSL_CERT_FILE` at a bundle
   that holds the authority: `gh api /zen`, `gh api graphql` and `gh run list` reached the
   proxy, with the stand-in in `authorization`. A file that holds the authority alone works
   too.
2. Without `SSL_CERT_FILE`, gh failed. With trustd blocked, it said `x509: OSStatus -26276`.
   With trustd allowed, it said that the certificate is not trusted.
3. Go's `crypto/x509` reads `SSL_CERT_FILE` and `SSL_CERT_DIR` on macOS too. When one of them
   has a value, Go uses the file and not the platform verifier (`loadSystemRoots`).
   `GODEBUG=x509sslcertoverrideplatform=0` turns that off. A tool built with an older Go can
   use the platform verifier alone.
4. srt 0.0.81 has `network.mitmProxy`. It refused a host that `allowedDomains` did not also
   name, before the hand-off. This decision does not use it.

## Consequences

- `gh` needs `SSL_CERT_FILE` at `${proxy.ca-file}` in the sandbox. The operator's resource for
  the connection sets it.
- A tool that trusts the platform verifier alone, such as .NET or Swift, cannot check the
  certificate of a route's host in a sandbox with the route. In a sandbox without the route, nothing changes.
- A tool that does not read `HTTPS_PROXY` has no way out, as under srt.
- `srt` stays the default until a session runs a real repo under `yession`. The session's
  own git sandbox keeps srt's proxy.
