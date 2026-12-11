# An entry is admitted by a grant in its claims

> Decided 2026-12-11 · Related: `EntryGrant`, `SandboxPattern`, `EntryPolicy` and
> `EntryAllowance` in `src/Yession.Domain/EntryGrants.fs`, `EntryClaims` in
> `src/Yession.Session/EntryWire.fs`, `EntryDoor.admission` in `app/EntryDoor.fs`,
> `SandboxEntered.AllowedBy` in `src/Yession.Domain/EntryFacts.fs`,
> [a sandbox has a door on a socket](2026-11-22-a-sandbox-has-a-door-on-a-socket.md)

## Context

A deployment gives a person SSH into a sandbox through the door of the session
(`examples/ssh`). The door believed each caller: the permissions of the socket were the trust,
and the session recorded the subject and did not check it. Who could enter which sandbox was
the deployment's business. In `examples/ssh` it was a file of keys for each person, or, with
`serve --trusted`, the reach of the tailnet to the port.

A tailnet policy can say more than "this person reaches this port". A grant in it can give a
person an app capability: a list of JSON objects that the tailnet hands, unchanged, to the node
that the person dials. The same is true of an OIDC provider's custom claims. The deployment's
identity provider can thus say which sandboxes a person may enter, and the operator writes the
list in one place, with no keys.

The HTTP door already carries such an object: `x-yession-user-claims`, recorded and not yet
policy.

## Decision

**One contract on both doors: a subject and a claims object.** `yession-enter --claims
<json>` carries a JSON object beside `--as`, the same object as `x-yession-user-claims`. The
wire carries it to the session, and `sandboxEntered` records it.

**The session decides an entry by a grant, when the operator asks for it.**
`YESSION_SESSION_GRANT_CLAIM` names one key of the claims object, for example
`example.com/cap/yession`. With no variable, nothing changes: the claims are recorded and
decide nothing. With the variable:

- The value at the key is a list of grants. A grant is a JSON object with `enter`, a list of
  patterns, and an optional `via`, a list of labels.
- An entry into the sandbox `<name>` (the name of its announcement: `default`, or
  `owner/repo:dev`) through `--via <label>` is admitted when a grant has a pattern in `enter`
  that names the sandbox and, when the grant has `via`, the label is in it.
- A pattern is one of three forms: `*` (each sandbox), `owner/repo:*` (each sandbox of the
  repo), or the name of one sandbox. A star anywhere else is refused, not read as a glob.
- Otherwise the session refuses the entry, in words, and `yession-enter` ends with 126.
- `sandboxEntered` records the grant that admitted the entry, with the key, or no field for an
  entry admitted with no policy.
- `--offer` is not an entry, and needs no grant.

yession knows the key and the shape, and nothing of the provider.

## Why

- **The shape of a Tailscale app capability.** Tailscale gives the value of a capability as a
  list of the objects that its matching grants carry, one for each grant. A grant object with
  `enter` and `via` is thus what an operator writes in the tailnet policy, and the deployment
  passes `CapMap` from `tailscale whois --json` (or the header that `tailscale serve
  --accept-app-caps` sends) through unchanged. An OIDC provider can put the same list in a
  claim.
- **The session decides, and not the deployment.** The session knows the names of its
  sandboxes and records each entry. A rule in each deployment's listener would be one rule for
  each deployment, untested here.
- **A key that the operator names, and not a key that yession owns.** A capability name is a
  domain of the tailnet's owner (`example.com/cap/…`). A fixed key would make each operator
  rename theirs.
- **Three pattern forms.** Each grant that an operator writes is one of "each sandbox", "each
  sandbox of this repo" or "this sandbox". A glob language would be a second thing to get
  right, and a pattern that a build reads differently from its writer grants what nobody
  granted.
- **A malformed grant refuses the entry, even when another grant would admit it.** The policy
  then says something that the session cannot read. A field that this build does not know is
  refused for the same reason: a field such as `until` narrows a grant, and a build that
  ignored it would admit more than the operator meant. The refusal names the grant and the
  field, so the operator sees it at the first entry.
- **The claims are read again in the session.** `yession-enter` refuses claims that are not a
  JSON object, with exit 2, but a caller of the socket need not be that bin.
- **The HTTP door stays at "recorded".** The Manager has no per-session rule to apply to a
  claim yet. The header and the door carry the same object, so a rule there later reads the
  same grants.

## Consequences

- The trust of the door does not change. A process that can dial the socket can write any
  subject and any claims. The claims are as true as the part of the deployment that dials the
  door, as the subject was. `examples/ssh/listen.mjs --whois` takes both from the tailnet.
- An entry under a policy from a `yession-enter` of an earlier build carries no claims, and the
  session refuses it. A session of an earlier build ignores the claims, and has no policy.
- The record of each entry holds its claims, so the log grows by their size. The door refuses
  claims past 16384 characters.
- A change of the variable needs a Manager restart, as each `YESSION_SESSION_*` does.
