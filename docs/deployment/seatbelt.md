# Seatbelt

`seatbelt` is a Mac's backend ([sandboxes.md](sandboxes.md#seatbelt-on-a-mac)). This page is
for a host that runs sandboxes under it: where to keep the data directory, and the rules
that a resource can add to a profile.

## The directories above a sandbox

Under `seatbelt`, a sandbox lists each directory above the directory where it works, and
above each directory that the session gave it (its home, for example). Tools such as nix and
Fable list them. The sandbox gets the entry names of each one, and nothing that is in one. From `--data-dir` down, a directory is Yession's own. Above `--data-dir`, the sandbox
lists a directory only when every account on the host can list it. When one of them is
closed to some accounts, the sandbox does not start, and the refusal names the directory
([the decision record](../decisions/2026-11-14-a-sandbox-lists-the-directories-above-its-tree.md)).

A home on macOS is closed to other accounts. So keep `--data-dir` out of a home on a host
that runs a sandbox under `seatbelt`: `/Users/Shared/yession`, for example. Then do these:

- Close the data directory to other accounts (mode 700). The Manager writes its files with
  the default mode. In a home, the home kept them private.
- Restart the Manager on a build that has this rule before you close the directory. A
  session learns the data directory from its Manager, and a session under an older Manager
  judges the data directory as one of the host's.
- Add the new place to the mounts of a docker daemon that runs in a VM. Colima mounts the
  home by default, and a `--mount` flag replaces that default. So name the home and the new
  place (`colima start --mount`). Without the mount, a container finds its checkout empty.
- Repair each git worktree that a sandbox made. A move changes the path of each checkout,
  and git writes the two ends of a linked worktree as absolute paths. One is the `.git`
  file of the worktree. The other is `worktrees/<name>/gitdir` in the `.git` directory of
  its repository. After the move, git in that worktree stops with "not a git repository".
  Put the new path in the two files. `git worktree repair` writes the same two files, but
  it runs as you in a checkout that a work sandbox wrote ([the git verbs](sandboxes.md#the-git-verbs)).
- Make a clean build where a build cache holds the old path. A Python virtual environment
  is an example.

## Rules in a resource

A resource can hold rules for a Seatbelt profile, under `seatbelt:`:

```yaml
resources:
  process-list:
    seatbelt:
      - (allow mach-lookup (global-name "com.apple.sysmond"))
  loopback:
    seatbelt:
      - (allow network-bind (local ip "localhost:*"))
      - (allow network-inbound (local ip "localhost:*"))
      - (allow network-outbound (remote ip "localhost:*"))
```

Each entry is one `(allow ...)` form in Seatbelt's own language, on one line. Yession checks
the shape of an entry (`SeatbeltAllow.parse` in `src/Yession.Domain/Resources.fs`). It does
not read what the rule allows, so a rule can open more than its resource's name tells a
reader. The loopback of a Mac is the host's own: a sandbox that holds the third `loopback`
rule can dial each service that listens there. Write a path in a rule as the kernel sees it
(`/private/tmp`, not `/tmp`).

### Unix sockets

A sandbox opens a unix socket beneath its `TMPDIR` with no rule of yours. `devenv up` puts the
socket of its process manager there. `TMPDIR` is one directory for all the sandboxes of a
session, so one of them can connect to a socket that a different one opened. At each other
path, a sandbox needs a `socket:` grant, and a path that it can write is not one.

### Rules that open the environment of other processes

Each profile denies the arguments and the environment of a process outside the sandbox
(`SeatbeltProfile.head` in `src/Yession.Domain/Seatbelt.fs`). A command holds the loan of a
person in its environment, so that deny keeps a loan in its sandbox. A rule of yours comes
after those denies. Seatbelt chooses between two rules for one operation in this order:

1. A rule that names the operation wins over a rule that names a family with `*`.
2. Between two rules for one name, a rule with a filter wins over a rule without one.
3. In each other case, the later rule wins.

So two kinds of rule open the arguments and the environment again for each process of your
user:

- a rule that allows `process-info*`, or one of its operations, with no filter.
  `(allow process-info-pidinfo)` is enough. With the filter `(target pgrp)`, the rule opens
  each process in the process group of a command, and a process outside the sandbox can be
  one of them. The filters `(target self)`, `(target children)`, `(target same-sandbox)` and
  `(target others)` opened no process outside the sandbox when we measured them.
- a rule that allows `sysctl-read` with a filter that covers the names `kern.procargs`,
  for example `(sysctl-name-prefix "kern.proc")`

`(allow sysctl-read)` with no filter does not open them. The `process-list` rule above
gives a sandbox the arguments of each process of the host: `pgrep -f` shows them.

### Version 3 of the language

A profile is version 3 of Seatbelt's language, and `sandbox-exec` reads each rule of yours
as version 3. It stops at a word that only version 1 knows. The sandbox then does not start,
and the refusal shows the word. These are the words that we found, each with what to write
in its place:

| version 1 | version 3 |
|---|---|
| `ipc-posix-shm` | `ipc-posix-shm*` |
| `ipc-posix-sem` | `ipc-posix-sem*` |
| `iokit-open` | `iokit-open-user-client` |
| `file-unlink` | `file-write-unlink` |
| `file-issue-extension*` | `file-issue-extension` |
| `(local unix-socket (subpath "/p"))` | `(subpath "/p")` |
| `(remote unix-socket (subpath "/p"))` | `(subpath "/p")` |
| `ipc-posix-shm-read-metadata` | nothing: the word allowed no operation |
| `mach-per-user-lookup` | nothing: the word allowed no operation |

Each form in the right column also compiles in version 1.

Version 3 refuses more than version 1 did. A profile allows by name what each process needs
(`SeatbeltProfile.essentials` gives each line and its reason). A sandbox had these
operations under version 1, and no profile allows them now, because no workload that we
measured needs one: `darwin-notification-post`, `fs-quota*`, `fs-snapshot-mount`,
`iokit-get-properties`, `iokit-open-service`, `mach-bootstrap`, `mach-cross-domain-lookup`,
`necp-client-open`, `nvram*`, `socket-ioctl`, `system-memorystatus-control` and
`system-necp-client-action`. A profile also allows a call to a policy of the kernel
(`system-mac-syscall`) for three policies only: `AMFI`, `Sandbox` and `Quarantine`. When a
tool needs one of these, the system log names the operation that the kernel refused
(`log stream --predicate 'sender == "Sandbox"'`), and a rule of yours can allow it, for
example `(allow iokit-get-properties)`.

### The versions of macOS

We measured a profile on macOS 26.5.2 only. Nobody measured macOS 13, 14 or 15, where
`(deny default)` can leave a different set of operations open. Each word that version 3
added to a profile is in Apple's own profiles of macOS 12, or stands behind a guard that
leaves it out where macOS does not know it (`SeatbeltProfile.head`). When `sandbox-exec`
cannot read a profile, the sandbox does not start, and its refusal ends with the words of
`sandbox-exec`: `seatbelt sandbox failed: the supervisor of this sandbox ended with code 65
before it was ready. It said: sandbox-exec: ...`.

### Under another backend

Only a sandbox under the `seatbelt` backend takes a rule. Each other confining backend
withholds it. A sandbox that `uses:` the resource then refuses to start, and a sandbox that
`wants:` it starts without the rule. So do not list such a resource under `always:` on a host
that also runs sandboxes under `srt` or `docker`. A rule with a word that Seatbelt does not
know stops the start of its sandbox, and the refusal shows what `sandbox-exec` said. A rule
that lets a signal out of the sandbox (`(allow signal)`) also stops the start: the stop of
such a sandbox would end processes of the host.
