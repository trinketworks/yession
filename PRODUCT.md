# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

## Users

Product teams that build software with coding agents.

- The person who sets Yession up is an engineer who already uses Claude Code alone.
- The people who join a session are that engineer's team: other engineers, product managers and
  designers. They join through a browser.

## Product Purpose

Yession is a local-first runtime where people and an AI agent work in one shared session: a
conversation and a workspace at the same time.

It exists because agents made the build short. A team used to align during a long build. Now
each person plans alone with an agent, ships in an afternoon, and the team aligns after the
change exists. Yession puts the team in the planning conversation, so that alignment happens
before the code does.

Success is a team that agrees on a plan before the agent builds it.

## Positioning

- The conversation with the agent is shared. A teammate sees a message while its author writes
  it, and can edit it before the agent reads it. A question the agent raises is answered by the
  room.
- It is real time everywhere: drafts, the queue, the agent's output and terminals.
- Each person brings their own Claude account, a subscription or an API key. A turn runs on the
  account of the person who asked. Yession has no seats and no token markup.
- It is self-hosted and MIT licensed.
- It is not a skin over Claude Code, and it is not an enterprise collaboration suite.

## Operating Context

- Yession runs on the team's own machine: a Manager, and one process for each session. By
  default it answers on loopback for one person.
- For a team, an identity-aware proxy stands in front of it. Tailscale is the supported hosting.
- The supported agent is Claude Code, through the Claude Agent SDK. Codex is planned.
- Work runs in sandboxes that a repository declares in `yession.yaml`. A session clones
  repositories, and opens, watches and merges pull requests.
- A person evaluates Yession by giving their own coding agent a prompt that points at
  [docs/deployment/try.md](docs/deployment/try.md).

## Capabilities and Constraints

[docs/GAPS.md](docs/GAPS.md) is the record of what is not built. A claim about the product
must not contradict it. Today:

- Releases are betas.
- A deployment is for one team that shares its work. A session has no owner and no member list.
- Nothing asks a person to approve what the agent does. The sandbox is the boundary.
- A person on a different machine needs a network that routes directly, such as a tailnet.
- Under `--auth localhost`, one Claude account serves every visitor.

## Brand Commitments

- The name is Yession. The wordmark is lowercase, `yession`.
- The mark and its files are in [assets/logo](assets/logo/README.md). The blue cube is the
  agent and the two green panels are the people.
- [docs/visual-design.md](docs/visual-design.md) is the visual doctrine and
  [app/tokens.css](app/tokens.css) holds its values. A new surface inherits both.
- The voice is plain: short sentences, everyday words, no hype.

## Evidence on Hand

- The product, and pictures of a real session.
- [docs/deployment](docs/deployment/README.md), its [Try procedure](docs/deployment/try.md), and
  the technical design.
- A public repository, the MIT licence and the releases.

There are no testimonials, customer names, benchmarks or prices. Do not invent any.

## Product Principles

- Local first: a session runs on a node the team owns.
- A person owns their credential, and decides who else may use it.
- State is said plainly, in the product and about the product.
- One team shares its work.

## Accessibility & Inclusion

WCAG 2.0 AA is the floor: contrast, keyboard operation, visible focus and the touch target. A
phone is a designed target. Motion honours `prefers-reduced-motion`.
