# GitHub

A session clones over HTTPS and watches pull requests with a credential that a person signs in
for from inside the session. There is no default client id. Register your own GitHub App, or
the only way in is to paste a token.

Register an App (not an OAuth App), and:

- **Enable device flow** — the session runs it. The code exchange needs a client secret that
  the Manager's public-client broker cannot carry.
- **Set no callback URL that matters, generate no client secret** — Yession uses neither.
- **Install it on the repositories it should reach** — a device-flow token sees the
  intersection of the user's access and the App's installations. Nothing in Yession re-checks
  that.
- **Give it the repository permissions a session spends**, because a user-to-server token
  can do no more than the App can:
  - *Contents: read and write* — clone, fetch and push through the git gateway, and a merge.
  - *Pull requests: read and write* — watch, open (`create_pr`), and merge (`merge_pr`: auto
    merge, the merge queue, and a direct merge alike).
  - *Checks: read* — the check-runs rollup a watched pull request reports.
  - *Metadata: read* — granted to every App. The picker reads the repository listing.
  - *Email addresses: read* (an account permission), optionally. Without it, the commit
    identity from the profile carries the account's `noreply` address, not its public one.

  GitHub mints the token without a missing permission. The verb that needed it fails, and
  Yession passes GitHub's 403 or 404 through in words.
- **Leave user-token expiration on** — the Manager holds the refresh token and rotates it
  before each turn. With expiration off, the token is permanent, and nothing tells you which
  setting you registered.
- **Point its webhook at `<YESSION_MANAGER_URL>/hooks/github`** if you declared a hook
  endpoint ([webhooks.md](webhooks.md)), with the secret the manager page shows, and subscribe it
  to the **Pull request**, **Pull request review**, **Pull request review comment** and
  **Check suite** events (Checks: read). Without the hook, polling still works. A hook
  advances its clock, and starts a reaped session whose pull request moved.

Then name the client id:

```
YESSION_GITHUB_CLIENT_ID=Iv1.0123456789abcdef
```

If you leave it unset, the sign-in surface says so and offers the paste path. A pasted
`github_pat_…` or `ghp_…` token works and **bypasses the installation rule** (recorded in
[GAPS.md](../GAPS.md)). Where device flow exists, Yession refuses a pasted `ghu_…` or `gho_…`
token, since it expires in hours and cannot rotate.

`YESSION_GITHUB_DEVICE_URL`, `YESSION_GITHUB_TOKEN_URL`, `YESSION_GITHUB_USER_URL` and
`YESSION_GITHUB_API_URL` override the four endpoints, for the test suites.
