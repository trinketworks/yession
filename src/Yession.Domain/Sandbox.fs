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
    /// reach, not the operator's. `host` is the operator's explicit choice. On a Mac, seatbelt
    /// is the profile that this codebase writes. It confines the clone too, which srt cannot
    /// (`FilesystemConfinement.forClone`). Docker is not a git backend, for the agent
    /// sandbox's reason: a container per session boot.
    let parseGit (raw: string option) : Result<SandboxBackend, string> =
        match raw |> Option.map (fun r -> r.Trim ()) with
        | None | Some "" -> Ok SrtBackend
        | Some value ->
            parse value
            |> Result.bind (fun backend ->
                match backend with
                | DockerBackend -> Error "docker is a backend for the work sandbox only. The git sandbox is host, srt or seatbelt"
                | HostBackend
                | SrtBackend
                | SeatbeltBackend -> Ok backend)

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
/// `Unconfined` exists for one caller: the repo clone under srt (`forClone`). srt refuses writes to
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

module FilesystemConfinement =

    /// The confinement of the one `git clone` on `backend`. Only srt refuses the names of a
    /// work tree wherever they appear, so only srt needs `Unconfined`. Seatbelt's profile
    /// grants the repos directory and refuses nothing under it, so its clone is confined like
    /// every other verb. Host and docker do not read the value.
    let forClone (backend: SandboxBackend) : FilesystemConfinement =
        match backend with
        | SrtBackend -> Unconfined
        | HostBackend
        | SeatbeltBackend
        | DockerBackend -> Confined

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
/// check: a script for `/bin/sh`, and the programs that the script runs from PATH.
///
/// A sandbox on the host (srt, seatbelt) has on PATH only what an operator grants. So the
/// programs of a job are a demand on the operator, and the job names them: the start-up
/// check asks for each one (`SandboxVerification.plan`), and the job asks again before its
/// script runs (`SandboxJob.exec`). A container has the programs of its image.
type SandboxJob =
    { /// The job as a `/bin/sh` script. Its arguments are `$1`, `$2` and so on.
      Script : string
      /// The programs that the script runs from PATH. A builtin of the shell is not one.
      Programs : string list
      /// The arguments of the script.
      Arguments : string list }

[<RequireQualifiedAccess>]
module SandboxJob =

    /// Shell-quote for `/bin/sh`.
    let private quoted (value: string) : string = "'" + value.Replace ("'", "'\\''") + "'"

    /// What a job says when its sandbox has no `program` on PATH. It names the program and
    /// who supplies it, because an agent reads it and tells a person.
    let missing (program: string) : string =
        sprintf
            "this sandbox has no %s on its PATH, and yession's file tools run it. On the host, an operator grants a program with an exec resource that names it. In a container, the image supplies it."
            program

    /// The process that runs `job` in a sandbox, bare (`Direct`), under `shell`.
    ///
    /// Before the script, the job asks `command -v` (a builtin) for each of its programs. A
    /// program that is not there ends the job with exit 127 and `missing` on stderr, so the
    /// reason is one sentence and not the error of whichever program failed first.
    let exec (shell: TerminalShell) (workingDirectory: string option) (job: SandboxJob) : SandboxExec =
        let guards =
            job.Programs
            |> List.map (fun program ->
                sprintf "command -v %s >/dev/null 2>&1 || { echo %s >&2; exit 127; }" (quoted program) (quoted (missing program)))
        { Executable = shell.Executable
          Arguments = shell.Arguments @ [ String.concat "\n" (guards @ [ job.Script ]); "sh" ] @ job.Arguments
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
    /// The program is on PATH (`command -v`).
    | Program of name: string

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
/// Ordered most-upstream first, and every failure is reported (`verdict`), so a person who
/// fixes one sees the others in the same report. One exception: the checks of the programs
/// come first, and when one fails, nothing after them runs. The checks of the places run
/// those programs, so each of them would fail for the same reason.
module SandboxVerification =

    /// Shell-quote for `/bin/sh`. Paths here come from an operator's file and a repo's
    /// selection, so they are not trusted to be free of spaces — or of quotes.
    let private quoted (value: string) : string =
        "'" + value.Replace ("'", "'\\''") + "'"

    /// The programs that the checks run from PATH (`probe`). `test`, `[` and `:` are
    /// builtins of the shell.
    let private ownPrograms : string list = [ "mkdir"; "touch"; "rm" ]

    /// Every program that a sandbox needs on PATH for yession's own work: the programs of
    /// the checks, and `programs`, the programs of yession's jobs (`FileJobs.programs`).
    /// The checks ask for each of them (`plan`), and a session asks for each of them in the
    /// grants of the operator's sandboxes at boot.
    let required (programs: string list) : string list = List.distinct (ownPrograms @ programs)

    /// The checks for this policy, in the order they should run.
    ///
    /// Pure, and that is the point: WHICH checks a policy deserves is decided here, where a
    /// test can read the list without a sandbox to run it in.
    ///
    /// Deliberately not checked: whether an endpoint answers. That is seconds per host, and
    /// it turns a registry having a bad minute into a sandbox that refuses to start — a check
    /// that fails when the thing checked is fine is worse than no check at all.
    ///
    /// `programs` are the programs that yession's own jobs run (`FileJobs.programs`). The
    /// check asks for each of them first, with the programs of the check itself
    /// (`programs` here), because a sandbox without them fails every other check and
    /// every file tool.
    let plan (programs: string list) (policy: SandboxPolicy) : SandboxCheck list =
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
            // The PATH goes in the sentence. A session once lacked every program because its
            // checkout predated the line that selected the grant: the PATH (the nix profile,
            // nix and git, and no tools) said so at once, and nothing else in the refusal did.
            let path = policy.Env |> Map.tryFind "PATH" |> Option.defaultValue "(not set)"
            let onPath (program: string) =
                { What = sprintf "the sandbox has no %s on its PATH" program
                  Asks = SandboxAsk.Program program
                  Because =
                    sprintf
                        "Its PATH is %s. yession's file tools and this check run these programs. On the host, an operator grants a program with an exec resource that names it, and the sandbox selects that resource with `uses:` or `wants:`. In a container, the image supplies them."
                        path }
            [ for program in required programs do
                  yield onPath program
              match home with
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
        | SandboxAsk.Program name -> sprintf "command -v %s" (quoted name)

    /// One job that runs the whole list and names each thing that failed.
    ///
    /// ONE spawn, not one per check. A wrapped spawn costs tens of milliseconds and this runs
    /// on the path to every sandbox start, so a list of twenty checks is the difference
    /// between a rounding error and something a person notices.
    ///
    /// Exits 0 when everything holds. Otherwise it prints the index of each failure, one a
    /// line, and exits 1, which is the only thing the caller has to parse. After the checks
    /// of the programs, it stops when one of them failed (the module says why).
    let job (checks: SandboxCheck list) : SandboxJob =
        let isProgram (check: SandboxCheck) = match check.Asks with SandboxAsk.Program _ -> true | _ -> false
        let line index (check: SandboxCheck) =
            sprintf "if ! { %s; } >/dev/null 2>&1; then echo %d; failed=1; fi" (probe check.Asks) index
        let indexed = List.indexed checks
        let programs = indexed |> List.filter (snd >> isProgram)
        let places = indexed |> List.filter (snd >> isProgram >> not)
        { Script =
            [ yield "failed="
              for index, check in programs do
                  yield line index check
              if not (List.isEmpty programs) then yield "[ -z \"$failed\" ] || exit 1"
              for index, check in places do
                  yield line index check
              yield "[ -z \"$failed\" ]" ]
            |> String.concat "\n"
          // None: the checks ask for each program (`plan`), and a guard in front would
          // answer before the index that names the check.
          Programs = []
          Arguments = [] }

    /// The lines of the probe's output, each as the index of a check, or `None` for a line
    /// that names no check.
    let private indices (checks: SandboxCheck list) (output: string) : (string * int option) list =
        output.Split '\n'
        |> Array.map (fun line -> line.Trim ())
        |> Array.filter (fun line -> line <> "")
        |> Array.map (fun line ->
            match System.Int32.TryParse line with
            | true, index when index >= 0 && index < List.length checks -> line, Some index
            | _ -> line, None)
        |> List.ofArray

    /// Whether the probe's output NAMES the checks — the difference between a verdict (a
    /// check ran and failed) and noise (the shell never ran the program: a daemon-level exec
    /// failure, an empty stream). A caller retries noise and believes a verdict.
    let named (checks: SandboxCheck list) (output: string) : bool =
        match indices checks output with
        | [] -> false
        | lines -> lines |> List.forall (snd >> Option.isSome)

    /// Each fault that the probe's output names, as a sentence, and each line that names no
    /// check. Every one, not the first: a check holds or it does not, independent of the
    /// others, so they combine with `and!`.
    ///
    /// The programs that are missing make ONE sentence. Each has the same cause and the same
    /// remedy, and a sentence for each repeated the remedy eleven times when a sandbox held
    /// none of them.
    let verdict (checks: SandboxCheck list) (output: string) : Validation<unit> =
        let lines = indices checks output
        let failed = lines |> List.choose snd |> Set.ofList
        let failedChecks = checks |> List.indexed |> List.filter (fst >> failed.Contains) |> List.map snd
        let missing =
            failedChecks |> List.choose (fun check -> match check.Asks with SandboxAsk.Program name -> Some (name, check) | _ -> None)
        let places = failedChecks |> List.filter (fun check -> match check.Asks with SandboxAsk.Program _ -> false | _ -> true)
        let named (names: string list) =
            match List.rev names with
            | [] -> ""
            | [ one ] -> one
            | last :: before -> sprintf "%s and %s" (before |> List.rev |> String.concat ", ") last
        validation {
            let! _ =
                match missing with
                | [] -> Validation.ok ()
                | (_, first) :: _ ->
                    Validation.error (
                        sprintf
                            "the sandbox has no %s on its PATH. %s The places that this sandbox was granted were not checked, because their checks run these programs."
                            (named (List.map fst missing))
                            first.Because)
            and! _ = places |> Validation.traverse (fun check -> Validation.error (sprintf "%s. %s" check.What check.Because))
            and! _ =
                lines
                |> Validation.traverse (fun (line, index) ->
                    match index with
                    | Some _ -> Validation.ok ()
                    | None -> Validation.error (sprintf "a start-up check failed without saying which: %s" line))
            and! _ =
                if List.isEmpty lines then Validation.error "a start-up check failed without saying which: it printed nothing"
                else Validation.ok ()
            return ()
        }

    /// The sentences of `verdict`, as one refusal.
    let explain (checks: SandboxCheck list) (output: string) : string =
        match verdict checks output with
        | Ok () -> "a start-up check failed without saying which"
        | Error [ one ] -> one
        | Error many -> sprintf "the start-up check of this sandbox found these faults:\n%s" (many |> List.map (sprintf "- %s") |> String.concat "\n")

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
      /// The directories where a write outlives the process that made it, when this
      /// backend keeps a write anywhere else only until that process exits instead of
      /// refusing it: srt on Linux mounts a tmpfs of the process's own over each
      /// directory the policy does not grant. Each is a real path, as `pwd -P` in the
      /// sandbox prints it. `None` is a backend that refuses such a write (seatbelt, srt on
      /// macOS) or keeps it (a container, the host).
      WriteScope : string list option
      Dispose : unit -> Async<unit> }

/// Create a sandbox under a policy. The policy is assembled fresh per creation —
/// secret references resolve there, at spawn, and the plaintext goes nowhere else.
type CreateSandbox = SandboxPolicy -> Async<Result<Sandbox, string>>
