---
description: "Principles"
applyTo: "**"
---

## Principles

[docs/technical-design.md §1](docs/technical-design.md#1-core-principles) lists the design
principles, and [§5](docs/technical-design.md#5-architectural-invariants) the numbered
invariants that follow from them. Read both before a change that adds a component, a
dependency, an option, a test or a rule. §1 owns colocation, one mechanism per requirement,
type safety, narrowing a type across call sites, and fixing a bug at both ends.
