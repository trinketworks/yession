# Webhooks

The Manager takes signed deliveries and hands them to the sessions that asked, without reading
them. A session declares a filter over paths, and the Manager matches it
([ADR](../decisions/2026-08-29-the-manager-relays-hooks-it-cannot-read.md)). A session can also
leave a doorbell: a filter the Manager keeps after the session stops. A delivery that matches
one starts the session, at most four from one delivery
([ADR](../decisions/2026-12-19-a-hook-delivery-can-start-a-stopped-session.md)).

```sh
yession-manager --webhook github --webhook 'linear=linear-signature:hex'
```

Linear signs in its own `linear-signature` header, in hex, with no prefix. Its endpoint
therefore carries a signature override (see below). GitHub uses the default.

The Manager serves each endpoint at `<YESSION_MANAGER_URL>/hooks/<name>`, so this needs a
fronted deployment ([addressing.md](addressing.md)). The manager page shows each endpoint's address and signing secret. The
Manager derives the secret from the credential manager's key, so it refuses endpoints under an
ephemeral store: a secret that changed at every restart would break deliveries silently.

To rotate, bump the counter. The Manager accepts the new secret and the one before it until
the next bump:

```sh
yession-manager --webhook github@1
```

The manager page shows each endpoint's declaration back to you, canonicalised. It is the only
place where the current rotation is visible.

Verification is HMAC-SHA256 over the raw body, in hex, in `X-Hub-Signature-256` behind
`sha256=` (the WebSub convention, which GitHub uses). For a sender with another header,
encoding or prefix, such as Shopify, add an override after an `=`:

```sh
yession-manager --webhook 'shopify=x-shopify-hmac-sha256:base64:'
```

The grammar is `name[@rotation][=header:encoding[:prefix]]`. A name is letters, digits, `-`,
and `_`. The signature part splits on its first two colons only, so a prefix may hold anything,
`sha256=` included. The option splits on its FIRST `=`.

Not supported: schemes that sign a timestamped string (Stripe `<t>.<body>`, Slack
`v0:<ts>:<body>`). `SignatureSpec` in `app/WebhookRelay.fs` says why.
