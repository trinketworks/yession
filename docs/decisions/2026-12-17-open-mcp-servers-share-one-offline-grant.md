# Open MCP servers share one offline grant

> Decided 2026-12-17 · Related: `OpenServersAway` in `src/Yession.Domain/ConnectionStatusList.fs`,
> `SecretsFile.setOpenAway` in `src/Yession.Manager/SecretsState.fs`,
> `connectionsApiFor` in `app/ProcessManager.fs`,
> [a connection can be used while its owner is away](2026-11-05-a-connection-can-be-used-while-its-owner-is-away.md),
> [a person may name an MCP url](2026-12-14-a-person-may-name-an-mcp-url.md)

## Context

A person's MCP server that needs a key or a sign-in reaches their turns while they are away
through the offline grant on its credential. A server that needs neither has no credential, so
nothing carries a grant. When its owner left, the Manager stopped sending its declaration, and
the agent lost the server.

## Decision

**One offline grant per person covers all their open MCP servers**: off, this session, or all
my sessions. It reads exactly as a credential's grant does (`OfflineGrant`), and the Manager
computes it on every call.

- **It is stored beside the declarations** in `secrets.json` (`mcpOpenAway`), keyed by person.
- **Only `UserScope` servers take it.** A session's servers are readable with nobody signed in,
  and the deployment's are not a person's.
- **Only its owner, signed in, sets it** (`POST /control/connections/mcp-open-away`, access
  `OpenServersAwayAccess`). Switching it off drops the servers from the next status frame.
- **A server that holds a credential keeps its own grant.** The shared one covers only servers
  with none.
- **It outlives the last open server.** A new open server is covered as the person last chose.

## Alternatives rejected

**A grant on each open declaration.** Every open server would need its own choice, and a person
with several would set the same thing several times.

**Always sending a person's open servers.** That is every grant, always, with nobody asked. The
2026-11-05 decision rejected it for credentials for the same reason.

## Consequences

- This departs from the 2026-11-05 decision, which rejected a per-person setting apart from the
  credential because it would need its own lifecycle. Here there is no credential to tie it to.
  Its lifecycle is the person's: it is removed only when they choose off.
- An older build reads the file without the field and drops it on its next save, which reads as
  off.
