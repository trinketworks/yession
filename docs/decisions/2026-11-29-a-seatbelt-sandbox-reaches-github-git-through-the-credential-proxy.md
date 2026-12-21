# A seatbelt sandbox reaches github.com's git through the credential proxy

> Decided 2026-11-29 · Superseded in part 2026-12-21: the proxy can be a seatbelt sandbox's
> egress, and then gives it the api route
> ([2026-12-21](2026-12-21-the-credential-proxy-can-be-the-egress-of-a-seatbelt-sandbox.md)) ·
> Supersedes in part: the srt-and-seatbelt clause of
> [2026-11-20](2026-11-20-a-container-reaches-github-git-through-the-credential-proxy.md) ·
> Related: `Carriage` and `provide` in `app/CredentialProxy.fs`, `GitHubAccess.gitDoor` in
> `app/GitHubAccess.fs`, `SeatbeltAllow.dialLoopback` in `src/Yession.Domain/Resources.fs`

## Context

The decision of 2026-11-20 moved a container's git to the credential proxy, so that apm sees no
`insteadOf`. srt and seatbelt sandboxes kept the `insteadOf` to the gateway's own listener,
because the proxy did not admit them: its door tunnels any internet host, and their egress is
their policy.

The `default` sandbox on a Mac is a seatbelt sandbox since 2026-11-16. So `apm install` failed
there with "HTTPS Git remote must not rewrite to insecure HTTP", for public dependencies too.

## Decision

A seatbelt sandbox's git reaches github.com through the credential proxy, as a container's
does. The session gives the sandbox no `insteadOf`.

- **The proxy carries a seatbelt sandbox to the handled hosts alone.** An admission has a
  `Carriage`. The proxy carries a container and the unconfined host to the internet, as
  before. It carries a seatbelt sandbox only to what a handled route's handler takes: git's
  three smart-HTTP requests on github.com. The proxy refuses each other `CONNECT` with a 403 and a
  sentence. It does this before it resolves the name. It also refuses each other request on
  github.com with a 403 and a sentence. Nothing goes up for a refused request.
- **The sandbox dials the proxy on loopback.** Its proxy URL names `127.0.0.1` and the port of
  the door there. Its profile holds one rule for that port, `(allow network-outbound (remote ip
  "localhost:<port>"))`, which the new `Provision.SeatbeltRules` carries. A profile can admit a port
  and cannot admit a name. So the URL does not use the host name that `hostAddressFrom` gives
  seatbelt for its own proxy.
- **The sandbox can read what it trusts.** `provide` adds the trust bundle and the authority's
  directory to the reads of a seatbelt sandbox.
- **The git config is the container's.** `http.https://github.com/.proxy`,
  `http.https://github.com/.sslCAInfo`, and a block's loan in
  `http.https://github.com/.extraheader`. The seatbelt env already sets
  `http.proxyAuthMethod=basic` and an empty `credential.helper`.

srt keeps the `insteadOf`. Its one way out is srt's own proxy, and its sandbox has no rule to
dial the door. The session's own git keeps the `insteadOf` too.

## Why

- **The reach does not grow.** Through the listener, a seatbelt sandbox reached git's three
  requests on github.com and nothing else. Through the proxy, `Carriage.Handled` keeps the same
  reach. A container's carriage would let the door tunnel round the sandbox's own proxy, and
  would carry the web, archives and LFS on github.com.
- **One handler answers.** The proxy hands git's requests to the gateway's handler
  (`Gateway.Serve`). So the loan, the credential resolved on each request, and the refusals as
  `ERR` packets work as they do through the listener.
- **No stand-in for git.** The proxy swaps a stand-in only when the stand-in is the last word of
  `authorization`. Git sends `Basic base64(user:password)`, so the proxy carried the stand-in up
  unswapped. The proxy swapped a `Bearer` header, but github.com's git endpoint refuses Bearer. A swap
  would also make the stand-in a credential for all of github.com. The loan header has none of
  these faults.

## The checks made before building

Each check used the real proxy and the real gateway. A `git http-backend` over a bare
repository, or a recording server, stood in for github.com. No check reached github.com.

1. git 2.53 with libcurl 8.18, on the host: clone, fetch and push through the proxy with no
   `insteadOf`. Each request carried the lent credential.
2. apm 0.35.0, its own `git_network_env` under its own interpreter: it accepts this config
   with no token, with a `GH_TOKEN` stand-in, and with its own managed auth. It refuses the
   listener's `insteadOf`. It keeps the loan header, because neither the name `X-Yession-Loan`
   nor a UUID value matches its rule for a credential header.
3. A real `apm install` of a one-dependency project, through the proxy. It installed on the
   host with and without a loan, and with `GH_TOKEN`, `GITHUB_TOKEN` or `GITHUB_APM_PAT` stand-ins
   in the environment. It also installed inside a real seatbelt sandbox under the loopback rule.
   With a loan, each request carried the lent credential. apm's own HTTP had no route out in
   these checks, and the install needed none.
4. A real seatbelt sandbox: without the rule, git said "Failed to connect to github.com port
   443 via 127.0.0.1". With the rule, git read the refs on the lent credential.

No suite runs apm. Check 3 needed an apm that no gate installs, so no suite keeps it.

## Consequences

- A `${proxy.https}` reference in a seatbelt sandbox's declaration now resolves to the
  loopback URL. That URL reaches git on github.com and nothing else. The seatbelt environment
  sets its own `HTTPS_PROXY` last, so a declaration cannot point a client away from srt's proxy.
- A tool in a seatbelt sandbox that reads `HTTPS_PROXY` still goes to srt's proxy. Only git's
  config scoped to github.com names the credential proxy.
- A `NO_PROXY` or a `GIT_SSL_CAINFO` that a seatbelt sandbox sets has the effects that the
  decision of 2026-11-20 states for a container.
