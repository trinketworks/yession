# Your own deployment

Use this page for a deployment that is not [Try](../try.md) and not
[Tailscale](tailscale.md): for example, a different proxy that authenticates people, or a
different network. The page says what Yession asks of each part around it. Each part links to
its exact rules, and to the part of the Tailscale deployment that does the same work.
[`examples/proxy`](../../examples/proxy/README.md) has the code of that proxy. A deployment in
another environment keeps its `main.mjs` and replaces its Caddyfile.

```
browser ──▶ your front ═════┬══▶ manager      /
            TLS + identity  │    socket
                            └──▶ session i    /s/<id>
                                 TCP, loopback
```

The front is what a browser connects to. It can be one process or two. On a tailnet it is
`tailscale serve` and a Caddy proxy.

## What the front does

1. **It authenticates each person.** The Manager authenticates nobody
   ([authorizing.md](authorizing.md)). Under `--auth trusted-headers`, it believes the
   `x-yession-*` headers of each request that reaches its socket.
2. **It sets the identity headers, and deletes the others.** Set `x-yession-user` to a stable,
   unique identifier of the person. Set each optional header that your authenticator asserts.
   Delete each other header that the Manager reads, because a client can send it
   ([the header scheme](authorizing.md#the-header-scheme)). The Tailscale deployment does
   this in one `handle` block of Caddy, which deletes each header by its name
   ([tailscale.md](tailscale.md#authorizing) says why).
3. **It dials the Manager on a socket that only it can dial.** A header is true only if
   nothing but the front can send it. So under `trusted-headers` the Manager listens on a unix
   socket, and refuses a TCP port. Give the front the user or the group of the Manager. Give no
   sandbox and no container a path to the socket
   ([where the Manager listens](authorizing.md#where-the-manager-listens)). When one process
   of the front believes a header from another, the hop between the two is a socket too.
4. **It answers `/control/*` with 404.** That path is the API of the Manager for its own
   sessions, which dial it on the socket. The Caddyfile of
   [`examples/proxy`](../../examples/proxy/caddy/Caddyfile) says why.
5. **It routes `/s/<id>` to the port of the session, and keeps the mount.** A session serves
   under its mount ([addressing.md](addressing.md#sessions)). A session authenticates each
   person through the Manager, as an OIDC issuer, and not by a header. So a session route
   needs no identity headers.
6. **It keeps the routes in step with the sessions.** Each session listens on a loopback port
   that the system chose when the session started. A process reads the registry stream, and writes one
   route for each session that runs
   ([the registry stream](addressing.md#the-registry-stream),
   [the rules that the process keeps](addressing.md#keeping-the-session-routes-in-step)).
   [`examples/proxy/main.mjs`](../../examples/proxy/main.mjs) is such a process, for a proxy
   that reads its routes from a file.

## What the host gives

1. **One origin.** Set `YESSION_MANAGER_URL` to the origin of the front, and
   `YESSION_SESSION_URL` to a template on it, for example `https://example.com/s/{id}`
   ([addressing.md](addressing.md)). Set both, or neither: the Manager refuses a pair with one
   half. The origin of the Manager must also resolve from the host, because each
   session runs OIDC discovery against it at boot.
2. **A key for durable credentials.** The Manager keeps its key in the credential manager of
   the operating system, or through a helper of yours: a cloud KMS, a Vault, or a TPM
   ([your own key store](credentials.md#your-own-key-store)). With neither, the Manager keeps
   credentials in memory and warns, or refuses to boot under `--secrets durable`
   ([credentials.md](credentials.md)).
3. **A supervisor.** A program of yours starts the Manager with its options and its
   environment, and starts it again when it stops ([configuration.md](configuration.md)). Each
   session stops with the Manager. The Manager reads its environment only when it starts, so
   a change needs a restart, and a restart stops each session. [lifetime.md](lifetime.md) says
   how sessions move to a new build with no restart. The Tailscale deployment uses three
   `launchd` agents ([nix.md](nix.md)).
4. **The sandbox backends that you choose.** Each backend that confines needs its mechanism
   on the host: srt, Seatbelt on a Mac, or a Docker daemon ([sandboxes.md](sandboxes.md)).

## What you can add

- **A way into a sandbox.** A program of yours on the host dials the door of a session, and
  runs one command in one sandbox, for example `sshd` ([doors.md](doors.md)). Your
  authenticator can give the claims that decide who may enter
  ([who may enter](doors.md#who-may-enter-grants-in-the-claims)).
  [`examples/ssh`](../../examples/ssh/README.md) has the pieces, and
  [tailscale.md](tailscale.md#ssh-into-a-sandbox) puts them on a tailnet.
- **Webhooks.** A sender posts to `<YESSION_MANAGER_URL>/hooks/<name>`, through the front. The
  Manager checks the signature of each delivery, and asks for no identity
  ([webhooks.md](webhooks.md)).
- **A GitHub App,** with which each person signs in to GitHub ([github.md](github.md)).
- **A follower of the announcements.** A program that follows the registry stream can act on
  each sandbox of each session ([announcements](addressing.md#announcements)).

## Check it

`yession-manager --check` shows what the Manager resolved from its options and its
environment, and starts nothing ([configuration.md](configuration.md)). The note at the end of
[the Tailscale authorizing section](tailscale.md#authorizing) lists what we checked of that
deployment. Check the same of your front. For example, send a request with a forged
`x-yession-user` through the front, and check that the Manager sees the person that the front
authenticated.
