# Tailscale

This deployment is for a team whose people are on one tailnet. Each person is their login of
the tailnet, and connects their own Claude account. [README.md](README.md) compares it with
the other deployments.

The deployment has one origin, behind one reverse proxy of your own. The Manager answers at `/`
and each session at `/s/<id>`:

```
browser ──tailnet──▶ tailscale serve ═════▶ your proxy ═════┬══▶ manager      /
                     TLS + identity   socket   one mapping    socket
                                                            └──▶ session i    /s/<id>
                                                                 TCP, loopback
```

`serve` holds one mapping: TLS on the tailnet, and who is calling. Routing, identity
translation, and stripping live in the proxy. Both hops that carry an identity are unix
sockets (`═`): `serve` to the proxy, and the proxy to the Manager. Nothing on a TCP port
believes its peer. The sessions' ports authenticate by cookie and token, not by peer. [`examples/proxy`](../../examples/proxy/README.md)
has the pieces and how to run them
([ADR](../decisions/2026-09-03-one-proxy-in-front.md)). This page describes what they
implement. [custom.md](custom.md) says what a front on another proxy must do.

## Authorizing

**Use `--auth trusted-headers`.** `serve` asserts the calling tailnet user on every request and
**overwrites** any such header that a client sent. This makes the headers trustworthy:

```
Tailscale-User-Login        the user's login name
Tailscale-User-Name         display name
Tailscale-User-Profile-Pic  avatar URL (empty where the account has none)
```

With `--accept-app-caps=<name>[,<name>…]` (Tailscale 1.92 and later), `serve` also sends the
caller's app capabilities from the tailnet policy, as a JSON object of each named capability
that the caller holds:

```
Tailscale-App-Capabilities  {"example.com/cap/yession":[{"enter":["*"],"via":["ssh"]}]}
```

It deletes any such header that a client sent, and sends none for a caller that holds none of
the names. The value is RFC 2047 encoded when it has a character that is not ASCII.

`serve` does not touch `x-yession-*`, so a forged `x-yession-user` reaches the proxy intact.
The translation below is therefore also the strip. `serve` cannot rename headers, so the proxy
does it on the Manager's route. The Caddy form, with its reasons, is the `handle` block in
[`examples/proxy/caddy/Caddyfile`](../../examples/proxy/caddy/Caddyfile):

| header | the proxy |
|---|---|
| `x-yession-user` | sets it from `Tailscale-User-Login` |
| `x-yession-user-name` | sets it from `Tailscale-User-Name` |
| `x-yession-user-picture` | sets it from `Tailscale-User-Profile-Pic` |
| `x-yession-user-claims` | sets it from `Tailscale-App-Capabilities` |
| `x-yession-user-email` | deletes it |
| `tailscale-*` | deletes it |

- **Set what `serve` asserts, delete what it does not** — a set replaces the client's value.
  Delete email by name, or a client chooses its own. The claims are `serve`'s or empty: with
  no `--accept-app-caps`, or a caller with none of the names, the header is empty. The
  Manager records the claims and does not enforce them
  ([the header scheme](authorizing.md#the-header-scheme)).
- **Delete by name, not `-x-yession-*`** — Caddy applies deletions after sets, so the wildcard
  strips what was just asserted. The fronted browser case in `tests/Yession.Tests/Browser.fs`
  measures this.
- **Every door that carries an identity is a socket** — the proxy believes
  `Tailscale-User-Login` and the Manager believes `x-yession-user`, so each listens where
  only its asserter can dial. A TCP port on loopback is dialled by every local process and
  by a container that reaches the host loopback. The Manager refuses one under
  `trusted-headers` ([where the Manager listens](authorizing.md#where-the-manager-listens)). The proxy's
  is the Caddyfile's `bind`.

The mapping is a socket target, run as root:

```sh
sudo tailscale serve --bg --https=8321 unix:/var/lib/yession/proxy.sock
# with the claims: the app capabilities of the caller that the policy grants
sudo tailscale serve --bg --https=8321 --accept-app-caps=example.com/cap/yession \
  unix:/var/lib/yession/proxy.sock
```

Two constraints decide whether that works on a host:

- **Tailscale 1.98.9 or later runs a socket target only from a root `serve`** (security
  bulletin TS-2026-005). Run the command once with `sudo`. The mapping persists in
  tailscaled's state. On 1.102 every change to `serve` is a root action, TCP targets
  included: the CLI refuses an operator too, with `must be root, or be an operator and able to
  run 'sudo tailscale'`.
- **The sandboxed macOS app cannot dial a socket.** The Standalone and App Store builds fail at
  request time with `dial unix …: connect: operation not permitted` (tailscale/tailscale#21900,
  open on 1.104.1). Use the open-source `tailscaled` on macOS, which is not sandboxed. While
  either app also runs, the bare `tailscale` CLI talks to the app, not to `tailscaled`.
  `tailscale --socket /private/var/run/tailscaled.socket` reaches the daemon: the CLI looks
  for the app only when `--socket` is its default `/var/run/tailscaled.socket`, and on macOS
  the two paths are one file.

On a host that must keep the sandboxed app, the alternative is the `caddy-tailscale` plugin. It
makes the Caddy site its own tailnet node (`bind tailscale/<name>`), so no ingress sits between
the tailnet and the proxy. Its `tailscale_auth` directive takes the user from the connection
itself, through tailscaled, and not from a header: replace the three `header_up` sets with
`tailscale_auth` and set `x-yession-user` from `{http.auth.user.tailscale_login}`. The Manager's
socket stays. The plugin is experimental, and this repository neither packages nor tests it.

Session routes carry none of this. A session authenticates through the Manager as OIDC issuer,
never by header, so a proxy that can only forward still fronts sessions correctly.

Callers on the Manager's socket assert themselves
([the registry stream](addressing.md#the-registry-stream)), for example
`main.mjs --manager unix:<path> --as proxy-map`.

> Verified against a live tailnet, on macOS with HTTPS certificates. Over a TCP mapping, on
> Tailscale 1.102.3: the identity headers, the overwrite, the `x-yession-*` pass-through, the
> deletion ordering, and the whole composition with a Manager and a session behind it. Over
> the socket mapping, on 2026-10-25, with the open-source tailscaled 1.102.4 under nix-darwin:
> the whole operator checklist of PR #1508, from the Manager refusing a TCP port under
> `trusted-headers` to a forged `x-yession-user` audited as the real tailnet login and a
> session's terminal reaching GitHub. Every pull request re-verifies the Caddy half over both
> sockets, against whichever Caddy the dev shell pins, with a TCP-to-socket relay standing in
> for `serve`.

### The trust rule and the team

`serve` terminates on loopback. So under `--auth localhost`, each tailnet visitor is the one
subject `local` ([what that costs](authorizing.md#what---auth-localhost-costs-behind-a-proxy)).
Under `trusted-headers`, each member of the tailnet can open and drive each session
([what a member can do](authorizing.md#what-a-member-can-do)).

## Addressing

Make one `serve` mapping, once, to your proxy, and set both URLs to the tailnet origin
([addressing.md](addressing.md)). The commands are in
[`examples/proxy`](../../examples/proxy/README.md#running-it).

The proxy routes `/s/<id>` to the session's port without stripping the mount
([addressing.md](addressing.md#sessions)). In Caddy, therefore, use `handle`, never
`handle_path`, with the bare port upstream.

Use `--https` where the tailnet issues certificates. [addressing.md](addressing.md) says what
plain HTTP costs.

A process writes the route of each session.
[`examples/proxy`](../../examples/proxy/README.md#running-it) has that reconciler and its
command, and [addressing.md](addressing.md#keeping-the-session-routes-in-step) gives the
rules that it keeps.

## A public issuer

A cloud's token service fetches the issuer's keys from the internet
([addressing.md](addressing.md#the-issuer)). Funnel can publish them. Funnel opens a whole
host and port, every path on it, so give it a port that holds the issuer socket and nothing
else. Funnel listens only on 443, 8443 and 10000. Use 443, because AWS accepts no port in a
provider URL.

```sh
tailscale funnel --bg --https=443 unix:/var/lib/yession/issuer.sock
yession-manager … --issuer https://host.tailnet.ts.net --issuer-socket /var/lib/yession/issuer.sock
```

The tailnet policy must give the node the `funnel` attribute (`nodeAttrs`). Move anything
else that serves on port 443 of that name first, or Funnel publishes it too. Inside the
tailnet the name resolves to the node, so sessions reach the issuer without the internet.

## SSH into a sandbox

This deployment runs on one host that is a node of a tailnet. A person runs
`ssh -p 22005 root@host` and is in the sandbox. The person installs nothing. The three
programs are those of [`examples/ssh`](../../examples/ssh/), and its README has each detail.
[doors.md](doors.md) describes the door that they dial, and the grants.

The operator offers one resource, and a repository selects it with `wants: [ remote-ssh ]`:

```yaml
# resources.yaml
resources:
  remote-ssh:
    mount: { from: /var/lib/yession-ssh/share, at: /run/yession-ssh, mode: read }
    capability: [ SETUID, SETGID, SYS_CHROOT ]   # only for a sandbox that runs as root
```

```
/var/lib/yession-ssh/share/
  serve                      # from examples/ssh. No keys: the tailnet policy is the list.
```

The Manager gives each session a door and names the key of the grants, and one service
follows the registry stream:

```sh
YESSION_SESSION_DOORS=/var/lib/yession/doors \
YESSION_SESSION_GRANT_CLAIM=example.com/cap/yession yession-manager …

node follow.mjs --manager unix:/var/lib/yession/manager.sock --as ssh-follow \
  --kind sandbox --where state=running --where resources~remote-ssh \
  --run /etc/yession-ssh/node
```

`/etc/yession-ssh/node` runs one time for each sandbox that selected the resource. It
chooses a port and keeps a listener on that port of the tailnet address of the host:

```sh
#!/bin/sh
set -eu
port=$(/etc/yession-ssh/port-for "$YESSION_SESSION_ID" "$YESSION_ANNOUNCEMENT_NAME")
exec node listen.mjs --listen "$(tailscale ip -4):$port" \
  --whois 'tailscale whois --json' --via ssh \
  --as ssh-prepare --claims '{"example.com/cap/yession":[{"enter":["*"],"via":["ssh"]}]}' \
  --address "ssh -p $port root@host" \
  --prepare '/run/yession-ssh/serve --prepare' --bare \
  -- /run/yession-ssh/serve --prepared --for '{subject}' --trusted
```

What each part gives:

- **The tailnet** decides who can reach a port, and proves the address of each peer. The
  listener is on the tailnet address and not on loopback, so no ingress is between the two
  and the system gives the listener the address of the peer.
- **The tailnet policy** is the access list. A grant gives a group the ports and an app
  capability that says which sandboxes it may enter:

  ```json
  { "src": ["group:platform"], "dst": ["tag:delivery-host"], "ip": ["tcp:22000-22015"],
    "app": { "example.com/cap/yession": [{ "enter": ["*"], "via": ["ssh"] }] } }
  ```

- **`listen.mjs`** asks `tailscale whois` for the login of that address. That login is the
  subject that the session records, and the `CapMap` of the same answer is the claims
  (`yession-enter --claims`). The session admits the entry only by a grant in them
  ([who may enter](doors.md#who-may-enter-grants-in-the-claims)). `--as` and `--claims` are the
  subject and the grant of the one entry of `--prepare`, which no peer makes. A peer that the tailnet does not know gets no entry. A
  peer on the host itself gets no entry: each process of the host has the addresses of the
  host, so such a peer proves no name.
- **`serve --for --trusted`** lets that login in with no key, because the host already
  proved the name. The policy of the tailnet for the ports is thus the full list of who can
  enter. `--trusted` needs a sandbox that runs as root, or a user whose password field in
  `/etc/passwd` the image left empty. With no `--trusted`, `serve --for` lets the login in
  only with a key from its own file. The keys are on a read-only mount, so the sandbox
  cannot add one.
- **The session** records `sandboxEntered` and `sandboxLeft` for each connection, and the
  list of places on its page says who is in a sandbox now.
- **`--address`** puts the command line on the page of the session, on the sandbox, so a
  person does not ask the operator for the port (`yession-enter --offer`). The page shows the
  address in its sidebar, under the environment. A person unfolds the sandbox there and
  copies the address. The address is the text that the deployment gave with `--address`, so
  the host name in it is the choice of the deployment.
- **`--prepare` and `--bare`** keep the entrypoint of the sandbox out of each connection. The
  entrypoint runs one time, and `serve --prepared` uses the `PATH` that it gave.

The limits of this example:

- A person on the host itself cannot use the address. That person has the host, and enters
  a sandbox with `yession-enter`.
- The listener stops when the host has no tailnet address at the start of the script.
- The set of ports is the limit on the number of sandboxes that have SSH at one time.

### Behind an ingress

A listener on loopback behind `tailscale serve --tcp
--proxy-protocol=2` gets the address of the peer from a PROXY header
(`listen.mjs --proxy-protocol`). Each process on the host that can dial the loopback port
can write a header, and thus a login. Do not use `--trusted` there. With keys, such a
process cannot log in without the private key of that login, but it can make the session
record that the login entered. `tailscale serve` does not send the header to a UNIX socket,
so a socket in a private directory cannot replace the port.
