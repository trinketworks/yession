---
description: "Build interface"
applyTo: "**"
---

## Build interface

`tasks.fsx` is the complete build interface. Its header and its verb table (`help`) say so.
devenv, the workflows and the Nix `outputs` are thin wrappers. To add a build step, add a
`Target` and its `needs`, not a call in a verb's body (the `Target` doc comment says why).
