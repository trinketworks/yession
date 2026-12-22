# A session follows the commit of each checkout

> Decided 2026-12-22 · Supersedes in part: the list of git backends in
> [2026-10-27](2026-10-27-the-git-sandbox-has-a-backend-of-its-own.md), and the rule for a
> name in [2026-11-14](2026-11-14-a-repo-names-the-body-the-operator-names-the-backend.md) ·
> Related: `RepoSandboxes.fold` in `app/RepoSandboxes.fs`, `startAs` in `app/Commands.fs`,
> [repository files come from the object store](2026-10-27-repository-files-come-from-the-object-store.md),
> [Yession writes the Seatbelt profile](2026-11-13-yession-writes-the-seatbelt-profile.md)

## Context

A session reads the `yession.yaml` of each checkout from `HEAD`, in a fold. The fold keeps
what it read. Each start of a repo's sandbox takes its declaration from that copy. A fold runs
at boot, after `add_repo`, `switch_branch` and `remove_repo`, when a credential arrives, and
when a person answers a trust card.

A work sandbox moves `HEAD` with its own git, and no fold runs then. So a sandbox that
somebody stops and starts again starts from the file that the last fold read. Only a new
session reads the new file. On 2026-12-22 an agent pulled a commit that added a resource to
the `wants:` of its sandbox. It started the sandbox again, and the sandbox did not get the
resource.

The copy also answers for sandboxes that run. A block's loan and an artifact share ask it for
the backend of a running sandbox (`backendOf` in `app/SessionMain.fs`). After a fold reads a
changed body, that answer is the backend of the new body, not the backend that the sandbox
runs under.

Three things move the `HEAD` of a checkout:

- the session's own verbs, which are the clone and `switch_branch`
- a work sandbox, which can write the refs of the checkout under each backend
- the operator, on the host

Under `host`, nothing confines a work sandbox. Under each backend, nothing confines the
operator. So the session cannot learn each commit from its own verbs alone.

## Decision

- **What a file declares is a fact about one commit.** The session reads `yession.yaml` at a
  commit id, not at `HEAD` by name. It keeps each read by the blob id of the file. A blob does
  not change, so a kept read always agrees with its file.
- **A start reads the commit of its checkout.** Each start of a repo's sandbox asks the git
  sandbox for the commit of the checkout. It starts from what that commit declares, and
  `WorkSandboxStarting` names the commit. If the session cannot read the commit, the start
  fails and says why.
- **A running sandbox keeps what it started from.** Its backend and its body are the ones that
  its start read. A block's loan and an artifact share ask the running sandbox, not the file.
  A sandbox whose declaration changed keeps running. The fold names the commit that the
  sandbox started from, and says that a stop and a start apply the new declaration.
- **A new commit runs the fold.** When the session reads a commit that differs from the last
  commit it recorded for that checkout, it appends `RepoHeadMoved`. Then it runs the fold.
  The notes, trust cards and starts of that fold name the move as their cause.
- **The session watches the refs of each checkout.** A change to the files that hold the refs
  makes the session read the commit again. The watch only says when to read. A start is
  correct without it. If the watch misses a change, the next start, verb or boot reads it.
- **The session's verbs name their commit.** The clone and `switch_branch` read the
  commit that they leave at `HEAD`, and append `RepoHeadMoved` for it.
- **The fold answers from one read.** The `repo_config` query shows the commit, what it
  declares and the outcome of each declaration, all from the same fold. For a checkout that
  git cannot read, the fold keeps the last read and says that it is not current, as before.
- **The git sandbox can be a Seatbelt sandbox on macOS.** `YESSION_SESSION_GIT_BACKEND` takes
  `seatbelt`. Its profile reads and writes the repos directory, and reaches the git gateway on
  one loopback port. The clone needs no `Unconfined` there, because Yession's profile refuses
  none of the names that srt refuses. The default stays `srt`.

## Why

- **No value is the current declaration.** A start, a view and a loan each ask with a key of
  their own: a commit, a fold or a running sandbox. No answer depends on when the last fold
  ran.
- **A start is correct, whoever moved `HEAD`.** It reads the commit itself. A commit in a work
  sandbox, a pull in a person's terminal and a change by the operator all reach it.
- **The watch is not a guard.** It decides how soon people learn of a new commit. It does not
  decide what a sandbox starts from.
- **The git sandbox runs more often now.** It reads a commit at each start and after each
  change to the refs, not only at a verb. The decision of 2026-11-13 says that the session's
  own sandboxes must move to Yession's profile, and that `Unconfined` must go with them. This
  decision moves the git sandbox. A check by hand on 2026-11-18 ran each git verb under a
  profile of this shape. That check did not send HTTP through the gateway.

## Alternatives rejected

**Keep the copy, and fold again when a start finds a new commit.** That keeps a current value
and checks it at one door. Each other reader of the copy then needs the same check, and a
reader without the check answers from an old file.

**Fold after each block and each turn.** That misses a move that a long-running process or a
person's terminal makes. It also ties a fact about the checkout to what the session does at
that time.

**Make the session the only writer of refs.** A work sandbox would lose write access to
`.git`. A Seatbelt profile, a read-only bind in a container and srt's deny can each do that.
Each git command that writes the repository would then run in the session's git sandbox,
through a verb or a `git` client in the sandbox. Each move would be an event of the
session, and a confining backend would need no watch. This decision does not take it:

- Under `host`, and for the operator, `HEAD` still moves outside the session. So a start must
  read the commit in any case.
- It changes how each agent and each person uses git. Hooks, editors, filters, LFS, bisect and
  worktrees would have to run through the session, or back in the sandbox.
- A later decision can take it. The read at each start stays, and the confining backends then
  need no watch.

**A `reference-transaction` hook in the checkout.** The work sandbox's git runs that hook.
The work sandbox can disable the hook, or write a ref without git.

**Read each commit on a timer.** That runs git for each checkout in each period, also when
nothing changed. The watch runs git only after a change.

## Consequences

- A commit, a pull or a reset that changes `yession.yaml` reaches the next start at once. The
  fold reads it soon after the change.
- Each start of a repo's sandbox costs one `rev-parse` in the git sandbox. A new blob costs one
  `ls-tree` and one `cat-file` more.
- The operator's profile is not part of the key. A session reads the profile once, at
  boot. A change to it restarts the Manager, and that stops every session.
- `SandboxRuntime.namedBackend` asks the running sandbox first. The rule of 2026-11-14 for a
  reader that has only the name of a sandbox holds only for a sandbox that does not run.
- `YESSION_SESSION_GIT_BACKEND` takes `host`, `srt` or `seatbelt`.
  [deployment/sandboxes.md](../deployment/sandboxes.md) says what each costs. A Linux host
  keeps `srt` or `host`. Nothing else in this decision depends on the backend.
- `docs/GAPS.md` loses "No file watcher", and its list of fold triggers changes. So do §4 of
  `technical-design.md` and `Declarations.whyNotCurrent`.
