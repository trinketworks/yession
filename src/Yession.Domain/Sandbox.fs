namespace Yession.Domain.Sandboxes

open Yession.Domain

/// The sandbox seam: one confined place a session runs processes. A session owns two
/// sibling sandboxes — the AgentSandbox hosting the agent CLI and the WorkSandbox
/// hosting agent-issued commands — both spawned by the Session and dying with
/// it. The Manager holds no environment authority; it keeps custody of secrets, which
/// cross to a session only at sandbox spawn (resolve-at-spawn, over the authenticated
/// control channel).

/// Which engine confines a sandbox's processes. Chosen once, at session boot, from
/// configuration — so an invalid choice fails the session loudly at start, never
/// silently mid-turn.
type SandboxBackend =
    /// Explicitly unsandboxed: plain child processes of the Session. No longer
    /// the default — it has to be asked for, and it is honest about what it is: the env
    /// allowlist still holds, the filesystem and the network do not.
    | HostBackend
    /// OS-level confinement via `@anthropic-ai/sandbox-runtime` (bubblewrap on Linux,
    /// Seatbelt on macOS): wrapped spawn, millisecond start, enforced egress filtering.
    | SrtBackend
    /// macOS's Seatbelt, under a profile this codebase writes (`SeatbeltProfile`): a spawn
    /// through `sandbox-exec`, millisecond start. Egress is still filtered by
    /// `@anthropic-ai/sandbox-runtime`'s proxy, and the profile names that proxy's port as
    /// the only route out. A Mac's backend: no other platform has a Seatbelt.
    | SeatbeltBackend
    /// A full isolated userland in a Docker container. Not the sub-second path; a
    /// hardened runtime (gVisor/Kata) is daemon configuration, invisible here.
    | DockerBackend

module SandboxBackend =

    /// Parse a configured backend name. Fail closed: anything unrecognised is a loud
    /// `Error` — a typo must never silently drop isolation.
    let parse (raw: string) : Result<SandboxBackend, string> =
        match raw.Trim().ToLowerInvariant () with
        | "host" -> Ok HostBackend
        | "srt" -> Ok SrtBackend
        | "seatbelt" -> Ok SeatbeltBackend
        | "docker" -> Ok DockerBackend
        | other -> Error (sprintf "unknown sandbox backend '%s'. Expected host, srt, seatbelt or docker" other)

    let describe (backend: SandboxBackend) : string =
        match backend with
        | HostBackend -> "host"
        | SrtBackend -> "srt"
        | SeatbeltBackend -> "seatbelt"
        | DockerBackend -> "docker"

    /// Parse the AgentSandbox backend: the agent CLI runs on host or under srt. Docker
    /// is BY DESIGN not an agent backend — a container per session boot is the
    /// opposite of the sub-second start the agent needs; the WorkSandbox keeps it.
    ///
    /// Seatbelt is not one either, and that is a matter of what has been measured: the
    /// agent CLI has run under srt's profile and never under this codebase's own.
    let parseAgent (raw: string) : Result<SandboxBackend, string> =
        parse raw
        |> Result.bind (fun backend ->
            match backend with
            | DockerBackend -> Error "docker is a backend for the work sandbox only. The agent sandbox is host or srt"
            | SeatbeltBackend -> Error "seatbelt is a backend for the work sandbox only. The agent sandbox is host or srt"
            | HostBackend
            | SrtBackend -> Ok backend)

    /// The git sandbox's backend, from `YESSION_SESSION_GIT_BACKEND` as read (`None` = unset).
    /// The git sandbox runs the session's own git verbs: clone, fetch, switch, status, log and
    /// diff. They read and write checkouts that every work sandbox can also write, so the
    /// default is srt: a planted `filter.<driver>.smudge` then runs with the git sandbox's
    /// reach, not the operator's. `host` is the operator's explicit choice. Docker is not a
    /// git backend, for the agent sandbox's reason: a container per session boot.
    let parseGit (raw: string option) : Result<SandboxBackend, string> =
        match raw |> Option.map (fun r -> r.Trim ()) with
        | None | Some "" -> Ok SrtBackend
        | Some value ->
            parse value
            |> Result.bind (fun backend ->
                match backend with
                | DockerBackend -> Error "docker is a backend for the work sandbox only. The git sandbox is host or srt"
                // The clone needs srt's whole-filesystem exemption (`FilesystemConfinement`)
                // or a profile with no refusal it cannot outrank. Seatbelt's has none, and
                // the git verbs have not been run under it.
                | SeatbeltBackend -> Error "seatbelt is a backend for the work sandbox only. The git sandbox is host or srt"
                | HostBackend
                | SrtBackend -> Ok backend)

    /// The backend a REPO's sandbox runs under when it declares the host's own userland
    /// (`host:`), from `YESSION_SESSION_REPO_BACKEND` as read (`None` = unset).
    ///
    /// Unset is none, and none refuses such a sandbox: running a repository's commands on
    /// this host and not in a container is the operator's to allow, by naming what confines
    /// them. `host` confines nothing, so it is not a name for that. Docker is not one
    /// either: it runs a repo's containers already, and a host body has no image to give it.
    let parseRepo (raw: string option) : Result<SandboxBackend option, string> =
        match raw |> Option.map (fun r -> r.Trim ()) with
        | None | Some "" -> Ok None
        | Some value ->
            parse value
            |> Result.bind (fun backend ->
                match backend with
                | SrtBackend
                | SeatbeltBackend -> Ok (Some backend)
                | HostBackend ->
                    Error "host confines nothing. It would run a repository's commands as you. A repo's host sandbox is seatbelt or srt"
                | DockerBackend ->
                    Error "docker runs a repo's `container:` sandboxes already. A repo's host sandbox is seatbelt or srt")

/// Whether a sandbox confines the FILESYSTEM at all. Egress, env and process
/// confinement are unaffected either way — this is only about paths.
///
/// `Unconfined` exists for one caller: the repo clone. srt refuses writes to
/// `.git/hooks`, `.git/config`, `.vscode`, `.idea`, `.claude/commands|agents`,
/// `.mcp.json`, `.gitmodules` and the shell rc names WHEREVER they appear, and no
/// allow-path outranks that refusal — so a checkout containing any of them cannot be
/// written by a confined process. The refusal is a set of patterns on macOS and a scan
/// of what already exists on Linux, which is why the same clone succeeds there; we take
/// the weaker state on BOTH rather than run a path in production that no CI here
/// exercises.
///
/// What the clone writes, the session never reads back as a file: a repository's files reach
/// it only through git's object store (technical-design §5, rule 20). So the exemption widens
/// what the one `git clone` process can touch, and nothing about what the work tree it
/// leaves can make the session open.
///
/// UNDO when srt can exempt a SUBTREE from those refusals (or macOS adopts the Linux
/// scan, which exempts a not-yet-existing checkout by construction): then the clone takes
/// the ordinary confined policy and this case has no callers left — delete it, rather
/// than leave an unused way to turn the filesystem off.
type FilesystemConfinement =
    | Confined
    | Unconfined

/// Everything a sandbox needs to know at creation. `Env` is the sandbox's WHOLE base
/// environment — backends pass it verbatim and must never merge the parent process's
/// env over or under it (that merge is exactly the credential leak this seam removes).
type SandboxPolicy =
    { /// Paths the sandbox may read (confining backends only; host ignores them).
      ReadPaths : string list
      /// Paths the sandbox may write.
      WritePaths : string list
      /// Domains the sandbox may reach. None = unrestricted; Some [] = no egress.
      AllowedDomains : string list option
      /// Every place this host could not give exactly what the resource named.
      ///
      /// On the policy because it has two readers and they must not disagree: a BACKEND reads
      /// it to do the coarser thing it said it would do (srt allows every unix socket when it
      /// could not scope one), and the session reads it to tell whoever is working here what
      /// they actually hold. A degradation the backend acts on and nobody is told about is
      /// the fault this exists to remove; one reported and not acted on is a lie the other
      /// way.
      ///
      /// Empty on a host that can express the whole selection, which is the common case and
      /// says nothing rather than saying "no degradations".
      Realisation : (ResourceLeaf * LeafRealisation) list
      /// Unix sockets the sandbox may CONNECT to.
      ///
      /// Its own axis, because connecting to a socket is its own permission and the file
      /// halves do not add up to it: macOS needs `network-outbound` on the path, which is
      /// granted separately from reading or writing the node. Measured — a sandbox holding
      /// the nix daemon socket readable and writable, with `test -S` passing, still could
      /// not talk to it: "could not connect to any lix socket".
      Sockets : string list
      /// The granted mounts VERBATIM — from, at, mode — beside the flattened path lists
      /// rather than instead of them, because the two backend families consume different
      /// questions from one grant: the confining host family closes path SETS over the
      /// host's own spellings, while a container backend materialises each mount at its
      /// declared target. Both fields are filled from the same leaves in one place
      /// (`Sandboxes.policyFor`), which is what keeps them one fact.
      Binds : ResourceMount list
      /// Granted named volumes, as (volume, target, mode). Only a container backend can hold
      /// one — everywhere else the leaf is withheld before a policy exists — so a backend
      /// that ignores this field is a backend that never receives it filled. The mode is
      /// `Read` or `Write`, never `Overlay` (the profile refuses one on a volume).
      Volumes : (string * string * ResourceMountMode) list
      /// Granted Seatbelt rules, each as the operator wrote it. Only the seatbelt backend
      /// takes one. Every other backend has the leaf withheld before a policy exists, as
      /// for `Volumes`.
      SeatbeltRules : SeatbeltAllow list
      /// Granted devices of the host, each passed in at its own path. Only a container
      /// backend passes one through. Every other backend has the leaf withheld before a
      /// policy exists, as for `Volumes`.
      Devices : string list
      /// Granted capabilities of the Linux kernel, added to the ones the backend always
      /// gives. Only a container backend adds one. Every other backend has the leaf withheld
      /// before a policy exists, as for `Volumes`.
      LinuxCapabilities : LinuxCapability list
      Env : Map<string, string>
      /// Where this sandbox stands: an ABSOLUTE directory, and the two things that
      /// depend on it are why it has to be.
      ///
      /// It is the directory a spawn naming none runs in, and it is the root every
      /// spawn that DOES name one is resolved against (`SandboxPath.resolvedFrom`, in
      /// each backend). A relative value breaks both — the backend creates it against
      /// its own process's cwd rather than the session's, and every per-spawn
      /// resolution stays relative on top of it.
      ///
      /// So the outside vocabulary stops at `policyFor`, which holds the root to
      /// resolve against. Nothing downstream re-resolves this, and nothing should.
      WorkingDirectory : string option
      /// Whether the paths above are enforced at all. `Confined` everywhere except the
      /// clone sandbox — see `FilesystemConfinement`.
      Filesystem : FilesystemConfinement
      /// Variables composed over what lies beneath them (`EnvTemplate`), left for the
      /// backend: only it knows what lies beneath — for a container, the image's own `ENV`,
      /// which exists only once the image has been pulled or built. `Env` holds no value
      /// that a template here composed. It can hold the baseline's value or a granted value
      /// for the same name, and that value lies beneath the template.
      Derived : Map<string, EnvTemplate> }

/// Whether a process runs behind the sandbox's declared entrypoint, or bare.
///
/// Compose's line, adopted as the rule: `entrypoint` governs the container's own process
/// and `docker exec` bypasses it. Here the entrypoint is what a repo puts in front of WORK
/// — a devshell that assembles the toolchain — and the two kinds of process a session
/// starts fall on the two sides of that line. What a person or agent runs (a terminal's
/// shell, a block, `setup:`) is work and runs behind it; what the session runs to keep
/// house (the start-up checks, `git` by path, a `test -d` for a profile) needs no
/// toolchain and must not pay for one, and runs bare. Work also raises its own OOM score
/// above the container's (`OomScoreAdj`), so a kill for memory takes work, not the
/// processes that keep the container up. Carried on the exec rather than decided by the
/// backend, because the exec is the only thing that knows which it is.
///
/// One more process runs bare: the command that a sandbox on the host declares to make
/// itself ready (`SandboxRuntime.preparation`). It is a repository's code and not the
/// session's housekeeping. It runs bare because the entrypoint can be a tool that it
/// installs.
type ProcessEntry =
    /// Behind the entrypoint when one is declared; bare when none is.
    | Entrypoint
    /// Bare, whatever is declared.
    | Direct

/// One process to run inside a sandbox. `Env` is merged over the sandbox's policy env
/// (the request wins); there is no timeout here — callers race `Exited` and `Kill`.
type SandboxExec =
    { Executable : string
      Arguments : string list
      Env : Map<string, string>
      /// Where the process runs, in the vocabulary everything outside the sandbox speaks
      /// (`SandboxPath`): relative to where the sandbox puts a process, or absolute. The
      /// BACKEND resolves it — see `SandboxPath.resolvedFrom` — because the sandbox is the
      /// only thing that knows its own root. `None` = wherever the policy puts it.
      WorkingDirectory : string option
      /// Behind the sandbox's entrypoint, or bare — see `ProcessEntry`.
      Via : ProcessEntry }

/// One shell, as a terminal opens it: what to run, how to hand it a command line, how to
/// run it interactively, and which instrumentation it speaks.
///
/// Composed by whoever knows the shell — the session's default for the host and srt
/// backends, and a container backend for what it found on the far side of the
/// entrypoint (`Sandbox.Shell`). The DIALECT is the part that has to be right: it names
/// the marks a terminal types in (`Marks.rcFor`), and a wrong one is a terminal that
/// waits for a prompt mark that never comes.
type TerminalShell =
    { Executable : string
      /// Arguments before the command line itself.
      Arguments : string list
      /// Which instrumentation dialect this shell speaks — the key `Marks.rcFor` is
      /// asked for. A name we do not know means no instrumentation, and therefore a
      /// terminal that keeps the per-block path.
      Name : string
      /// How to launch this shell INTERACTIVELY, with its own startup files suppressed
      /// so ours is the only instrumentation in play.
      InteractiveArguments : string list }

module TerminalShell =

    /// The dialects a shell can be asked for, most capable first — the order a container
    /// backend prefers when the repo left the choice to it. bash has a preexec hook
    /// emulated with a DEBUG trap and is the best instrumented; zsh has real hooks; a
    /// POSIX `sh` has neither, and rides its marks in the prompt.
    let dialects = [ "bash"; "zsh"; "sh" ]

    /// The shell for a dialect, at `executable` — how a backend turns what it found on a
    /// container's PATH into a shell a terminal can open. `None` for a name that is not a
    /// dialect.
    let forDialect (dialect: string) (executable: string) : TerminalShell option =
        match dialect with
        | "bash" ->
            Some
                { Executable = executable
                  Arguments = [ "-c" ]
                  Name = "bash"
                  InteractiveArguments = [ "--noprofile"; "--norc"; "-i" ] }
        | "zsh" ->
            Some
                { Executable = executable
                  Arguments = [ "-c" ]
                  Name = "zsh"
                  // `-f`: no rc files, so ours is the only instrumentation in play.
                  InteractiveArguments = [ "-f"; "-i" ] }
        | "sh" ->
            Some
                { Executable = executable
                  Arguments = [ "-c" ]
                  Name = "sh"
                  InteractiveArguments = [ "-i" ] }
        | _ -> None

    /// The host's `/bin/sh` — what a terminal opens where no backend said otherwise. `sh`
    /// on purpose: it is the one shell every host has at that path, and the probe decides
    /// by observation whether what is there marks its prompt.
    let posix : TerminalShell =
        { Executable = "/bin/sh"
          Arguments = [ "-c" ]
          Name = "sh"
          InteractiveArguments = [ "-i" ] }

    /// The host's bash — what the pty cases open to exercise the bash dialect.
    let bash : TerminalShell =
        { Executable = "/bin/bash"
          Arguments = [ "-c" ]
          Name = "bash"
          InteractiveArguments = [ "--noprofile"; "--norc"; "-i" ] }

    /// The zsh on PATH — what the pty cases open to exercise the zsh dialect. On PATH
    /// rather than at a path because no host puts one at `/bin/zsh` the way every host
    /// puts `sh` and most put bash; the dev shell (devenv.nix) provides it.
    let zsh : TerminalShell =
        { Executable = "zsh"
          Arguments = [ "-c" ]
          Name = "zsh"
          InteractiveArguments = [ "-f"; "-i" ] }

/// A path the agent gave, resolved (`SandboxPath.leadingVariable`), as it may stand in a
/// program's argv: it starts with `/` or `.`, so no program reads it as anything but a path.
///
/// The rule reads the FIRST character only, because that is all a program reads. `find`
/// takes a first argument that starts with `-`, `!` or `(` as the start of its expression,
/// so `find "-delete" …` deletes where it stands, and `--` is no cure there: BSD `find`
/// reads the argument after it as an expression still. `cd` takes `-` for `$OLDPWD`, and
/// `cat` takes `-` for stdin. A path that starts with `/` or `.` is a path to all three,
/// on GNU and on BSD alike, wherever it stands in the argv. A denylist of the characters
/// each program reads would have to know every program; `./` in front is true of all.
type PathOperand = private PathOperand of operand: string * given: string

module PathOperand =

    /// The one way to make one, and total. A path that already starts with `/` or `.`
    /// (`.`, `..`, `.git`, `/tmp/x`) stands as given, and any other gets `./` in front —
    /// `src` is `./src` and `-delete` is `./-delete`, the same file to every program.
    let ofPath (path: string) : PathOperand =
        if path.StartsWith "/" || path.StartsWith "." then PathOperand (path, path) else PathOperand ("./" + path, path)

    /// The path as it goes into an argv.
    let value (PathOperand (operand, _)) : string = operand

    /// The path as the agent gave it: what an answer that echoes a path names, so that
    /// `find` under `src` answers `src/x`, not a `./src/x` nobody wrote.
    let given (PathOperand (_, given)) : string = given

/// One positional parameter of a script the session runs in a sandbox (`sh -c script sh
/// args…`). The agent's strings reach a program only through here, and only as operands
/// (docs/technical-design.md §5).
[<RequireQualifiedAccess>]
type ScriptArg =
    /// A path, as a `PathOperand`: it starts with `/` or `.`, so it stands anywhere.
    | Path of PathOperand
    /// A pattern, a glob, a variable name, or the script's own literal. It must stand after
    /// `--` or as an option's own argument in the script (`-e "$1"`, `--include=…`,
    /// `-name "$1"`), where a leading `-` is data. Nothing here can check that; the review
    /// of each script that takes one does.
    | Word of string

module ScriptArg =

    /// The argv element.
    let render (arg: ScriptArg) : string =
        match arg with
        | ScriptArg.Path path -> PathOperand.value path
        | ScriptArg.Word word -> word

/// How a sandboxed process ended.
type SandboxRun =
    /// The process ran and exited with this code (-1 when the OS reported none).
    | SandboxExited of code: int
    /// The process was ended by a signal, named as the OS names it (`SIGINT`), by a backend
    /// that was told which. Not `SandboxExited -1`: a signal is the answer to "why did this
    /// end", and the one a person needs when it ended something they did not mean to end —
    /// a ^C that reached the wrong process closed terminals as "exited with code -1", which
    /// pointed at nothing.
    | SandboxSignalled of signal: string
    /// The process could not run, or its streams failed, for this reason.
    | SandboxRunFailed of reason: string
    /// The kernel's OOM killer ended the process, which a shell or docker reports as exit
    /// 137, and the sandbox's own memory counters say why (`MemoryWatch`). Only a backend
    /// whose processes share a memory cgroup of their own can tell; every other one
    /// reports the same death as `SandboxExited 137`.
    | SandboxKilledForMemory of kill: MemoryKill

/// A live sandboxed process. Stdin is piped from day one — the agent CLI's stdio
/// transport and interactive work both ride this same handle.
type SandboxProcessHandle =
    { WriteStdin : string -> unit
      CloseStdin : unit -> unit
      /// Best-effort immediate termination of the process (and its tree, where the
      /// backend can).
      Kill : unit -> unit
      /// Resolves exactly once, when the process ends.
      Exited : Async<SandboxRun> }

/// Start one process: what to run, and where each chunk of its output goes.
type SandboxSpawn = SandboxExec -> (OutputStream * string -> unit) -> Async<Result<SandboxProcessHandle, string>>

/// A live sandboxed process whose three streams carry bytes.
///
/// `SandboxProcessHandle` carries text: a backend decodes each output as UTF-8, and encodes
/// each input as UTF-8. That changes the bytes of a protocol that is not text. This handle
/// changes no byte, in each direction.
///
/// The field names are not those of `SandboxProcessHandle`, so that a record expression
/// names one of the two types.
type SandboxByteHandle =
    { /// Bytes for the input of the process. The call does not wait, and a backend holds
      /// in memory what the process did not read yet.
      WriteBytes : byte [] -> unit
      /// No more input comes.
      CloseInput : unit -> unit
      /// End the process now, as `SandboxProcessHandle.Kill` does.
      Kill : unit -> unit
      /// Resolves one time, when the process ends.
      Exited : Async<SandboxRun> }

/// Start one process whose streams carry bytes: what to run, and where each chunk of its
/// output goes. A chunk is the bytes of one read. A chunk can end in the middle of a
/// character.
type SandboxSpawnBytes = SandboxExec -> (OutputStream * byte [] -> unit) -> Async<Result<SandboxByteHandle, string>>

/// Telling a process the kernel killed for memory from one killed for any other reason.
///
/// Both end in SIGKILL, exit 137. What tells them apart is the memory cgroup the sandbox's
/// processes share: its counters (`MemoryEvents`) read before the process started and after
/// it ended. So the watch belongs to the backend that has that cgroup, around its own spawn,
/// and every process it starts is watched: a git clone the kernel killed is as worth
/// explaining as a build.
[<RequireQualifiedAccess>]
module MemoryWatch =

    /// How long a read of the counters may take before the process's ending is answered
    /// without it. A read is one exec, and a container under memory pressure is exactly
    /// when one is slow. A late read only loses the cause; it must never hold an ending.
    let window = System.TimeSpan.FromSeconds 5.0

    /// Start every one of `works` now, and answer whichever finishes first, however many
    /// times it is awaited. An `Async` is cold: awaited twice, it runs twice, and an ending
    /// that is read twice must not read the counters twice.
    let private first (works: Async<'T> list) : Async<'T> =
        let mutable answer : 'T option = None
        let mutable waiting : ('T -> unit) list = []
        let settle (value: 'T) =
            if answer.IsNone then
                answer <- Some value
                let held = waiting
                waiting <- []
                held |> List.iter (fun resume -> resume value)
        for work in works do
            Async.StartImmediate (
                async {
                    let! value = work
                    settle value
                })
        Async.FromContinuations (fun (cont, _, _) ->
            match answer with
            | Some value -> cont value
            | None -> waiting <- cont :: waiting)

    /// Start `work` now, and answer what it answered, or that it was late, at most
    /// `window` later.
    let private within (clock: Clock) (work: Async<Result<MemoryEvents, string>>) : Async<Result<MemoryEvents, string>> =
        first
            [ work
              async {
                  do! clock.After window
                  return Error (sprintf "no answer within %.0fs" window.TotalSeconds)
              } ]

    /// How a process ended, given the counters read around it. Only exit 137 changes, and
    /// only when both readings show an OOM kill in the window. `Error` is an exit 137 whose
    /// readings were missing, with why: a missing reading loses the cause and never
    /// invents one, and the backend says which reading went missing.
    let ended
        (before: Result<MemoryEvents, string>)
        (after: Result<MemoryEvents, string>)
        (run: SandboxRun)
        : Result<SandboxRun, string> =
        match run, before, after with
        | SandboxExited code, Ok before, Ok after when code = CommandResult.sigkillExit ->
            match MemoryEvents.killed before after with
            | Some kill -> Ok (SandboxKilledForMemory kill)
            | None -> Ok run
        | SandboxExited code, Error reason, _ when code = CommandResult.sigkillExit ->
            Error (sprintf "exit %d. The counters before it could not be read: %s" code reason)
        | SandboxExited code, _, Error reason when code = CommandResult.sigkillExit ->
            Error (sprintf "exit %d. The counters after it could not be read: %s" code reason)
        | _ -> Ok run

    /// `spawn`, with every process it starts watched. The first read starts before the
    /// process does and is not waited for, so it adds no time to a spawn. The second
    /// happens only after an exit 137. `unread` hears why an exit 137 could not be told.
    let watched
        (clock: Clock)
        (read: unit -> Async<Result<MemoryEvents, string>>)
        (unread: string -> unit)
        (spawn: SandboxSpawn)
        : SandboxSpawn =
        fun exec onChunk ->
            async {
                let before = within clock (read ())
                match! spawn exec onChunk with
                | Error reason -> return Error reason
                | Ok handle ->
                    let exited =
                        async {
                            match! handle.Exited with
                            | SandboxExited code as run when code = CommandResult.sigkillExit ->
                                let! before = before
                                let! after = within clock (read ())
                                match ended before after run with
                                | Ok told -> return told
                                | Error reason ->
                                    unread reason
                                    return run
                            | run -> return run
                        }
                    return Ok { handle with Exited = first [ exited ] }
            }

/// A live process on a PSEUDO-TERMINAL (Plan 13, stage 2c).
///
/// Distinct from `SandboxProcessHandle` because a pty is not a pipe, and the difference is
/// not cosmetic: a pty has a line discipline, a size, and a controlling terminal, so a
/// program can ask whether it is interactive, redraw on `SIGWINCH`, and take the alternate
/// screen. Over pipes most full-screen programs refuse or degrade — which is why a terminal
/// that wants to run `vim` needs this shape and not the other one.
///
/// There is no stdout/stderr split, and that is a property of ptys rather than an omission:
/// both streams share one terminal device, which is what a tty IS. The piped handle keeps
/// the distinction because it genuinely has it.
type PtyHandle =
    { /// Raw bytes to the pty master — a command line, a keystroke, a control character.
      Write : string -> unit
      /// Tell the pty its new size, which is what raises `SIGWINCH` in the foreground
      /// program. A terminal whose program never learns its size is the one that redraws
      /// wrongly.
      Resize : int -> int -> unit
      Kill : unit -> unit
      /// Resolves exactly once, when the process ends.
      Exited : Async<SandboxRun> }

/// A piece of yession's own work inside a sandbox, such as a read of a file or a start-up
/// check. It runs in one of two forms: as a script for a shell, or as a verb of yession's
/// own job program (`SandboxJobs` in the host, run by its entry `SandboxJob.js`).
///
/// The job program is for a sandbox on the host. Such a sandbox has on PATH only what an
/// operator grants, and yession needs no grant for its own work: the interpreter and the
/// job program are files that each such sandbox can read and run by their paths
/// (`Sandbox.Jobs`). So the work uses no `cat`, `mkdir` or `find` of the host, and none of
/// the shims of the developer tools of Apple. The script is for a container. A container
/// has the shell and the tools of its image, and its image has no program of yession.
///
/// The two forms do the same work and answer in the same way: the same exit codes, the
/// same text on stdout, and an error on stderr in the form `<path>: <reason>`. A caller
/// reads one answer and does not know which form ran.
type SandboxJob =
    { /// The job as a `/bin/sh` script. Its arguments are `$1`, `$2` and so on.
      Script : string
      /// The job as a verb of the job program.
      Verb : JobVerb
      /// The arguments, as the argv elements that the two forms receive.
      Arguments : string list }

/// The verbs of yession's job program, one for each job. The program reads its first
/// argument as one of them (`JobVerb.parse`).
and [<RequireQualifiedAccess>] JobVerb =
    | Read
    | ReadBase64
    | Write
    | Variable
    | Search
    | Find
    | Weigh
    | Copy
    | Check

/// How a sandbox on the host runs yession's job program: the interpreter, and the entry of
/// the program, each by its absolute path.
type JobRunner = { Interpreter : string; Entry : string }

[<RequireQualifiedAccess>]
module JobVerb =

    let all =
        [ JobVerb.Read; JobVerb.ReadBase64; JobVerb.Write; JobVerb.Variable; JobVerb.Search
          JobVerb.Find; JobVerb.Weigh; JobVerb.Copy; JobVerb.Check ]

    /// The verb as the argument that names it.
    let word (verb: JobVerb) : string =
        match verb with
        | JobVerb.Read -> "read"
        | JobVerb.ReadBase64 -> "read-base64"
        | JobVerb.Write -> "write"
        | JobVerb.Variable -> "variable"
        | JobVerb.Search -> "search"
        | JobVerb.Find -> "find"
        | JobVerb.Weigh -> "weigh"
        | JobVerb.Copy -> "copy"
        | JobVerb.Check -> "check"

    /// The verb that an argument names, if it names one.
    let parse (text: string) : JobVerb option = all |> List.tryFind (fun verb -> word verb = text)

[<RequireQualifiedAccess>]
module SandboxJob =

    /// The process that runs `job` in a sandbox, bare (`Direct`): the job program under
    /// `jobs` when the sandbox has one, and the script under `shell` when it has none.
    ///
    /// `NODE_OPTIONS` is empty, so a value of the sandbox (a repo can set it) adds no module
    /// and no flag to yession's own program.
    let exec (jobs: JobRunner option) (shell: TerminalShell) (workingDirectory: string option) (job: SandboxJob) : SandboxExec =
        match jobs with
        | Some runner ->
            { Executable = runner.Interpreter
              Arguments = [ runner.Entry; JobVerb.word job.Verb ] @ job.Arguments
              Env = Map.ofList [ "NODE_OPTIONS", "" ]
              WorkingDirectory = workingDirectory
              Via = Direct }
        | None ->
            { Executable = shell.Executable
              Arguments = shell.Arguments @ [ job.Script; "sh" ] @ job.Arguments
              Env = Map.empty
              WorkingDirectory = workingDirectory
              Via = Direct }

/// What a start-up check asks of one path.
[<RequireQualifiedAccess>]
type SandboxAsk =
    /// A write to the path succeeds: a file made in it and taken away again for a
    /// directory or a path that does not exist yet, an append for a file, and only that it
    /// exists for anything else (a socket, a device).
    | Writable of path: string
    /// The path can be read.
    | Readable of path: string

/// One thing that has to be true before a sandbox is worth handing to anybody.
///
/// `Asks` says nothing: it holds or it does not. What a person reads is `What` and
/// `Because`, which is why they are here rather than inferred from a failing command's
/// stderr — the faults this catches produce no stderr worth reading, and several produce
/// none at all.
type SandboxCheck =
    { /// What is being asserted, in the words of whoever has to fix it.
      What : string
      /// What the check asks the sandbox. `SandboxVerification` writes it as a script.
      Asks : SandboxAsk
      /// What stops working when it does not.
      Because : string }

/// What must hold before a sandbox is declared started.
///
/// Every fault this catches was MEASURED as a silent one. A sandbox granted
/// `/etc/ssl/cert.pem` on macOS is denied it, because `/etc` is a symlink and the grant
/// canonicalises past it; a sandbox whose `TMPDIR` is srt's default cannot write it, for the
/// same reason; a sandbox that inherits the operator's `HOME` cannot write a byte of it.
/// None of the three says anything at the point it is wrong. The first two now cannot happen
/// — they are refused where the path is written — and this is what catches the NEXT one: a
/// different cause arriving at the same place, turned into a sentence instead of a tool
/// failing strangely an hour later.
///
/// Ordered most-upstream first, and only the FIRST failure is reported, because the rest are
/// usually its consequences. A HOME that cannot be written makes half the list fail, and a
/// report naming all of them buries the one that explains the others.
module SandboxVerification =

    /// Shell-quote for `/bin/sh`. Paths here come from an operator's file and a repo's
    /// selection, so they are not trusted to be free of spaces — or of quotes.
    let private quoted (value: string) : string =
        "'" + value.Replace ("'", "'\''") + "'"

    /// The checks for this policy, in the order they should run.
    ///
    /// Pure, and that is the point: WHICH checks a policy deserves is decided here, where a
    /// test can read the list without a sandbox to run it in.
    ///
    /// Deliberately not checked: whether an endpoint answers. That is seconds per host, and
    /// it turns a registry having a bad minute into a sandbox that refuses to start — a check
    /// that fails when the thing checked is fine is worse than no check at all.
    let plan (policy: SandboxPolicy) : SandboxCheck list =
        match policy.Filesystem with
        // Nothing to verify where nothing is enforced. A check that always passes reads as
        // coverage and is not.
        | Unconfined -> []
        | Confined ->
            let home = policy.Env |> Map.tryFind "HOME"
            let tmp = policy.Env |> Map.tryFind "TMPDIR"
            // A place that cannot be written is reported as the FIRST thing wrong with it,
            // so `HOME` and `TMPDIR` lead: every toolchain keeps state in one or the other,
            // and a failure in either makes everything after it fail too.
            // `touch` and `>>` rather than `test -w`: on a Seatbelt host `test -w` consults
            // the file MODE, which is the operator's and says yes, while the write itself is
            // refused by the sandbox profile. The question is whether a write SUCCEEDS, so
            // the probe writes.
            //
            // Three shapes, because a write path is not always a directory and the wrong
            // probe is a false alarm — measured: a granted nix daemon socket is a write path
            // (a socket is read AND written by anything that talks to it), and asking
            // whether a file could be created inside it refused a sandbox that was fine.
            //
            // The third arm is a known LIMIT, not a check: for a socket or a device, "can
            // this be written" is "can this be connected to", which cannot be asked without
            // doing it. Existence is all this can honestly assert there, and a socket whose
            // far end is gone will pass. Said out loud rather than left to be discovered.
            let writable (what: string) (path: string) (because: string) =
                // Phrased as the FAILURE, because that is the only state this is ever
                // read in. A claim rendered in the affirmative and then reported as a
                // refusal reads, at a glance, as the opposite of what happened.
                { What = sprintf "%s (%s) is not usable as granted" what path
                  Asks = SandboxAsk.Writable path
                  Because = because }
            let readable (path: string) =
                { What = sprintf "%s cannot be read" path
                  Asks = SandboxAsk.Readable path
                  Because = "It was granted to this sandbox. A grant that is not held is the fault this check exists for." }
            [ match home with
              | Some path ->
                  yield writable "the sandbox's home" path
                            "Every toolchain keeps state under $HOME. A tool given a home it cannot touch fails where a tool given none would have fallen back."
              | None -> ()
              match tmp with
              | Some path ->
                  yield writable "the sandbox's temporary directory" path
                            "Anything that writes a temporary file writes here. Examples are a compiler, an archive tool and a package manager."
              | None -> ()
              for path in policy.WritePaths do
                  yield writable "a granted path" path
                            "It was granted writable. A grant that is not held is the fault this check exists for."
              // Read paths after the writable ones, because everything writable is also
              // readable and a read that fails on a path that could not be written says the
              // less useful half of the same thing.
              for path in policy.ReadPaths do
                  if not (List.contains path policy.WritePaths) then yield readable path ]

    /// One check as a `/bin/sh` expression that exits 0 when it holds.
    ///
    /// `touch` and `>>` rather than `test -w`: on a Seatbelt host `test -w` consults the
    /// file MODE, which is the operator's and says yes, while the write itself is refused
    /// by the sandbox profile. The question is whether a write SUCCEEDS, so the probe
    /// writes.
    let private probe (ask: SandboxAsk) : string =
        match ask with
        | SandboxAsk.Writable path ->
            sprintf
                "d=%s; if [ -d \"$d\" ] || [ ! -e \"$d\" ]; then mkdir -p \"$d\" && touch \"$d/.yession-check\" && rm -f \"$d/.yession-check\"; elif [ -f \"$d\" ]; then : >> \"$d\"; else test -e \"$d\"; fi"
                (quoted path)
        | SandboxAsk.Readable path -> sprintf "test -r %s" (quoted path)

    /// The checks as the arguments of the job program (`JobVerb.Check`): a letter for the
    /// ask, then the path. The program asks what `probe` asks, with the same three shapes of
    /// a writable path.
    let private asked (ask: SandboxAsk) : string list =
        match ask with
        | SandboxAsk.Writable path -> [ "w"; path ]
        | SandboxAsk.Readable path -> [ "r"; path ]

    /// One job that runs the whole list and names the first thing that failed.
    ///
    /// ONE spawn, not one per check. A wrapped spawn costs tens of milliseconds and this runs
    /// on the path to every sandbox start, so a list of twenty checks is the difference
    /// between a rounding error and something a person notices.
    ///
    /// Exits 0 when everything holds; otherwise prints the index of the first failure and
    /// exits non-zero, which is the only thing the caller has to parse.
    let job (checks: SandboxCheck list) : SandboxJob =
        { Script =
            checks
            |> List.mapi (fun index check ->
                sprintf "if ! { %s; } >/dev/null 2>&1; then echo %d; exit 1; fi" (probe check.Asks) index)
            |> String.concat "\n"
          Verb = JobVerb.Check
          Arguments = checks |> List.collect (fun check -> asked check.Asks) }

    /// Whether the probe's output NAMES one of the checks — the difference between a
    /// verdict (a check ran and failed) and noise (the shell never ran the program:
    /// a daemon-level exec failure, an empty stream). A caller retries noise and
    /// believes a verdict.
    let named (checks: SandboxCheck list) (output: string) : bool =
        match System.Int32.TryParse (output.Trim ()) with
        | true, index -> index >= 0 && index < List.length checks
        | _ -> false

    /// The sentence for a failure at `index`, or a fallback when the probe said something
    /// this code cannot place.
    ///
    /// Says what nothing after it was checked, because that is true and because a person
    /// reading one fault out of a list of twenty will otherwise assume the other nineteen
    /// passed.
    let explain (checks: SandboxCheck list) (output: string) : string =
        let said = output.Trim ()
        match System.Int32.TryParse said with
        | true, index when index >= 0 && index < List.length checks ->
            let check = List.item index checks
            sprintf "%s. %s Nothing after that was checked." check.What check.Because
        | _ ->
            sprintf
                "a start-up check failed without saying which: %s"
                (if said = "" then "it printed nothing" else said)

/// One confined place to run processes. Created by, and dying with, its session.
type Sandbox =
    { /// The backend's reference for this sandbox (a container id, "host", ...) —
      /// what lifecycle events record.
      Ref : string
      /// Spawn a process, streaming its output through the callback in order.
      Spawn : SandboxSpawn
      /// Spawn a process whose streams carry bytes, unchanged. The entry, the working
      /// directory and the environment are those of `Spawn`.
      SpawnBytes : SandboxSpawnBytes
      /// Spawn a process on a pty of the given size, streaming everything the terminal
      /// emits through the callback (Plan 13, stage 2c).
      ///
      /// An OPTION because pty support is genuinely per-backend, not because it is
      /// optional to care about. docker has it free (exec with `Tty: true`, plus the
      /// exec-resize endpoint); the host needs a native addon that may not be installed;
      /// srt wraps the host spawn and so inherits whatever the host answered. seatbelt
      /// opens none until a profile can name the one terminal it is for. `None` is a
      /// backend saying it cannot host a live terminal — declared up front rather than
      /// discovered when someone runs `vim`, which is the same declare-and-skip honesty the
      /// capability-tagged test tiers use.
      SpawnPty : (SandboxExec -> int -> int -> (string -> unit) -> Async<Result<PtyHandle, string>>) option
      /// The shell a terminal in this sandbox opens, when the backend knows better than the
      /// session's default: a container backend looks on the far side of the entrypoint
      /// for the dialects it can instrument and says which it found. `None` is the host,
      /// srt and seatbelt backends — the session's own `/bin/sh` is the right answer there.
      Shell : TerminalShell option
      /// How yession runs its own work in this sandbox (`SandboxJob`): the interpreter that
      /// runs the session and the entry of the job program. The host, srt and seatbelt
      /// backends give it, and each such sandbox can read both files. `None` is a
      /// container, whose work runs under its shell.
      Jobs : JobRunner option
      Dispose : unit -> Async<unit> }

/// Create a sandbox under a policy. The policy is assembled fresh per creation —
/// secret references resolve there, at spawn, and the plaintext goes nowhere else.
type CreateSandbox = SandboxPolicy -> Async<Result<Sandbox, string>>
