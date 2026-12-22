# Addressing

A deployment is either **loopback** (nothing set, everything on `127.0.0.1`) or **fronted**
(both set, everything public). The Manager refuses a half-set pair at boot, because either half
alone points somebody at loopback. The header of `src/Yession.Domain/PublicAccess.fs` and the
[ADR](../decisions/2026-08-28-deployment-fronts-everything-or-nothing.md) give both failures.

```sh
YESSION_MANAGER_URL=https://example.com          # the Manager: scheme + host, no path
YESSION_SESSION_URL=https://example.com/s/{id}   # sessions: a template
```

Derive the scheme in both URLs from one variable, or the Manager and its sessions become two
origins. A browser withholds the Cache API and service workers outside a secure context, so
over plain HTTP a session keeps no history on the device and cannot open cold offline.
Loopback is a secure context, so the default is unaffected.

## The Manager

Use scheme + host, with an optional port and **no path**. The Manager's routes are
origin-anchored and its issuer is a concatenation base, so it rejects a prefix. That is what
lets the Manager share an origin with its sessions: the Manager owns `/` and sessions own
`/s/*`.

The Manager is the OIDC issuer that sessions redirect users through, so browsers must reach
the origin. It must also resolve **from this host**. Every session runs OIDC discovery, JWKS,
and token requests against it at boot, and refuses to half-start if it cannot. Split-horizon
DNS or a proxy on an external interface only fails registration.

## The issuer

The Manager's origin is its OIDC issuer by default. A relying party outside the deployment,
such as a cloud's token service, must fetch the issuer's discovery document and keys from the
public internet. Do not make the Manager's own origin public for that. Its routes trust the
headers of the proxy ([authorizing.md](authorizing.md#where-the-manager-listens)).

Publish the issuer apart instead, with two options:

- `--issuer <url>` is the issuer's identifier: an `https://` origin, with no path. Use no
  port. AWS accepts no port in a provider URL.
- `--issuer-socket <path>` is a second listener. It answers `GET` and `HEAD` of
  `/.well-known/openid-configuration` and `/jwks`, and 404 for everything else. It believes
  no header.

Each option needs the other. Map the issuer's origin to the socket, and to nothing else.
People still sign in at the Manager's origin: the discovery document names it for
`/authorize` and `/token`. The Manager's own origin stops serving the two documents, so one
address answers for the issuer. A session takes the issuer from its registration, so the
issuer must resolve from this host too. [tailscale.md](tailscale.md#a-public-issuer) does
this with Funnel.

## Sessions

The URL is a template over `{id}` (the session id) and `{port}` (its OS-assigned port), which
is what the registry stream publishes:

```sh
YESSION_SESSION_URL=https://example.com:{port}         # a port mirrored per session
YESSION_SESSION_URL=https://{id}.sessions.example.com  # a subdomain per session
YESSION_SESSION_URL=https://example.com/s/{id}         # a path per session
```

Yession refuses a template with no placeholder, since every session would share one address.
`{port}` may appear in the authority but never in the **path**: a session must know its mount
before it binds, because the mount fixes its `<base href>`, cookie `Path`, and stripped prefix.

A session serves under its mount. Under `https://example.com/s/{id}`, it answers at
`/s/<id>/…` and returns 404 at `/`. So a proxy routes `/s/<id>` to the session's port
**without stripping the mount**.

## Prefer `{id}`

A `{port}` template gives a session a new origin per launch, and the browser partitions
storage by origin, so what it wrote while the session was away is stranded. The shell then
emits `<meta name="yession-ephemeral-storage" content="1">`, and the client stops promising a
sync it cannot deliver. Under `{id}`, the promise holds. Everything already sent is on the
server either way.

## The registry stream

The stream sends full snapshots, never deltas. A subscriber applies each frame whole, and a
missed frame costs nothing:

```sh
curl -sN http://127.0.0.1:8321/sessions/stream
# data: {"sessions":[{"id":"local-session","name":"…","port":57239,"pid":95225}]}
curl -sN --unix-socket /var/lib/yession/manager.sock \
  -H 'x-yession-user: tracker' http://yession/sessions/stream      # under trusted-headers
```

The trust rule gates the stream like every management route. Under `trusted-headers`, every
caller on the Manager's socket (a proxy binding, a health check, a tracker) asserts an
`x-yession-user` that names what it is, or gets 401s and no frames. Under `localhost`, nothing
reads the header.

The template is not on the wire. The deployment applies its own to `id` and `port`, so the
prefix has one home. [`examples/proxy/main.mjs`](../../examples/proxy/)
is a reference reconciler. [tailscale.md](tailscale.md) composes it.

### Keeping the session routes in step

A session's port is OS-assigned per launch, so a process writes its route.
[`examples/proxy`](../../examples/proxy/README.md#running-it) has the reconciler and its command.
Any reconciler against the stream should keep three rules:

- **Render the whole set, every frame** — a frame is the running set, so a reaped-and-relaunched
  session (same path, new port) can never leave a route aimed at a dead port. Rewrite only on
  change, beside-then-rename, so the proxy never reads half a file.
- **Nothing persists between runs** — the file is the state and the next frame replaces it, so
  no restart needs a cleanup pass, unlike routes pushed into an ingress's own persisted state.
- **Which silence means what:**
  - A stream that ends is a Manager restart. Keep the map. The snapshot on reconnect heals it.
  - A connection refused means no Manager. Write the map empty, because sessions cannot
    outlive the Manager.
  - A 401 is a misconfigured header. Log it, keep the map, and retry. A misconfigured header
    must never unmap a deployment.

### Announcements

Each entry has an `announcements` list. An announcement is a fact that the session tells the
hosts of the deployment. The Manager relays it and does not read its `data`
([decision](../decisions/2026-11-22-a-session-announces-and-the-manager-relays.md)):

```json
{ "id": "local-session", "name": "…", "port": 57239, "pid": 95225,
  "announcements": [
    { "kind": "sandbox", "name": "octo/hello:dev",
      "data": { "state": "running", "backend": "docker", "resources": ["ca", "github"] } } ] }
```

- `kind` says what the announcement is about. `name` says which one. One session has at most
  one announcement for each pair of `kind` and `name`.
- `data` is a JSON object. Its fields belong to the kind.
- The list is empty for a session that announced nothing. A Manager older than the field
  sends no list.

A session announces the kind `sandbox` for each sandbox that it has:

| Field of `data` | Value |
| --- | --- |
| `state` | `running`, or `not-running` for a sandbox that the session has and that does not run now. |
| `backend` | The backend of the sandbox, for example `docker` or `seatbelt`. |
| `resources` | The names of the operator's resources that the sandbox holds on this host. |
| `door` | The socket of the session's door, for `yession-enter --door`. Absent when the session has no door ([doors.md](doors.md)). |

A program that follows announcements obeys these rules:

1. Apply each frame whole. An announcement that is not in the newest frame is gone. A session
   that is not in the newest frame is gone, with each of its announcements.
2. Ignore a kind that you do not know.
3. Ignore a field of `data` that you do not know. A newer session can add a field.
4. Identify an announcement by the session `id`, the `kind` and the `name`.
5. Trust an announcement as much as you trust the session. The Manager checks the size of an
   announcement, and does not check that it is true.

## Rough edges

- **A bare `/s/<id>` has no canonicalising redirect** — the auth cookie's `Path` is `/s/<id>/`,
  so that one request carries no cookie. This is harmless because `<base href>` makes every
  sub-fetch absolute.
- **The session id is not percent-encoded into the path** — ids are Docker-safe by
  construction, so nothing can yet produce one that needs it.
