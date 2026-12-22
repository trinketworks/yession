# AWS

A sandbox can call AWS as a role, with no AWS key. The Manager signs a token that names the
sandbox's repository. AWS STS exchanges the token for credentials of the role. The token
lives fifteen minutes, and the session renews it every five.

## Before you start

- The issuer is public, at an https origin with no port
  ([addressing.md](../addressing.md#the-issuer)). On a tailnet, Funnel does this
  ([tailscale.md](../tailscale.md#a-public-issuer)).
- STS reads the issuer's keys when it sees a token with a new key id. The issuer must answer
  in five seconds.
- The sandbox is a repository's, on docker or seatbelt.

## In AWS

Make the issuer a provider of the account:

```bash
aws iam create-open-id-connect-provider \
  --url https://issuer.example \
  --client-id-list sts.amazonaws.com
```

Make a role that trusts one repository. `sub` is `repo:<owner>/<repo>`, and AWS compares it
case by case:

```bash
aws iam create-role --role-name yession-read --assume-role-policy-document '{
  "Version": "2012-10-17",
  "Statement": [{
    "Effect": "Allow",
    "Principal": { "Federated": "arn:aws:iam::<account>:oidc-provider/issuer.example" },
    "Action": "sts:AssumeRoleWithWebIdentity",
    "Condition": { "StringEquals": {
      "issuer.example:aud": "sts.amazonaws.com",
      "issuer.example:sub": "repo:octo/hello" } }
  }]
}'
```

Give the role what it may do. `ViewOnlyAccess` reads the configuration of resources, and no
data. `ReadOnlyAccess` also reads data, such as the objects in a bucket.

```bash
aws iam attach-role-policy --role-name yession-read \
  --policy-arn arn:aws:iam::aws:policy/job-function/ViewOnlyAccess
```

## In Yession

Declare a resource in the resources profile ([resources.md](../resources.md)):

```yaml
resources:
  aws-read:
    identity: { audience: sts.amazonaws.com }
    env:
      AWS_ROLE_ARN: arn:aws:iam::<account>:role/yession-read
      AWS_WEB_IDENTITY_TOKEN_FILE: ${identity.token-file}
      AWS_ROLE_SESSION_NAME: ${session.id}
      AWS_REGION: <region>
```

The repository selects it in its `yession.yaml`, with `uses: [ aws-read ]`. Each AWS SDK and
the CLI read the three `AWS_` variables, and get credentials from STS. The SDK for Go needs
`AWS_REGION`. A sandbox that filters its egress also needs the resource to grant
`endpoint: [ "*.amazonaws.com" ]`. AWS accepts a role session name of at most 64
characters. A minted session id has 26, and an id that a person chose can be longer.

## Check

In the sandbox:

```bash
aws sts get-caller-identity
```

The ARN is `assumed-role/yession-read/<session id>`. CloudTrail records the token's `sub` in
the `AssumeRoleWithWebIdentity` event.

## What the sandbox holds

Each command in the sandbox can read the token and the credentials that it buys. They work
for whoever holds them until they expire. A role that trusts a repository trusts every
session of that repository. Give the role only what each of those sessions may do.
