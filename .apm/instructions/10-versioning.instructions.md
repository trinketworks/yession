---
description: "Versioning"
applyTo: "**"
---

## Versioning

The commit history determines the version. Every green master push publishes `1.0.0-beta.<n>`.
A PR squash-merges as its title and description, so put a bump marker (`+semver: minor`, alone
on its line) in the description, and wrap the description at 72 columns. The version comment and
`bumpOf` in `tasks.fsx` own the markers.

- A breaking change to the Manager ↔ Session API is a major bump.
- New user-facing capability is a minor bump. A bug fix is a patch. A plain `feat:` subject does
  NOT bump.
