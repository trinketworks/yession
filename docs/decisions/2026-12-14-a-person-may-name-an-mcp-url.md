# A person may name an MCP url

> Decided 2026-12-14, declaration split 2026-12-15 · Related: `ConnectionStatusList` in
> `src/Yession.Domain/ConnectionStatusList.fs`, `SecretsFile.putMcpServer` in
> `src/Yession.Manager/SecretsState.fs`, `McpPeoplePolicy`, `McpPeopleDial`, `McpConnection` and
> `McpResolution` in `src/Yession.Domain/McpConnections.fs`, `McpClient.turnServers` and
> `McpClient.mayDial` in `app/McpClient.fs`, `McpDial` in `app/McpDial.fs`,
> `McpConnect` in `app/McpConnect.fs`, `GrantCall` in `app/Broker.fs`,
> `McpSignIn` in `src/Yession.Manager/McpSignIn.fs`,
> `OAuthDiscovery` and `ClientRegistration` in `src/Yession.Manager/OAuthDiscovery.fs`,
> [secrets and connections are two families](2026-10-26-secrets-and-connections-are-two-families.md)

## Context

The host's MCP servers are the operator's: `mcp:` in the profile, read by every session at
boot. "Neither an agent nor a peer can name a url" kept what a session talks to in the
operator's hands.

People want their own servers too: Linear, Notion, one their team runs, each with their own
sign-in. A server named by a person is a url the session process dials, and, for one that
signs in by OAuth, metadata documents that name more urls: a token endpoint and a
registration endpoint that the Manager posts to. Each of those is an address a person chose,
reached from a process on the host.

## Decision

**A verified person may name an MCP url. An agent and a peer still cannot.**
`McpConnection.add` takes a `CredentialOwner`, which `CredentialOwner.ofPrincipal` never
gives a peer. The server is declared at the person's scope ("all my sessions") or the
session's ("everyone in this session").

**Only the turns its scope reaches get it.** `McpResolution.resolve` gives a turn the host's
servers and the servers declared in the scopes the turn's party reaches
(`McpConnection.scopesFor`). Alice's server for all her sessions, and its tool descriptions,
never reach Bob's turn. A server for everyone in a session is in every turn there, as a
session-wide Claude or GitHub credential is.

**Every url a person's server leads to is held to one rule.** `McpPeoplePolicy.judge`: https,
and not an address on the host's own networks (loopback, link-local, private, unspecified),
unless the operator opens the host under `mcp-people: { hosts: [...] }`. The rule is asked of
the server's url when it is added and on every resolve, of every metadata document's url
before it is fetched, and of the authorization, token and registration endpoints before the
broker is given them. The dial also judges the addresses a name resolves to
(`McpPeopleDial.judge`), so a public name that points inward is refused.

**Signing in is the broker's standard flow, with the server as the resource.** The session
finds where to sign in from the server's address: its protected-resource metadata (RFC 9728),
then its authorization server's (RFC 8414, OpenID Connect Discovery as the fallback). It
refuses a server whose metadata names another resource, an issuer that answers as another,
and an authorization server that does not offer PKCE with S256. It hands the broker the
endpoints as data, as it does for Claude and GitHub. With no client id, the broker registers a
public client for its own redirect (RFC 7591), and names the server as the resource on the
authorization request, the exchange and every refresh (RFC 8707). The Manager still never
learns which service it brokered.

**A server's declaration is kept apart from its credential.** The declaration
(`McpConnection`: scope, name, address, the header a credential rides in) is not secret.
The Manager stores it unencrypted in `secrets.json` and sends it on the status leg to every
launch that reads its scope (`ConnectionStatusList.McpServers`), so a page can show where a
server answers, and a turn can reach an open one, without resolving anything. Its
credential, if it has one, is an ordinary connection under the same id, `mcp/<name>`: a key
put as a static value, or a grant from a sign-in. A turn resolves it per call, as it does a
Claude or GitHub credential. An open server has no credential at all.

The two stay one thing to the person who changes them:

- A changed address, or header, drops the stored credential in the same write
  (`SecretsFile.putMcpServer`). A credential was given for the server at one address. Anyone
  who may declare in a shared scope could otherwise point a key someone else stored at a
  server of their own.
- A disconnect of the id removes the declaration and the credential together.
- A sign-in is bound to the address the server is declared at. The broker reads the
  declaration when the flow begins (`McpConnection.boundUrl`) and again before it spends the
  code, and keeps nothing if it changed or went. A token got for the address a server had is
  not sent to the address it has now. A sign-in for a server nobody declared is not begun.

**An address that carries a credential is refused.** A user name or password before the
host (`https://user:secret@host`) is refused by the rule (`McpUrlRefusal.HoldsCredentials`),
and again by the Manager before it stores a declaration: the declaration is stored
unencrypted and sent to every launch in its scope. A key goes in as a key, which is sealed.
A query string is allowed, because most say nothing secret, but the probe tells the page
that the address may hold a key (`McpProbeReport.KeyInAddress`), so the person can move it.

## Consequences

- A person's tool descriptions are untrusted text read by the model in that person's turns
  only. The GAPS entry on MCP tool descriptions narrows to "a person's own server can steer
  their own turns".
- The broker posts to endpoints a person's server named, so it holds them to the same rule.
  The Manager does not read the operator's profile, so the session sends the `mcp-people`
  hosts with the begin request (`ConnectionBeginRequest.People`), and the broker keeps them
  with the grant (`OAuthGrant.People`). Before every post, the registration, the exchange
  and each refresh, it judges the endpoint as written, looks its name up, judges every
  answer, and dials only the addresses judged (`McpDial.routeFor`, `McpRoute.Pinned`), the
  mechanism a session's own dial uses. A resolver that answers the check one way cannot
  answer the post another.
- A refresh is judged afresh, not held to the addresses of the sign-in. An endpoint's
  addresses move legitimately over a grant's months, and the answer worth trusting is the
  one judged at the post. What is kept is the rule (the operator's hosts at sign-in), so an
  operator who later closes a host closes it for sessions at once and for a grant at its
  next sign-in.
- The session still checks the token and registration endpoints before it sends a person
  to sign in (`McpConnect.signIn`). That is the early answer, so nobody consents at a
  provider whose token endpoint will be refused afterwards; the broker's check is the guard.
- An open server can only be used where it is declared: a launch reads it in its scopes, or,
  on its owner's offline grant, beside the credential bound there. An open server has no
  credential to grant, so it is not offered offline. Declaring it for the session is how it
  reaches turns while its owner is away.
- An operator who wants no person-named servers at all has, today, no switch beyond opening no
  hosts: public https servers stay admitted. A switch is a later change if one is asked for.
