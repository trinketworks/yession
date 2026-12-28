// The complete, standalone build interface for Yession. Every Yession-specific build/test/
// package function lives here so that devenv (devenv.nix scripts) and CI (.github/workflows)
// are thin wrappers — you can throw both away and still drive everything directly with
// `dotnet fsi tasks.fsx <verb>`. Only tool-specific glue (nix/devenv bootstrap, actions/*
// steps, artifact upload) stays in the callers; no Yession logic does.
//
// The verbs are the table at the bottom of this file, which the dispatch runs and `help` prints;
// each has its own section below. A bare version (`dotnet fsi tasks.fsx 1.2.3`) is shorthand
// for `package`.
//
// Yession ships as ONE npm package with two bins: `yession` (the Manager) and
// `yession-session` (a Session). Each is esbuild-bundled to a single ESM file
// with the native / self-resolving deps kept EXTERNAL — node-datachannel loads its addon and
// the Agent SDK resolves its native `claude` sibling via import.meta.url, neither of which
// works bundled. Assets are copied in and read package-relative at runtime.

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text.RegularExpressions

// The one declaration of what a build ships (`src/Yession.App/AssetFile.fs`), loaded rather
// than restated. Both halves of the repository are F#, so the build and the server can read
// the SAME list: the match in `produce` below is exhaustive, which is what makes adding a file
// a compile error here until this script knows how to make it.
#load "src/Yession.App/AssetFile.fs"
open Yession.App

// The one rule for where Chromium is (`src/Fable.NodeExtras/ChromiumExecutable.fs`), loaded for
// the same reason: the `Chromium` capability's probe asks the rule the launcher finds the browser
// by, so `check` admits exactly the boxes its suite can launch one on.
#load "src/Fable.NodeExtras/ChromiumExecutable.fs"

// The server that the browser suite serves its harness page with (`tests/Yession.Tests/Loopback.fs`),
// loaded for `frames --harness`. The camera then photographs the page as the suite serves it.
#load "tests/Yession.Tests/Loopback.fs"

let repoRoot = Path.GetFullPath __SOURCE_DIRECTORY__
let dist = Path.Combine (repoRoot, "dist")
let pkg = Path.Combine (dist, "npm")
let binDir = Path.Combine (repoRoot, "node_modules", ".bin")
let esbuild = Path.Combine (binDir, "esbuild")
let tailwind = Path.Combine (binDir, "tailwindcss")

// What a .NET child that died on a SIGNAL left behind, so the next one says more than a number.
//
// `dotnet fable` has died inside the nix build sandbox with exit 139 three times, each the
// instant Fable started compiling: aarch64-linux with the CoreCLR's W^X on (release run 753),
// x86_64-linux with it off (runs 849 and 946). A native crash unwinds nothing and prints
// nothing, so the first two said nothing more than that number.
//
// Run 946 was the first to leave a report, and it names the fault's neighbourhood: the thread
// that took the signal was inside `Regex866_Scan`, a method Reflection.Emit had just generated,
// called from Fable's `Printer.ParsedXmlDoc.Parse`, with two more threads inside its siblings.
// That function builds a fresh `RegexOptions.Compiled` regex for every XML doc comment it
// prints, so a compile emits, runs and discards hundreds of dynamic methods across the thread
// pool. W^X only changes how those pages are mapped, which is why toggling it moved nothing and
// why the flag that once did so is gone.
//
// The cause was the runtime's, and is fixed in it. Symbolized, every report is the JIT's first
// compile of one of those methods failing in `LCGMethodResolver::GetCodeInfo`, which copies the
// method's IL out of a managed array the GC did not know was live across a return: a collection
// on another thread moved or reclaimed it first (dotnet/runtime#131267, a .NET 10 regression,
// fixed by the backport in 10.0.12). The same fault also compiles whatever bytes it finds, so it
// does not always crash — `crash-repro` caught freshly compiled regexes answering wrongly and
// throwing InvalidProgramException, on Microsoft's build of 10.0.10 as much as the nixpkgs one.
// Both nixpkgs pins moved to a 10.0.12 runtime for that; the report below stays, because an
// upstream fix that is "not the whole answer" (MeshWeaver still saw one after it) should be
// caught saying so.
//
// The runtime can be told to account for itself: a crash report names the faulting thread's
// frames, native and managed. Children are started here, so here is where they are told to
// write one and where it is read back out. A run that does not crash pays nothing — no dump is
// written unless the runtime dies — and the dump is dropped once its report has been read,
// because the stacks are the evidence and the heap is several hundred megabytes of nobody's.
let private crashPrefix = sprintf "yession-crash-%d." (Process.GetCurrentProcess ()).Id

let private accountsForItself (psi: ProcessStartInfo) =
    psi.Environment.["DOTNET_DbgEnableMiniDump"] <- "1"
    psi.Environment.["DOTNET_DbgMiniDumpType"] <- "1" // stacks and modules, not the heap
    psi.Environment.["DOTNET_DbgMiniDumpName"] <- Path.Combine (Path.GetTempPath (), crashPrefix + "%p.dmp")
    psi.Environment.["DOTNET_EnableCrashReport"] <- "1"
    psi

/// 128 + N is how an exit code says "killed by signal N": the shell's convention, and what .NET
/// reports for a child that never got to exit on its own.
let private killedBy (code: int) : string option =
    match code - 128 with
    | 4 -> Some "SIGILL"
    | 6 -> Some "SIGABRT"
    | 7 -> Some "SIGBUS"
    | 8 -> Some "SIGFPE"
    | 9 -> Some "SIGKILL"
    | 11 -> Some "SIGSEGV"
    | n when n > 0 && n < 64 -> Some (sprintf "signal %d" n)
    | _ -> None

/// The reports written since this script started. The dumps beside them go; the reports stay on
/// disk as well as in the message, for a crash on a box somebody can still walk up to.
let private crashEvidence () : string =
    let written pattern = Directory.GetFiles (Path.GetTempPath (), crashPrefix + pattern)
    written "*.dmp" |> Array.iter (fun dump -> try File.Delete dump with _ -> ())
    written "*.crashreport.json"
    |> Array.map (fun report -> sprintf "\n%s:\n%s" report (File.ReadAllText report))
    |> String.concat ""

/// How a failed child is named in a message: its exit code, and the signal that ended it when
/// one did — the difference between "failed (139)" and a fault somebody can start reading.
let private diedOf (code: int) : string =
    match killedBy code with
    | Some signal -> sprintf "%d, killed by %s" code signal
    | None -> string code

/// A child that did not exit 0. A type rather than a string, so that `make` can tell a child
/// that said no from one a signal ended part way, and name the second in the last line it prints.
exception ChildFailed of tool: string * code: int * report: string with
    override this.Message = this.report

/// Why a child died, when a signal ended it, in the words a failed run ends with. SIGKILL gets
/// a guess, because nothing in this build sends it and an out-of-memory killer does: `build`
/// was killed half way through the browser client, and its last line named the target and no
/// cause.
let private killedWhy (code: int) : string option =
    match killedBy code with
    | Some _ when code - 128 = 9 -> Some "signal 9, likely out of memory"
    | Some _ -> Some (sprintf "signal %d" (code - 128))
    | None -> None

// A STEP'S OWN DEADLINE, for the steps that can hang where nothing smaller bounds them: a suite,
// `lint`, the Nix build, an npm install. Without one, a hang there is caught only by the CI job's
// `timeout-minutes`, and GitHub cancels a job where it stands: no line says which step hung, or
// for how long, and nothing the step would have said is printed. So the step is stopped here
// instead, before the job's bound, by the one party that knows its name.
//
// The bound is put IN FORCE for a step rather than handed to each call it makes, because a step
// is seldom one process. `lint` is dozens of them: actionlint, the tools' restore through `make`,
// a build, a restore per fixture, the analyzer runs, several from helpers every verb shares. A
// deadline passed to each call is one the next call forgets, and `make` would have to carry it
// through its targets for this alone. In force, it holds for every child the step starts through
// any helper here, on whichever thread its work runs.

/// A step with a budget of its own, and all that its refusal says when the budget runs out:
/// a killed step cannot say anything for itself.
type private Bound =
    { /// The step as a message names it.
      Step: string
      BudgetMs: int
      /// What the budget rests on, said when it runs out: a number alone sends the reader to
      /// tasks.fsx to learn whether it was ever meant to hold.
      Basis: string
      /// What to do next. The refusal is the last word the step gets.
      Next: string }

/// A step that outran its `Bound`, after the refusal has been printed. A type rather than a
/// string, so that a verb with exit codes of its own (`lint`) can answer it with one of them.
exception Overran of step: string * ranMs: int64 with
    override this.Message = sprintf "%s timed out after %ds" this.step (this.ranMs / 1000L)

/// The bound in force, with the clock of the step it bounds.
let private inForce = Threading.AsyncLocal<(Bound * Stopwatch) option> ()

/// Run `body` as the step `bound` describes: every child it starts must exit inside the budget.
let private bounded (bound: Bound) (body: unit -> 'a) : 'a =
    let outer = inForce.Value
    inForce.Value <- Some (bound, Stopwatch.StartNew ())
    try body () finally inForce.Value <- outer

/// Wait for a child to exit: for as long as it takes, or for as long as the bound in force has
/// left. Past that, the child and every process it started are killed, and the refusal says which
/// step, how long it ran, what its budget rests on and what to do next.
///
/// The whole tree, because that is where a hang lives: `dotnet run` is a parent of the test host,
/// which is a parent of the Playwright driver and Chromium; npm of an addon's install script.
let private awaitExit (p: Process) =
    match inForce.Value with
    | None -> p.WaitForExit ()
    | Some (bound, clock) ->
        let left = int64 bound.BudgetMs - clock.ElapsedMilliseconds
        if not (p.WaitForExit (int (max 0L left))) then
            let ran = clock.ElapsedMilliseconds
            let command = String.concat " " (p.StartInfo.FileName :: List.ofSeq p.StartInfo.ArgumentList)
            eprintfn
                "%s ran for %ds, outrunning its budget of %ds — killing `%s` and every process it started.\n\
                 The budget is %s.\n\
                 %s"
                bound.Step
                (ran / 1000L)
                (bound.BudgetMs / 1000)
                (if command.Length > 200 then command.Substring (0, 200) + " …" else command)
                bound.Basis
                bound.Next
            try p.Kill true with _ -> ()
            raise (Overran (bound.Step, ran))

// Run a command capturing stdout (fails on non-zero); used where the output is a value.
//
// A failure carries what the command PRINTED. `compile` restores the solution through this, and
// a build that cannot restore a package inside the Nix sandbox — a NuGet reference added
// without re-deriving the fixed-output cache's hash — failed as one line, `dotnet build
// Yession.slnx failed (1)`, with the NU1101 that named the package captured and discarded.
// That cost a rebuild outside the sandbox to learn what the sandbox already knew.
let runIn (workingDir: string) (command: string) (arguments: string list) : string =
    let psi = ProcessStartInfo (command)
    arguments |> List.iter psi.ArgumentList.Add
    psi.WorkingDirectory <- workingDir
    psi.RedirectStandardOutput <- true
    use p = Process.Start (accountsForItself psi)
    // Read while it runs, so that the wait for its exit is what decides how long this takes, and
    // a bound in force can end it.
    let output = p.StandardOutput.ReadToEndAsync ()
    awaitExit p
    let output = output.Result
    if p.ExitCode <> 0 then
        let report =
            sprintf
                "%s %s failed (%s):\n%s%s"
                command
                (String.concat " " arguments)
                (diedOf p.ExitCode)
                (output.Trim ())
                (crashEvidence ())
        raise (ChildFailed (Path.GetFileName command, p.ExitCode, report))
    output.Trim ()

let run (command: string) (arguments: string list) : string = runIn repoRoot command arguments

// Run a command with inherited stdio (streams straight to the console); returns the exit code.
let runInherit (workingDir: string) (command: string) (arguments: string list) : int =
    let psi = ProcessStartInfo (command)
    arguments |> List.iter psi.ArgumentList.Add
    psi.WorkingDirectory <- workingDir
    psi.UseShellExecute <- false
    use p = Process.Start (accountsForItself psi)
    awaitExit p
    p.ExitCode

let exec (command: string) (arguments: string list) : unit =
    let code = runInherit repoRoot command arguments
    if code <> 0 then
        let report = sprintf "%s %s failed (%s)%s" command (String.concat " " arguments) (diedOf code) (crashEvidence ())
        raise (ChildFailed (Path.GetFileName command, code, report))

/// Commands that run side by side until one of them ends, which ends the others: a set that has
/// lost a member no longer does what it was started for. The others end too when this process
/// is told to stop, by Ctrl-C or by a signal: .NET ends a process on one without a word to
/// `ProcessExit`, and what it had started runs on, holding its port.
let private together (commands: (string * string list) list) : unit =
    let started =
        commands
        |> List.map (fun (command, arguments) ->
            let psi = ProcessStartInfo (command, WorkingDirectory = repoRoot, UseShellExecute = false)
            arguments |> List.iter psi.ArgumentList.Add
            command, arguments, Process.Start (accountsForItself psi))
    let stop () = for _, _, p in started do try p.Kill true with _ -> ()
    let registrations =
        let on signal =
            PosixSignalRegistration.Create (signal, fun context ->
                context.Cancel <- true
                stop ()
                exit 130)
        [ PosixSignal.SIGINT; PosixSignal.SIGTERM; PosixSignal.SIGHUP ] |> List.map on
    let ended = started |> List.map (fun (_, _, p) -> p.WaitForExitAsync ()) |> Array.ofList |> Threading.Tasks.Task.WaitAny
    let command, arguments, p = started.[ended]
    let code = p.ExitCode
    // A registration that is collected no longer answers its signal.
    GC.KeepAlive registrations
    stop ()
    failwithf "%s %s ended (%s), so the rest were stopped" command (String.concat " " arguments) (diedOf code)

// --- version: the continuous-delivery number, bumped from commit messages ---------------------

// Trunk-based continuous delivery: every green master push publishes 1.0.0-beta.<n>. To move the
// triple, put a marker in the commit message — for a squash-merged PR, its title or body:
//
//     +semver: major | breaking   (or a BREAKING CHANGE: footer)  -> 2.0.0-beta.0
//     +semver: minor | feature                                    -> 1.1.0-beta.0
//     +semver: fix   | patch                                      -> 1.0.1-beta.0
//
// A marker counts anywhere in the message as long as it is alone on its line; BREAKING CHANGE:
// is read only from the footer. Markers are scanned over the commits since the last reachable v*
// tag. A tag is cut on every green push, so that range is normally the single merge commit. A
// plain `feat:` deliberately does NOT bump minor: with a tag per push, nearly every release would
// bump. Breaking changes are the case worth catching automatically, so BREAKING CHANGE: is
// honoured alongside the explicit marker.

type private Bump =
    | Major
    | Minor
    | Patch

/// The FOOTER: the last blank-line-separated block of the message, where conventional commits put
/// their trailers. Only `BREAKING CHANGE:` is read from here (see `bumpOf`).
let private footerOf (message: string) =
    let blocks = Regex.Split (message.Replace("\r\n", "\n").Trim (), @"\n[ \t]*\n")
    if blocks.Length = 0 then "" else blocks.[blocks.Length - 1]

/// A `+semver:` marker counts ANYWHERE in the message — subject, body, or footer. It used to be
/// footer-only, which reads well until something has to come after it: a PR body that ends with a
/// required trailer (an attribution line, a bot signature) pushes the marker out of the last block
/// and the bump is silently lost. That happened, and a lost bump is as wrong as a spurious one.
///
/// What still holds the line is the LINE: a marker must be the ONLY thing on it, whitespace aside.
/// Anything else — a bullet, a quote marker, a trailing comment, a word before it — makes the line
/// prose, so a message that mentions a marker in passing cannot move the release. The separator is
/// `[ \t]*`, not `\s*`: `\s` matches a newline, which would let `+semver:` on one line pair with
/// `fix` on the next, and then neither line carries the marker.
///
/// The sharp edge left is quoting — a marker table reproduced verbatim in a message DOES bump, so
/// keep examples annotated (as the table above is: the trailing `-> 2.0.0-beta.0` makes those lines
/// inert) rather than bare.
///
/// `BREAKING CHANGE:` stays footer-only. It is a conventional-commits trailer, defined to live
/// there, and it is the one marker read only from the footer — an earlier policy scanned the whole
/// body for it and line-wrapped prose that happened to start a line with it cut a spurious major
/// tag.
///
/// Highest severity wins when several appear.
let private bumpOf (message: string) =
    let body = message.Replace("\r\n", "\n")
    let has pattern =
        Regex.IsMatch (body, pattern, RegexOptions.IgnoreCase ||| RegexOptions.Multiline)
    if has @"^[ \t]*\+semver:[ \t]*(breaking|major)[ \t]*$"
       || Regex.IsMatch (footerOf message, @"^BREAKING[ -]CHANGE:", RegexOptions.Multiline) then Some Major
    elif has @"^[ \t]*\+semver:[ \t]*(feature|minor)[ \t]*$" then Some Minor
    elif has @"^[ \t]*\+semver:[ \t]*(fix|patch)[ \t]*$" then Some Patch
    else None

// Run a command, returning None instead of failing when it exits non-zero. `git describe` reports
// "no tag" that way, which is a legitimate state (a repository before its first release).
let private tryRun (command: string) (arguments: string list) : string option =
    let psi = ProcessStartInfo (command)
    arguments |> List.iter psi.ArgumentList.Add
    psi.WorkingDirectory <- repoRoot
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true // "fatal: No names found" is an answer here, not an error.
    use p = Process.Start psi
    let output = p.StandardOutput.ReadToEnd ()
    p.StandardError.ReadToEnd () |> ignore
    p.WaitForExit ()
    if p.ExitCode = 0 then Some (output.Trim ()) else None

/// The version source: the nearest reachable v* tag, plus every commit message since it, OLDEST
/// FIRST. `%x1e` separates the records because a message is multi-line and a marker may sit in a
/// footer. `describe` walks history rather than sorting tag names, so the tag is the one this
/// commit actually descends from.
let private versionHistory () =
    if tryRun "git" [ "rev-parse"; "--is-shallow-repository" ] = Some "true" then
        failwith "version: shallow clone — the history IS the version (git fetch --unshallow --tags)"

    // `v[0-9]*`, not `v*`. A tag that is merely v-SHAPED must not be selectable: `describe`
    // walks history and answers with the nearest match, so one junk tag anywhere in the line
    // becomes the answer for every commit after it. A release run that computed an empty
    // version once pushed a tag named exactly `v`, and from that commit on every version was
    // computed against it — which is how a 6.13.1 line restarted at 1.0.0.
    let tag = tryRun "git" [ "describe"; "--tags"; "--abbrev=0"; "--match"; "v[0-9]*" ]
    let range = match tag with Some t -> t + "..HEAD" | None -> "HEAD"
    let messages =
        (run "git" [ "log"; range; "--reverse"; "--format=%B%x1e" ]).Split '\u001e'
        |> Array.map (fun message -> message.Trim ())
        |> Array.filter (fun message -> message <> "")
    tag, messages

/// `v1.0.0-beta.94` -> (1, 0, 0, Some 94). A tag off this scheme's shape yields None, and is
/// treated as no tag at all.
let private parseTag (tag: string) =
    let m = Regex.Match (tag, @"^v?(\d+)\.(\d+)\.(\d+)(?:-beta\.(\d+))?$")
    if not m.Success then None
    else
        let value (i: int) = int m.Groups.[i].Value
        Some (value 1, value 2, value 3, (if m.Groups.[4].Success then Some (value 4) else None))

let private computeVersion () =
    let tag, messages = versionHistory ()
    let count = messages.Length

    // Every marker in the range, with its position. The STRONGEST decides the new triple; the
    // EARLIEST decides where the prerelease counter restarts.
    let marks =
        messages
        |> Array.mapi (fun i message -> i, bumpOf message)
        |> Array.choose (fun (i, bump) -> bump |> Option.map (fun b -> i, b))
    let strongest =
        if Array.isEmpty marks then None
        else Some (marks |> Array.map snd |> Array.minBy (function Major -> 0 | Minor -> 1 | Patch -> 2))

    // A tag `describe` FOUND but this scheme cannot read is a repository state somebody has to
    // look at, never an input to guess from. Treating it as "no tag" seeds the line at 1.0.0 —
    // which, on a repository already at 6.13.1, publishes a version that goes BACKWARDS, and a
    // number that goes backwards is worse than no number: the guard against re-publishing an
    // existing version passes happily, and every consumer reads the newest release as a
    // downgrade. Refuse, exactly as the shallow-clone guard above refuses, and for the reason:
    // the history IS the version, so history that makes no sense has no version.
    match tag with
    | Some found when Option.isNone (parseTag found) ->
        failwithf
            "version: the nearest release tag is %s, which is not this scheme's shape (vMAJOR.MINOR.PATCH[-beta.N]). Delete it, or fix the tag, before releasing."
            found
    | _ -> ()

    match tag |> Option.bind parseTag, strongest with
    // No release tag yet — seed the line. Genuinely no tag, now: the unreadable case refused
    // above rather than arriving here.
    | None, _ -> sprintf "1.0.0-beta.%d" count

    // No marker: carry the tag's own prerelease counter forward, so the number keeps climbing
    // across releases (v1.0.0-beta.94 + 1 commit -> 1.0.0-beta.95).
    | Some (major, minor, patch, Some n), None -> sprintf "%d.%d.%d-beta.%d" major minor patch (n + count)

    // A tag with no prerelease (this scheme never cuts one, but a human might). ON the tag, that
    // release IS the version; past it bump patch, because X.Y.Z-beta.n would sort BELOW the tag.
    | Some (major, minor, patch, None), None when count = 0 -> sprintf "%d.%d.%d" major minor patch
    | Some (major, minor, patch, None), None -> sprintf "%d.%d.%d-beta.%d" major minor (patch + 1) count

    // Marked: bump the triple and restart the counter AT the marker, so the first build carrying
    // a breaking change is X.0.0-beta.0 and every commit after it gets a fresh number.
    | Some (major, minor, patch, _), Some bump ->
        let major, minor, patch =
            match bump with
            | Major -> major + 1, 0, 0
            | Minor -> major, minor + 1, 0
            | Patch -> major, minor, patch + 1
        sprintf "%d.%d.%d-beta.%d" major minor patch (count - 1 - fst marks.[0])

// YESSION_VERSION wins when set. It is how a version enters a build that cannot compute one: the
// Nix derivations (lib.cleanSource strips .git, so nix/packages.nix supplies it), and rebuilding
// a past release without today's history reporting today's number.
let gitVersion () =
    match Environment.GetEnvironmentVariable "YESSION_VERSION" with
    | null | "" -> computeVersion ()
    | version -> version

// --- restore: deps (npm + .NET tools) -------------------------------------------------------

// node_modules is provided by the environment when one exists: under devenv it's a Nix artifact
// (the offline npm tree + the source-built node-datachannel addon) symlinked in by enterShell —
// so the native addon is present with no Yession-specific env var or per-file linking, and we
// don't `npm install` over it. Off-Nix (no such tree) a plain `npm install` materializes the
// deps; the node-datachannel addon there still comes from Nix or a manual build (the `Native`
// tier self-skips without it), same as before.
let private restoreTools () =
    if not (Directory.Exists (Path.Combine (repoRoot, "node_modules"))) then
        exec "npm" [ "install"; "--ignore-scripts" ]
    run "dotnet" [ "tool"; "restore" ] |> ignore

/// The version to build with when the caller supplied none: `gitVersion`, which is
/// `YESSION_VERSION` when set and otherwise computed from the commit history.
let private defaultVersion () =
    // TODO: this restore dates from when GitVersion, a dotnet local tool, computed the number, and
    // `computeVersion` now needs only git. Drop it if `version` should not restore, or say why not.
    restoreTools ()
    gitVersion ()

// --- compile: F# -> JS (both entries), the browser client bundle, and the stylesheet --------

// Fable copies each referenced package's `fable/` folder into `<out>/fable_modules/<pkg>`
// verbatim, package.json included — and a package whose manifest omits `"type"` (Fable.Lit
// 1.4.2 is the one) shadows the repo root's `"type": "module"` for everything beneath it. Node
// then has to reparse each of those files to discover they are ESM after all, and says so:
// eighteen five-line MODULE_TYPELESS_PACKAGE_JSON warnings per run, about a tree that is ESM
// and always was. Stamp the field the manifest should have carried. Idempotent, and re-run
// after every Fable invocation because a recompile restores the package's own copy.
let private declareEsm (outDir: string) =
    let modules = Path.Combine (repoRoot, outDir, "fable_modules")
    if Directory.Exists modules then
        for manifest in Directory.GetFiles (modules, "package.json", SearchOption.AllDirectories) do
            let node = Text.Json.Nodes.JsonNode.Parse (File.ReadAllText manifest)
            if isNull node.["type"] then
                node.["type"] <- Text.Json.Nodes.JsonValue.Create "module"
                let options = Text.Json.JsonSerializerOptions (WriteIndented = true)
                File.WriteAllText (manifest, node.ToJsonString options + "\n")

/// The resolved package set behind a project: the exact `<package>/<version>` pairs NuGet
/// settled on, hashed. Only the `libraries` keys, so it does not move with the machine's
/// package-folder path or with a restore that changed nothing.
let private packageGraph (project: string) : string =
    let assets = Path.Combine (Path.GetDirectoryName project, "obj", "project.assets.json")
    let node = Text.Json.Nodes.JsonNode.Parse (File.ReadAllText assets)
    let libraries = node.["libraries"] :?> Text.Json.Nodes.JsonObject
    let keys = libraries |> Seq.map (fun kv -> kv.Key) |> Seq.sort |> String.concat "\n"
    Convert.ToHexString (Security.Cryptography.SHA256.HashData (Text.Encoding.UTF8.GetBytes keys))

/// Fable caches the cracked project and the package sources it copied under
/// `<out>/fable_modules`, and its cache key does not include the RESOLVED package graph — so
/// a version bump in Directory.Packages.props leaves the previous package's sources in place
/// and Fable compiles THEM. project.assets.json said Ylmish 1.0.0-beta0222 while fable_modules
/// still held beta0219, and the build was green against the previous library; it was only loud
/// because that release changed the API's shape, and a source-compatible bump would have passed
/// in silence. So key the out dir on the graph here: if it moved, the cached crack is void.
let private dropStalePackages (project: string) (outDir: string) =
    let stamp = Path.Combine (outDir, ".package-graph")
    let graph = packageGraph project
    if File.Exists stamp && File.ReadAllText stamp <> graph then
        let modules = Path.Combine (outDir, "fable_modules")
        if Directory.Exists modules then Directory.Delete (modules, true)
    // Stamped BEFORE compiling, not after: it records which graph `fable_modules` holds, and
    // once the stale copy is gone that is settled. A compile error in OUR sources says nothing
    // about the packages.
    Directory.CreateDirectory outDir |> ignore
    File.WriteAllText (stamp, graph)

/// Compile an F# project to JS. Captured rather than streamed, because compiles run side by side
/// (`make`) and two Fables interleaved read as neither; a failure carries what it printed.
///
/// `--noRestore`, because the restore is already this function's precondition — `packageGraph`
/// reads the project's `obj/project.assets.json` before Fable starts, and every caller comes
/// through `Target.Packages` — so Fable's own restore was a second evaluation of every project in
/// the graph that changed nothing: twelve of the suite's forty-seven seconds of parsing.
///
/// Fable's own idea of fresh is one timestamp: a source older than
/// `fable_modules/project_cracked.json` is not compiled again. Fable can write that file BEFORE
/// it compiles, so a run that did not succeed can leave a cache newer than every source:
///
/// - `build` was killed (out of memory) while the browser client was being written. The next
///   `build` said "done in 1s" over an `app/out/browser` with no `Browser.js`, and esbuild failed
///   on the missing import.
/// - A compile error, run again with nothing edited, can pass: Fable skips the file it rejected.
///
/// So this records the half Fable does not. `.succeeded` goes before Fable starts and comes back
/// only once Fable has exited 0. A cache without it belongs to a run that did not succeed, and
/// `--noCache` throws that run's claims away. That costs the attempt after a failure a compile
/// from scratch, packages included. That is cheap next to a green build over a tree that is not
/// one.
let private fable (project: string) (outDir: string) =
    dropStalePackages project outDir
    let succeeded = Path.Combine (outDir, ".succeeded")
    let unproven =
        File.Exists (Path.Combine (outDir, "fable_modules", "project_cracked.json"))
        && not (File.Exists succeeded)
    if unproven then
        printfn "fable: nothing records that the last compile into %s succeeded. Fable compiles it from scratch." outDir
    File.Delete succeeded
    try
        run "dotnet" [ "fable"; project; "-o"; outDir; "--noRestore"; if unproven then "--noCache" ] |> ignore
    with ChildFailed (_, code, report) ->
        raise (ChildFailed ("Fable", code, report))
    declareEsm outDir
    File.WriteAllText (succeeded, "")

/// What a file of the asset set is made from. `buildAssets` makes it once, and `dev` keeps it
/// made, so what each file comes from is said here for both.
[<RequireQualifiedAccess>]
type private AssetSource =
    /// One entry of the browser project's Fable output, bundled on its own. `format` is what
    /// loads it: `esm` for a page's `<script type="module">`, `iife` for a classic script,
    /// which is what a service worker is unless registered as a module.
    | Program of entry: string * format: string
    /// A stylesheet under `app/`, through Tailwind.
    | Sheet of path: string
    /// A vendored face, copied from the set's own path under `app/`.
    | Vendored

let private sourceOf (file: AssetFile) : AssetSource =
    match file with
    | AssetFile.``client`` -> AssetSource.Program ("Browser", "esm")
    // The Manager page. An entry of its own in the browser project, so the page does not
    // load the session client and the client does not carry it.
    | AssetFile.``manager-page`` -> AssetSource.Program ("ManagerPage", "esm")
    // The session shell's service worker. Classic, because the client registers it as one
    // (`register(url)`, no `type: 'module'`); the session serves it at its mount root with
    // the build's config in front of it (`WorkerConfig`).
    | AssetFile.``service-worker`` -> AssetSource.Program ("ServiceWorker", "iife")
    // The shell's stylesheet scans the F# sources for composed class names; the player's is
    // its own file because the shell defers it (see `app/player.css`).
    | AssetFile.``app`` -> AssetSource.Sheet "app/tailwind.css"
    | AssetFile.``player`` -> AssetSource.Sheet "app/player.css"
    | AssetFile.``noto-sans-200``
    | AssetFile.``noto-sans-300``
    | AssetFile.``noto-sans-400``
    | AssetFile.``noto-sans-600``
    | AssetFile.``neon-400``
    | AssetFile.``neon-600``
    | AssetFile.``source-serif-350``
    | AssetFile.``source-serif-400``
    | AssetFile.``source-serif-600`` -> AssetSource.Vendored

/// Copy a vendored face into the set at `root`.
let private vendor (root: string) (file: AssetFile) =
    let target = Path.Combine (repoRoot, root, AssetFile.path file)
    Directory.CreateDirectory (Path.GetDirectoryName target) |> ignore
    File.Copy (Path.Combine (repoRoot, "app", AssetFile.path file), target, true)

// The asset set a build ships. What goes in it is declared once, in `AssetFile` — which this
// script loads rather than restates, so the build cannot emit a file the servers will not serve
// and cannot forget one they will. `sourceOf` matches exhaustively: a new case does not compile
// until this script says how to make it.
//
// The directory is rebuilt from empty every time, which is what keeps it EXACTLY this build:
// the whole set is addressed by one digest of its contents, so a file left behind from an
// earlier build would be served under an address that claims to describe what the build holds.
//
// Nothing rewrites the stylesheet. Tailwind passes `url()` through verbatim, so the
// `url(fonts/x.woff2)` written in `app/tailwind.css` resolves against wherever the sheet is
// served — which is inside this directory, next to `fonts/`.
let private buildAssets (outDir: string) (minify: bool) =
    let root = Path.Combine (repoRoot, outDir, "assets")
    if Directory.Exists root then Directory.Delete (root, true)
    let extra = if minify then [ "--minify" ] else []
    /// Where a file goes, its directory made — as a repo-relative path, which is what the
    /// tools take.
    let at (file: AssetFile) =
        Directory.CreateDirectory (Path.GetDirectoryName (Path.Combine (root, AssetFile.path file))) |> ignore
        outDir + "/assets/" + AssetFile.path file

    let produce (file: AssetFile) =
        match sourceOf file with
        | AssetSource.Program (entry, format) ->
            run esbuild
                ([ sprintf "app/out/browser/%s.js" entry; "--bundle"; "--format=" + format; "--outfile=" + at file ] @ extra)
            |> ignore
        | AssetSource.Sheet sheet -> run tailwind ([ "-i"; sheet; "-o"; at file ] @ extra) |> ignore
        | AssetSource.Vendored -> vendor (outDir + "/assets") file

    AssetFile.all |> List.iter produce

    // A declared file that nothing produced. `sourceOf` is matched exhaustively, but an
    // unhandled case is only a WARNING in a script (fsi has no warnaserror), so this is what
    // turns it into a stopped build rather than a 404 someone meets in a browser later.
    for file in AssetFile.all do
        if not (File.Exists (Path.Combine (root, AssetFile.path file))) then
            failwithf "%s is declared in AssetFile but no producer wrote it" (AssetFile.path file)

// Each file of a built set, stored beside itself in every coding its declaration names
// (`AssetFile.encodings`): `client.js.br` and `client.js.gz` beside `client.js`. A server sends
// the copy a browser accepts, and never compresses anything itself (`app/Assets.fs` says why
// here and not at serve time).
//
// At the smallest size each coding has, because it is paid once per build: brotli at quality
// 11 is four seconds for the 2.3 MB client, and 0.51 MB against quality 6's 0.58. Side by side,
// so the build waits for the client's brotli and not for the sum.
//
// Only the set that ships. The harness's set (`Target.Harness`) is unminified and served by the
// suite's own static server (`Loopback.fs`), never by `Assets`, so no copy there is ever read.
let private encodeAssets (outDir: string) =
    let root = Path.Combine (repoRoot, outDir, "assets")
    let encode (file: AssetFile, encoding: ContentEncoding) =
        let bytes = File.ReadAllBytes (Path.Combine (root, AssetFile.path file))
        use target = File.Create (Path.Combine (root, AssetFile.encodedPath file encoding))
        // Brotli's quality 11 and zlib's level 9. Disposing the coder flushes it into `target`.
        let smallest = System.IO.Compression.CompressionLevel.SmallestSize
        use coder : Stream =
            match encoding with
            | ContentEncoding.Brotli -> new System.IO.Compression.BrotliStream (target, smallest) :> Stream
            | ContentEncoding.Gzip -> new System.IO.Compression.GZipStream (target, smallest) :> Stream
        coder.Write (bytes, 0, bytes.Length)
    [| for file in AssetFile.all do
           for encoding in AssetFile.encodings file -> file, encoding |]
    |> Array.Parallel.iter encode

// --- stage: bundle the two bins (deps external) and assemble dist/npm ------------------------

// node-datachannel (native addon) and @anthropic-ai/claude-agent-sdk (resolves its own native
// `claude` sibling via import.meta.url) MUST NOT be bundled — they only work from their real
// node_modules. @anthropic-ai/sandbox-runtime is the same shape: it reaches for vendored
// helper binaries beside its own module. zod is the agent adapter's, and shared with the
// SDK; dockerode is pure JS but pulls ssh2 (with an optional native addon), so it resolves
// from node_modules too. Everything else (yjs, lib0, Thoth, prosemirror, …) inlines.
//
// `serialport` is NOT here: it belongs to the example provider, which has its own bundle and
// its own externals (see the `example` verb). The product neither imports it nor declares it.
let private externals =
    [ "node-datachannel"; "@anthropic-ai/claude-agent-sdk"; "@anthropic-ai/sandbox-runtime"
      "zod"; "dockerode"; "@napi-rs/keyring" ]
    |> List.map (sprintf "--external:%s")

// The OTel SDK does a dynamic `require('util')`; esbuild's ESM output can't satisfy a runtime
// `require`, so restore a real one at the top of each bundle via createRequire.
let private banner =
    "--banner:js=import { createRequire as __createRequire } from 'module'; const require = __createRequire(import.meta.url);"

// The build version is a COMPILE-TIME constant: esbuild substitutes the `YESSION_BUILD_VERSION`
// identifier for this literal, so `Version.current` costs nothing at run time and the bundle
// needs no package.json (it never ships next to one it could trust). An unbundled run of the
// Fable output has no define and reports "dev" — see app/Version.fs.
let private bundle (version: string) (entry: string) (outFile: string) =
    run esbuild
        ([ Path.Combine (repoRoot, entry); "--bundle"; "--platform=node"; "--format=esm"; banner
           sprintf "--define:YESSION_BUILD_VERSION=\"%s\"" version ]
         @ externals
         @ [ sprintf "--outfile=%s" (Path.Combine (pkg, outFile)) ])
    |> ignore

let private depVersion (name: string) =
    let json = File.ReadAllText (Path.Combine (repoRoot, "package.json"))
    let marker = sprintf "\"%s\":" name
    let start = json.IndexOf marker + marker.Length
    let quote1 = json.IndexOf ('"', start)
    let quote2 = json.IndexOf ('"', quote1 + 1)
    json.Substring (quote1 + 1, quote2 - quote1 - 1)

// Bin shims and package.json live at module level (offside column 0) so their column-0
// string content doesn't trip F#'s indentation rule inside the `stage` function.
let private managerBinJs = """#!/usr/bin/env node
import { fileURLToPath } from 'node:url'
import { dirname, join } from 'node:path'
process.env.YESSION_SPAWN_MAIN ||= join(dirname(fileURLToPath(import.meta.url)), '..', 'session.js')
import('../manager.js')
"""

let private yessionSessionBinJs = """#!/usr/bin/env node
import('../session.js')
"""

let private yessionEnterBinJs = """#!/usr/bin/env node
import('../enter.js')
"""

/// The commands the package offers, and the entry each one runs.
///
/// ONE list: the manifest's `bin` map is rendered from it and every smoke walks it, so a command
/// added here is packaged AND checked with no second place to remember. It used to be a literal
/// inside the manifest that nothing else could read, which is how `yession-session` came to be
/// shipped by two packages and booted by neither.
let private packagedBins =
    [ "yession-manager", "bin/yession-manager.js"
      "yession-session", "bin/yession-session.js"
      // The far end of a session's door (`app/Enter.fs`): one command in one sandbox.
      "yession-enter", "bin/yession-enter.js" ]

// package.json — runtime deps are exactly the externals; npm resolves their platform-native
// optionalDependencies (node-datachannel's addon, the SDK's native `claude`) on install.
let private packageJson (version: string) =
    sprintf """{
  "name": "yession",
  "version": "%s",
  "description": "Local-first runtime where humans and AI agents collaborate inside a shared session.",
  "license": "MIT",
  "type": "module",
  "bin": {
%s
  },
  "files": ["bin/", "manager.js", "session.js", "enter.js", "SandboxHost.js", "SandboxSupervisor.js", "assets/", "README.md", "npm-shrinkwrap.json"],
  "engines": { "node": ">=24.14" },
  "dependencies": {
    "@anthropic-ai/claude-agent-sdk": "%s",
    "@anthropic-ai/sandbox-runtime": "%s",
    "@napi-rs/keyring": "%s",
    "dockerode": "%s",
    "node-datachannel": "%s",
    "zod": "%s"
  }
}
"""
        version
        (packagedBins
         |> List.map (fun (name, entry) -> sprintf "    \"%s\": \"%s\"" name entry)
         |> String.concat ",\n")
        (depVersion "@anthropic-ai/claude-agent-sdk")
        (depVersion "@anthropic-ai/sandbox-runtime")
        (depVersion "@napi-rs/keyring")
        (depVersion "dockerode")
        (depVersion "node-datachannel")
        (depVersion "zod")

/// Assemble `dist/npm` from what the compiles left: the two bins bundled, the asset set copied,
/// the shims and the manifest written. `Target.Package`'s producer — which is what guarantees the
/// compiles under it ran first.
let private assemble (version: string) =
    // Every build states what it is — a release number, `test`, `dev`, or a rev. An empty string
    // is no provenance at all, and would reach the published package.json, so it fails here.
    if String.IsNullOrWhiteSpace version then
        failwith "stage: no version (pass one, or set YESSION_VERSION)"

    // The entries of the bins. The asset set checks itself, in `buildAssets`, against its declaration.
    for required in [ "app/out/Main.js"; "app/SessionMain.js"; "app/Enter.js"; "app/SandboxHost.js"; "app/SandboxSupervisor.js" ] do
        if not (File.Exists (Path.Combine (repoRoot, required))) then
            failwithf "missing %s after compile" required

    if Directory.Exists pkg then Directory.Delete (pkg, true)
    Directory.CreateDirectory pkg |> ignore
    Directory.CreateDirectory (Path.Combine (pkg, "bin")) |> ignore
    Directory.CreateDirectory (Path.Combine (pkg, "assets")) |> ignore

    bundle version "app/out/Main.js" "manager.js"
    bundle version "app/SessionMain.js" "session.js"
    // The `yession-enter` bin. It dials a session's door, so it is a bundle of its own and
    // not a part of the session's.
    bundle version "app/Enter.js" "enter.js"
    // A session's srt host, one process per srt sandbox. Not a bin — a session starts it, found
    // BESIDE the session's own file (`SrtSandbox.hostEntry`), which is why it keeps the name
    // its Fable output has: the unbundled session finds `app/SandboxHost.js` the same way.
    bundle version "app/SandboxHost.js" "SandboxHost.js"
    // The supervisor of a seatbelt sandbox, one process inside each such sandbox. Not a bin
    // either, and found beside the session's own file in the same way.
    bundle version "app/SandboxSupervisor.js" "SandboxSupervisor.js"

    // The asset set, copied whole (read package-relative at runtime by `Assets.load`). A
    // directory rather than a list of files, because which files a build ships is the BUILD's
    // business — `stage` is the last place that should have an opinion about it.
    let rec copyInto (source: string) (target: string) =
        Directory.CreateDirectory target |> ignore
        for file in Directory.GetFiles source do
            File.Copy (file, Path.Combine (target, Path.GetFileName file), true)
        for dir in Directory.GetDirectories source do
            copyInto dir (Path.Combine (target, Path.GetFileName dir))

    copyInto (Path.Combine (repoRoot, "app/out/public/assets")) (Path.Combine (pkg, "assets"))

    // Bin shims. `yession-manager` points the Manager at the packaged session bundle (both live
    // in one install), so it spawns `node session.js` with no PATH assumptions.
    File.WriteAllText (Path.Combine (pkg, "bin/yession-manager.js"), managerBinJs)
    File.WriteAllText (Path.Combine (pkg, "bin/yession-session.js"), yessionSessionBinJs)
    File.WriteAllText (Path.Combine (pkg, "bin/yession-enter.js"), yessionEnterBinJs)
    File.WriteAllText (Path.Combine (pkg, "package.json"), packageJson version)
    File.Copy (Path.Combine (repoRoot, "README.md"), Path.Combine (pkg, "README.md"), true)
    File.Copy (Path.Combine (repoRoot, "LICENSE"), Path.Combine (pkg, "LICENSE"), true)

// --- the build: what a verb needs, made once, side by side where nothing orders it ------------

/// The landing page at yession.dev (`tools/Yession.Site`), as the directory a host serves:
/// `dist/site`. Three tools make it, in the order each reads the last one's output.
///
/// The pages are F# (`Page.fs`), rendered on Node by the entry in `main/`, which also copies
/// the files that are copies and empties the directory first. The stylesheet goes through
/// Tailwind for one thing: to resolve the product's tokens (`app/tokens.css`) into it. The
/// page's program is F# too (`browser/Client.fs`), bundled as a module.
///
/// What goes in the directory is declared once, in `Files.fs`, and the suite checks the pages
/// against it (`tests/Yession.Tests/Site.fs`). This says only HOW the two built files are made.
let private buildSite () =
    let site = "tools/Yession.Site"
    let out = "dist/site"
    fable (site + "/main/Yession.Site.Main.fsproj") (site + "/out")
    fable (site + "/browser/Yession.Site.Browser.fsproj") (site + "/out/browser")
    printf "%s" (run "node" [ site + "/out/Main.js"; repoRoot; Path.Combine (repoRoot, out) ])
    run tailwind [ "-i"; site + "/site.css"; "-o"; out + "/site.css"; "--minify" ] |> ignore
    run esbuild
        [ site + "/out/browser/Client.js"; "--bundle"; "--format=esm"; "--minify"
          "--outfile=" + out + "/client.js" ]
    |> ignore

/// Something the build leaves on disk. A verb names the targets it needs and `make` makes them —
/// each once, after everything it stands on, and at the same time as anything nothing orders it
/// against. So no verb can bundle before the compile under it or forget a restore, and a verb
/// that needs three compiles waits for the longest rather than for the sum.
///
/// That last part is where the time went. `check` used to compile the browser client, then the
/// server, then the suite, one after another, though none reads anything another writes and a
/// Fable compile keeps under two of a runner's four cores busy: 317 seconds on a clean tree
/// against 119 side by side, for byte-identical output.
///
/// The cases are what exists afterwards, not the tool that writes it. A new one does not compile
/// until `needs` says what it stands on and `produce` says how it is made.
[<RequireQualifiedAccess>]
type Target =
    /// The .NET local tools (Fable among them), and `node_modules` where the environment has not
    /// already provided one.
    | Tools
    /// Every project's NuGet restore — `obj/project.assets.json`, which Fable reads and nothing
    /// else here needs. Deliberately not a BUILD: Fable cracks referenced projects from source and
    /// never loads an assembly, and no Node suite does either (see `build` for who does).
    | Packages
    /// The server's JavaScript: `app/out/Main.js`, the Manager's entry, and `app/SessionMain.js`,
    /// a session's — with every module both import.
    | Server
    /// The browser project's JavaScript, `app/out/browser`: the session client, its service
    /// worker, and the Manager's page programs.
    | Client
    /// The asset set a build ships, `app/out/public/assets`: the browser programs bundled, the
    /// stylesheets, the vendored faces, and each text file's compressed copies beside it.
    | Assets
    /// The npm package, `dist/npm`, stamped with the version it states.
    | Package of version: string
    /// The test suite's JavaScript, `tests/Yession.Tests/out` — every product module compiled
    /// again beside the suites, since Fable compiles a project's references into its own output.
    | Suite
    /// The page the browser suites drive, `tests/browser/out`: the editor harness bundled, with an
    /// unminified asset set beside it, and the probes the suites install into every page.
    | Harness
    /// The suite compiled for the .NET CLR, `tests/Yession.Tests/bin/Debug`: where the browser
    /// suites run, since Playwright is a .NET driver and Fable never sees them.
    | ClrSuite
    /// The landing page, `dist/site`: the directory yession.dev serves.
    | Site

module private Target =

    /// What a target stands on. Only what it READS: an order kept for any other reason is a
    /// compile that waits for nothing.
    let needs (target: Target) : Target list =
        match target with
        | Target.Tools
        | Target.Packages -> []
        | Target.Server
        | Target.Client
        | Target.Suite
        | Target.Site -> [ Target.Tools; Target.Packages ]
        | Target.Assets
        | Target.Harness -> [ Target.Client ]
        | Target.Package _ -> [ Target.Server; Target.Assets ]
        | Target.ClrSuite -> [ Target.Packages ]

    let describe (target: Target) : string =
        match target with
        | Target.Tools -> "the tools"
        | Target.Packages -> "the package restore"
        | Target.Server -> "the server"
        | Target.Client -> "the browser client"
        | Target.Assets -> "the asset set"
        | Target.Package version -> sprintf "the npm package (%s)" version
        | Target.Suite -> "the test suite"
        | Target.Harness -> "the browser harness"
        | Target.ClrSuite -> "the test suite (.NET CLR)"
        | Target.Site -> "the landing page"

    /// How a target is made, given that everything it `needs` already has been.
    let produce (target: Target) =
        match target with
        | Target.Tools -> restoreTools ()
        | Target.Packages -> run "dotnet" [ "restore"; "Yession.slnx" ] |> ignore
        | Target.Server -> fable "app/main/Yession.Host.Main.fsproj" "app/out"
        | Target.Client -> fable "app/browser/Yession.Browser.fsproj" "app/out/browser"
        | Target.Assets ->
            buildAssets "app/out/public" true
            encodeAssets "app/out/public"
        | Target.Package version -> assemble version
        | Target.Suite -> fable "tests/Yession.Tests/Yession.Tests.fsproj" "tests/Yession.Tests/out"
        | Target.Harness ->
            Directory.CreateDirectory (Path.Combine (repoRoot, "tests/browser/out")) |> ignore
            run esbuild
                [ "app/out/browser/EditorHarness.js"; "--bundle"; "--format=esm"
                  "--outfile=tests/browser/out/harness.js" ]
            |> ignore
            // The probes every context the suite opens is given before any page script runs
            // (`Yession.App.Probes`). A classic script, because an init script is not a module.
            run esbuild
                [ "app/out/browser/Probes.js"; "--bundle"; "--format=iife"
                  "--outfile=tests/browser/out/probes.js" ]
            |> ignore
            // The shims a case installs into one page (`Yession.App.Shims`), classic for the
            // same reason.
            run esbuild
                [ "app/out/browser/Shims.js"; "--bundle"; "--format=iife"
                  "--outfile=tests/browser/out/shims.js" ]
            |> ignore
            // The harness renders the REAL shell (Plan 14), so it needs the real stylesheet:
            // without it every Tailwind class is inert, and any layout the browser tier measures
            // there — a phone viewport most of all — is a layout nobody will ever get.
            buildAssets "tests/browser/out" false
        // A target rather than the build `dotnet run` does on its way in, because that build was
        // the browser tier's longest step and nothing ran beside it: ninety seconds on a runner,
        // after the Fable compiles had finished and before the first case. Here it overlaps them.
        //
        // Beside Fable is safe where `build`'s solution build is not, for two reasons, both in
        // the arguments. `--no-restore`: the restore is `Packages`, so this writes nothing Fable
        // reads. And Debug: Fable cracks every project in Release (its default outside watch
        // mode), so the two write disjoint `obj/<configuration>` directories.
        | Target.ClrSuite -> run "dotnet" [ "build"; "tests/Yession.Tests/Yession.Tests.fsproj"; "--no-restore"; "-c"; "Debug" ] |> ignore
        | Target.Site -> buildSite ()

/// What this process has made, or is making. Once per PROCESS rather than per `make`, because a
/// verb that makes the tools before it probes the box and then makes what its suites need is
/// asking for the tools once, not twice.
let private started = Collections.Concurrent.ConcurrentDictionary<Target, Lazy<Threading.Tasks.Task>> ()

/// Make these targets and everything they stand on: each once, each the moment what it needs
/// exists. Fails only after everything already started has finished, naming every target that
/// could not be made — a compile error in the suite must not hide behind one in the client, and
/// a compile killed half way by somebody else's failure leaves a tree nobody should read.
let make (targets: Target list) =
    let failed = Collections.Concurrent.ConcurrentQueue<Target * exn> ()
    let rec made (target: Target) : Threading.Tasks.Task =
        let start (target: Target) =
            lazy
                (task {
                    do! Threading.Tasks.Task.WhenAll (Target.needs target |> List.map made |> Array.ofList)
                    do!
                        Threading.Tasks.Task.Run (
                            Action (fun () ->
                                let clock = Stopwatch.StartNew ()
                                printfn "make: %s" (Target.describe target)
                                try
                                    Target.produce target
                                    printfn "make: %s, done in %.0fs" (Target.describe target) clock.Elapsed.TotalSeconds
                                with ex ->
                                    failed.Enqueue (target, ex)
                                    reraise ())
                        )
                 }
                 :> Threading.Tasks.Task)
        started.GetOrAdd(target, fun t -> start t).Value
    try
        Threading.Tasks.Task.WhenAll(targets |> List.map made |> Array.ofList).Wait ()
    with :? AggregateException ->
        // A target this process already failed to make, asked for again, fails again with nothing
        // of this call's own to report.
        if failed.IsEmpty then failwith "make: something this needs could not be made earlier in this run"
        // Only the targets whose OWN making failed: everything above one of them failed with the
        // same exception, and saying so again would read as more faults than there are.
        for target, ex in failed do
            eprintfn "make: could not make %s:\n%s\n" (Target.describe target) ex.Message
        // The last line is the one a reader sees, below everything the failed children printed.
        // So a child a signal killed is named there, and the cause does not hide in a report
        // above it.
        let killed =
            failed
            |> Seq.choose (fun (target, ex) ->
                match ex with
                | ChildFailed (tool, code, _) ->
                    killedWhy code
                    |> Option.map (sprintf "\n%s: %s was killed (%s)." (Target.describe target) tool)
                | _ -> None)
            |> String.concat ""
        failwithf
            "make: %s%s"
            (failed |> Seq.map (fst >> Target.describe) |> String.concat ", " |> sprintf "could not make %s")
            killed

// --- build slots: one heavy build at a time across every sandbox on a daemon ------------------
//
// Every session's work sandboxes share one container VM, and a dotnet/Fable build peaks at
// 3.6–4.2 GB there. Two at once do not fit, and the kernel's OOM killer then takes the largest
// process on the VM, which is as often the OTHER session's build as this one's. So a heavy verb
// first takes a slot: an exclusive lock on one of N files on a path every sandbox mounts. The
// `nix-container-store` volume is that path (`/nix`, the `yession-nix` volume); every sandbox is
// on the same kernel, so a lock one container takes is a lock every other container sees.
//
// The lock is `flock`, through `FileShare.None` (.NET's Unix FileStream takes `LOCK_EX` for it).
// The kernel drops it when the descriptor closes, and it closes when the process dies, however
// it dies: an OOM kill or a SIGKILL never leaves a stale slot. .NET opens every file
// close-on-exec, so a child that outlives this script — an MSBuild node kept for reuse — does not
// keep the slot.
//
// Opt-in through the environment, so a laptop and CI pay nothing:
//   TASKS_BUILD_SLOTS          how many heavy builds may run at once. Unset: no limit, no lock
//                                (yession.yaml sets it for `dev`). `0`: no limit, for
//                                one run that must not wait.
//   TASKS_BUILD_SLOT_DIR       where the slot files are (default /nix/var/yession/build-slots).
//   TASKS_BUILD_SLOT_TIMEOUT   minutes to wait before failing (default 60; 0 waits for ever).
// What is NOT here is any limit on the build itself: no `-m:N`, no node-reuse switch, no GC
// setting. Those make every build slower to make a rare overlap smaller; this makes the overlap
// not happen, and leaves each build as fast as it was.

/// Set in this process, and so in every child, once a slot is held: a `check` that re-runs itself
/// under the keyring wrapper is the same build, and must not wait on its own slot.
let private slotHeldVar = "TASKS_BUILD_SLOT_HELD"

/// Who holds a slot, in words a waiting person can act on: the verb, the sandbox and its
/// container (docker's hostname is the container's short id, which `docker ps` shows), the pid
/// inside it, and since when.
let private slotHolder (verb: string) =
    let sandbox = Environment.GetEnvironmentVariable "YESSION_SANDBOX" |> Option.ofObj |> Option.defaultValue "?"
    sprintf
        "`%s` in sandbox %s on %s, pid %d, since %s"
        verb
        sandbox
        (Environment.MachineName)
        (Process.GetCurrentProcess ()).Id
        (DateTime.UtcNow.ToString "HH:mm:ss 'UTC'")

/// Run `body` holding one of the build slots, waiting for one when all are taken. A no-op when
/// the environment asks for no limit, or when a parent process already holds the slot.
let withBuildSlot (verb: string) (body: unit -> 'a) : 'a =
    let env name = Environment.GetEnvironmentVariable name |> Option.ofObj |> Option.filter (String.IsNullOrWhiteSpace >> not)
    let slots =
        match env "TASKS_BUILD_SLOTS" with
        | None -> 0
        | Some text ->
            match Int32.TryParse text with
            | true, n when n >= 0 -> n
            | _ -> failwithf "TASKS_BUILD_SLOTS=%s: give a whole number of builds (0 for no limit)" text
    if slots = 0 || (env slotHeldVar).IsSome then body () else
    let dir = env "TASKS_BUILD_SLOT_DIR" |> Option.defaultValue "/nix/var/yession/build-slots"
    let timeoutMin =
        match env "TASKS_BUILD_SLOT_TIMEOUT" with
        | None -> 60
        | Some text ->
            match Int32.TryParse text with
            | true, n when n >= 0 -> n
            | _ -> failwithf "TASKS_BUILD_SLOT_TIMEOUT=%s: give whole minutes (0 to wait for ever)" text
    let holderFile i = Path.Combine (dir, sprintf "slot-%d.holder" i)
    let holders () =
        [ for i in 0 .. slots - 1 -> try (File.ReadAllText (holderFile i)).Trim () with _ -> "?" ]
        |> String.concat "; "
    let tryTake () =
        [ 0 .. slots - 1 ]
        |> List.tryPick (fun i ->
            try Some (i, new FileStream (Path.Combine (dir, sprintf "slot-%d" i), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            with :? IOException -> None)
    // A slot directory this box cannot make is a box that cannot take part, and a build that
    // refused to run for that would be a worse failure than the one the slots prevent.
    let unusable = try Directory.CreateDirectory dir |> ignore; None with ex -> Some ex.Message
    if unusable.IsSome then
        eprintfn "build slot: cannot use %s (%s); building without waiting" dir unusable.Value
        body ()
    else
    let clock = Stopwatch.StartNew ()
    let rec take (said: string option) (saidAt: TimeSpan) =
        match tryTake () with
        | Some held -> held
        | None ->
            let now = holders ()
            if timeoutMin > 0 && clock.Elapsed.TotalMinutes >= float timeoutMin then
                failwithf
                    "build slot: waited %d min and every slot (%d) is still held by %s. Wait for it, or run with TASKS_BUILD_SLOTS=0 to build now and risk an out-of-memory kill"
                    timeoutMin slots now
            let again =
                if said <> Some now then
                    eprintfn "build slot: waiting for another session's build (held by %s) …" now
                    true
                elif clock.Elapsed - saidAt >= TimeSpan.FromMinutes 5.0 then
                    eprintfn "build slot: still waiting after %.0f min (held by %s) …" clock.Elapsed.TotalMinutes now
                    true
                else false
            Threading.Thread.Sleep 1000
            take (Some now) (if again then clock.Elapsed else saidAt)
    let i, lock = take None TimeSpan.Zero
    if clock.Elapsed.TotalSeconds >= 1.0 then
        eprintfn "build slot: got it after %.0fs" clock.Elapsed.TotalSeconds
    use _ = lock
    let me = slotHolder verb
    (try File.WriteAllText (holderFile i, me) with _ -> ())
    Environment.SetEnvironmentVariable (slotHeldVar, me)
    try body ()
    finally Environment.SetEnvironmentVariable (slotHeldVar, null)

// --- the verbs over it -----------------------------------------------------------------------

/// The tools and `node_modules` — what every other verb calls first. Not the package restore,
/// which is part of whatever needs it.
let restore () = make [ Target.Tools ]

/// Everything that ships, compiled: the server, the client, and the asset set.
let compile () = make [ Target.Server; Target.Client; Target.Assets ]

/// The npm package, assembled from what `compile` makes.
let stage (version: string) = make [ Target.Package version ]

// The whole solution compiled for .NET, and then the JavaScript. `lint` sends its reader here
// when the source did not compile, so this has to report what the compiler says about EVERY
// project — a fault in the suite or an analyzer included — and not only about the ones that
// compile to what ships.
//
// Outside the graph, and before it rather than beside it, because nothing the graph makes reads
// an assembly — and because MSBuild writing every project's `obj/` while Fable reads them is two
// processes racing over one directory, which no order written in `needs` could express.
let build () =
    make [ Target.Tools; Target.Packages ]
    run "dotnet" [ "build"; "Yession.slnx" ] |> ignore
    compile ()

// --- start / dev: run the Session locally --------------------------------------------

// The resources profile a session this repository runs for itself is under — the suites'
// and a local `start`/`dev`'s. A session's own sandboxes are the ones its operator declares,
// so without one it would have no `default` to open a terminal in.
//
// That operator also grants the dev shell's base tools to `default`, as `tools`. A confined
// sandbox has only its grants on PATH (`policyFor` in `app/Sandboxes.fs`). yession's file
// tools run coreutils, grep and find there (`FileJobs.programs`), and terminal cases run
// `sleep` and `seq`. A grant is a store path, which a file in the tree cannot name. So the
// profile is `tests/resources.yaml` with that grant written in, under `tests/out`.
let ownProfile () : string =
    let source = Path.Combine (repoRoot, "tests", "resources.yaml")
    let directories =
        (Environment.GetEnvironmentVariable "PATH" |> Option.ofObj |> Option.toList)
        |> List.collect (fun path -> path.Split ':' |> List.ofArray)
    // One leaf for each package: its directory goes on PATH, and every program beside it.
    // An exec grant names the file the kernel checks, never a link to it.
    let leaf (program: string) =
        match directories |> List.map (fun dir -> Path.Combine (dir, program)) |> List.tryFind File.Exists with
        | None -> failwithf "no %s on PATH, and the suites' profile grants it to `default`" program
        | Some found ->
            match (FileInfo found).ResolveLinkTarget true with
            | null -> Path.GetFullPath found
            | target -> target.FullName
    let leaves = [ "sleep"; "grep"; "find" ] |> List.map leaf |> List.distinct |> String.concat ", "
    let text = File.ReadAllText source
    let granted =
        text
            .Replace("\nresources:\n", sprintf "\nresources:\n  tools:\n    exec: [ %s ]\n" leaves)
            .Replace("wants: [ github-git ]", "uses: [ tools ]\n    wants: [ github-git ]")
    if granted.Contains "exec:" && granted.Contains "uses: [ tools ]" then
        let written = Path.Combine (repoRoot, "tests", "out", "resources.yaml")
        Directory.CreateDirectory (Path.GetDirectoryName written) |> ignore
        File.WriteAllText (written, granted)
        written
    else
        failwithf "%s changed shape: it has no `resources:` line or no `wants: [ github-git ]` for the tools grant" source

let private underOwnProfile () =
    Environment.SetEnvironmentVariable ("YESSION_SESSION_RESOURCES", ownProfile ())

// `dev`: the Manager, rebuilt and restarted as you edit. Each step is the watch mode of the tool
// that already does it, so an edit costs what it changed:
//
//   fable        one watch for the server and one for the client. `--watchDelay` is how long it
//                waits for a second edit before it compiles, 200ms unless told.
//   esbuild      the browser programs, not minified and with no compressed copies.
//   tailwindcss  the stylesheets.
//   node         starts the Manager again when its modules or the asset set change. The Manager
//                reads the set once, at boot, so a new set needs a new process.
//
// `--run` starts esbuild and node after the first compile, when there is something to read.
//
// All of it is under `app/out/dev`, apart from what `build` and `check` write: a watch stopped
// half way through a write leaves nothing that they would read.
let dev () =
    let out = "app/out/dev"
    // Fable writes a module of `app/` one directory ABOVE the output of `app/main`.
    let server = out + "/server"
    let browser = out + "/browser"
    let assets = out + "/assets"
    let at (file: AssetFile) = assets + "/" + AssetFile.path file
    make [ Target.Tools; Target.Packages ]
    underOwnProfile ()
    Environment.SetEnvironmentVariable ("YESSION_ASSETS", Path.Combine (repoRoot, assets))
    Environment.SetEnvironmentVariable ("YESSION_SPAWN_MAIN", Path.Combine (repoRoot, server, "SessionMain.js"))
    let fable (project: string) (outDir: string) (first: string list) =
        dropStalePackages project outDir
        "dotnet", [ "fable"; "watch"; project; "-o"; outDir; "--noRestore"; "--watchDelay"; "20"; "--run" ] @ first
    let sources = AssetFile.all |> List.map (fun file -> file, sourceOf file)
    for file, source in sources do
        if source = AssetSource.Vendored then vendor assets file
    // One esbuild for the programs. `iife` for all of them: a module script runs one as it is,
    // and one process takes one format.
    let programs =
        sources
        |> List.choose (function
            | file, AssetSource.Program (entry, _) ->
                Some (sprintf "%s=%s/%s.js" (Path.ChangeExtension (AssetFile.path file, null)) browser entry)
            | _ -> None)
    let sheets =
        sources
        |> List.choose (function
            | file, AssetSource.Sheet sheet -> Some (tailwind, [ "-i"; sheet; "-o"; at file; "--watch=always" ])
            | _ -> None)
    together
        ([ fable
               "app/main/Yession.Host.Main.fsproj"
               (server + "/main")
               [ "node"; "--watch-path=" + server; "--watch-path=" + assets; "--watch-preserve-output"
                 server + "/main/Main.js"; "--auth"; "localhost" ]
           fable
               "app/browser/Yession.Browser.fsproj"
               browser
               ([ esbuild ] @ programs @ [ "--bundle"; "--format=iife"; "--outdir=" + assets; "--watch=forever" ]) ]
         @ sheets)

// --- boot-smoke: run a yession bin with ephemeral ports and assert it comes up ---------------

// What each bin says when it is up, quoted once so a caller cannot smoke the wrong line.
let managerReady = "management UI at"
// Both examples are MCP servers, and both announce their control url the same way. One
// string, because "the provider is up" is one fact however the provider was written.
let providerReady = "MCP at"

// The Manager's smoke arguments. `--secrets ephemeral` matches the throwaway data dir: a smoke
// boot has no business minting a KEK in the developer's real Keychain, and it makes the boot
// behave the same on a laptop (credential manager present) as in CI (absent). It is also the
// only place anything proves the flag STRING reaches its resolver — `Interop.argValue` is an
// [<Emit>] over process.argv that no unit test can drive.
//
// A CALL-SITE argument rather than something `bootSmoke` adds: the verb smokes other bins too,
// and `--secrets` means nothing to them. Same for the scratch data dir and port 0 beside it,
// which is why this takes the dir `bootSmoke` made: they are the Manager's options now, and
// the serial and jumpstarter providers still take their port from their own variable.
let managerSmokeArgs (dataDir: string) =
    [ "--secrets"; "ephemeral"; "--data-dir"; dataDir; "--port"; "0" ]

/// A throwaway Manager's data dir: under the repository (ignored), never under `/tmp`, because
/// the default srt sandbox refuses a session home there and `set_shell_profile` then fails.
/// Given to `run`, and deleted when it returns however it returns.
let withScratchDataDir (run: string -> 'a) : 'a =
    let dataDir = Path.Combine (repoRoot, ".yession-scratch", Guid.NewGuid().ToString "N")
    Directory.CreateDirectory dataDir |> ignore
    try run dataDir
    finally try Directory.Delete (dataDir, true) with _ -> ()

// Local runs are single-machine, so the loopback trust rule is the right default here;
// the shipped binary defaults to `--auth none` (deny) until the operator chooses.
//
// `start --scratch` is the same Manager made disposable — the smoke's options, so it takes a
// port of its own (the address is on its `management UI at` line), keeps nothing, and leaves
// alone whatever Manager this machine already runs on 8321. What to run in a background
// terminal when a loop needs one Manager across several pictures (`frames --manager`).
let start (args: string list) =
    // The slot is for the build, not for the Manager it then runs for as long as you like.
    withBuildSlot "start" build
    underOwnProfile ()
    let manager = [ "app/out/Main.js"; "--auth"; "localhost" ]
    if List.contains "--scratch" args then withScratchDataDir (fun dataDir -> exec "node" (manager @ managerSmokeArgs dataDir))
    else exec "node" manager

/// Every command the package offers answers `--version`.
///
/// The cheap half of a smoke, and the only half some bins can have: `yession-session` cannot
/// boot without a launch envelope a Manager mints, so asking it to serve would test the envelope
/// rather than the shim. What this proves is that the shim exists, that its entry resolves, and
/// that the bundle behind it loads — which is what was missing when a package shipped a bin
/// nothing ever ran. It asks the product's own contract (`Cli.fs` gives every bin `--version`
/// from one boundary) rather than an affordance invented for a build.
///
/// The nix package asks the same question of its own wrappers, in the derivation that makes them
/// (`nix/packages.nix`). This is the npm side of it, for the two artefacts nix never sees: the
/// staged tree and a clean install of the tarball.
let versionSmoke (what: string) (commandFor: string -> string * string list) =
    for name, _ in packagedBins do
        let command, arguments = commandFor name
        let version = run command (arguments @ [ "--version" ])
        printfn "version-smoke: %s %s -> %s" what name version

/// A bin started and seen to be UP: spawned in the repository root, and returned once it has
/// printed `ready` — with the line that said so, which is where a bin on port 0 says which port
/// it got. Fails, saying which, when the bin EXITS first or stays silent past 30 seconds.
///
/// Both halves of that are what hand-written boots got wrong. A background `&` and an
/// `until curl …` loop waits for ever on a bin that died at launch, and sends whatever it said
/// on the way out to a log nobody reads: in session NR5KB8B5 the Manager refused a variable it
/// no longer reads, exited in a second, and an agent polled the wait loop for thirteen minutes.
/// So nothing here waits on a port. It waits on the bin's own account of itself, and the exit
/// that ends the wait early is reported with its code while stderr — inherited, never captured
/// — is already on the screen saying why.
///
/// Stdout is read ASYNCHRONOUSLY and for as long as the process lives, because a caller that
/// keeps the bin running (`frames --boot`) would otherwise fill the pipe and stall the bin on
/// its next line. What it said is KEPT and printed only when the boot fails — a Manager's
/// telemetry is pages of it, and on success the one line worth showing is the ready line.
let booted
    (ready: string)
    (environment: (string * string) list)
    (command: string)
    (arguments: string list)
    : Process * string =
    // A command with a path separator (e.g. ./result/bin/yession) resolves to an absolute path;
    // a bare name (node) is left for PATH lookup.
    let command = if command.Contains "/" then Path.GetFullPath command else command
    let psi = ProcessStartInfo (command)
    arguments |> List.iter psi.ArgumentList.Add
    psi.WorkingDirectory <- repoRoot
    psi.RedirectStandardOutput <- true
    psi.UseShellExecute <- false
    for name, value in environment do
        psi.EnvironmentVariables.[name] <- value
    let p = new Process (StartInfo = psi)
    let seen = new System.Threading.ManualResetEventSlim (false)
    let readyLine = ref ""
    let said = Collections.Concurrent.ConcurrentQueue<string> ()
    p.OutputDataReceived.Add (fun e ->
        if not (isNull e.Data) && not seen.IsSet then
            said.Enqueue e.Data
            if e.Data.Contains ready then
                readyLine.Value <- e.Data
                seen.Set ())
    p.Start () |> ignore
    p.BeginOutputReadLine ()
    let deadline = DateTime.UtcNow.AddSeconds 30.0
    while not seen.IsSet && not p.HasExited && DateTime.UtcNow < deadline do
        seen.Wait 100 |> ignore
    if seen.IsSet then
        printfn "%s" readyLine.Value
        p, readyLine.Value
    else
        said |> Seq.iter (printfn "[%s] %s" (Path.GetFileName command))
        let why =
            if p.HasExited then sprintf "exited (%s) before it printed %s" (diedOf p.ExitCode) ready
            else sprintf "never printed %s in 30s" ready
        try p.Kill true with _ -> ()
        failwithf "%s %s %s" command (String.concat " " arguments) why

// Reused by `package`, `install-smoke`, and CI's nix-package job: spawn the given command with
// an ephemeral data dir + port 0, and assert it prints `ready` before a deadline. A bin that
// cannot boot never passes the gate.
//
// The readiness line is a PARAMETER because not everything bootable announces the same thing:
// the Manager serves the management UI, an example provider serves an MCP endpoint and names
// itself. Hard-coding the Manager's line once made a bin unsmokeable, and an unsmokeable bin
// is how one of them shipped unwrapped.
let bootSmoke (ready: string) (command: string) (arguments: string -> string list) =
    let dataDir = Path.Combine (Path.GetTempPath (), "yession-boot-" + Guid.NewGuid().ToString "N")
    Directory.CreateDirectory dataDir |> ignore
    let p, _ =
        booted
            ready
            [ "YESSION_SERIAL_PORT", "0"; "JUMPSTARTER_PROVIDER_PORT", "0" ]
            command
            (arguments dataDir)
    printfn "boot-smoke: %s booted and printed %s" command ready
    try p.Kill true with _ -> ()

// --- package: restore + stage + boot smoke + npm pack ----------------------------------------

/// Each package an npm lockfile pins, `node_modules/…` path to version. The root entry (`""`) is
/// the project itself and is left out.
let private lockedVersions (lockfile: string) : Map<string, string> =
    use doc = Text.Json.JsonDocument.Parse (File.ReadAllText lockfile)
    [ for entry in doc.RootElement.GetProperty("packages").EnumerateObject () do
        if entry.Name <> "" then
            match entry.Value.TryGetProperty "version" with
            | true, version -> yield entry.Name, version.GetString ()
            | _ -> () ]
    |> Map.ofList

/// The shrinkwrap the tarball ships, beside the manifest in `dist/npm`.
let private shrinkwrapOf (dir: string) = Path.Combine (dir, "npm-shrinkwrap.json")

/// Pin the production tree the tarball installs to the one `check` ran: `dist/npm`'s manifest
/// over the repository's own package-lock.json, pruned to what that manifest needs, as
/// `npm-shrinkwrap.json`. Without it, an install resolves the manifest's `^` ranges afresh and
/// picks versions CI never ran, with install scripts on.
///
/// Which is why the documented install is `npm ci --omit=dev` in the EXTRACTED tarball, then
/// `npm i -g` of that directory (docs/deployment/install.md, "Installing a release"), and never
/// `npm i -g <tarball>`. npm honours a dependency's shrinkwrap only when its manifest carries
/// `_hasShrinkwrap`, which only a registry packument sets: pacote strips `_` fields from a
/// tarball's own package.json, so a tarball installed by path or URL floats, shrinkwrap or not.
/// `npm ci` in the extracted directory reads the shrinkwrap as the ROOT lockfile, which it
/// honours. `install-smoke` installs the same way and holds the result to the shrinkwrap.
///
/// The cost is the point: a fix in a transitive dependency reaches an operator through a Yession
/// release, never through reinstalling alone.
///
/// `--package-lock-only --offline`: npm reconciles the lock against the manifest and fetches
/// nothing, so a manifest the lock cannot satisfy fails here rather than resolving a new version.
/// npm writes the tree; nobody writes it by hand. Then every pinned version is held to the lock,
/// so "the tree `check` ran" is checked rather than trusted to npm's reconciliation.
///
/// In `package`, not in `assemble`: the Nix build runs `stage` offline and ships its own
/// `node_modules`, and has no use for a file only an npm install reads.
let private shrinkwrap () =
    let repoLock = Path.Combine (repoRoot, "package-lock.json")
    File.Copy (repoLock, Path.Combine (pkg, "package-lock.json"), true)
    runIn pkg "npm" [ "install"; "--package-lock-only"; "--ignore-scripts"; "--offline"; "--no-audit"; "--no-fund" ] |> ignore
    runIn pkg "npm" [ "shrinkwrap"; "--offline" ] |> ignore
    let pinnedHere = lockedVersions (shrinkwrapOf pkg)
    let locked = lockedVersions repoLock
    let drifted =
        [ for KeyValue (path, version) in pinnedHere do
            match Map.tryFind path locked with
            | Some lockedVersion when lockedVersion = version -> ()
            | Some lockedVersion -> yield sprintf "%s: %s, where package-lock.json has %s" path version lockedVersion
            | None -> yield sprintf "%s: %s, which package-lock.json does not pin" path version ]
    if not drifted.IsEmpty then
        failwithf "package: npm-shrinkwrap.json does not match package-lock.json:\n  %s" (String.concat "\n  " drifted)
    printfn "package: npm-shrinkwrap.json pins %d packages, each at package-lock.json's version" pinnedHere.Count

let package (version: string) =
    stage version
    shrinkwrap ()
    // Every shim the manifest offers runs, then the Manager's boots (it self-sets
    // YESSION_SPAWN_MAIN); externals resolve from the repo node_modules two levels up from
    // dist/npm.
    versionSmoke "staged" (fun name -> "node", [ Path.Combine (pkg, "bin/" + name + ".js") ])
    bootSmoke managerReady "node" (fun dataDir -> [ Path.Combine (pkg, "bin/yession-manager.js") ] @ managerSmokeArgs dataDir)
    let packed = runIn pkg "npm" [ "pack"; "--pack-destination"; dist ] |> fun out -> out.Split('\n') |> Array.last
    printfn "packaged dist/%s" (Path.GetFileName (packed.Trim ()))

// --- install-smoke: prove a clean npm install pulls the native deps and boots ----------------

/// The install itself, as docs/deployment/install.md tells an operator to do it, retried: the tarball
/// extracted into a directory of its own, `npm ci --omit=dev` there, and `npm i -g` of that
/// directory into a scratch global prefix. Answers the install directory and the global `bin`.
///
/// A clean install reaches a host this repository does not own: the registry. Every native
/// addon now comes from it too — node-datachannel ships its prebuilt binary as a per-platform
/// optional package (`@node-datachannel/linux-x64-gnu`, …), not from GitHub release assets an
/// install script fetched — but the registry still has bad minutes, and they arrive here as
/// "the published package does not install".
///
/// So the FETCH (`npm ci`) is retried, which is what a person installing the package does, and
/// each attempt gets a fresh directory so a half-populated tree is never what the next one reads.
/// The global link fetches nothing, so it runs once, after.
/// What the install was worth is still decided by the assertions below it rather than by
/// this exit code: a package that resolves but carries no addon fails there, retries or no.
///
/// A fetch can also STALL rather than fail, and a retry never sees that: the attempt simply does
/// not end. So the attempts share one deadline, which a stalled one spends.
let private installed (tgz: string) : string * string =
    let attempts = 3
    let pause (n: int) = TimeSpan.FromSeconds (10.0 * float n)
    // THE ATTEMPTS' BUDGET, made of the retry policy above so that it moves when that does.
    // Measured on CI from 3 to 17 Oct 2026: release.yml's `install-smoke` step took 13-32s in 260
    // `package:npm` jobs. The install is most of it: in the slowest, 32s in all, npm said `added
    // 191 packages in 26s`, and the rest was the boot smoke.
    //
    // So each attempt is allowed 65s, two and a half times that install, and the budget is three
    // of those with both pauses between them: 225s. Three attempts that each fail slowly still
    // fit, which a budget sized for one would not let them. It sits far under `package:npm`'s
    // 25 minutes, whose steps before this one took at most 247s.
    let budget : Bound =
        { Step = "install-smoke: npm ci"
          BudgetMs = attempts * 65_000 + ([ 1 .. attempts - 1 ] |> List.sumBy (fun n -> int (pause n).TotalMilliseconds))
          Basis =
            sprintf
                "65s for each of %d attempts and the pauses between them, two and a half times the slowest install on CI (`installed` in tasks.fsx has the measurements)"
                attempts
          Next =
            "A stalled install is a fetch that never answered: the registry, or the release assets a native addon's\n\
             install script downloads. Run `install-smoke` again; each attempt starts on a fresh directory. If it\n\
             stalls again, extract the tgz and watch which fetch hangs: `npm ci --omit=dev --loglevel http` in it." }
    let rec attempt (n: int) : string =
        let root = Path.Combine (Path.GetTempPath (), "yession-install-" + Guid.NewGuid().ToString "N")
        let dir = Path.Combine (root, "yession")
        Directory.CreateDirectory dir |> ignore
        runIn dir "tar" [ "-xzf"; tgz; "--strip-components=1" ] |> ignore
        match runInherit dir "npm" [ "ci"; "--omit=dev" ] with
        | 0 -> root
        | code ->
            try Directory.Delete (root, true) with _ -> ()
            if n = attempts then
                failwithf "install-smoke: npm ci failed on all %d attempts (last exit %d)" attempts code
            let pause = pause n
            printfn
                "install-smoke: npm ci failed (exit %d) on attempt %d of %d; again in %.0fs, in a fresh directory"
                code n attempts pause.TotalSeconds
            Threading.Thread.Sleep pause
            attempt (n + 1)
    let root = bounded budget (fun () -> attempt 1)
    let dir = Path.Combine (root, "yession")
    let globalPrefix = Path.Combine (root, "global")
    run "npm" [ "install"; "--global"; "--prefix"; globalPrefix; dir ] |> ignore
    dir, Path.Combine (globalPrefix, "bin")

/// Every package the tarball's shrinkwrap pins is installed at that version, at the path it pins
/// it under: `npm ci` lays the tree out exactly as the lockfile says. An optional package for
/// another platform (the SDK's other `claude` binaries) is pinned and rightly absent; a required
/// one that is absent is a failure.
let private installedAsShrinkwrapped (dir: string) =
    let shrinkwrap = shrinkwrapOf dir
    if not (File.Exists shrinkwrap) then
        failwith "install-smoke: the tarball carries no npm-shrinkwrap.json, so an install resolves a tree CI never ran"
    use doc = Text.Json.JsonDocument.Parse (File.ReadAllText shrinkwrap)
    let wrong =
        [ for entry in doc.RootElement.GetProperty("packages").EnumerateObject () do
            match entry.Name, entry.Value.TryGetProperty "version" with
            | "", _ | _, (false, _) -> ()
            | path, (true, pinned) ->
                let optional =
                    match entry.Value.TryGetProperty "optional" with
                    | true, flag -> flag.ValueKind = Text.Json.JsonValueKind.True
                    | _ -> false
                let manifest = Path.Combine (dir, path, "package.json")
                match File.Exists manifest with
                | false when optional -> ()
                | false -> yield sprintf "%s: pinned at %s, not installed" path (pinned.GetString ())
                | true ->
                    use installed = Text.Json.JsonDocument.Parse (File.ReadAllText manifest)
                    let version = installed.RootElement.GetProperty("version").GetString ()
                    if version <> pinned.GetString () then
                        yield sprintf "%s: pinned at %s, installed at %s" path (pinned.GetString ()) version ]
    if not wrong.IsEmpty then
        failwithf "install-smoke: the installed tree is not the one the tarball's shrinkwrap pins:\n  %s" (String.concat "\n  " wrong)
    printfn "install-smoke: the installed tree is the shrinkwrapped one"

let installSmoke (tgz: string) =
    let tgz = Path.GetFullPath tgz // a bare dist/x.tgz looks like a GitHub owner/repo to npm.
    let dir, bin = installed tgz
    installedAsShrinkwrapped dir

    // The SDK's native `claude` binary is an optional dep keyed by platform (…-linux-x64 etc.);
    // assert one such package resolved, without hard-coding the arch suffix.
    let scope = Path.Combine (dir, "node_modules/@anthropic-ai")
    let claudePulled =
        Directory.Exists scope
        && Directory.GetDirectories (scope, "claude-agent-sdk-*")
           |> Array.exists (fun d -> File.Exists (Path.Combine (d, "claude")))
    if not claudePulled then failwith "install-smoke: native claude binary was not pulled by npm"

    // node-datachannel's addon is an optional dep keyed by platform too (since 0.33): assert
    // one `@node-datachannel/<platform>` package resolved with its `.node`, the same way.
    let ndcScope = Path.Combine (dir, "node_modules/@node-datachannel")
    let ndcPulled =
        Directory.Exists ndcScope
        && Directory.GetDirectories ndcScope
           |> Array.exists (fun d -> (Directory.GetFiles (d, "*.node")).Length > 0)
    if not ndcPulled then failwith "install-smoke: node-datachannel's native addon was not pulled by npm"

    // Over what npm ACTUALLY linked into the global bin, so a manifest that offers a command npm
    // did not install is a failure here rather than a missing command on somebody's PATH.
    versionSmoke "installed" (fun name -> Path.Combine (bin, name), [])
    bootSmoke managerReady "node" (fun dataDir -> [ Path.Combine (bin, "yession-manager") ] @ managerSmokeArgs dataDir)
    printfn "install-smoke: native deps resolved and the installed package booted"

// --- example: build a standalone example integration -----------------------------------------

// The examples are NOT part of the product: `stage` never sees them, the npm package does not
// carry them, and the Nix installable does not wrap them. That separation is the whole point —
// an example that quietly rides the product's build is not demonstrating anything a reader
// could reproduce.
//
// They are built here anyway, because an example that does not compile is worse than none, and
// because the suite drives one of them. The bundle keeps `serialport` external for the same
// reason the product's does: a native addon cannot be bundled, it resolves at run time.
//
// An example is built the way ITS OWN ecosystem builds one, which is the point of the
// examples at all: the F# one goes through Fable and esbuild, the Python one through uv. What
// they owe this verb is identical and small — compile, and then BOOT, because an example that
// does not start is worse than none.
let private pythonExample (dir: string) (name: string) =
    // `uv sync` against the committed lock, so the suite runs the resolution the author had
    // rather than whatever PyPI holds today. (The DEPLOYMENT resolves fresh from the ranges
    // in pyproject.toml — uvx from a git ref never sees a lock — which is why those ranges
    // are pinned where the API is not stable.)
    exec "uv" [ "sync"; "--project"; dir; "--all-groups" ]
    printfn "testing example %s" name
    exec "uv" [ "run"; "--project"; dir; "pytest"; "-q" ]
    bootSmoke providerReady "uv" (fun _ -> [ "run"; "--project"; dir; name + "-provider" ])
    printfn "built and tested examples/%s" name

let example (name: string) =
    let dir = Path.Combine (repoRoot, "examples", name)
    if not (Directory.Exists dir) then
        let available =
            Directory.GetDirectories (Path.Combine (repoRoot, "examples"))
            |> Array.map Path.GetFileName
            |> String.concat ", "
        failwithf "no example called '%s' (have: %s)" name available
    if File.Exists (Path.Combine (dir, "pyproject.toml")) then pythonExample dir name else

    // The fourth shape: shell scripts an operator installs where the product will run them
    // (examples/nix-store). Nothing to build, so the verb does what a build would have
    // caught — a script `sh` cannot parse. What they DO is proved by the suite
    // (`DevContainer.fs`), which needs docker and a nix image, which is why not here.
    let scripts =
        Directory.GetFiles dir
        |> Array.filter (fun path -> (File.ReadLines path |> Seq.tryHead) = Some "#!/bin/sh")
    if scripts.Length > 0 then
        for script in scripts do
            run "sh" [ "-n"; script ] |> ignore
        printfn "examples/%s: %d scripts parse; nothing to build — see its README" name scripts.Length
    else

    // The third shape: plain Node, no dependencies, nothing to bundle. There is no build to
    // run, so the verb does what a build would have caught — a file node cannot parse — and
    // says so. What the example DOES is proved by the suite (`ProxyMap.fs`), which needs a
    // Manager to drive it against, which is why it is not smoked here.
    let plain = Path.Combine (dir, "main.mjs")
    if File.Exists plain then
        run "node" [ "--check"; plain ] |> ignore
        printfn "examples/%s/main.mjs parses; nothing to build — run it with node, see its README" name
    else

    let project = Directory.GetFiles (dir, "*.fsproj") |> Array.exactlyOne
    make [ Target.Tools; Target.Packages ]
    printfn "building example %s" name
    run "dotnet" [ "build"; project ] |> ignore
    let out = Path.Combine (dir, "out")
    fable project out
    // Fable mirrors the project's own source layout under `-o`, so the entry is wherever
    // `Main.fs` sat rather than at the root — found rather than assumed, so an example is free
    // to lay its sources out however reads best. `fable_modules` is excluded because the
    // copied packages have `Main.js` files of their own.
    let entry =
        Directory.GetFiles (out, "Main.js", SearchOption.AllDirectories)
        |> Array.filter (fun path -> not (path.Contains "fable_modules"))
        |> function
            | [| one |] -> one
            | [||] -> failwithf "example %s: no Main.js under %s — is the entry module called Main?" name out
            | many -> failwithf "example %s: %d candidate entries under %s" name many.Length out
    Directory.CreateDirectory (Path.Combine (dir, "dist")) |> ignore
    let outFile = Path.Combine (dir, "dist/main.js")
    run esbuild
        [ entry; "--bundle"; "--platform=node"; "--format=esm"
          "--external:serialport"; sprintf "--outfile=%s" outFile ]
    |> ignore
    // A build is not a boot, here for the same reason it is not one for the product's bins.
    bootSmoke providerReady "node" (fun _ -> [ outFile ])
    printfn "built examples/%s/dist/main.js" name

// --- check: capability-gated test orchestration ----------------------------------------------

let private hasAny (caps: Set<string>) names = names |> List.exists caps.Contains

// Ask the box whether it really has a capability, by running the cheapest command that can
// only succeed if it does. A missing binary, a non-zero exit and a hang all answer false.
//
// The deadline is a parameter because one probe is not cheap: resolving a Python environment
// fetches wheels the first time, and thirty seconds would make `check Jumpstarter` refuse on a
// cold cache and pass on a warm one — a capability that depends on what you did yesterday.
//
// `probeFailure` runs it and answers WHY as well as whether (`None` is a pass). A probe that only
// says no sends a person to rerun it by hand to learn what the box refused; `probeWithin` is the
// yes-or-no of it.
let private probeFailure (timeoutMs: int) (command: string) (arguments: string list) : string option =
    try
        let psi = ProcessStartInfo command
        arguments |> List.iter psi.ArgumentList.Add
        psi.WorkingDirectory <- repoRoot
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        use p = Process.Start psi
        // Both pipes are read as the probe runs, so one that fills a pipe is not left blocked on it.
        let said = p.StandardError.ReadToEndAsync ()
        p.StandardOutput.ReadToEndAsync () |> ignore
        if p.WaitForExit timeoutMs then
            if p.ExitCode = 0 then None
            else
                said.Wait 2000 |> ignore
                let lines =
                    if said.IsCompletedSuccessfully then
                        said.Result.Split '\n' |> Array.map (fun line -> line.Trim ()) |> Array.filter (fun line -> line <> "")
                    else [||]
                let detail = lines |> Array.truncate 3 |> String.concat " / "
                Some (if detail = "" then sprintf "`%s` exited %d, saying nothing" command p.ExitCode else detail)
        else
            p.Kill true
            Some (sprintf "`%s` gave no answer in %ds" command (timeoutMs / 1000))
    with e -> Some e.Message

let private probeWithin (timeoutMs: int) (command: string) (arguments: string list) =
    probeFailure timeoutMs command arguments |> Option.isNone

let private probeSucceeds (command: string) (arguments: string list) = probeWithin 30000 command arguments

// `docker info` talks to the daemon over the same socket / DOCKER_HOST the dockerode backend
// uses, so it answers the question the suites care about (not merely "is the socket file
// there").
let private dockerReachable () = probeSucceeds "docker" [ "info" ]

// For Nix the CLI being there is the whole question: the invocations below pass
// `--extra-experimental-features nix-command` themselves, so a box that never opted into the
// new CLI still runs the gate rather than failing on an unrecognised subcommand.
let private nixAvailable () = probeSucceeds "nix" [ "--version" ]

// A pty is probed by OPENING one, not by looking for the addon's file. `require` succeeding
// proves the package resolved; it does not prove the compiled `.node` beside it matches this
// Node's ABI, and it certainly does not prove the kernel will hand out a pty — which is the
// thing the suites need and the thing a container can be configured without.
let private ptyAvailable () =
    probeSucceeds
        "node"
        [ "-e"
          "const p=require('node-pty');const t=p.spawn('/bin/sh',['-c','exit 0'],{cols:80,rows:24});t.kill()" ]

// The live agent suites need a real credential; the SDK reads either of these.
// A GitHub token, and a GitHub that ACCEPTS it. Asked of this repository, which is public and
// answers anybody — so a 200 with the token attached says the token is good (a bad one is a
// 401 even here), not merely that the repository exists. HttpClient follows HTTPS_PROXY, which
// is what lets a sandbox whose proxy holds the real credential behind a placeholder count.
let private githubAccepts () =
    match Environment.GetEnvironmentVariable "GITHUB_TOKEN" with
    | null | "" -> false
    | token ->
        try
            use client = new Net.Http.HttpClient (Timeout = TimeSpan.FromSeconds 30.0)
            use request =
                new Net.Http.HttpRequestMessage (Net.Http.HttpMethod.Get, "https://api.github.com/repos/trinketworks/yession")
            request.Headers.UserAgent.ParseAdd "yession-check"
            request.Headers.Authorization <- Net.Http.Headers.AuthenticationHeaderValue ("Bearer", token)
            use response = client.Send request
            response.IsSuccessStatusCode
        with _ -> false

let private agentCredentials () =
    [ "ANTHROPIC_API_KEY"; "CLAUDE_CODE_OAUTH_TOKEN" ]
    |> List.exists (fun name -> not (String.IsNullOrEmpty (Environment.GetEnvironmentVariable name)))

// The srt backend confines with bubblewrap on Linux and Seatbelt on macOS. Seatbelt is part
// of the OS, so darwin always has the capability. On Linux, bubblewrap, socat (the bridge into
// the unshared network namespace), ripgrep (srt refuses to start a sandbox without one) and
// util-linux's setsid (a terminal's shell takes its pty with it) have to be there, and being
// installed is not the same as WORKING: bwrap needs unprivileged user namespaces, and what it
// may do inside them depends on who runs it.
//
// So the probe asks srt. It runs `true` through srt's own command line, configured as a session
// configures srt, and srt builds the bwrap profile itself. THE PROFILE IS NOT RESTATED HERE.
// It was: a pair of nested `bwrap --cap-drop ALL … --unshare-user` calls standing in for srt's,
// and srt does not issue that pair. For a uid-0 caller it adds `--cap-add CAP_SETFCAP`
// (`capabilityArgs` in srt's linux-sandbox-utils.js). Without it this kernel refuses the nested
// namespace's uid map ("bwrap: setting up uid map: Operation not permitted"). The copy lacked
// the flag, so `check Srt` refused a root container where srt's strict profile runs, and any
// other copy goes stale the same way at srt's next release.

/// Whether the run configures srt's WEAKER nesting profile (`enableWeakerNestedSandbox`), under
/// which a command sees the host's `/proc` instead of a fresh one; docs/GAPS.md says what else
/// does and does not change. Read as `SrtSandbox.toolsFrom` reads it, so the probe below runs the
/// profile a session on this box would.
let private weakNesting () =
    (match Environment.GetEnvironmentVariable "YESSION_NESTED_SANDBOX" with null -> "" | v -> v.Trim().ToLowerInvariant ()) = "weak"

/// srt's own command line, in the package `restore` installs.
let private srtCli = Path.Combine (repoRoot, "node_modules", "@anthropic-ai", "sandbox-runtime", "dist", "cli.js")

/// The settings file the probe hands srt's command line: the fields of the config a session builds
/// (`toJs` in app/Sandboxes.fs) that decide WHICH profile srt builds. Those are the tools it runs
/// and the weak-nesting flag, which is absent when strict, as `toJs` leaves it. The network and
/// filesystem rules are present and empty, because with none srt applies none and the run is not
/// confined at all. What they list changes no namespace and no capability, which is all a box can refuse.
let private srtSettings (weak: bool) (bwrap: string option) (socat: string option) (ripgrep: string option) : string =
    let settings =
        Text.Json.Nodes.JsonNode.Parse
            """{ "network": { "allowedDomains": [], "deniedDomains": [] },
                 "filesystem": { "denyRead": [], "allowWrite": [], "denyWrite": [] } }"""
        :?> Text.Json.Nodes.JsonObject
    bwrap |> Option.iter (fun path -> settings.["bwrapPath"] <- Text.Json.Nodes.JsonValue.Create path)
    socat |> Option.iter (fun path -> settings.["socatPath"] <- Text.Json.Nodes.JsonValue.Create path)
    ripgrep
    |> Option.iter (fun command ->
        let config = Text.Json.Nodes.JsonObject ()
        config.["command"] <- Text.Json.Nodes.JsonValue.Create command
        settings.["ripgrep"] <- config)
    if weak then settings.["enableWeakerNestedSandbox"] <- Text.Json.Nodes.JsonValue.Create true
    settings.ToJsonString ()

/// Why this box cannot run a command in a work sandbox under the profile the run configures, or
/// `None` when it can. That is all `Sandbox` asks; `Srt` asks for more (see `srtRefusal`).
///
/// srt answers for bubblewrap, socat, ripgrep and the user namespace: it refuses to start without
/// the first three and the fourth is its own profile. Only setsid is the product's, not srt's.
let private sandboxProblem () : string option =
    if OperatingSystem.IsMacOS () then None
    else
        let named name =
            match Environment.GetEnvironmentVariable name with
            | null | "" -> None
            | path -> Some path
        let setsid = named "YESSION_BIN_SETSID" |> Option.defaultValue "setsid"
        match probeFailure 30000 setsid [ "--version" ] with
        | Some why -> Some (sprintf "setsid: %s" why)
        | None ->
            let weak = weakNesting ()
            let settings = Path.GetTempFileName ()
            try
                File.WriteAllText (
                    settings,
                    srtSettings weak (named "YESSION_BIN_BWRAP") (named "YESSION_BIN_SOCAT") (named "YESSION_BIN_RIPGREP")
                )
                probeFailure 30000 "node" [ srtCli; "--settings"; settings; "true" ]
                |> Option.map (fun why -> sprintf "srt could not run `true` under the %s profile: %s" (if weak then "weak" else "strict") why)
            finally
                File.Delete settings

// A real serial engine, probed by USING it rather than by looking for files — the same rule
// `Srt` follows, and for a sharper reason here: the `serialport` addon can be present and still
// unable to enumerate, because `SerialPort.list()` shells out to `udevadm` on Linux and a box
// without it throws. socat is the third leg: a PTY pair is a serial port at both ends, which is
// how the engine is exercised with no hardware attached.
let private serialAvailable () =
    let socat = match Environment.GetEnvironmentVariable "YESSION_BIN_SOCAT" with null | "" -> "socat" | path -> path
    let listed =
        // `SerialPort.list()` for real. Zero ports is a pass — the question is whether the
        // engine ANSWERS, not whether this box has hardware.
        probeSucceeds
            "node"
            [ "-e"
              "import('serialport').then(m => m.SerialPort.list()).then(() => process.exit(0), () => process.exit(1))" ]
    probeSucceeds socat [ "-V" ] && listed

// uv, an interpreter it can resolve, and every dependency the jumpstarter example locked —
// probed by BUILDING that environment, because each of those three is a way for this to be
// absent and only the last one is visible from outside. `--frozen` makes it the lock's
// resolution or nothing: a probe that quietly re-resolved would answer a different question
// from the one the suite goes on to ask.
let private jumpstarterAvailable () =
    probeWithin 600000 "uv" [ "sync"; "--project"; "examples/jumpstarter"; "--all-groups"; "--frozen" ]

// The proxy example's Caddyfile, run for real in front of a Manager. `caddy version` is the
// cheapest thing that only a runnable caddy answers; the dev shell provides one.
let private caddyAvailable () = probeSucceeds "caddy" [ "version" ]

// A Chromium the Node launcher (`Fable.NodeExtras.Chromium`) can start: found by the rule it
// finds one by (`ChromiumExecutable`, loaded above), reading this machine through the .NET view
// declared beside the rule, and then RUN, because a path that names something that will not
// execute is a box the suite cannot launch on either. `--version` answers without starting a
// browser, as root too.
let private chromiumProblem () : string option =
    let found = Fable.NodeExtras.ChromiumExecutable.find Fable.NodeExtras.ChromiumExecutable.dotnetMachine
    match found with
    | Error why -> Some why
    | Ok executable ->
        probeFailure 30000 executable [ "--version" ]
        |> Option.map (sprintf "%s did not answer --version: %s" executable)

/// A capability a run can ask `check` for: something a box may or may not be able to host.
///
/// THE ONE TABLE of them. `requireCapabilities` probes it, `verify` asks for the `Gated` rows,
/// `help` prints it, and the `Tasks capabilities` suite holds its names equal to `Need` in
/// `tests/Yession.Tests/Tags.fs`. A capability is a row here and a case there, never one alone.
type private Capability =
    { /// Spelled as `Need` spells it, and as `check` is given it.
      Name: string
      /// What it needs and how it is probed: the one line `help` prints.
      Needs: string
      /// Whether `verify`, the release gate, asks for it. `Bench` and `Dogfood` are asked for by name.
      Gated: bool
      /// Why this box cannot host it, or `None`. Run only for a capability the run asked for.
      Refusal: unit -> string option }

/// Refused with `reason` unless `hosted` answers true.
let private unless (hosted: unit -> bool) (reason: string) () : string option =
    if hosted () then None else Some reason

/// Refused with `reason`, and what the probe said, when `problem` finds one. For a probe that can
/// say WHY, so a refusal is never a reason to rerun it by hand.
let private because (reason: string) (problem: unit -> string option) () : string option =
    problem () |> Option.map (fun said -> sprintf "%s. The probe said: %s" reason said)

/// A capability nothing probes: its suites find out for themselves, and skip or fail by name.
let private unprobed () : string option = None

/// Why `Srt` is refused, or `None`. `Srt` is CONFINEMENT under test: a green escape probe has
/// to describe the profile production runs, which is the strict one. So it is refused under
/// weak nesting on every platform — this answers the request to weaken confinement under test,
/// not what the box could host — before it asks whether the box can host the profile at all.
let private srtRefusal () : string option =
    if weakNesting () then
        Some (
            "Srt: confinement under test needs the strict profile, and YESSION_NESTED_SANDBOX=weak is set. "
            + "Weak nesting only gives a suite somewhere to RUN: run the suites that run a command with "
            + "`Sandbox`. The strict probes run in CI (pr.yaml), with `vm-check Srt` on a Mac, and on any "
            + "box that hosts the strict profile once the variable is unset"
        )
    else
        because
            ("Srt: this box cannot run srt's strict profile. If srt could not mount /proc, the box covers "
             + "part of it, as a Docker container does by default: run `Sandbox` there under "
             + "YESSION_NESTED_SANDBOX=weak, and leave the strict probes to CI (pr.yaml) or `vm-check Srt` "
             + "on a Mac. For any other refusal, docs/GAPS.md (\"The strict confinement profile mounts a "
             + "fresh /proc\") says what refuses both profiles and what clears each")
            sandboxProblem
            ()

let private capabilities : Capability list =
    [ { Name = "Browser"
        Needs = "Chromium, on the .NET CLR. Probe: none."
        Gated = true
        Refusal = unprobed }
      { Name = "Chromium"
        Needs = "Chromium on Node, for the CDP client. Probe: the launcher's own rule finds it, and it answers --version."
        Gated = true
        Refusal = because "Chromium: no Chromium the Node launcher can start" chromiumProblem }
      { Name = "Ports"
        Needs = "TCP ports and child processes. Probe: none."
        Gated = true
        Refusal = unprobed }
      { Name = "Native"
        Needs = "the node-datachannel addon (WebRTC). Probe: none."
        Gated = true
        Refusal = unprobed }
      { Name = "Docker"
        Needs = "a Docker daemon. Probe: `docker info`."
        Gated = true
        Refusal = unless dockerReachable "Docker: no daemon answers `docker info` (is it running, is DOCKER_HOST right?)" }
      { Name = "LiveAgent"
        Needs = "ANTHROPIC_API_KEY or CLAUDE_CODE_OAUTH_TOKEN. Probe: one is set."
        Gated = true
        Refusal = unless agentCredentials "LiveAgent: no ANTHROPIC_API_KEY or CLAUDE_CODE_OAUTH_TOKEN in the environment" }
      { Name = "LiveGitHub"
        Needs = "a GITHUB_TOKEN that GitHub accepts. Probe: an authenticated API call."
        Gated = true
        Refusal =
            unless
                githubAccepts
                ("LiveGitHub: no GITHUB_TOKEN, or GitHub refused it (a workflow passes "
                 + "secrets.GITHUB_TOKEN; a sandbox whose proxy holds the credential needs HTTPS_PROXY)") }
      { Name = "Keyring"
        Needs = "an OS credential manager. Probe: none; headless Linux gets a private D-Bus."
        Gated = true
        Refusal = unprobed }
      { Name = "Nix"
        Needs = "the nix CLI, to evaluate the build source. Probe: `nix --version`."
        Gated = true
        Refusal = unless nixAvailable "Nix: no `nix` on PATH" }
      { Name = "NixBuild"
        Needs = "builds and boots the installable (minutes); pair with --runtime none. Probe: as Nix."
        Gated = true
        Refusal = unless nixAvailable "NixBuild: no `nix` on PATH" }
      { Name = "Sandbox"
        Needs = "a work sandbox to run a command in: bubblewrap, socat, ripgrep, setsid. Probe: srt's own command line runs `true` under the profile the run configures (weak under YESSION_NESTED_SANDBOX=weak)."
        Gated = true
        Refusal =
            because
                ("Sandbox: this box cannot run a command in srt under the profile the run configures. If "
                 + "srt could not mount /proc under the strict profile, the box covers part of it, as a "
                 + "Docker container does by default: set YESSION_NESTED_SANDBOX=weak. For any other "
                 + "refusal, docs/GAPS.md (\"The strict confinement profile mounts a fresh /proc\") says "
                 + "what refuses both profiles and what clears each")
                sandboxProblem }
      { Name = "Srt"
        Needs = "confinement under test, so the STRICT profile only; also grants Sandbox. Probe: as Sandbox, and refused under YESSION_NESTED_SANDBOX=weak."
        Gated = true
        Refusal = srtRefusal }
      { Name = "Pty"
        Needs = "the node-pty addon. Probe: opens a pseudo-terminal."
        Gated = true
        Refusal =
            unless
                ptyAvailable
                ("Pty: node-pty could not open a pseudo-terminal (is the native addon built, and "
                 + "does this box allow /dev/pts?)") }
      { Name = "Serial"
        Needs = "serialport, udevadm, socat. Probe: lists ports through the engine."
        Gated = true
        Refusal =
            unless
                serialAvailable
                ("Serial: no working serial engine (needs the `serialport` addon, `udevadm` for "
                 + "enumeration, and socat for a PTY pair — `devenv shell` provides all three on Linux)") }
      { Name = "Jumpstarter"
        Needs = "uv and Python 3.11+. Probe: `uv sync` on examples/jumpstarter (slow when cold)."
        Gated = true
        Refusal =
            unless
                jumpstarterAvailable
                ("Jumpstarter: the example's Python environment would not resolve (needs `uv` and a "
                 + "CPython >= 3.11 it can find, plus a network on the first run — try "
                 + "`uv sync --project examples/jumpstarter --all-groups`)") }
      { Name = "Caddy"
        Needs = "the caddy binary. Probe: `caddy version`."
        Gated = true
        Refusal = unless caddyAvailable "Caddy: no `caddy` on PATH (`devenv shell` provides one)" }
      { Name = "Bench"
        Needs = "a timing run, not an assertion. Probe: none. `bench` asks for it."
        Gated = false
        Refusal = unprobed }
      { Name = "Dogfood"
        Needs = "this suite in the dev container: Docker, up to an hour. Probe: cache.nixos.org answers."
        Gated = false
        // Egress, because the self-hosting run's container substitutes a whole devshell
        // closure before a single test runs — a box that cannot reach the cache would sit
        // silent for the length of a source build and then fail on something unrelated.
        // The daemon half is `Docker`'s own probe; asking for Dogfood without Docker gets
        // Docker's refusal when the suite's tag goes unmet — no second copy here.
        Refusal =
            unless
                (fun () -> probeSucceeds "curl" [ "-fsSI"; "https://cache.nixos.org/nix-cache-info" ])
                ("Dogfood: cache.nixos.org is unreachable — the in-container devshell substitutes "
                 + "from it, so this run would be a source build measured in hours") } ]

// ASKING FOR A CAPABILITY IS REQUIRING IT. A run names the capabilities it wants; anything it
// named and cannot host is an ERROR, with the reason, before a single test runs.
//
// This used to drop the capability instead, so its suites reported a skip — which reads as
// prudence and behaves as a blind spot. A release workflow that named a secret this repository
// does not have shipped every version up to v5.0.0-beta.0 with the live agent suite quietly
// skipped: green, and never once a real agent turn. The `YESSION_REQUIRE_*` overrides that
// existed to patch exactly that hole are gone with the drop that needed them; there is one
// rule now, and it is the obvious one.
//
// What stays a skip is the RUNTIME partition (`Tag.needs`): a Node suite on the .NET CLR and a
// browser suite on Node are not availability questions, they are the other runtime's tests.
let private requireCapabilities (caps: string list) =
    let missing =
        capabilities
        |> List.filter (fun capability -> List.contains capability.Name caps)
        |> List.choose (fun capability -> capability.Refusal ())
    if not (List.isEmpty missing) then
        failwithf
            "check: this box cannot host every capability it was asked for:\n  - %s\nRun a tier it can host, or install what is missing."
            (String.concat "\n  - " missing)

// THE BUDGET IS THE TIER'S, NOT ONE NUMBER FOR ALL OF THEM.
//
// It was 240s flat, which is two different mistakes at once. On the cheap tier (57s here) it is
// four minutes of nothing before a hang reports — a detector that dull may as well not fire. On
// a tier that spawns real processes it is a pool every suite draws on, so a case that
// legitimately needs two minutes cannot have them: a live clone case with a 180s deadline blew
// the whole run's 240s and the runner killed every suite before a word was printed, which is
// how that fault took two release runs and a dispatched gate to name.
//
// So: a base that covers the cheap tier, plus what each capability's suites actually cost. The
// allowances are deliberately generous against measured times (57s cheap, 86s with
// Ports/Native/Srt on this box) for the same reason `waitForTimeoutMs` is 30s against sub-9s
// waits — this is a hang detector, and the sharp instruments are elsewhere.
//
// `Browser` buys nothing: the browser suites are the other run, on the .NET CLR, and
// `clrBudgetMs` is theirs. A capability that adds no Node suite adds no time here, and one added
// later that does carries its own allowance in.
//
// `Nix` bought nothing either, on the reasoning that the build happens after this process has
// exited — which was true while `Nix` only ever rode along with every other capability, and stopped
// being true when the gate was split into tiers: `check Nix` is now a job of its own, so its Node
// run is `NixSource` and the cheap tier alone, against the base allowance alone. `NixSource`
// EVALUATES derivations (that is the contract it reads), which is tens of seconds a laptop's 57s
// cheap tier never included, so it carries its own allowance like everything else that runs.
let private nodeBudgetMs (caps: Set<string>) =
    let allowing (name: string) (ms: int) = if caps.Contains name then ms else 0
    150_000
    + allowing "Nix" 90_000
    + allowing "Ports" 90_000
    + allowing "Native" 30_000
    // `Srt` hosts the `Sandbox` suites as well (`Tag.withImplied`), so its allowance carries both.
    + allowing "Sandbox" 45_000
    + allowing "Srt" 90_000
    + allowing "LiveAgent" 150_000
    + allowing "LiveGitHub" 30_000
    + allowing "Docker" 150_000
    + allowing "Keyring" 45_000
    + allowing "Pty" 45_000
    + allowing "Serial" 45_000
    + allowing "Jumpstarter" 90_000
    // `Chromium` is one browser for one suite. Measured on a 4-core dev container: twenty cases
    // in 2.1s, the launch inside the first of them (0.4s warm). A COLD launch took 26s there,
    // and the launcher allows a still-running browser 60s for its port and 10s for its page. So
    // the allowance is the launcher's own deadlines and then some: a launch that fails says why
    // itself, before this budget kills the run.
    + allowing "Chromium" 90_000
    // The self-hosting run substitutes a devshell closure and then runs this whole suite
    // again inside the container: ~11 minutes measured warm on the machine it was built
    // for, and cold CI is bounded by substitution rather than compute. An hour is the
    // hang detector's line, not an expectation.
    + allowing "Dogfood" 3_600_000

// THE BROWSER SUITES' BUDGET, the .NET CLR run's, built the way `nodeBudgetMs` is: what each
// capability's suites cost, and generous against it.
//
// The run takes three cases at once (`BrowserRunner`). Measured on CI in every green run that did,
// from the first on 18 Oct 2026, three in all: the release `verify / browser` job (`Browser Native
// Srt Caddy --runtime clr`) ran this suite in 244s, and two pr.yaml `test` jobs in 243s and 301s.
// Those ask for Chromium Ports Serial Jumpstarter as well, none of them a browser suite's, so they
// ran the same 271 cases, with `lint` beside them for their first two minutes or so (`pr-gate`).
// The slowest, 301s, splits by what each allowance's cases took of it: 164s for the suites that
// need only `Browser` (the editor's cases and the browser waits, 222 in all), 135s for the 48
// `Native` ones, 2.5s for the one `Caddy` case. `bench`'s `Client performance` (`Browser Bench`,
// narrowed to that suite) took 37-43s then, and 94s once it swept a working session's filler
// beside the prose one and timed each render's phases (7 Nov). One case at a time, the release tier took 390-453s on CI
// (six runs, 15 Oct), and a 4-core dev container, alone under a shared build lock, ran it in
// 469-500s, against 216-233s three at a time.
//
// Each allowance is about two and a half times its share of the slowest run, for the reason
// `nodeBudgetMs` gives: this is a hang detector, and the sharp instruments are elsewhere
// (`Wait.timeoutMs`). It is not a deadline the slow runner should meet with a minute to spare.
// Three runs are few, so each is rounded up to the next half minute rather than to the nearest.
// `Caddy`'s is one case, whose share is mostly the noise of starting it, so it gets a round 30s.
// A case that hangs holds only its own worker; the run still waits for it until this kills it,
// and its `▶` line, with no verdict after it, says which one it was. What this replaces is no
// deadline at all, which let one hung Playwright call hold a release run for 48 minutes; the
// release tier's 810s ends a hang inside 14 minutes, saying which suite and why.
//
// An allowance pays for the suites its capability admits, so a run adds up the allowances of the
// suites it executes, which is not always every capability it asks for (`CheckRun.Allowances`).
// `bench` asks for `Browser Bench` and executes `Client performance` alone, on `Bench`'s 120s.
//
// A run whose cases each spend a full 30s wait failing is not a hang, but enough of them overrun
// this too. Their failures are printed above the kill, as they ended.
let private clrBudgetMs (caps: Set<string>) =
    let allowing (name: string) (ms: int) = if caps.Contains name then ms else 0
    allowing "Browser" 420_000
    + allowing "Native" 360_000
    + allowing "Caddy" 30_000
    + allowing "Bench" 240_000

// Build the installable from the WORKING TREE, which boots it: the derivation checks itself.
//
// Every nix build CI runs goes through a flake, and a flake source copy is what git tracks —
// so no CI job has ever built the tree a developer actually has, and nothing outside this gate
// notices when the two diverge (a `node_modules` symlink from the dev shell landing in the
// derivation; a dotnet-tools FOD hash that no longer matches what a tool restore produces). release.yml's
// package-nix job stays the check of the pure consumer route; this is the check of yours.
let private buildNixPackage () =
    // A build IS a boot: the derivation's `installCheckPhase` runs every bin it wrapped and
    // serves the Manager, so the wrapped bins resolving their runtime node_modules and their
    // native addons out of the store is proven by this build succeeding. It used to be booted
    // again here from the returned store path — a second copy of an invocation the derivation
    // owns, and the reason `--print-out-paths` was asked for.
    //
    // THE BUILD'S BUDGET. Measured on CI from 3 to 17 Oct 2026: this step, the release gate's
    // `nix` tier (`check NixBuild --runtime none`), took 14-193s across 284 runs, counting the
    // whole step and not the build alone. The slowest build seen alone was 209s, inside a
    // dispatched `check Nix` on 24 Sep whose job took 12 minutes in all. The same derivation
    // through the flake, in release.yml's `package:nix`, took up to 304s on x86_64 and 239s on
    // aarch64 (260 runs each). A Mac is slower: pr.yaml's `darwin-package` builds it in 389s at
    // the median and 871s at worst (201 runs, 13 to 17 Oct), and `verify` on a Mac runs this step.
    //
    // So the allowance is 20 minutes: about four times the slowest Linux build, and one and a half
    // times the slowest Mac one. Two and a half times the Linux build would refuse a Mac that is
    // only building cold; two and a half times the Mac's would be 36 minutes, which cannot sit
    // under the gate job's 40 (verify.yml) above a cold dev shell. Like `clrBudgetMs`, it is a
    // hang detector. What it replaces is no deadline at all: a hung build ran to the job's bound
    // and was cancelled there, with no line saying which step.
    let budget : Bound =
        { Step = "check: the Nix build of the working tree"
          BudgetMs = 1_200_000
          Basis =
            "about four times the slowest Linux build of this installable on CI, and one and a half times the slowest Mac one (`buildNixPackage` in tasks.fsx has the measurements)"
          Next =
            "`--print-build-logs` put what the build was doing above, each line under its derivation's name, so the\n\
             last of them is where it hung. Run `check NixBuild --runtime none` again. If it stops in the same\n\
             derivation, build it by hand to watch it: `nix build --file nix/worktree.nix nix --print-build-logs`." }
    bounded budget (fun () ->
        run "nix" [ "build"; "--extra-experimental-features"; "nix-command"
                    "--file"; "nix/worktree.nix"; "nix"
                    "--no-link"; "--print-build-logs" ]
        |> ignore)

// A run is a few minutes of tools that are either silent or so chatty their own progress reads as
// scrollback, so it looks hung. One line per step, named for the step and not the tool, is enough
// to tell "working" from "wedged" — `make` says the same of each target it makes.
let private progress (label: string) = printfn "check: %s" label

/// Which of the suite's two runtimes a run executes. Every suite runs on exactly one (`Tag`:
/// `Browser` pins the .NET CLR, everything else is Node), so a run that names one executes only
/// the suites that live there — and compiles only what they need.
///
/// This exists for the release gate, which is spread over several runners (`verify-tiers.json`).
/// The `browser` tier asks for `Browser Native Srt Caddy`, and every Node suite those also admit is
/// one the `node` tier runs anyway, under a superset of them; running them again cost that tier a
/// Fable compile of the suite and a Node run whose every verdict was a duplicate. A capability
/// could not say this, because a capability is what a BOX can host and this is which half of the
/// work a run is for. `VerifyTiers` is what keeps the tiers honest about it.
///
/// `Neither` (`--runtime none`) is the run that is not a suite at all: `NixBuild`, which builds
/// the installable from the working tree and boots it. That is minutes of work no suite shares,
/// and the gate's `nix` tier used to pay a product build, a suite compile and a cheap-tier Node run
/// ahead of it — every one of them repeated, verdict for verdict, by the `node` tier.
[<RequireQualifiedAccess>]
type private Runtime =
    | Node
    | Clr
    | Neither

/// Whether a run executes its Node suites, and whether it executes its browser suites.
let private runsNode (runtime: Runtime option) = runtime = None || runtime = Some Runtime.Node

let private runsClr (caps: Set<string>) (runtime: Runtime option) =
    caps.Contains "Browser" && (runtime = None || runtime = Some Runtime.Clr)

/// Where `Target.Suite` leaves the suite's entry.
let private suiteEntry = "tests/Yession.Tests/out/Main.js"

/// What a run of these capabilities must have made before its first suite starts. Asked of the
/// graph in ONE `make`, which is the point: the suite (for whichever runtime will run it), the
/// product the suites drive and the browser harness stand on nothing of each other's, so they
/// compile side by side.
///
/// The product is the assembled npm package because the host-spawning Node suites drive it: a
/// session spawned from `app/SessionMain.js`, the composition case from `dist/npm`. `test` names
/// what this build is, and the suites assert the bins report it back.
///
/// `Nix` asks for it for a different reason, and it is the subtle one: `NixSource` asserts that
/// the derivation's source carries nothing git ignores, and an artefact that is not in the tree
/// cannot be leaked by a filter that has stopped excluding it. `app/out` and `dist/npm` are two
/// of the four leaks that contract exists for, so a run that builds neither is asking a narrower
/// question while printing the same green. The tree a developer has is the subject, and a
/// developer has built and staged.
let private preparing (caps: Set<string>) (runtime: Runtime option) : Target list =
    [ if runsNode runtime then Target.Suite
      if runtime <> Some Runtime.Neither && hasAny caps [ "Ports"; "Native"; "Docker"; "LiveAgent"; "Nix" ] then
          Target.Package "test"
      if runsClr caps runtime then
          Target.Harness
          Target.ClrSuite ]

/// One of the suite's two runs, as `runSuite` starts and bounds it: the Fable bundle on Node, or
/// the browser suites on the .NET CLR. Everything the kill has to say is here, because a killed
/// run cannot say anything for itself: `runSuite` makes the run's `Bound` from it.
type private SuiteRun =
    { /// The run as a message names it.
      Suite: string
      Command: string
      Arguments: string list
      BudgetMs: int
      /// What the budget rests on, said when it runs out: a number alone sends the reader to
      /// tasks.fsx to learn whether it was ever meant to hold.
      Basis: string
      /// What already fails on its own inside this run, and so cannot be what hung.
      Bounded: string
      /// How this run's log shows which case hung: what it prints of a case, and when.
      Hung: string }

// Run a suite with a hard deadline, so a hung WebRTC connection, a Playwright call with no
// deadline of its own, or any other hang can never hold the run. Inherits stdio (output streams;
// env passes through, incl. YESSION_TEST_CAPS) and forwards the suite's exit code.
//
// This is the LAST resort, not the working deadline. A single wait fails at 30s on either runtime
// (`Support.Harness.waitForTimeoutMs` on Node, `BrowserWait.Wait.timeoutMs` on the CLR) and a case
// with its own deadline fails as itself (`Support.settledWithin`), each naming the case. A kill
// here means something hung outside them — so the message says what the budget was and what
// bought it, because the one thing this failure cannot say is which test it was. It can say where
// to look, which differs by run (`SuiteRun.Hung`).
//
// The CLR run had no deadline at all. One Playwright call that never answered held a release
// run's browser tier for 48 minutes, until GitHub lost the runner, and no line said which suite
// had hung or why. Its deadline is now the one every step with a budget has (`bounded`), and
// `awaitExit` says why the kill takes the whole tree.
let private runSuite (caps: string list) (run: SuiteRun) =
    let psi = ProcessStartInfo run.Command
    run.Arguments |> List.iter psi.ArgumentList.Add
    psi.WorkingDirectory <- repoRoot
    psi.UseShellExecute <- false
    // The suite is told its own budget, because a case's deadline is spent out of it: a wait
    // that asks for more than the run can afford is refused at the call rather than taking the
    // runner down later (`Support.settledWithin`). Told here, by the runner that enforces it,
    // because each run has its own and they differ by minutes.
    psi.Environment.["YESSION_TEST_BUDGET_MS"] <- string run.BudgetMs
    progress (sprintf "running %s (budget %ds)" run.Suite (run.BudgetMs / 1000))
    let named = if List.isEmpty caps then "none (cheap tier)" else String.concat " " caps
    let bound : Bound =
        { Step = sprintf "tests: %s (capabilities: %s)" run.Suite named
          BudgetMs = run.BudgetMs
          Basis = run.Basis
          Next =
            sprintf
                "%s, so this is a hang outside them.\n\
                 %s Narrow to it with\n\
                 `check %s--only \"<part of its name>\"`."
                run.Bounded
                run.Hung
                (if List.isEmpty caps then "" else named + " ") }
    bounded bound (fun () ->
        use p = Process.Start (accountsForItself psi)
        awaitExit p
        if p.ExitCode <> 0 then
            let report = sprintf "tests: %s failed (exit %s)%s" run.Suite (diedOf p.ExitCode) (crashEvidence ())
            raise (ChildFailed (Path.GetFileName run.Command, p.ExitCode, report)))

/// One `check` run, as everything after the arguments reads it: what it asks the box to host,
/// which runtime it confines itself to, what it is narrowed to, and so what its budgets buy.
type private CheckRun =
    { /// What the box must host, and what the suites are told this run has (`YESSION_TEST_CAPS`).
      Caps: string list
      Runtime: Runtime option
      /// The text a case's full name must contain to run (`YESSION_TEST_ONLY`), or every case.
      Only: string option
      /// The capabilities whose suites this run executes: the allowances `nodeBudgetMs` and
      /// `clrBudgetMs` add up. Not `Caps`, because a run can ask for a capability only to host
      /// the suite it keeps. `measuring` asks for `Browser` so its one suite has a browser, and
      /// `Browser`'s allowance pays for the suites its narrowing drops.
      ///
      /// Only a run that declares its narrowing in this file can buy less than it asks for.
      /// `--only` text is matched against case names in the suite, which this script cannot see,
      /// so it buys nothing back: `check Browser --only "editor"` still runs 210 cases.
      Allowances: Set<string> }

/// The capabilities a run's budget was added up from, as a kill message names them.
let private allowanceNames (allowances: Set<string>) =
    if Set.isEmpty allowances then "none" else String.concat " " allowances

/// The Node run: the Fable bundle `Target.Suite` left at `suiteEntry`.
let private nodeRun (allowances: Set<string>) : SuiteRun =
    { Suite = "the Node suite"
      Command = "node"
      Arguments = [ suiteEntry ]
      BudgetMs = nodeBudgetMs allowances
      Basis =
        sprintf
            "a base for the cheap tier plus an allowance for each capability whose suites this run executes (%s), generous against measured times (`nodeBudgetMs` in tasks.fsx)"
            (allowanceNames allowances)
      Bounded = "A single wait fails at 30s and a case's own deadline fails as itself"
      Hung =
        "Cases run one at a time and each prints its `Yession - …` line when it ENDS, so the case\n\
         that hung is the one after the last such line above." }

/// The .NET CLR run: the browser suites, which `Target.ClrSuite` built beside the Fable
/// compiles. Without `--no-build` this would build it again, alone, ahead of the first case.
let private clrRun (allowances: Set<string>) : SuiteRun =
    { Suite = "the browser suite (.NET CLR)"
      Command = "dotnet"
      Arguments = [ "run"; "--project"; "tests/Yession.Tests/Yession.Tests.fsproj"; "--no-build"; "-c"; "Debug" ]
      BudgetMs = clrBudgetMs allowances
      Basis =
        sprintf
            "an allowance for each capability whose suites this run executes (%s), about two and a half times what those suites take on CI (`clrBudgetMs` in tasks.fsx has the measurements)"
            (allowanceNames allowances)
      Bounded = "Every browser wait fails by itself within 30s"
      Hung =
        "Cases run several at once (`BrowserRunner`): each prints `▶ Yession - …` when it STARTS and\n\
         its verdict when it ends, so a case that hung is one with a `▶` line above and no verdict." }

let private runCheckOnce (run: CheckRun) =
    let caps = run.Caps
    let runtime = run.Runtime
    restore ()
    requireCapabilities caps
    let capSet = Set.ofList caps
    // Naming a runtime that the capabilities give nothing to do is a run that would print green
    // having executed nothing, which is the shape of silence `requireCapabilities` refuses for a
    // box; this refuses it for a request.
    match runtime with
    | Some Runtime.Clr when not (capSet.Contains "Browser") ->
        failwith "check --runtime clr: the .NET CLR runs only the browser suites, and this run does not ask for Browser"
    | Some Runtime.Node when capSet.Contains "Browser" ->
        failwith "check --runtime node: this run asks for Browser, whose suites all run on the .NET CLR"
    | Some Runtime.Neither when caps <> [ "NixBuild" ] ->
        failwith "check --runtime none: runs no suite, so NixBuild is the only thing it can be asked for"
    | _ -> ()
    Environment.SetEnvironmentVariable ("YESSION_TEST_CAPS", String.concat " " caps)
    run.Only |> Option.iter (fun text -> Environment.SetEnvironmentVariable ("YESSION_TEST_ONLY", text))
    underOwnProfile ()
    progress (sprintf "capabilities: %s" (if List.isEmpty caps then "none (cheap tier)" else String.concat " " caps))
    runtime
    |> Option.iter (fun r ->
        progress (
            match r with
            | Runtime.Neither -> "runtime: none (no suite runs)"
            | r -> sprintf "runtime: %A only" r))

    make (preparing capSet runtime)

    if runsNode runtime then runSuite caps (nodeRun run.Allowances)

    // The .NET CLR (Playwright) path. No browser install step: Chromium comes from the
    // environment (PLAYWRIGHT_BROWSERS_PATH, set by devenv.nix from nixpkgs' playwright-driver),
    // like every other tool the suite needs. `check` used to shell out to `npx playwright install
    // --with-deps`, which fetched from the network and installed system packages as root —
    // mid-test-run, and only ever workable on a CI image.
    if runsClr capSet runtime then
        // The Microsoft.Playwright .NET package ships `node` as a stock glibc binary under
        // `.playwright/node/<rid>/`, and in a nixos/nix work sandbox — where an agent runs
        // this suite against its checkout — that binary's ELF loader (`/lib/ld-linux-*.so`)
        // does not exist, so every browser test errors with "No such file or directory" on
        // the driver's node before Chromium is ever reached (seen in a real session: 46
        // browser tests, all errored). PLAYWRIGHT_BROWSERS_PATH does not help — that is the
        // browser, this is the driver's own node. Playwright's own override for exactly this
        // is PLAYWRIGHT_NODEJS_PATH: the node the driver spawns instead of the shipped one
        // (it wins over the `.playwright/node/<rid>/node` path the driver otherwise guesses
        // from the assembly's location). The dev shell's `node` runs wherever this task does
        // (the sandbox, CI, a laptop), so point the driver at it; a box with no `node` on
        // PATH sets nothing and keeps the shipped binary, behaving as before.
        match Environment.GetEnvironmentVariable "PATH" with
        | null -> ()
        | path ->
            path.Split (Path.PathSeparator)
            |> Array.map (fun dir -> Path.Combine (dir, "node"))
            |> Array.tryFind File.Exists
            |> Option.iter (fun node -> Environment.SetEnvironmentVariable ("PLAYWRIGHT_NODEJS_PATH", node))
        runSuite caps (clrRun run.Allowances)

    // Last, because it is the long pole (a cold NuGet fetch plus the whole compile again,
    // offline, inside the sandbox) and because the suites are the sharper signal. `Nix` asserts
    // what the derivation is allowed to SEE (NixSource.fs); this asserts that what it sees still
    // builds and boots. Two capabilities because they are two costs: the first is an evaluation
    // that belongs beside the suites that build the tree it reads, the second is minutes of
    // sandboxed compile that belongs on a runner of its own.
    if capSet.Contains "NixBuild" then
        progress "building the Nix package from the working tree"
        buildNixPackage ()

// The Keyring-tagged suites need a usable Secret Service. A desktop has one; a headless Linux
// host (CI, dev containers) has no session bus at all, so `check` wraps ITSELF in a private
// D-Bus session with gnome-keyring's secrets component unlocked by an empty password. The bus
// must be an ancestor of every test process, which a running process cannot arrange for itself
// — hence the re-exec under this script rather than an env tweak.
let private keyringWrapper = """#!/usr/bin/env bash
set -euo pipefail
# The Nix dbus package expects its config in /etc, which headless containers lack — hand the
# daemon the config that ships inside the package instead. dbus-run-session only accepts a
# bare binary name, so wrap the flag in a shim.
dbus_bin="$(readlink -f "$(command -v dbus-daemon)")"
session_conf="$(dirname "$dbus_bin")/../share/dbus-1/session.conf"
shim_dir="$(mktemp -d)"
trap 'rm -rf "$shim_dir"' EXIT
cat > "$shim_dir/dbus-daemon-shim" <<SHIM
#!/usr/bin/env bash
# dbus-run-session passes --session; replace it with the packaged config file.
args=()
for a in "\$@"; do [ "\$a" = "--session" ] || args+=("\$a"); done
exec "$dbus_bin" --config-file="$session_conf" "\${args[@]}"
SHIM
chmod +x "$shim_dir/dbus-daemon-shim"

# dbus-daemon always tries to raise RLIMIT_NOFILE to 65536 and says so when it cannot. Here it
# never can — the container's hard limit is 4096 and raising it needs CAP_SYS_RESOURCE — and the
# daemon carries on regardless, but the line lands third in every `check Keyring` looking like a
# hard failure. Drop that ONE pattern and let every other word reach stderr.
#
# The filter sits out here, on dbus-run-session, and NOT inside the shim: a process substitution
# in the shim would hand `grep` a copy of the fd dbus-daemon prints the bus address on, so
# dbus-run-session would wait forever for an EOF that a live grep is holding open.
exec dbus-run-session --dbus-daemon="$shim_dir/dbus-daemon-shim" -- bash -euo pipefail -c '
  # An isolated keyring home so runs never touch (or depend on) a real user keyring.
  export XDG_DATA_HOME="$(mktemp -d)"
  export XDG_RUNTIME_DIR="$XDG_DATA_HOME/runtime"
  mkdir -p "$XDG_RUNTIME_DIR"
  chmod 700 "$XDG_RUNTIME_DIR"
  # Unlock with an empty (newline) password on stdin — the keyring-rs CI recipe: this
  # creates + unlocks the login collection and its "default" alias on first run.
  eval "$(printf "\n" | gnome-keyring-daemon --unlock | sed "s/^/export /")"
  exec "$@"
' -- "$@" 2> >(grep --line-buffered -v 'Failed to set fd limit to' >&2)
"""

let private needsKeyringWrap (caps: string list) =
    List.contains "Keyring" caps
    && OperatingSystem.IsLinux ()
    && String.IsNullOrEmpty (Environment.GetEnvironmentVariable "DBUS_SESSION_BUS_ADDRESS")
    && Environment.GetEnvironmentVariable "YESSION_KEYRING_WRAPPED" <> "1"

/// Re-run `check` inside the wrapper with the arguments it was given — ALL of them, because the
/// re-exec is a fresh process and anything it is not told (a runtime, a narrowing) it does not
/// know.
let private rerunUnderKeyring (args: string list) : int =
    for tool in [ "dbus-run-session"; "gnome-keyring-daemon" ] do
        if runInherit repoRoot "bash" [ "-c"; sprintf "command -v %s >/dev/null" tool ] <> 0 then
            failwithf "check Keyring: %s not found — it backs the headless Secret Service (devenv provides it; see devenv.nix packages)" tool
    let script = Path.Combine (Path.GetTempPath (), sprintf "yession-keyring-%s.sh" (Path.GetRandomFileName ()))
    File.WriteAllText (script, keyringWrapper)
    try
        Environment.SetEnvironmentVariable ("YESSION_KEYRING_WRAPPED", "1")
        runInherit repoRoot "bash" ([ script; "dotnet"; "fsi"; "tasks.fsx"; "check" ] @ args)
    finally
        File.Delete script

/// Split `--only <text>` out of the arguments. What is left is the capability list, which is
/// what everything downstream expects — a capability the box cannot host still refuses the run,
/// narrowed or not, because "which box is this" and "which cases do I want" are different
/// questions and only the first one is a reason to stop.
let private takeOnly (args: string list) : string list * string option =
    let rec go acc only remaining =
        match remaining with
        | "--only" :: text :: rest -> go acc (Some text) rest
        | [ "--only" ] -> failwith "check --only: give it something to match (e.g. --only \"session is gone\")"
        | arg :: rest -> go (arg :: acc) only rest
        | [] -> List.rev acc, only
    go [] None args

/// Split `--runtime node|clr` out of the arguments, the same way `--only` is.
let private takeRuntime (args: string list) : string list * Runtime option =
    let rec go acc runtime remaining =
        match remaining with
        | "--runtime" :: "node" :: rest -> go acc (Some Runtime.Node) rest
        | "--runtime" :: "clr" :: rest -> go acc (Some Runtime.Clr) rest
        | "--runtime" :: "none" :: rest -> go acc (Some Runtime.Neither) rest
        | "--runtime" :: other :: _ -> failwithf "check --runtime: `%s` is not a runtime (node, clr, none)" other
        | [ "--runtime" ] -> failwith "check --runtime: name one (node, clr, none)"
        | arg :: rest -> go (arg :: acc) runtime rest
        | [] -> List.rev acc, runtime
    go [] None args

// check [caps…] [--only <text>] [--runtime node|clr]. Default = cheap tier; each cap adds its
// suites (Browser, Ports, Native, …). `--only` narrows BOTH runtimes to the cases whose full name
// contains the text — the build is unchanged, so this buys back the running, not the compiling,
// and not the budget either (`CheckRun.Allowances` says why).
// `--runtime` runs one of them, and does buy back the compiling: see `Runtime`.
// The gate runs once and is deterministic — the native WebRTC suites used to abort intermittently,
// but that was a real defect (the addon carried its own C++ runtime; see nix/node-datachannel.nix),
// now fixed, not inherent flakiness. A failure here is a genuine break, so don't paper it over.
let check (args: string list) =
    let rest, only = takeOnly args
    let caps, runtime = takeRuntime rest
    if needsKeyringWrap caps then exit (rerunUnderKeyring args)
    runCheckOnce { Caps = caps; Runtime = runtime; Only = only; Allowances = Set.ofList caps }

/// The release gate: every capability, no exceptions. Takes the same trailing arguments `check`
/// does — which in practice means `--only`, so a gate run by hand can be narrowed to the case
/// being worked on without the caller having to restate the tier list and get it subtly wrong.
let verify (args: string list) =
    check ((capabilities |> List.filter (fun capability -> capability.Gated) |> List.map (fun capability -> capability.Name)) @ args)

// --- vm-check: run a Node test tier on a Linux target -----------------------------------------
//
// The Mac runs srt as Seatbelt and cannot host the STRICT bubblewrap profile CI uses. Neither can
// a Docker container there: by default it covers part of `/proc`, and so refuses the fresh one
// that profile mounts (docs/GAPS.md). A Linux box that shares this checkout can, and iterating
// there is seconds rather than a ~4-minute `verify.yml` round-trip. This compiles the suite on
// the host (the JS is portable) and runs it on such a target under strict nesting.
//
// The TARGET is a parameter. Today there is exactly one — the Colima VM on a Mac — but the
// verb is written against `LinuxTarget`, so a remote SSH box or another VM is a new union case
// and a new set of branches in the module below, and nothing above it changes. Everything
// Colima-specific lives behind this seam.

let private shquote (s: string) = "'" + s.Replace ("'", "'\\''") + "'"

type private LinuxTarget =
    | Colima
    // future: | RemoteSsh of host: string | Lima of profile: string

module private LinuxTarget =

    let describe = function Colima -> "the Colima VM"

    // The repo builds on Node 24, so the target must run the suite on Node 24 too — its own
    // system Node (Ubuntu ships 18) will not do. Fetched into the target's cache on first use.
    let private nodeVersion = "v24.8.0"

    // A shell command line on the target, stdio streamed to the console; returns the exit code.
    // Colima shares $HOME over virtiofs, so the checkout is at the SAME path the Mac sees.
    let private ssh target (command: string) : int =
        match target with
        | Colima -> runInherit repoRoot "colima" [ "ssh"; "--"; "bash"; "-c"; command ]

    // The same, capturing stdout for a probe or a path (None if the command fails).
    let private sshOut target (command: string) : string option =
        match target with
        | Colima ->
            try Some (runIn repoRoot "colima" [ "ssh"; "--"; "bash"; "-c"; command ]) with _ -> None

    /// None if the target is usable right now; otherwise the reason, with the fix.
    let unavailable target : string option =
        match target with
        | Colima ->
            match sshOut Colima "echo ok" with
            | Some s when s.Trim () = "ok" -> None
            | _ -> Some "the Colima VM is not reachable — start it with `colima start`"

    /// The checkout as the target sees it. On Colima that is the Mac path (shared $HOME) — but
    /// only when the checkout is UNDER $HOME, since a bind outside the share is invisible there.
    let repoPathOnTarget target : Result<string, string> =
        match target with
        | Colima ->
            let home = Environment.GetEnvironmentVariable "HOME"
            if not (String.IsNullOrEmpty home) && repoRoot.StartsWith (home.TrimEnd '/' + "/") then Ok repoRoot
            else
                Error (sprintf "the checkout (%s) is outside $HOME, the only path Colima shares into its VM" repoRoot)

    /// Provision (idempotently) a Node 24 and a Linux `node_modules` for `lockHash` on the
    /// target, and report their paths. One remote script rather than a dozen round-trips — glue
    /// that must run where `dotnet` cannot, which is the sanctioned exception to "no scripts".
    /// `node_modules` is keyed on the lockfile, so a dependency change rebuilds it and nothing
    /// else does; node-datachannel's addon arrives as its per-platform optional package, so Native
    /// suites run where one exists and self-skip where it does not.
    let provision target (repoPath: string) (lockHash: string) : string * string =
        let prelude =
            String.concat "\n"
                [ "set -euo pipefail"
                  "cache=$HOME/.cache/yession-vm; mkdir -p \"$cache\""
                  "case \"$(uname -m)\" in aarch64) narch=arm64;; x86_64) narch=x64;; *) echo \"vm-check: unsupported arch $(uname -m)\" >&2; exit 1;; esac"
                  // The tarball's top-level dir — and so `$nodedir` — is `node-<ver>-linux-<arch>`.
                  sprintf "nodedir=\"$cache/node-%s-linux-$narch\"; node=\"$nodedir/bin/node\"" nodeVersion
                  sprintf "nm=\"$cache/nm-%s\"" lockHash ]
        let build =
            String.concat "\n"
                [ prelude
                  // `.tar.gz`, not `.tar.xz`: the VM has gzip but not always xz. `rm -rf` first
                  // so a half-extracted dir from an interrupted run cannot masquerade as ready.
                  sprintf "if [ ! -x \"$node\" ]; then rm -rf \"$nodedir\"; curl -fsSL \"https://nodejs.org/dist/%s/node-%s-linux-$narch.tar.gz\" | tar -xz -C \"$cache\"; fi" nodeVersion nodeVersion
                  // Export, not a per-command prefix: bash resolves the command name against the
                  // PATH already in the environment, so `PATH=… npm` would still not find npm.
                  "export PATH=\"$nodedir/bin:$PATH\""
                  "if [ ! -d \"$nm/node_modules\" ]; then"
                  "  rm -rf \"$nm\"; mkdir -p \"$nm\""
                  sprintf "  cp %s/package.json %s/package-lock.json \"$nm/\"" (shquote repoPath) (shquote repoPath)
                  "  ( cd \"$nm\" && npm ci --ignore-scripts --no-audit --no-fund )"
                  "fi" ]
        if ssh target build <> 0 then
            failwithf "vm-check: could not provision the toolchain on %s (see output above)" (describe target)
        match sshOut target (prelude + "\necho \"$node\"; echo \"$nm/node_modules\"") with
        | Some out ->
            match out.Trim().Split '\n' |> Array.map (fun s -> s.Trim ()) |> Array.filter (fun s -> s <> "") with
            | [| node; nm |] -> node, nm
            | _ -> failwithf "vm-check: provisioning %s reported no node/node_modules:\n%s" (describe target) out
        | None -> failwithf "vm-check: could not read the toolchain paths on %s" (describe target)

    /// Best-effort: make srt possible at all, strict profile included. Ubuntu 24.04 ships
    /// `kernel.apparmor_restrict_unprivileged_userns=1`, which strips the capabilities from a new
    /// user namespace, and neither of srt's profiles runs without them (docs/GAPS.md); CI clears
    /// it the same way.
    let enableStrictNesting target : unit =
        match target with
        | Colima ->
            ssh Colima "sudo sysctl -w kernel.apparmor_restrict_unprivileged_userns=0 >/dev/null 2>&1 || true" |> ignore

    /// The sandbox tools srt names, at their paths ON the target (a name absent is left unset —
    /// `toolsFrom` treats that as "not here" rather than guessing).
    let sandboxTools target : (string * string) list =
        [ "YESSION_BIN_BWRAP", "bwrap"; "YESSION_BIN_SOCAT", "socat"; "YESSION_BIN_GIT", "git"; "YESSION_BIN_RIPGREP", "rg"
          "YESSION_BIN_SETSID", "setsid" ]
        |> List.choose (fun (var, bin) ->
            match sshOut target (sprintf "command -v %s || true" bin) with
            | Some p when p.Trim () <> "" -> Some (var, p.Trim ())
            | _ -> None)

    /// Run `node <mainJs>` on the target from `repoPath`, with `env`, streaming stdio.
    let runNode target (repoPath: string) (node: string) (mainJs: string) (env: (string * string) list) : int =
        let exports = env |> List.map (fun (k, v) -> sprintf "export %s=%s" k (shquote v)) |> String.concat "\n"
        ssh target (sprintf "cd %s\n%s\nexec %s %s" (shquote repoPath) exports (shquote node) (shquote mainJs))

// vm-check [caps…] [--only <text>]: like `check`, but the Node suite runs on a Linux target
// under strict nesting instead of on this box. Same capability words; the target supplies
// node_modules and the sandbox, this side supplies the compiled (portable) JS.
let private vmCheck (target: LinuxTarget) (args: string list) =
    let caps, only = takeOnly args
    match LinuxTarget.unavailable target with
    | Some reason -> failwithf "vm-check: %s" reason
    | None -> ()
    let repoPath =
        match LinuxTarget.repoPathOnTarget target with
        | Ok path -> path
        | Error reason -> failwithf "vm-check: %s" reason
    let capSet = Set.ofList caps
    // Host-side compile — the JS is portable; only node_modules is the target's to provide.
    make (preparing capSet (Some Runtime.Node))
    let mainJs = suiteEntry
    let lockHash =
        use sha = System.Security.Cryptography.SHA256.Create ()
        File.ReadAllBytes (Path.Combine (repoRoot, "package-lock.json"))
        |> sha.ComputeHash
        |> Array.take 8
        |> Array.map (sprintf "%02x")
        |> String.concat ""
    progress (sprintf "provisioning %s (Node %s + node_modules)" (LinuxTarget.describe target) "24")
    let node, nodeModules = LinuxTarget.provision target repoPath lockHash
    LinuxTarget.enableStrictNesting target
    // Node walks up from a compiled file to the FIRST `node_modules`. Point the ones the suite
    // and the child Sessions it spawns resolve from at the Linux tree — and put them
    // back afterwards, so a later run on THIS box does not load Linux binaries. Cleared up front
    // too, in case a crashed run left one behind.
    let linkPaths = [ "tests/Yession.Tests/node_modules"; "app/node_modules" ] |> List.map (fun r -> Path.Combine (repoRoot, r))
    let clearLinks () =
        linkPaths |> List.iter (fun p -> runInherit repoRoot "bash" [ "-c"; sprintf "[ -L %s ] && rm -f %s || true" (shquote p) (shquote p) ] |> ignore)
    clearLinks ()
    try
        linkPaths |> List.iter (fun p -> exec "ln" [ "-sfn"; nodeModules; p ])
        let env =
            [ "YESSION_TEST_CAPS", String.concat " " caps
              "YESSION_NESTED_SANDBOX", "strict"
              // The same tree, at the same path (`repoPath`), so the same file.
              "YESSION_SESSION_RESOURCES", Path.Combine (repoPath, "tests", "resources.yaml") ]
            @ (only |> Option.map (fun text -> "YESSION_TEST_ONLY", text) |> Option.toList)
            @ LinuxTarget.sandboxTools target
        progress
            (sprintf
                "running the Node suite on %s (caps: %s)"
                (LinuxTarget.describe target)
                (if List.isEmpty caps then "cheap tier" else String.concat " " caps))
        let code = LinuxTarget.runNode target repoPath node mainJs env
        if code <> 0 then failwithf "vm-check: the suite failed on %s (exit %d)" (LinuxTarget.describe target) code
    finally
        clearLinks ()

// --- bench: what a person waits for, and whether it is getting worse --------------------------

// `check` proves behaviour and says nothing about time, which leaves a whole class of change
// invisible. So: a measuring run (`bench`), a judgement (`bench-guard`) and a record
// (`bench-publish`) — three verbs because they are three jobs, and keeping them apart is what
// lets the release record without judging and a pull request judge without recording.
//
// The history lives on an ORPHAN `bench` branch, one JSON line per release. Orphan so it never
// touches master's history and never triggers release.yml (`branches: [master]`), and a branch
// rather than a file on master so recording a measurement is not a commit everybody rebases past.

let private benchJson = Path.Combine (dist, "bench.json")
let private benchSvg = Path.Combine (dist, "bench.svg")
let private benchBranch = "bench"
let private benchHistoryFile = "history.jsonl"

/// A recorded point: what it was, and every metric it carried.
type private BenchPoint = { Label : string; Metrics : Map<string, float> }

let private readMetrics (json: string) : Map<string, float> =
    use doc = Text.Json.JsonDocument.Parse json
    let array =
        // A recorded line wraps the array in an object; `dist/bench.json` is the bare array.
        match doc.RootElement.ValueKind with
        | Text.Json.JsonValueKind.Array -> doc.RootElement
        | _ -> doc.RootElement.GetProperty "metrics"
    array.EnumerateArray ()
    |> Seq.map (fun e -> e.GetProperty("name").GetString (), e.GetProperty("value").GetDouble ())
    |> Map.ofSeq

/// Make the recorded history readable here: the branch is not in a fresh clone, and every verb
/// below reads it. It lives with the read rather than in the caller, because a caller that forgot
/// it gets an EMPTY history and no error — `bench-guard` then judges against no baseline and says
/// so, which reads exactly like a repository that has never recorded a point.
///
/// Never with `--depth`, and that is the whole reason this is a function: bench.yml fetched this
/// branch shallow (`--depth=50`, to avoid deepening a clone it had taken at depth 1), and a shallow
/// fetch of ANY ref writes `.git/shallow`, which makes `git rev-parse --is-shallow-repository`
/// answer true for the repository. `bench-publish` computes the version it records, that computation
/// refuses a shallow clone, and on the release path the step is `continue-on-error` — so the whole
/// chart would have stopped being recorded, loudly in one step's log and nowhere else. The history
/// is a few hundred one-line commits on an orphan branch; there was never anything to save here.
let private fetchBenchHistory () =
    tryRun "git" [ "fetch"; "origin"; sprintf "%s:%s" benchBranch benchBranch ] |> ignore

/// Every point recorded so far, oldest first. Read with `git show` rather than a checkout, so
/// this never disturbs the working tree it is being run from.
let private benchHistory () : BenchPoint list =
    fetchBenchHistory ()
    match tryRun "git" [ "show"; sprintf "%s:%s" benchBranch benchHistoryFile ] with
    | None -> []
    | Some text ->
        text.Split '\n'
        |> Array.map (fun l -> l.Trim ())
        |> Array.filter (fun l -> l.StartsWith "{")
        |> Array.map (fun line ->
            use doc = Text.Json.JsonDocument.Parse line
            let label =
                match doc.RootElement.TryGetProperty "version" with
                | true, v -> v.GetString ()
                | _ -> "?"
            { Label = label; Metrics = readMetrics line })
        |> List.ofArray

let private measured () : Map<string, float> =
    if not (File.Exists benchJson) then
        failwithf "no %s — run `bench` first (it is what produces the measurement this judges)" benchJson
    readMetrics (File.ReadAllText benchJson)

/// The middle value of a list. Used for the baseline, so one unlucky release cannot move it.
let private median (xs: float list) : float =
    let sorted = List.sort xs
    sorted.[List.length sorted / 2]

// THE THRESHOLDS, AND WHY THEY ARE THIS LOOSE.
//
// A millisecond budget on a shared CI runner is the flaky test this repo warns about: it goes
// red for reasons nobody changed, everyone learns to re-run it, and it stops being read. A 3x
// one does not — that is far outside anything scheduling noise produces, and it is exactly the
// class of change worth stopping.
//
// The additive floor is what stops a SUB-MILLISECOND metric tripping on jitter, where "3x" is
// 0.9ms and means nothing. 2ms, calibrated against what these metrics actually do: `caret.push`
// sits at 0.3ms and varies by about 0.1 between runs, so the floor is twenty times its jitter
// and still lets a 3x regression in the ~7ms metrics trip. It was 8ms first — half a frame, on
// the reasoning that below that nobody can tell — which made every metric here untrippable,
// because they are all smaller than that. A floor above the thing it is protecting is not a
// floor, it is an off switch.
//
// The slope is a RATIO, so it barely moves with the hardware it was taken on — it can afford
// to be tighter, and it is the one that answers the question this suite was built for.
let private regressionFactor = 3.0
let private regressionFloorMs = 2.0
let private slopeFactor = 2.0
/// Every metric that is a RATIO rather than a duration — a slope across a sweep, or a count
/// per record. They are judged more tightly than the rest (`slopeFactor`) because a ratio
/// taken on one box divides the box out of itself, so what is left moving is the complexity
/// — which is what these exist to catch. A list rather than one name: the suite sweeps three
/// axes now, and a slope that fell through to the duration threshold would be judged three
/// times looser than the number it is. `scroll.renders` is renders per record landing during
/// a fling: exactly one today, and a count has no jitter at all, so 2x is a real change.
///
/// The composer's are the same two kinds. `compose.type.slope` is a keystroke's cost at the
/// largest conversation over the smallest. `compose.renders@<items>` is renders per keystroke,
/// a count like `scroll.renders`, one per size of the sweep (`composeSizes` in Bench.fs),
/// because renders merge where one outlasts the gap between keys and an average across the
/// sizes would mix that in. A count that a fix takes to none leaves no baseline to judge
/// against (`benchGuard` skips a baseline of 0), not a line that any render trips.
///
/// Each scroll and compose ratio again under `.mixed`: the same scenarios over a working
/// session's tool calls and commands rather than prose (`fillers` in Bench.fs).
let private slopeMetrics =
    [ "caret.push.slope"
      "transcript.read.slope"
      "scroll.render.slope"
      "scroll.renders"
      "compose.type.slope"
      "compose.renders@20"
      "compose.renders@200"
      "compose.renders@1000"
      "scroll.mixed.render.slope"
      "scroll.mixed.renders"
      "compose.mixed.type.slope"
      "compose.mixed.renders@20"
      "compose.mixed.renders@200"
      "compose.mixed.renders@1000"
      // Renders per collaborator's caret move, a count like the composer's.
      "watch.renders@200"
      "watch.renders@1000" ]
/// Below this many recorded points there is no baseline worth the name. A guard with nothing to
/// compare against must not invent something.
let private minimumHistory = 3
/// How far back the baseline looks. Long enough to be stable, short enough to track reality.
let private baselineWindow = 10

let private thresholdFor (metric: string) (baseline: float) =
    if List.contains metric slopeMetrics then baseline * slopeFactor
    else max (baseline * regressionFactor) (baseline + regressionFloorMs)

/// The metrics a regression is judged on: p50 (the tail is where a runner's noise lives) and
/// the slopes. p95 is recorded and charted; it is just not what trips the wire.
let private judged (name: string) = name.Contains ".p50@" || List.contains name slopeMetrics

let private benchBaselines () : Map<string, float> =
    let history = benchHistory ()
    if List.length history < minimumHistory then Map.empty
    else
        let window =
            history
            |> List.rev
            |> List.truncate baselineWindow
        window
        |> List.collect (fun p -> Map.toList p.Metrics)
        |> List.groupBy fst
        |> List.map (fun (name, pairs) -> name, median (List.map snd pairs))
        |> Map.ofList

/// THE MEASURING RUN, declared whole, because its budget rests on its narrowing and the two must
/// not be read apart.
///
/// On the .NET CLR alone: every timing suite needs a real browser to time a render (`Verify
/// tiers` refuses one that does not), so compiling the Node suite for a measuring run cost 84
/// seconds of Fable and bought a Node process with not one case in it that measures anything.
///
/// `Browser` is asked for because that one suite needs it. Its allowance is not bought: those
/// 420s pay for the suites that need only a browser, the editor's 210 cases among them, and the
/// narrowing keeps none of them. So the budget is `Bench`'s allowance alone, 240s against the
/// 94s this suite took on CI once it swept two fillers (it was 120s against 37-43s, until the
/// suite grew past the point where 120s was a margin rather than a deadline). It was the 720s
/// of both, which let a hang hold the bench job for twelve minutes before it was named, and
/// `bench-guard`'s re-measure for twelve more.
let private measuring : CheckRun =
    { Caps = [ "Browser"; "Bench" ]
      Runtime = Some Runtime.Clr
      Only = Some "Client performance"
      Allowances = set [ "Bench" ] }

/// Run the measurement. Never judges: `bench-guard` does that, and the release deliberately
/// wants the first without the second.
let bench () =
    runCheckOnce measuring
    let now = measured ()
    match benchBaselines () with
    | b when Map.isEmpty b ->
        printfn "bench: no baseline yet (%d recorded points; %d needed)" (List.length (benchHistory ())) minimumHistory
    | baselines ->
        printfn ""
        printfn "  %-26s %10s %10s %8s" "metric (vs baseline)" "baseline" "now" "change"
        for KeyValue (name, value) in now do
            if judged name then
                match Map.tryFind name baselines with
                | Some b when b > 0.0 ->
                    printfn "  %-26s %10.2f %10.2f %+7.0f%%" name b value ((value / b - 1.0) * 100.0)
                | _ -> ()
        printfn ""

/// Judge the measurement against the recorded history. The ONLY thing in this design that fails
/// on a number, and it fails only on a big one.
///
/// `remeasure` re-runs the suite once when something trips and requires it to trip twice. The
/// dominant flake mode is a single unlucky sample; the scenario costs seconds, so this buys most
/// of the stability a repeat-until-stable loop would, for almost none of the time.
let benchGuard () =
    let baselines = benchBaselines ()
    if Map.isEmpty baselines then
        printfn
            "bench-guard: %d recorded points (%d needed) — recording only, nothing to judge against."
            (List.length (benchHistory ())) minimumHistory
    else
        let trips (values: Map<string, float>) =
            [ for KeyValue (name, value) in values do
                if judged name then
                    match Map.tryFind name baselines with
                    | Some baseline when baseline > 0.0 ->
                        let limit = thresholdFor name baseline
                        if value > limit then yield name, baseline, value, limit
                    | _ -> () ]
        match trips (measured ()) with
        | [] -> printfn "bench-guard: no metric is more than %gx its baseline." regressionFactor
        | first ->
            printfn "bench-guard: %d metric(s) over the line — measuring again before calling it." (List.length first)
            bench ()
            let again = trips (measured ())
            let confirmed =
                again |> List.filter (fun (name, _, _, _) -> first |> List.exists (fun (n, _, _, _) -> n = name))
            if List.isEmpty confirmed then
                printfn "bench-guard: nothing tripped twice — treating the first run as noise."
            else
                let lines =
                    confirmed
                    |> List.map (fun (name, baseline, value, limit) ->
                        let firstValue =
                            first |> List.pick (fun (n, _, v, _) -> if n = name then Some v else None)
                        sprintf
                            "  %s: baseline %.2f, measured %.2f then %.2f, limit %.2f (%.1fx baseline)"
                            name baseline firstValue value limit (value / baseline))
                failwithf
                    "bench-guard: a big performance regression, confirmed by a second measurement:\n%s\n\
                     Baseline is the median of the last %d recorded points on the `%s` branch. Small\n\
                     regressions are charted, not enforced — this is over %gx (%gx for the slope)."
                    (String.concat "\n" lines) baselineWindow benchBranch regressionFactor slopeFactor

// --- the chart -------------------------------------------------------------------------------

// Hand-authored SVG, for two reasons. It adds no dependency to a repository that has been
// careful about them, and the asset has to read on GitHub in BOTH themes — which one
// `prefers-color-scheme` block inside the file handles and no chart library reliably does.
//
// Small multiples: one panel per metric, x = release, one line per document size. The sweep is
// the whole point of the suite, so it is the whole point of the picture.

let private panelW, panelH = 300.0, 150.0
let private padL, padT, gapX, gapY = 46.0, 26.0, 26.0, 42.0

/// Each measured series with the sweep it was taken across, and what that axis COUNTS. The
/// axis is part of the series rather than one list for all of them, because there are two of
/// them now — a document's characters and a terminal transcript's records — and a panel drawn
/// against the wrong one finds no points and draws an empty box that looks like a metric
/// nobody has recorded yet.
///
/// And the UNIT each was taken in. Most are waits, in milliseconds; the open scenario's are
/// what a person opening a session sees — renders and paints counted, the page's movement in
/// pixels — and a panel that called a count of paints "ms" would be read as one.
let private benchSeries =
    let chars = [ 200; 2_000; 20_000 ], "chars"
    let records = [ 400; 1_500; 6_000 ], "records"
    let items = [ 20; 60; 200 ], "items"
    // The composer's sweep reaches further out than the conversation's (`composeSizes` in
    // Bench.fs), so a keystroke's cost is drawn against its own sizes.
    let composed = [ 20; 200; 1_000 ], "items"
    [ "type", chars, "ms"
      "receive", chars, "ms"
      "caret.push", chars, "ms"
      "caret.paint", chars, "ms"
      "transcript.read", records, "ms"
      "scroll.render", items, "ms"
      "scroll.mixed.render", items, "ms"
      "scroll.frame", items, "ms"
      "open.renders", items, "renders"
      "open.paints", items, "paints"
      "open.jump", items, "px"
      "open.blocked", items, "ms"
      "open.time", items, "ms"
      "cold.renders", items, "renders"
      "cold.paints", items, "paints"
      "cold.jump", items, "px"
      "cold.blocked", items, "ms"
      "cold.time", items, "ms"
      "compose.type", composed, "ms"
      "compose.mixed.type", composed, "ms" ]
/// One hue per document size, darkest = largest. Ordered, because the sizes are.
let private sizeColours = [ "#7fd0f5"; "#1ba1e2"; "#0b5f88" ]

let private svgEscape (t: string) = t.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")

let private renderChart (history: BenchPoint list) : string =
    let sb = Text.StringBuilder ()
    let add (fmt: Printf.StringFormat<'a, unit>) = Printf.kprintf (fun s -> sb.AppendLine s |> ignore) fmt
    // Every panel plus one for the slope, two across.
    let panels = (benchSeries |> List.map (fun (metric, _, _) -> metric)) @ slopeMetrics
    let cols = 2
    let rows = (List.length panels + cols - 1) / cols
    let width = padL + float cols * (panelW + gapX)
    let height = padT + float rows * (panelH + gapY) + 18.0
    add "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 %.0f %.0f\" width=\"%.0f\" role=\"img\" aria-label=\"Yession client latency by release, at three sizes per sweep\">" width height width
    add "<style>"
    add "  :root { --ink:#1c1c1c; --dim:#6b6b6b; --grid:#e2e2e2; --ground:#ffffff }"
    add "  @media (prefers-color-scheme: dark) { :root { --ink:#f0f0f0; --dim:#9a9a9a; --grid:#2a2a2a; --ground:#0d1117 } }"
    add "  text { font-family: ui-sans-serif, system-ui, sans-serif; fill: var(--ink) }"
    add "  .ax { fill: var(--dim); font-size: 9px }"
    add "  .ti { font-size: 11px; font-weight: 600 }"
    add "  .gr { stroke: var(--grid); stroke-width: 1 }"
    add "</style>"
    add "<rect width=\"100%%\" height=\"100%%\" fill=\"var(--ground)\"/>"

    let at (i: int) = padL + float (i % cols) * (panelW + gapX), padT + float (i / cols) * (panelH + gapY)
    let points (name: string) = history |> List.map (fun p -> Map.tryFind name p.Metrics)

    panels |> List.iteri (fun i metric ->
        let x0, y0 = at i
        let isSlope = List.contains metric slopeMetrics
        let axis = benchSeries |> List.tryPick (fun (m, (_, counts), _) -> if m = metric then Some counts else None)
        let unit =
            if isSlope then "x"
            else benchSeries |> List.tryPick (fun (m, _, unit) -> if m = metric then Some unit else None) |> Option.defaultValue "ms"
        let series =
            if isSlope then [ (metric, "") ]
            else
                benchSeries
                |> List.tryPick (fun (m, (sizes, _), _) -> if m = metric then Some sizes else None)
                |> Option.defaultValue []
                |> List.map (fun size -> sprintf "%s.p50@%d" metric size, string size)
        let values = series |> List.collect (fun (n, _) -> points n |> List.choose id)
        let top = if List.isEmpty values then 1.0 else max 0.001 (List.max values) * 1.15
        add "<text class=\"ti\" x=\"%.0f\" y=\"%.0f\">%s</text>" x0 (y0 - 8.0) (svgEscape metric)
        add "<line class=\"gr\" x1=\"%.0f\" y1=\"%.0f\" x2=\"%.0f\" y2=\"%.0f\"/>" x0 (y0 + panelH) (x0 + panelW) (y0 + panelH)
        add "<line class=\"gr\" x1=\"%.0f\" y1=\"%.0f\" x2=\"%.0f\" y2=\"%.0f\"/>" x0 y0 x0 (y0 + panelH)
        add "<text class=\"ax\" x=\"%.0f\" y=\"%.0f\" text-anchor=\"end\">%.1f%s</text>" (x0 - 4.0) (y0 + 8.0) top unit
        add "<text class=\"ax\" x=\"%.0f\" y=\"%.0f\" text-anchor=\"end\">0</text>" (x0 - 4.0) (y0 + panelH)
        let n = max 1 (List.length history - 1)
        series |> List.iteri (fun k (name, label) ->
            let colour = if isSlope then "#a8dd00" else List.item (min k (List.length sizeColours - 1)) sizeColours
            let path =
                points name
                |> List.mapi (fun j v -> j, v)
                |> List.choose (fun (j, v) -> v |> Option.map (fun v ->
                    sprintf "%.1f,%.1f" (x0 + panelW * float j / float n) (y0 + panelH - panelH * v / top)))
            if not (List.isEmpty path) then
                add "<polyline fill=\"none\" stroke=\"%s\" stroke-width=\"1.6\" points=\"%s\"/>" colour (String.concat " " path)
                if label <> "" then
                    add "<text class=\"ax\" x=\"%.0f\" y=\"%.0f\" fill=\"%s\">%s</text>" (x0 + panelW - 4.0) (y0 + 10.0 + 11.0 * float k) colour (svgEscape (label + " " + Option.defaultValue "" axis))))

    let last = history |> List.tryLast |> Option.map (fun p -> p.Label) |> Option.defaultValue "?"
    add "<text class=\"ax\" x=\"%.0f\" y=\"%.0f\">%d releases, oldest left · newest: %s · p50 · lower is better</text>" padL (height - 4.0) (List.length history) (svgEscape last)
    add "</svg>"
    sb.ToString ()

/// Record this measurement and redraw. Appends one line to the orphan `bench` branch and pushes
/// it; the chart is rendered from the whole history, including the line just added.
let benchPublish (label: string) =
    let metrics = File.ReadAllText benchJson
    let stamp = DateTime.UtcNow.ToString "yyyy-MM-ddTHH:mm:ssZ"
    let commit = tryRun "git" [ "rev-parse"; "--short"; "HEAD" ] |> Option.defaultValue "?"
    let runner =
        match Environment.GetEnvironmentVariable "RUNNER_OS" with
        | null | "" -> Environment.OSVersion.Platform.ToString ()
        | os -> os
    // One line, so appending is appending and the history is diffable by eye.
    let line =
        sprintf
            "{\"version\":%s,\"commit\":%s,\"at\":%s,\"runner\":%s,\"metrics\":%s}"
            (Text.Json.JsonSerializer.Serialize label)
            (Text.Json.JsonSerializer.Serialize commit)
            (Text.Json.JsonSerializer.Serialize stamp)
            (Text.Json.JsonSerializer.Serialize runner)
            (Text.Json.JsonSerializer.Serialize (Text.Json.JsonDocument.Parse(metrics).RootElement))

    // A worktree rather than a checkout: this runs in a tree that has just built, and a branch
    // switch under it would be a surprise to everything else in the job.
    let work = Path.Combine (Path.GetTempPath (), sprintf "yession-bench-%s" (Path.GetRandomFileName ()))
    let existing = benchHistory ()   // which is what fetches the branch this is about to add a worktree for
    if tryRun "git" [ "rev-parse"; "--verify"; benchBranch ] |> Option.isSome then
        exec "git" [ "worktree"; "add"; work; benchBranch ]
    else
        // First ever run: an ORPHAN, so this branch shares no history with master and nothing
        // that walks master's log ever sees a measurement commit.
        exec "git" [ "worktree"; "add"; "--detach"; work; "HEAD" ]
        exec "git" [ "-C"; work; "checkout"; "--orphan"; benchBranch ]
        exec "git" [ "-C"; work; "rm"; "-rf"; "--quiet"; "." ]
    try
        File.AppendAllText (Path.Combine (work, benchHistoryFile), line + "\n")
        exec "git" [ "-C"; work; "add"; benchHistoryFile ]
        exec "git" [ "-C"; work; "-c"; "user.name=yession-bench"; "-c"; "user.email=bench@yession.invalid"
                     "commit"; "-m"; sprintf "bench: %s" label ]
        exec "git" [ "-C"; work; "push"; "origin"; benchBranch ]
    finally
        exec "git" [ "worktree"; "remove"; "--force"; work ]

    Directory.CreateDirectory dist |> ignore
    let history = existing @ [ { Label = label; Metrics = readMetrics metrics } ]
    File.WriteAllText (benchSvg, renderChart history)
    printfn "bench-publish: recorded %s on `%s` (%d points) -> %s" label benchBranch (List.length history) benchSvg

// --- lint: static checks the ordinary build cannot make ---------------------------------------

// Run a command capturing stdout AND its exit code. Everywhere else in this file a non-zero
// exit is a build failure; here one of the two runs is SUPPOSED to fail, and what it printed
// while failing is the thing being checked.
let private runCapturing (command: string) (arguments: string list) (env: (string * string) list) : int * string =
    let psi = ProcessStartInfo (command)
    arguments |> List.iter psi.ArgumentList.Add
    env |> List.iter (fun (name, value) -> psi.Environment.[name] <- value)
    psi.WorkingDirectory <- repoRoot
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    use p = Process.Start psi
    // Both pipes read while it runs, so one that fills cannot stall it, and `lint`'s bound can
    // end the wait.
    let out = p.StandardOutput.ReadToEndAsync ()
    let err = p.StandardError.ReadToEndAsync ()
    awaitExit p
    p.ExitCode, out.Result + err.Result

/// Every project the solution knows about. Read from Yession.slnx rather than listed here so
/// that a project added tomorrow is analyzed tomorrow — a hand-kept list would let a new
/// template-bearing project opt out of the rule by being forgotten.
let private solutionProjects () =
    let slnx = File.ReadAllText (Path.Combine (repoRoot, "Yession.slnx"))
    [ for m in Text.RegularExpressions.Regex.Matches (slnx, "Path=\"([^\"]+)\"") -> m.Groups.[1].Value ]

let private analyzerOutput =
    Path.Combine (repoRoot, "analyzers", "Yession.Analyzers", "bin", "Release", "net10.0")

/// Every rule, with the fixture that keeps it honest: a source file whose every case is
/// marked with the rule's code or deliberately left unmarked, and which must be reported
/// exactly that way. One entry per rule, because a fixture answers for one rule's eyesight
/// and a shared one would let a blind rule hide behind a sighted one's verdicts.
/// The rule that answers for the others: source the compiler could not build is source no rule
/// read, and `lint` must not report that as a clean product. It exits on its own code because
/// the next step is a different verb — `build`, not a rule to go and fix.
[<Literal>]
let private unjudged = "YES000"

[<Literal>]
let private unjudgedExit = 2

/// A rule rejected the source: the one answer that IS a verdict, and the one a reader fixes right
/// here. It exits on 1, the code any failed task has, and every other `lint` exit is a code of its
/// own so that this one cannot be mistaken for a run that judged nothing.
[<Literal>]
let private rejectedExit = 1

/// A run that did not FINISH judged nothing either, and it exits on a code of its own for the
/// same reason `unjudgedExit` does: the next step is a different verb again. Source that does
/// not compile is answered by `build`; an analyzer that died is answered by running it again,
/// and there is nothing in the product to go and fix.
[<Literal>]
let private unfinishedExit = 3

/// One finding, as the report gives it: which rule, in which file, on which line and column. The
/// message is deliberately not carried — pinning its text would make every reword of a rule a
/// failure of that rule, and stdout already shows a reader the words. The column is, because
/// where on its line a `YES000` starts is what tells the phantom from a real error
/// (`isPhantomMismatch`).
type private Finding =
    { Rule : string
      File : string
      Line : int
      /// 1-based, as SARIF numbers columns.
      Column : int }

/// What one run of the CLI amounted to, which is NOT what its exit code says.
type private Verdict =
    /// It finished and reported what it found — possibly nothing, which is a clean product.
    | Judged of Finding list
    /// It did not finish. That is not a verdict about the source: every rule is still looking,
    /// and the reason belongs to the run rather than to anything in the repository.
    | Unfinished of string

/// Every fixture, and every one of its files whose markers are checked. Usually one — a rule
/// about a declaration can put all its cases in a single file. A rule about how many FILES do
/// something cannot: one file could not break it, so one file could not prove the rule still
/// sees a break either, and every file the fixture spreads its cases across has to be read or
/// the ones outside the first are unchecked.
let private fixtures =
    [ unjudged, "UnjudgedFixture", [ "Uncompilable.fs" ]
      "YES001", "TemplateHoleFixture", [ "Holes.fs" ]
      "YES002", "EmitMacroFixture", [ "Emits.fs" ]
      "YES003", "EmitBodyFixture", [ "Bodies.fs" ]
      "YES004", "RecordShapeFixture", [ "Shapes.fs" ]
      "YES005", "NamespaceShadowingFixture", [ "Scopes.fs" ]
      "YES006", "DomainExportsFixture", [ "Slices.fs" ]
      "YES007", "EnvWriteFixture", [ "Access.fs"; "Owner.fs"; "Elsewhere.fs" ]
      "YES008", "EnvReaderFixture", [ "Access.fs"; "Boot.fs"; "Elsewhere.fs" ]
      "YES009", "EmptyDefaultFixture", [ "Defaults.fs" ]
      // Two projects for one rule. YES010 judges a project that can NAME an awaiting seam, so
      // the silence of a project with none is half of what it says and cannot be shown from
      // inside a project that declares one.
      "YES010", "AwaitSeamFixture", [ "Seam.fs"; "Elsewhere.fs" ]
      "YES010", "AwaitNoSeamFixture", [ "Unguarded.fs" ]
      // Three for YES011, which judges a project by what is in its REACH: one reaching a Yession
      // project by reference, one that is a Yession project and references nothing (the
      // Domain's shape), and one with nothing Yession in reach, which must stay silent over the
      // same emits the first is reported for.
      "YES011", "EmitInProductFixture", [ "Product.fs" ]
      "YES011", "Yession.EmitInDomainFixture", [ "Domain.fs" ]
      "YES011", "EmitInBindingFixture", [ "Binding.fs" ]
      "YES012", "PageScriptFixture", [ "Typed.fs"; "Seam.fs"; "Elsewhere.fs" ]
      // Two for YES013, which shares YES011's line between product and binding (`Population.reach`):
      // a Yession project, which must be reported, and one with nothing Yession in reach, which
      // must stay silent over the same constructs.
      "YES013", "Yession.BindingOnlyFixture", [ "Product.fs" ]
      "YES013", "BindingOnlyInBindingFixture", [ "Binding.fs" ]
      "YES014", "SleepFixture", [ "Sleeps.fs" ]
      // Two each for YES015, YES016 and YES017, on YES013's line between product and binding
      // (`Population.reach`): a Yession project, which must be reported, and one with nothing
      // Yession in reach, which must stay silent over the same constructs.
      "YES015", "Yession.DynamicAccessFixture", [ "Product.fs" ]
      "YES015", "DynamicAccessInBindingFixture", [ "Binding.fs" ]
      "YES016", "Yession.UncheckedCastFixture", [ "Product.fs" ]
      "YES016", "UncheckedCastInBindingFixture", [ "Binding.fs" ]
      "YES017", "Yession.ObjSignatureFixture", [ "Signatures.fs" ]
      "YES017", "ObjSignatureInBindingFixture", [ "Binding.fs" ]
      // Two for YES018, on the same line between product and binding (`Population.reach`): a
      // Yession project, which must be reported, and one with nothing Yession in reach, which
      // must stay silent over the same literals.
      "YES018", "Yession.EmDashFixture", [ "Copy.fs" ]
      "YES018", "EmDashInBindingFixture", [ "Binding.fs" ]
      "YES019", "SyncLoopFixture", [ "Loops.fs" ]
      "YES020", "TemplateHolePositionFixture", [ "Positions.fs" ]
      "YES021", "SignalFixture", [ "Signals.fs" ] ]

let private fixtureProject name =
    Path.Combine ("analyzers", "fixtures", name, name + ".fsproj")

// --- lock: rewrite every packages.lock.json --------------------------------------------------

// The one restore allowed to change a lockfile. Directory.Build.props puts every restore in
// locked mode, so a package added, removed or bumped fails the next build until this runs; a
// global property on the command line outranks the one in the props file, and that is the
// whole switch. Covers every project anything restores: the solution, and the analyzer fixtures
// that live outside it.
let private lock () =
    let projects =
        "Yession.slnx" :: (fixtures |> List.map (fun (_, name, _) -> fixtureProject name) |> List.distinct)
    for project in projects do
        exec "dotnet" [ "restore"; project; "--force-evaluate"; "-p:RestoreLockedMode=false" ]

let private fixtureSource name file =
    Path.Combine (repoRoot, "analyzers", "fixtures", name, file)

/// The CLI answers by EXITING non-zero, and it does that for two different reasons: it
/// reported something, or it fell over. Those must not read the same. It reads a project by
/// COMPILING it, and asking the typed tree about an expression the compiler only got through
/// by error recovery throws out of FCS — so an unrestored project takes the whole run down.
/// A run that died judged nothing, and reporting it as "a hole renders the wrong thing" sends
/// the next reader to a template that is fine.
let private findingsIn (report: string) : Finding list option =
    try
        use doc = Text.Json.JsonDocument.Parse (File.ReadAllText report)

        Some
            [ for run in doc.RootElement.GetProperty("runs").EnumerateArray () do
                  for result in run.GetProperty("results").EnumerateArray () do
                      // One location each: the rules anchor a finding at the declaration or the
                      // call it is about, and a second would be the same finding again.
                      for location in result.GetProperty("locations").EnumerateArray () |> Seq.truncate 1 do
                          let at = location.GetProperty "physicalLocation"

                          yield
                              { Rule = result.GetProperty("ruleId").GetString ()
                                File = at.GetProperty("artifactLocation").GetProperty("uri").GetString ()
                                Line = at.GetProperty("region").GetProperty("startLine").GetInt32 ()
                                Column = at.GetProperty("region").GetProperty("startColumn").GetInt32 () } ]
    with _ ->
        // A report that will not parse is a report that was not finished being written.
        None

/// The phantom `YES000`: a type mismatch that appears in CI alone, anchored at a column that
/// addresses no character of its own line (`analyzers/AGENTS.md`, "A YES000 that will not
/// reproduce"). An error the compiler really made starts ON the code it is about, so a start
/// column past the last character of the line it names is the one tell the report carries.
/// `column` is 1-based, as SARIF numbers it, so a line of `n` characters has columns 1 to `n`.
let private isPhantomMismatch (column: int) (lineText: string) : bool = column > lineText.Length

/// Where a finding's file is on disk. The CLI spells a report path relative to `--code-root`
/// (`analyzers/...`; before FSharp.Analyzers.SDK 0.41 it began with the repository directory's
/// own name). The fixture check in `analyzers` fails if that stops being true, because
/// `sourceLine` would otherwise go quiet without saying so.
let private findingPath (finding: Finding) : string =
    Path.Combine (repoRoot, finding.File)

/// The text of the line a finding is anchored on, or nothing when it cannot be read: a report
/// path that is not in this tree, or a line number the file does not reach. Either way the
/// finding is not shown to be the phantom, which is what `None` answers.
let private sourceLine (finding: Finding) : string option =
    try
        let lines = File.ReadAllLines (findingPath finding)

        if finding.Line >= 1 && finding.Line <= lines.Length then
            Some lines.[finding.Line - 1]
        else
            None
    with
    | :? IOException
    | :? UnauthorizedAccessException -> None

/// What `lint` says right after a `YES000` it can recognise as the phantom, so that the reader
/// meets the known remedy at the moment they need it. Nothing for any other `YES000`: those
/// are real compile errors, and `build` shows them.
let private phantomHint (findings: Finding list) : string option =
    let phantoms =
        findings
        |> List.filter (fun f ->
            f.Rule = unjudged && (sourceLine f |> Option.exists (isPhantomMismatch f.Column)))

    if List.isEmpty phantoms then
        None
    else
        let where =
            phantoms
            |> List.map (fun f -> $"%s{Path.GetRelativePath (repoRoot, findingPath f)}:%d{f.Line}")
            |> String.concat ", "

        Some(
            $"lint: %s{where}: this YES000 starts past the end of its line. If `build` compiles the "
            + "file cleanly, it is the phantom type mismatch that appears in CI alone.\n"
            + "lint: every known case was a name rebound across an option boundary (`x : T option`, "
            + "then `x : T`). Rename the inner binding.\n"
            + "lint: the cause is not known, so a case that does not fit is worth reporting."
        )

let private analyze (projects: string list) : Verdict * string =
    // A path of this run's own. Two `lint`s can be in flight on one box — several agents
    // working in parallel worktrees is exactly how this repository is often driven — and a
    // shared path would let one run read the other's receipt, or delete it mid-write.
    let runId = Guid.NewGuid().ToString "N"
    let report = Path.Combine (Path.GetTempPath (), $"yession-lint-%s{runId}.sarif")

    try
        let code, output =
            runCapturing
                "dotnet"
                [ "fsharp-analyzers"
                  for p in projects do
                      "--project"
                      p
                  "--analyzers-path"
                  analyzerOutput
                  // So the report's paths are relative to the repository rather than to
                  // whatever directory this happened to run from.
                  "--code-root"
                  repoRoot
                  "--report"
                  report ]
                // THE ANALYZER CLI'S HEAP IS CAPPED. Left alone, the GC let it grow to about 10 GB
                // before collecting, while what it keeps alive is 2-3 GB: on a 4-core, 15 GB box
                // (Nov 2026), the solution run peaked at 10.5 GB uncapped, 5.4 GB at a 5 GiB cap
                // (310s against 335s), 3.4 GB at 3 GiB (376s), and died at 2 GiB. Whole `lint`
                // went from a 10.0-11.0 GB peak to 5.9 GB. 5 GiB keeps twice the floor as
                // headroom. A run that outgrows it dies without a report, which `analyze`
                // answers as `Unfinished`, not as a finding; raise the cap then.
                [ "DOTNET_GCHeapHardLimit", "0x140000000" ]

        let verdict =
            // A death the CLI lives long enough to NAME. Read first because it says more than
            // the missing report does, and it is the same answer either way.
            if output.Contains "critical: Unhandled exception" then
                Unfinished "an analyzer died reading these projects"
            elif not (File.Exists report) then
                Unfinished $"the analyzer exited %d{code} without writing a report"
            else
                match findingsIn report with
                | Some findings -> Judged findings
                | None -> Unfinished $"the analyzer exited %d{code} leaving a report nothing could read"

        verdict, output
    finally
        try
            File.Delete report
        with _ ->
            ()

/// Whether a finding was reported in one fixture's project. Every fixture is analyzed in ONE run,
/// so the report holds all of their findings, and this is what hands each fixture its own. By
/// the fixture's directory, because a file name alone is not unique across fixtures:
/// `EnvWriteFixture` and `EnvReaderFixture` each have an `Access.fs` and an `Elsewhere.fs`, with
/// cases for different rules on different lines.
let private inFixture (fixture: string) (finding: Finding) : bool =
    finding.File.Replace('\\', '/').StartsWith ($"analyzers/fixtures/%s{fixture}/")

/// The lines ONE rule reported on in one fixture, whatever else it said. Enough to compare
/// against that fixture's markers and nothing more: pinning the message text would make every
/// reword of it a failure of the rule.
///
/// Filtered by the rule's code, because a fixture answers for one rule's eyesight and the
/// others are still looking. The emit rules read the same macros from opposite ends, so a case
/// one of them is asking about is routinely something the other has an opinion on — a repeated
/// `$0` is a correct macro to `YES002` and a re-evaluated argument to `YES003`, and each
/// fixture needs to be able to carry it without the other's verdict landing in the count.
let private reportedLines (code: string) (source: string) (findings: Finding list) =
    // `source` is the fixture file's NAME, and the report spells a path relative to
    // `--code-root`; matching on the tail is what makes the comparison independent of which
    // prefix the CLI chose. It is asked about one fixture's findings at a time (`inFixture`), so
    // a name is unambiguous within them.
    findings
    |> List.filter (fun f -> f.Rule = code && f.File.Replace('\\', '/').EndsWith ("/" + source))
    |> List.map (fun f -> f.Line)
    |> List.distinct
    |> List.sort

// `analyzers/Yession.Analyzers` reads the typed tree — first to check that there IS one worth
// reading (a file the compiler could not build is a file no rule judged), then for the things
// the compiler will not say: what a Lit template hole renders, whether an `[<Emit>]` macro names the arguments its
// binding takes, and whether the JavaScript around those substitutions survives being pasted
// into a caller's scope (each rule's own source says why the compiler cannot). They are run here
// rather than in `check` because they are the same shape of check as actionlint — source
// judged without running it — and because they need nothing `check` makes, so the PR gate runs
// them beside it rather than after it (`pr-gate`).
//
// One run over the product, then one over every fixture, and the fixtures are what keep the
// product run honest. The product must be clean; each FIXTURE must report exactly the lines it
// marks with its rule's code. Without them a rule that had stopped seeing anything — a loader
// that no longer matches the assembly name, a typed-tree shape moved by a compiler upgrade, a
// project that failed to restore — would report a clean product and pass.
let private analyzers () =
    restore ()
    exec "dotnet" [ "build"; "analyzers/Yession.Analyzers/Yession.Analyzers.fsproj"; "-c"; "Release" ]
    // Every restore here is load-bearing, and the solution one is easy to think redundant on a
    // machine that has built before. It is not: in the PR gate `lint` starts on a fresh checkout
    // at the same moment as `check` (`pr-gate`), so nothing has restored anything yet, and a
    // project whose references have not resolved compiles only through error recovery — which
    // is the one thing the typed-tree API cannot be asked about. The fixtures are not in the
    // solution, so each needs its own.
    exec "dotnet" [ "restore"; "Yession.slnx" ]

    for _, name, _ in fixtures do
        exec "dotnet" [ "restore"; fixtureProject name ]

    let verdict, output = analyze (solutionProjects ())

    // THREE answers, not two, and each calls for a different verb. A rule rejecting source is a
    // fault to fix right here. A file the compiler could not build is not a verdict at all:
    // what it could not build is missing from the tree every rule reads, so the rules passed
    // over it in silence. And a run that never finished is not a verdict either — nothing was
    // judged, and nothing in the repository is what went wrong.
    //
    // The last of those used to arrive as the first. The CLI exits non-zero for a finding and
    // for its own death alike, and a process that is KILLED — a runner reclaimed, a container
    // out of memory — says nothing at all on its way out, so "your source is bad" and "I never
    // ran" were one sentence with an empty body under it. That reached CI twice in a day, each
    // time sending a reader to hunt a rule that had never fired.
    //
    // So the verdict is read from the report rather than inferred from the exit code, because
    // the report is ours: this run names the path, and a run that finishes writes one whether
    // or not it found anything while a run that is killed writes none.
    match verdict with
    | Unfinished why ->
        printfn "%s" output

        eprintfn
            "lint: %s — so nothing was judged. This is not a finding to fix: run `lint` again."
            why

        exit unfinishedExit
    | Judged findings when findings |> List.exists (fun f -> f.Rule = unjudged) ->
        printfn "%s" output
        phantomHint findings |> Option.iter (eprintfn "%s")

        eprintfn
            "lint: %s"
            ("source that does not compile cannot be judged — the rules read a tree missing "
             + "whatever the compiler dropped. Run `build`, fix the errors above, then lint again.")

        exit unjudgedExit
    | Judged findings when not (List.isEmpty findings) ->
        printfn "%s" output

        // Not a `failwith`: its stack trace would be the last thing printed, and the line that
        // names the next step has to be.
        eprintfn "lint: a rule rejected the source. Fix the findings above, then run `lint` again."

        exit rejectedExit
    | Judged _ -> ()

    // ONE run over every fixture, not one each. A fixture took nine and a half seconds on its
    // own, and five of them went before any rule read a line: starting the CLI, loading FCS and
    // the analyzers, cracking the project through MSBuild, and type-checking it against
    // FSharp.Core and the framework. One run pays for those once, and the 25 fixtures went from
    // about 240s to about 100s with byte-identical findings. Each fixture is still judged on its
    // own findings (`inFixture`), and a project the CLI cannot load ends the run without a
    // report, which `analyze` answers as `Unfinished` rather than as a fixture that saw nothing.
    //
    // The same three answers, and the middle one matters most here: a fixture exists to catch a
    // rule that has gone blind, so a run that died must not be read as one that saw nothing.
    // That was silently possible while this discarded the exit code. One death stops every
    // fixture's verdict, and only the exception the CLI printed says which project it was reading.
    let fixtureProjects = fixtures |> List.map (fun (_, name, _) -> fixtureProject name) |> List.distinct

    let fixtureFindings, fixtureOutput =
        match analyze fixtureProjects with
        | Judged findings, output -> findings, output
        | Unfinished why, output ->
            printfn "%s" output
            failwithf "lint: the fixtures could not be judged: %s. Run `lint` again." why

    for code, name, files in fixtures do
        let own = fixtureFindings |> List.filter (inFixture name)

        // What the CLI printed about this fixture alone. The run printed every fixture's
        // findings, and a reader chasing one rule needs the lines for this one.
        let printOwn () =
            fixtureOutput.Split '\n'
            |> Array.filter (fun line -> line.Replace('\\', '/').Contains ($"/analyzers/fixtures/%s{name}/"))
            |> Array.iter (printfn "%s")

        // A fixture that does not compile was read only as far as the compiler got, so what its
        // rule did not report there is no evidence that the rule can see. That matters most for
        // a fixture whose rule must stay SILENT: a binding fixture whose emits the compiler
        // dropped is silent for the wrong reason, and reads exactly like one that passed. The
        // unjudged fixture is the one that must not compile, and its markers say where.
        if code <> unjudged then
            match own |> List.tryFind (fun f -> f.Rule = unjudged) with
            | Some f ->
                printOwn ()
                failwithf
                    "lint: the %s fixture does not compile (%s:%d, above), so what %s did not report in it proves nothing. Fix the fixture, then run `lint` again."
                    name
                    (Path.GetRelativePath (repoRoot, findingPath f))
                    f.Line
                    code
            | None -> ()

        for file in files do
            let expected =
                File.ReadAllLines (fixtureSource name file)
                |> Array.indexed
                |> Array.filter (fun (_, line) -> line.EndsWith ("// " + code))
                |> Array.map (fun (i, _) -> i + 1)
                |> List.ofArray

            let actual = reportedLines code file own

            if actual <> expected then
                printOwn ()
                failwithf
                    "lint: %s is not seeing what it should. %s marks lines %A; the analyzer reported %A"
                    code
                    file
                    expected
                    actual

        // `phantomHint` says nothing when it cannot find the line a finding names, so a report
        // path convention that moved would switch it off in silence. The `YES000` this fixture
        // marks is a real error inside its line: `sourceLine` must read that line, and
        // `isPhantomMismatch` must not take it for the phantom.
        if code = unjudged then
            for f in own |> List.filter (fun f -> f.Rule = unjudged) do
                if Option.isNone (sourceLine f) then
                    failwithf
                        "lint: the YES000 hint cannot read %s:%d, so it could never fire. The CLI spells report paths relative to --code-root; if that changed, change `findingPath` in tasks.fsx"
                        f.File
                        f.Line

            if Option.isSome (phantomHint own) then
                failwithf
                    "lint: the YES000 hint fired on %s, whose error lies inside its line. SARIF columns are 1-based; if that changed, change `isPhantomMismatch` in tasks.fsx"
                    name

// THE LINT'S BUDGET IS THE WHOLE VERB'S: actionlint, the tools' restore, the analyzers' build, a
// restore per fixture, and an analyzer run over the product and then one over the fixtures. Any
// of them can hang, and the analyzer runs print nothing until they end.
//
// Measured on CI from 13 to 17 Oct 2026: pr.yaml's lint step took 234-593s in 200 green `test`
// jobs, 375s at the median. It ran on its own then, ahead of `check`. The PR gate now runs it
// beside `check` (`pr-gate`), on a fresh checkout that pays every restore cold, and the two share
// the runner's cores. Every green `test` job since, four on 18 Oct 2026, timed it there in
// 520-643s, with one analyzer run over all the fixtures. A 4-core dev container, alone under a
// shared build lock, took 868s beside check against 611s alone.
// Twenty-seven minutes is about two and a half times the slowest of those four, for the reason
// `nodeBudgetMs` gives: this is a hang detector, not a deadline a slow runner should meet with a
// minute to spare. Four runs are few, so it is rounded up to the next minute rather than to the
// nearest. The `test` job's steps before `pr-gate` took at most 268s, so a hung lint is refused
// by about the thirty-second minute of that job's forty-eight, while `check` carries on beside
// it. What this replaces is no deadline at all: a hang ran to the job's bound and was cancelled
// there, with no line saying which step.
let private lintBudget : Bound =
    { Step = "lint"
      BudgetMs = 1_620_000
      Basis =
        "about two and a half times the slowest `lint` on CI beside `check` (`lintBudget` in tasks.fsx has the measurements)"
      Next =
        "A run that did not finish judged nothing, so there is no finding here to fix. Run `lint` again. If it\n\
         stops in the same command again, that command hangs by itself: run it by hand, from the repository\n\
         root, to watch where." }

// A workflow file is only validated by GitHub when it RUNS. release.yml runs on master — after a
// PR has merged — so a syntax error in it is invisible to PR CI and lands already broken: a
// colon-space in an unquoted step name once stopped the whole file parsing, and every master
// release failed at startup (zero jobs) until it was fixed. actionlint parses every workflow and
// type-checks its expressions, so the PR gate can catch that class of break before it merges.
// Run from repoRoot with no arguments, it finds .github/workflows itself.
let lint () =
    try
        bounded lintBudget (fun () ->
            exec "actionlint" []
            analyzers ())
    with Overran _ ->
        // A run that did not finish, which is what `unfinishedExit` answers. Not a `failwith`:
        // the refusal above says what to do next, and a stack trace would bury it.
        exit unfinishedExit

// --- audit: the shipped npm tree against the advisory database ---------------------------------
//
// `npm audit --omit=dev` asks the registry which advisories cover the production tree that
// package-lock.json locks. Every advisory it reports fails this verb, unless
// `audit-exceptions.json` lists it: an advisory somebody has read and cannot close yet, with why
// and since when. So a new advisory stops the next pull request rather than waiting for somebody
// to run an audit by hand, and one that cannot be fixed stays written down beside the reason.
//
// An exception names the advisory's URL and the package's path in the lock, not its bare name.
// One advisory can cover two copies of a package, and the path keeps an exception for a copy
// nothing can move from also covering one that a bump would fix: the nested `zod` 3 under the
// sandbox runtime, and the root `zod` 4 beside it.
//
// It is not part of `lint`. It reads the registry, and lint judges the source alone, so it gives
// the same answer offline and on a commit that has not changed.

/// One advisory `npm audit` reported against one copy of a package.
type private Advisory =
    { /// The package's path in package-lock.json, as `node_modules/<name>` or nested below one.
      Package: string
      Url: string
      Severity: string
      Title: string }

let private auditExceptions = Path.Combine (repoRoot, "audit-exceptions.json")

/// The advisories `audit-exceptions.json` lists, as (package, advisory URL). An entry with no
/// reason or no date is refused: an exception nobody can judge again is one nobody removes.
let private listedExceptions () : Set<string * string> =
    use doc = Text.Json.JsonDocument.Parse (File.ReadAllText auditExceptions)
    [ for entry in doc.RootElement.EnumerateArray () do
          let field (name: string) =
              match entry.TryGetProperty name with
              | true, value when value.ValueKind = Text.Json.JsonValueKind.String && value.GetString () <> "" -> value.GetString ()
              | _ -> failwithf "audit: an entry in audit-exceptions.json has no `%s`:\n%s" name (entry.GetRawText ())
          let package, advisory = field "package", field "advisory"
          field "reason" |> ignore
          match DateOnly.TryParseExact (field "date", "yyyy-MM-dd") with
          | true, _ -> ()
          | _ -> failwithf "audit: the `date` of the exception for %s is not yyyy-MM-dd" advisory
          package, advisory ]
    |> Set.ofList

/// What `npm audit` reports. It exits 1 when it finds an advisory, so the exit code says nothing
/// here: the JSON does, and a failed lookup is a JSON with an `error` in it.
let private reportedAdvisories () : Advisory list =
    let psi = ProcessStartInfo "npm"
    [ "audit"; "--omit=dev"; "--json" ] |> List.iter psi.ArgumentList.Add
    psi.WorkingDirectory <- repoRoot
    psi.RedirectStandardOutput <- true
    use p = Process.Start psi
    let output = p.StandardOutput.ReadToEndAsync ()
    awaitExit p
    use doc = Text.Json.JsonDocument.Parse output.Result
    match doc.RootElement.TryGetProperty "error" with
    | true, error -> failwithf "audit: npm audit could not answer (exit %d):\n%s" p.ExitCode (error.GetRawText ())
    | _ -> ()
    // A package's `via` holds its own advisories as objects, and the packages it inherits one
    // from as names. The names are skipped: that advisory is reported again on the package it is in.
    [ for vulnerability in doc.RootElement.GetProperty("vulnerabilities").EnumerateObject () do
          for via in vulnerability.Value.GetProperty("via").EnumerateArray () do
              if via.ValueKind = Text.Json.JsonValueKind.Object then
                  for node in vulnerability.Value.GetProperty("nodes").EnumerateArray () do
                      { Package = node.GetString ()
                        Url = via.GetProperty("url").GetString ()
                        Severity = via.GetProperty("severity").GetString ()
                        Title = via.GetProperty("title").GetString () } ]
    |> List.distinct

let audit () =
    let listed = listedExceptions ()
    let unlisted =
        reportedAdvisories ()
        |> List.filter (fun advisory -> not (listed.Contains (advisory.Package, advisory.Url)))
    for advisory in unlisted do
        eprintfn "%-8s %s  %s\n         %s" advisory.Severity advisory.Package advisory.Url advisory.Title
    if not unlisted.IsEmpty then
        // An exit, not a `failwith`: the lines above are the finding, and a stack trace would bury them.
        eprintfn
            "audit: %d advisor%s against the production tree, not in audit-exceptions.json. Move the package out of the range (`npm update <name>`, or a bump in package.json); list it only when no release does, with the reason and the date."
            unlisted.Length
            (if unlisted.Length = 1 then "y" else "ies")
        exit 1
    printfn "audit: no advisory outside audit-exceptions.json"

// --- agents: the agent files apm generates, against their sources --------------------------------
//
// `.apm/` holds the sources of this repository's agent files, and `apm.yml` names the packages
// beside them. `apm install` deploys the skills into `.claude/skills/` and `.agents/skills/` and
// the instructions into `.claude/rules/`, and records a hash of every file it wrote in
// `apm.lock.yaml`. `apm compile --target agents` writes the instructions into each `AGENTS.md`,
// which a Yession session reads from a checkout. Every one of them is generated: an edit to a
// copy, or to a source without a redeploy, leaves the two apart, and the agent in this checkout
// reads text no review saw. So the PR gate runs this, and `--install` is what clears it.
//
// Two checks, because apm has one for each half. `apm audit --ci` replays the lock and fails on
// a deployed file that differs from it. It does not look at `AGENTS.md`, which compile writes and
// the lock does not record, so this compiles them again and compares the result with the tree,
// then puts the tree back: a check that rewrote files would hide the drift it found.
//
// apm is nixpkgs' (devenv.nix). Not part of `lint`: the replay fetches each remote dependency
// again, and lint judges the source alone.
let agents (args: string list) =
    let apm (arguments: string list) = exec "apm" arguments
    let compile () = apm [ "compile"; "--target"; "agents" ]
    // Every AGENTS.md git would commit, with its text, or None for one that is not there.
    let agentsMds () =
        run "git" [ "ls-files"; "--cached"; "--others"; "--exclude-standard"; "--"; ":(glob)**/AGENTS.md" ]
        |> fun listed -> listed.Split ('\n', StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun path ->
            let full = Path.Combine (repoRoot, path)
            path, (if File.Exists full then Some (File.ReadAllText full) else None))
        |> Map.ofArray
    let refuse (what: string) =
        // An exit, not a `failwith`: apm's report above is the finding, and a stack trace would bury it.
        eprintfn
            "agents: %s. Edit the source in `.apm/` (or the package `apm.yml` names), never a generated copy, then run `agents --install` and commit what it changes."
            what
        exit 1
    match args with
    | [] ->
        try apm [ "audit"; "--ci" ] with ChildFailed _ -> refuse "the deployed agent files differ from apm.lock.yaml"
        let before = agentsMds ()
        compile ()
        let after = agentsMds ()
        let stale =
            Set.union (before |> Map.keys |> Set.ofSeq) (after |> Map.keys |> Set.ofSeq)
            |> Set.filter (fun path -> Map.tryFind path before |> Option.flatten <> (Map.tryFind path after |> Option.flatten))
        for path, text in Map.toSeq before do
            let full = Path.Combine (repoRoot, path)
            match text with
            | Some text -> File.WriteAllText (full, text)
            | None -> ()
        for path in after |> Map.keys do
            if not (before.ContainsKey path) then File.Delete (Path.Combine (repoRoot, path))
        if not stale.IsEmpty then
            refuse (sprintf "%s differ%s from what .apm/instructions compiles to" (String.concat ", " stale) (if stale.Count = 1 then "s" else ""))
    | [ "--install" ] ->
        apm [ "install" ]
        compile ()
    | _ -> failwith "agents [--install]"

// --- pr-gate: lint and check at once ----------------------------------------------------------
//
// pr.yaml's `test` job ran `lint` and then `check`, and neither needs anything the other makes:
// lint judges the source, check builds it and runs it. On CI, over 40 green runs, that was 9.0
// minutes of lint ahead of 14.6 of check, in the one job the merge queue waits for. Side by side,
// the job takes `check`'s time and what the two cost each other. Measured on a 4-core dev
// container, alone under a shared build lock, each run from a clean tree with the box's package
// caches warm, and with the PR's capabilities (one run each, 17 Oct 2026):
//
//                          wall    box memory at peak
//     lint, then check     1578s    8.8 GB
//     pr-gate               970s   11.0 GB   (lint 868s, check 963s)
//     check alone           861s    5.8 GB
//     lint alone            611s    8.5 GB
//
// So the two cost each other 109s of `check`'s time, in place of all of lint's, and need about
// 11 GB at once, which a 16 GB runner holds.
//
// It takes no build slot of its own. Each side is a verb that takes one (`withBuildSlot`), and
// each side is a build's worth of memory: under one slot, the two would be two builds where the
// slot count promised one. Where slots are off, as on CI, both start at once; where they are
// scarce, the second side waits for one, and the gate is as slow as running them in turn.
//
// Each side is this script again, in a child process of its own, rather than the verb called
// here, for two reasons. `lint` answers with an exit code of its own (`unjudgedExit`,
// `unfinishedExit`) by EXITING, which in this process would end `check` half way. And both send
// their tools' output straight to the console (`runInherit`), so two of them in one process
// interleave with nothing to say whose a line is. Through a pipe of its own, every line a side or
// anything it starts prints arrives here, and goes out marked with the side's name.
//
// Both sides restore the tools and the solution on their way in (`analyzers`, and check's
// `Target.Tools` and `Target.Packages`). Two solution restores at once NuGet takes: probed three
// times on a clean tree, each pair finished green. Two TOOL restores at once it does not, on a
// runner whose package folder is empty: the first `dotnet tool restore` extracts each tool's
// package, and the second fails on the same file ("being used by another process"), which is
// how this gate's first CI run ended. A dev box never shows it, because its tools are already
// in place. So the gate makes both targets once, before either side starts, and each side's own
// restore then finds them there. The two also share `obj/Debug`: the analyzers crack every project in Debug, which writes
// its generated `AssemblyInfo.fs` and caches there, and check's `Target.ClrSuite` builds into the
// same directories. Forced to overlap twice on a clean tree, both finished green and the
// analyzers found nothing; the files they share are generated identically by either.

/// One side of the gate: the verb it runs, and the name its lines are marked with.
type private Side =
    { Name: string
      Verb: string list }

/// Run one side to its end, handing each line it prints to `say`, marked with its name. Answers
/// its exit code and how long it took.
let private runSide (say: string -> unit) (mark: string) (side: Side) : int * TimeSpan =
    let psi = ProcessStartInfo "dotnet"
    "fsi" :: "tasks.fsx" :: side.Verb |> List.iter psi.ArgumentList.Add
    psi.WorkingDirectory <- repoRoot
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    let clock = Stopwatch.StartNew ()
    use p = new Process (StartInfo = psi)
    let forward = DataReceivedEventHandler (fun _ line -> if not (isNull line.Data) then say (mark + line.Data))
    p.OutputDataReceived.AddHandler forward
    p.ErrorDataReceived.AddHandler forward
    p.Start () |> ignore
    p.BeginOutputReadLine ()
    p.BeginErrorReadLine ()
    // The overload with no deadline, because it also waits for both pipes to drain: the last
    // lines a side prints are the ones that say why it failed.
    p.WaitForExit ()
    p.ExitCode, clock.Elapsed

let private prGate (checkArgs: string list) =
    make [ Target.Tools; Target.Packages ]
    let sides = [ { Name = "lint"; Verb = [ "lint" ] }; { Name = "check"; Verb = "check" :: checkArgs } ]
    let width = sides |> List.map (fun side -> side.Name.Length) |> List.max
    // `Console.Out` is synchronised, so a line written by one side is never split by the other's.
    let say (line: string) = Console.Out.WriteLine line
    let verdict (side: Side) (code: int) (took: TimeSpan) =
        if code = 0 then sprintf "pr-gate: %s passed in %.0fs" side.Name took.TotalSeconds
        else sprintf "pr-gate: %s FAILED (exit %s) after %.0fs" side.Name (diedOf code) took.TotalSeconds
    let ended =
        sides
        |> List.map (fun side ->
            Threading.Tasks.Task.Run (fun () ->
                let code, took = runSide say (sprintf "%-*s | " width side.Name) side
                // Said the moment it ends, so a reader of a live log knows one side is done.
                say (verdict side code took)
                side, code, took))
        |> Array.ofList
    let results = (Threading.Tasks.Task.WhenAll ended).Result
    // Again at the end, both together and below everything either side printed, because that is
    // where a reader looks first.
    for side, code, took in results do
        say (verdict side code took)
    let failed = results |> Array.filter (fun (_, code, _) -> code <> 0)
    for side, _, _ in failed do
        eprintfn
            "pr-gate: %s failed. Its lines above are marked `%s |`, and its last ones say what to do next. `%s` alone prints the same, unmarked."
            side.Name
            side.Name
            (String.concat " " side.Verb)
    if failed.Length > 0 then exit 1

// --- brand -----------------------------------------------------------------------------------
// The mark, as the product carries it: `src/Yession.App/Brand.fs` is GENERATED from
// `assets/logo` (the reference set, itself generated by `assets/logo/gen.py`), so the bytes a
// session serves for its icon and its tab are the reference set's by construction and never
// a copy somebody pasted. A cheap-tier test (`Phase4`) reads both and says when they have
// drifted, which is what makes running this after regenerating the assets a thing you cannot
// forget rather than a thing you have to remember.

let brandFile = Path.Combine (repoRoot, "src", "Yession.App", "Brand.fs")

let brandSource () =
    let asset name = Path.Combine (repoRoot, "assets", "logo", name)
    let svg name =
        let text = (File.ReadAllText (asset name)).Trim ()
        if text.Contains "\"\"\"" then failwithf "%s contains a triple quote and cannot be a triple-quoted literal" name
        if text.Contains "{" || text.Contains "}" then failwithf "%s contains a brace, which an interpolated template would read as a hole" name
        text
    // ONE literal, continued with backslashes so the file diffs line by line rather than as
    // a single 160KB line — and not a chain of `+`, which the compiler would nest 1,500 deep.
    let iconPng = Convert.ToBase64String (File.ReadAllBytes (asset "icon-512.png"))
    let wrapped =
        [ for i in 0 .. 100 .. iconPng.Length - 1 -> "          " + iconPng.Substring (i, min 100 (iconPng.Length - i)) ]
        |> String.concat "\\\n"
    String.concat "\n" [
        "namespace Yession.App"
        ""
        "open Lit"
        ""
        "/// GENERATED by `dotnet fsi tasks.fsx brand` from `assets/logo` — do not edit; regenerate."
        "///"
        "/// The mark as the product carries it: constants in the binary, because a process serving"
        "/// from a store path has no assets directory beside it and the tab and home screen still"
        "/// need a mark. `Phase4` checks these against `assets/logo` on every cheap-tier run."
        "module Brand ="
        ""
        "    /// `assets/logo/icon-512.png`: the app icon, PNG because iOS takes only PNG for a"
        "    /// home-screen icon."
        "    let iconPngBase64 ="
        "        \"\\"
        wrapped + "\""
        ""
        "    /// `assets/logo/logo-16.svg`: the mark cut for 16px, the tab's icon where a browser"
        "    /// takes SVG."
        "    let faviconSvg ="
        "        \"\"\"" + svg "logo-16.svg" + "\"\"\""
        ""
        "    /// `assets/logo/logo.svg`: the mark, as a template the chrome draws inline beside the"
        "    /// wordmark — a template rather than a string so the same value renders in the client"
        "    /// and through the SSR wrapper, neither of which takes raw markup."
        "    let mark : TemplateResult ="
        "        html $\"\"\"" + svg "logo.svg" + "\"\"\""
        ""
        "    /// `assets/logo/intro.svg`: the mark's intro, SMIL in one SVG, for the page a browser"
        "    /// looks at while a session starts. Its last frame is `mark`."
        "    let intro : TemplateResult ="
        "        html $\"\"\"" + svg "intro.svg" + "\"\"\""
        ""
    ]

let brand () =
    File.WriteAllText (brandFile, brandSource ())
    printfn "wrote %s" brandFile

// --- clean -----------------------------------------------------------------------------------

let clean () =
    for d in [ "node_modules"; "app/out"; "tests/Yession.Tests/out"; "dist" ] do
        let p = Path.Combine (repoRoot, d)
        if Directory.Exists p then
            // A symlinked node_modules is the Nix-managed tree — immutable and always fresh, so
            // leave it (removing the link would strand the shell without its addon-baked deps).
            // A real dir (off-Nix npm install) is cleaned normally.
            if (DirectoryInfo p).LinkTarget = null then Directory.Delete (p, true)
    // .NET build outputs live BESIDE a project file, so find the projects and delete THEIR
    // bin/obj — rather than deleting every directory in the tree that happens to carry the
    // name. A name match is a guess about where output lives; a project's own output
    // directory is not, and the guess had teeth: this walk used to follow `.devenv/profile`
    // into the Nix store and delete the devenv profile's `bin`, 806 tool symlinks, after
    // which every devenv invocation failed until the store path was repaired.
    //
    // Symlinks and dot-directories are skipped, which is one rule and not two: this
    // repository's build outputs are inside this repository, and both are paths out of it.
    // `node_modules` is named as well because off Nix it is a real directory, full of `bin`.
    let rec projects dir = seq {
        yield! Directory.GetFiles (dir, "*.fsproj")
        for sub in Directory.GetDirectories dir do
            let name = Path.GetFileName sub
            if (DirectoryInfo sub).LinkTarget = null
               && not (name.StartsWith ".")
               && name <> "node_modules" then yield! projects sub
    }
    for project in projects repoRoot do
        for out in [ "bin"; "obj" ] do
            let p = Path.Combine (Path.GetDirectoryName project, out)
            if Directory.Exists p && (DirectoryInfo p).LinkTarget = null then Directory.Delete (p, true)

// Reused CI runners must not leak session containers/volumes between jobs. Best-effort.
let cleanDocker () =
    let lines (s: string) = s.Split('\n') |> Array.map (fun x -> x.Trim ()) |> Array.filter (fun x -> x <> "")
    try
        for id in lines (run "docker" [ "ps"; "-aq"; "--filter"; "label=yession-session" ]) do
            runInherit repoRoot "docker" [ "rm"; "-f"; id ] |> ignore
        for v in lines (run "docker" [ "volume"; "ls"; "-q"; "--filter"; "label=yession-session" ]) do
            runInherit repoRoot "docker" [ "volume"; "rm"; v ] |> ignore
        for n in lines (run "docker" [ "network"; "ls"; "-q"; "--filter"; "label=yession-session" ]) do
            runInherit repoRoot "docker" [ "network"; "rm"; n ] |> ignore
    with ex -> eprintfn "clean-docker: %s" ex.Message

/// The probe: a headless peer with a command line, for investigating how an agent behaves in
/// a real session (`tools/Yession.Probe`).
///
/// A verb rather than a script, like everything else here — and NOT part of `check`, `build`
/// or the package: it is an instrument, not a product, and nothing that ships reaches it.
/// Its arguments pass straight through, so the probe states its own usage.
let probe (args: string list) =
    let out = Path.Combine (repoRoot, "tools", "Yession.Probe", "out")
    withBuildSlot "probe" (fun () ->
        make [ Target.Tools; Target.Packages ]
        fable (Path.Combine (repoRoot, "tools", "Yession.Probe", "Yession.Probe.fsproj")) out)
    runInherit repoRoot "node" ([ Path.Combine (out, "Probe.js") ] @ args) |> ignore

/// The camera: a session's first load against a real deployment, every painted frame and every
/// client render, labelled with each other — or, with `--still`, one honest picture of any page
/// (`tools/Yession.Frames`). The same terms as the probe — an instrument, nothing shipped
/// reaches it — and the same shape: its arguments pass straight through, and it states its own
/// usage. The module's header says how to read what it makes.
///
/// One argument is this verb's rather than the camera's: `--boot`, which builds this tree,
/// starts a scratch Manager on it and points the camera there with `--manager`. A scratch
/// Manager is four facts that every hand-written boot got one of wrong — port 0 (a fixed port
/// is somebody's installed Manager), a throwaway `--data-dir` outside `/tmp` (the default srt
/// sandbox refuses a home there), `--secrets ephemeral` (no KEK in the real Keychain), and this
/// repository's resources profile (without one a session has no sandboxes at all, so a
/// terminal cannot open) — and `booted` is what knows the bin is up rather than a port loop.
/// They are said once, here, so a skill that wants a picture names a verb and not a recipe.
///
/// The other argument of this verb is `--harness <page>`. It photographs the browser harness
/// (`app/browser/EditorHarness.fs`): the real `View.view` on a seeded model, with no session and
/// no agent behind it. Use it to see a conversation that has content. A `--boot` session starts
/// empty, and only a real agent can fill it. The verb builds `Target.Harness`, serves
/// `tests/browser` with the browser suite's own server (`Loopback.serveStatic`), and gives the
/// camera that address with `--page`. The pages:
///
///   lines         the model that the browser cases use: 16 short lines, chips, a burst of
///                 commands, a queued command and terminals.
///   replies       the same model, with 24 items in which a person and the agent take turns.
///                 The agent replies with paragraphs, a list and a code block.
///   replies=<n>   the same, with <n> items.
///   surface       the model that the browser cases use, with an agent's A2UI question in the
///                 dock, answered and ready to send.
///   surface=<s>   the same question in another state: `waiting` (nothing chosen yet),
///                 `sending` (the answer on its way), `answered` (on the record, waiting on
///                 the agent) or `folded` (put away to its line above the composer).
///   state=<name>  any state the harness names (`__state`, its `states` list), such as
///                 `mcp-servers` or `mcp-again-sign-in`: a surface no `--boot` session can
///                 reach without a real server on the far side.
let frames (args: string list) =
    let out = Path.Combine (repoRoot, "tools", "Yession.Frames", "out")
    let harnessPage, cameraArgs =
        match List.tryFindIndex ((=) "--harness") args with
        | None -> None, args
        | Some at ->
            if List.contains "--boot" args then
                failwith "frames: give --harness or --boot, not both. The harness has no Manager."
            let page =
                match List.tryItem (at + 1) args with
                | Some "lines" -> "/"
                | Some "replies" -> "/?replies=24"
                | Some page when page.StartsWith "replies=" -> "/?" + page
                | Some "markdown" -> "/?markdown"
                | Some "markdown=plain" -> "/?markdown=plain"
                | Some "surface" -> "/?surface"
                | Some page when page.StartsWith "surface=" -> "/?" + page
                | Some page when page.StartsWith "state=" -> "/?" + page
                | _ -> failwith "frames --harness: give lines, replies, replies=<n>, markdown, markdown=plain, surface, surface=<state> or state=<name>"
            Some page, List.take at args @ List.skip (at + 2) args
    withBuildSlot "frames" (fun () ->
        make [ Target.Tools; Target.Packages ]
        fable (Path.Combine (repoRoot, "tools", "Yession.Frames", "Yession.Frames.fsproj")) out
        if harnessPage.IsSome then make [ Target.Harness ])
    let camera (args: string list) =
        match runInherit repoRoot "node" ([ Path.Combine (out, "Frames.js") ] @ args) with
        | 0 -> ()
        | code -> failwithf "frames: the camera failed (%s)" (diedOf code)
    match harnessPage with
    | Some page ->
        let server = Yession.Tests.Loopback.serveStatic (Path.Combine (repoRoot, Yession.Tests.Loopback.harnessRoot))
        try camera ([ "--page"; server.At page ] @ cameraArgs)
        finally server.Stop ()
    | None when not (List.contains "--boot" args) -> camera args
    | None ->
        withBuildSlot "frames" build
        withScratchDataDir (fun dataDir ->
            let manager, said =
                booted
                    managerReady
                    [ ("YESSION_SESSION_RESOURCES", ownProfile ()) ]
                    "node"
                    ([ "app/out/Main.js"; "--auth"; "localhost" ] @ managerSmokeArgs dataDir)
            try
                // The address is the bin's own: `management UI at http://127.0.0.1:<port>/`.
                let url = said.Substring(said.IndexOf "http").Trim().TrimEnd '/'
                camera ([ "--manager"; url ] @ List.filter ((<>) "--boot") args)
            finally
                try manager.Kill true with _ -> ()
                manager.WaitForExit ())

// --- crash-repro: the fable SIGSEGV, run until it happens --------------------------------------

// `dotnet fable` dies with SIGSEGV about once in a hundred release builds (runs 753, 849, 946 —
// the header of this file has the evidence). Once in a hundred cannot be bisected, and cannot be
// said to be fixed, so this verb turns it into something that can: it does, over and over and
// in parallel, what the faulting thread was doing, and stops at the first child that dies.
//
// Two layers, tightest first:
//
//   regex — what Fable's `Printer.ParsedXmlDoc.Parse` does, with no Fable in it: construct a
//           `RegexOptions.Compiled` regex over the same pattern, match one doc comment, drop it,
//           from thread-pool work items as Fable's printer does. Each construction is a
//           Reflection.Emit dynamic method generated, run and made collectible. Alone, that
//           churn did not crash (about 20M regexes on both architectures, crash-repro run 1) —
//           under fsi's Server GC. Under the workstation collector Fable uses, and with `heapMb`
//           standing in for the rest of a compiler (a live object graph of that size, rewritten
//           by mutator threads), it does: 6 of 8 x86_64 jobs in crash-repro run 9, three by
//           SIGSEGV with run 946's stack and three by a compiled regex answering wrongly.
//   fable — the real compiler over the real browser client, `--noCache` so every run prints
//           (and so parses) every doc comment again. This one crashes: two x86_64 children in
//           about 130 compiles (crash-repro run 2), with run 946's stack.
//
// Each round spawns `workers` children side by side; a child is a fresh process, because the
// runtime state that goes wrong dies with the process that corrupted it. Children run under the
// same crash-report instrumentation as every other child here, so a hit comes back with stacks.
// Any `NAME=value` argument is set in every child's environment, which is how a runtime knob
// (`DOTNET_TieredCompilation=0`, `DOTNET_gcServer=1`) is tried against the crash rate.
//
//   crash-repro regex [rounds] [workers] [seconds] [heapMb] [NAME=value …]   defaults 20, cores, 60, 2000
//   crash-repro fable [rounds] [workers] [NAME=value …]                      defaults 10, 2
//   crash-repro child <seconds> <heapMb>        the worker each regex child runs; not for hands
//
// Exit 0: no child died in the budget. Exit 1: one did, and its report is printed. The nix
// sandbox, where every crash so far has happened, is reached through `nix build --file
// nix/worktree.nix crashRepro` (and `--rebuild` to run it again); `crash-repro.yml` fans either
// out across both architectures.

/// The pattern and the input shape Fable matches for every declaration with a doc comment.
let private summaryPattern = @"<summary>([\s\S]*?)</summary>"

let private docComment (i: int) =
    sprintf "<summary>\n Declaration %d, %s\n</summary>\n<param name=\"x\">%s</param>" i (String ('w', i % 400)) (string i)

/// A live graph of roughly `heapMb` megabytes that stays reachable until `until`, with mutator
/// threads replacing random nodes so the old generation keeps acquiring pointers into the new
/// one — the write-barrier and card-marking traffic a compiler's heap produces and a regex loop
/// alone does not. Returns the threads so the caller can wait on them.
let private liveHeap (heapMb: int) (until: DateTime) : Threading.Thread list =
    if heapMb <= 0 then []
    else
        // A node is 64 references and a payload: about half a kilobyte.
        let nodes : obj array array = Array.init (heapMb * 2000) (fun i -> Array.zeroCreate 64)
        for i in 1 .. nodes.Length - 1 do
            nodes.[i].[0] <- box nodes.[i - 1]
        [ for m in 0 .. max 1 (Environment.ProcessorCount / 2) - 1 ->
            let t =
                Threading.Thread (fun () ->
                    let random = Random (m)
                    while DateTime.UtcNow < until do
                        let fresh : obj array = Array.zeroCreate 64
                        fresh.[1] <- box (String ('h', random.Next 256))
                        fresh.[2] <- box nodes.[random.Next nodes.Length]
                        nodes.[random.Next nodes.Length] <- fresh)
            t.IsBackground <- true
            t.Start ()
            t ]

/// One child's work: until the deadline, thread-pool work items compile, match and discard,
/// over a live heap when one is asked for. Prints how many regexes it got through, which is the
/// rate a fix has to be judged at.
let private regexChurn (seconds: float) (heapMb: int) =
    let deadline = DateTime.UtcNow.AddSeconds seconds
    let mutators = liveHeap heapMb deadline
    let workers = Environment.ProcessorCount * 2
    let built = ref 0L
    let work (w: int) =
        Threading.Tasks.Task.Run (fun () ->
            let mutable i = w
            while DateTime.UtcNow < deadline do
                let regex = Regex (summaryPattern, RegexOptions.Compiled)
                let m = regex.Match (docComment i)
                // A miss here is not a bug in the pattern — it matches every comment this makes —
                // but the same fault answering wrongly instead of crashing: the JIT compiled this
                // regex from some other method's IL (crash-repro run 9 got three of these).
                if not m.Success then
                    failwithf "crash-repro: WRONG RESULT: a freshly compiled regex did not match comment %d" i
                Threading.Interlocked.Increment &built.contents |> ignore
                i <- i + workers)
    Threading.Tasks.Task.WaitAll (Array.init workers work)
    mutators |> List.iter (fun t -> t.Join ())
    printfn "crash-repro: %d compiled regexes in %.0fs on %d work items, %d MB live" built.Value seconds workers heapMb

/// Rounds of children, side by side; the first death ends the run with its evidence.
let private rounds
    (layer: string)
    (count: int)
    (workers: int)
    (env: (string * string) list)
    (child: int -> string * string list)
    =
    let clock = Stopwatch.StartNew ()
    env |> List.iter (fun (name, value) -> printfn "crash-repro %s: children run with %s=%s" layer name value)
    for round in 1 .. count do
        let children =
            [ for w in 1 .. workers ->
                let command, args = child w
                let psi = ProcessStartInfo (command)
                args |> List.iter psi.ArgumentList.Add
                psi.WorkingDirectory <- repoRoot
                psi.RedirectStandardOutput <- true
                psi.RedirectStandardError <- true
                env |> List.iter (fun (name, value) -> psi.Environment.[name] <- value)
                let p = Process.Start (accountsForItself psi)
                let out = p.StandardOutput.ReadToEndAsync ()
                let err = p.StandardError.ReadToEndAsync ()
                p, out, err ]
        let died =
            [ for p, out, err in children do
                p.WaitForExit ()
                let output = out.Result.Trim ()
                if layer = "regex" && output <> "" then printfn "%s" output
                if p.ExitCode <> 0 then yield p.ExitCode, output + "\n" + err.Result.Trim ()
                p.Dispose () ]
        match died with
        | (code, output) :: _ ->
            failwithf
                "crash-repro %s: a child died (%s) in round %d of %d, after %.0fs:\n%s%s"
                layer (diedOf code) round count clock.Elapsed.TotalSeconds output (crashEvidence ())
        | [] -> printfn "crash-repro %s: round %d of %d clean (%d children, %.0fs)" layer round count workers clock.Elapsed.TotalSeconds
    printfn "crash-repro %s: no crash in %d rounds of %d children" layer count workers

let crashRepro (args: string list) =
    let isSetting (a: string) = a.Contains "="
    let env =
        args
        |> List.filter isSetting
        |> List.map (fun a -> let i = a.IndexOf '=' in a.[.. i - 1], a.[i + 1 ..])
    let positional = args |> List.filter (isSetting >> not)
    let number (i: int) (fallback: int) =
        positional |> List.tryItem i |> Option.map int |> Option.defaultValue fallback
    match positional with
    | "regex" :: _ ->
        let seconds = number 3 60
        let heapMb = number 4 2000
        // `dotnet fsi` runs with Server GC (its runtimeconfig says so), and under Server GC the
        // fault has never shown — not in fsi and not in Fable. Fable runs with the workstation
        // collector, so that is what a child gets unless the arguments say otherwise.
        let env = if env |> List.exists (fst >> (=) "DOTNET_gcServer") then env else ("DOTNET_gcServer", "0") :: env
        rounds "regex" (number 1 20) (number 2 Environment.ProcessorCount) env (fun _ ->
            "dotnet", [ "fsi"; Path.Combine (repoRoot, "tasks.fsx"); "crash-repro"; "child"; string seconds; string heapMb ])
    // The worker that `rounds "regex"` starts for each of its children. A subcommand rather than
    // a verb of its own, because nobody runs it by hand and `help` would list it as though they did.
    | "child" :: _ -> regexChurn (float (number 1 60)) (number 2 0)
    | "fable" :: _ ->
        make [ Target.Tools; Target.Packages ]
        let project = Path.Combine (repoRoot, "app", "browser", "Yession.Browser.fsproj")
        // One compile before the rounds, uncounted: Fable's project cracker writes each
        // project's `obj/` on first sight, and two children cracking side by side race on it
        // (MSB3491, a SIGABRT in round 1 that is not the fault this is chasing).
        let warm = Path.Combine (Path.GetTempPath (), "yession-crash-repro-warm")
        run "dotnet" [ "fable"; project; "-o"; warm; "--noRestore" ] |> ignore
        rounds "fable" (number 1 10) (number 2 2) env (fun w ->
            let out = Path.Combine (Path.GetTempPath (), sprintf "yession-crash-repro-%d" w)
            "dotnet", [ "fable"; project; "-o"; out; "--noRestore"; "--noCache" ])
    | _ ->
        failwith
            "crash-repro regex [rounds] [workers] [seconds] [heapMb] [NAME=value …] | crash-repro fable [rounds] [workers] [NAME=value …]"

// --- verbs: the table the dispatch and `help` both read --------------------------------------

/// One verb of this script. THE ONE TABLE of them: the dispatch below runs it, and `help` prints
/// it, so a verb that can be run is a verb that is described, and the reverse.
type private Verb =
    { Name: string
      /// What it does, in one imperative line, with its arguments when it takes any.
      Summary: string
      /// Runs it, given the arguments after its name.
      Run: string list -> unit }

/// The text of `help`: every verb, then every capability, each on a line of its own.
let private listing (verbs: Verb list) =
    let column (names: string list) = names |> List.map String.length |> List.max
    let verbWidth = verbs |> List.map (fun verb -> verb.Name) |> column
    let capabilityWidth = capabilities |> List.map (fun capability -> capability.Name) |> column
    let outside =
        capabilities
        |> List.filter (fun capability -> not capability.Gated)
        |> List.map (fun capability -> capability.Name)
        |> String.concat ", "
    printfn "Run a verb bare in `devenv shell`, or as `dotnet fsi tasks.fsx <verb> [args]`."
    printfn "verbs"
    for verb in verbs do
        printfn "  %-*s  %s" verbWidth verb.Name verb.Summary
    printfn "capabilities (check <name…> adds its suites; verify asks for all but %s)" outside
    for capability in capabilities do
        printfn "  %-*s  %s" capabilityWidth capability.Name capability.Needs

let rec private verbs () : Verb list =
    // The first argument, or the version computed from the commit history when there is none.
    let orVersion (args: string list) = args |> List.tryHead |> Option.defaultWith defaultVersion
    [ { Name = "restore"; Summary = "install the tools and node_modules"; Run = fun _ -> restore () }
      { Name = "compile"; Summary = "compile the server, client and assets"; Run = fun _ -> withBuildSlot "compile" compile }
      { Name = "build"; Summary = "build the solution, then compile"; Run = fun _ -> withBuildSlot "build" build }
      { Name = "stage"
        Summary = "assemble the npm package in dist/npm. [version]"
        Run = fun args -> withBuildSlot "stage" (fun () -> stage (orVersion args)) }
      { Name = "package"
        Summary = "stage, smoke-test and npm pack. [version]"
        Run = fun args -> withBuildSlot "package" (fun () -> package (orVersion args)) }
      { Name = "clean"; Summary = "delete the build outputs"; Run = fun _ -> clean () }
      { Name = "lock"; Summary = "re-lock the NuGet packages after adding or bumping one"; Run = fun _ -> lock () }
      { Name = "start"
        Summary = "build, then run the Manager. [--scratch]: throwaway data dir, free port"
        Run = start }
      { Name = "dev"; Summary = "run the Manager, rebuilt and restarted as you edit it or the client"; Run = fun _ -> dev () }
      { Name = "check"
        Summary = "run the suite: cheap tier + caps. [caps…] [--only <text>] [--runtime node|clr|none]"
        Run = fun args -> withBuildSlot "check" (fun () -> check args) }
      { Name = "verify"; Summary = "run the release gate: check with every capability it means. Takes check's args"; Run = fun args -> withBuildSlot "verify" (fun () -> verify args) }
      { Name = "vm-check"
        Summary = "run a Node tier in the Colima VM, under strict Srt. Takes check's args"
        Run = vmCheck Colima }
      { Name = "lint"; Summary = "actionlint, then the F# analyzers"; Run = fun _ -> withBuildSlot "lint" lint }
      { Name = "audit"; Summary = "fail on an npm advisory against the production tree not in audit-exceptions.json"; Run = fun _ -> audit () }
      { Name = "agents"
        Summary = "fail when an agent file apm generates differs from its source in .apm/. [--install] regenerates them"
        Run = agents }
      { Name = "pr-gate"
        Summary = "run lint and check at once, each line marked with its side. Takes check's args"
        // No slot here: each side takes its own (the `pr-gate` section says why).
        Run = prGate }
      { Name = "bench"
        Summary = "measure client performance against the recorded baseline"
        // Arguments would change the run `measuring` declares, and its budget fits that run alone.
        Run =
            function
            | [] -> withBuildSlot "bench" bench
            | _ ->
                failwith
                    "bench takes no arguments: its budget fits the one run it declares (`measuring` in tasks.fsx). To run part of the suite, `check Browser Bench --runtime clr --only \"<part of a case name>\"`" }
      { Name = "bench-guard"; Summary = "fail on a large regression against the recorded history"; Run = fun _ -> benchGuard () }
      { Name = "bench-publish"
        Summary = "record this measurement on the bench branch and redraw its chart. [label]"
        Run = fun args -> benchPublish (orVersion args) }
      { Name = "version"; Summary = "print the version computed from the commit history"; Run = fun _ -> printfn "%s" (defaultVersion ()) }
      { Name = "install-smoke"
        Summary = "install a tarball into a clean prefix and boot it. <tgz>"
        Run =
            function
            | tgz :: _ -> installSmoke tgz
            | [] -> failwith "install-smoke <tgz>" }
      { Name = "boot-smoke"
        Summary = "run a bin and wait for its ready line. <ready-line> <command…>"
        Run =
            function
            | ready :: command :: arguments -> bootSmoke ready command (fun _ -> arguments)
            | _ -> failwith "boot-smoke <ready-line> <command…>" }
      { Name = "clean-docker"; Summary = "remove session containers, volumes and networks (CI runners)"; Run = fun _ -> cleanDocker () }
      { Name = "example"
        Summary = "build and boot an example integration. <name> (see examples/)"
        Run =
            function
            | name :: _ -> withBuildSlot "example" (fun () -> example name)
            | [] -> failwith "example <name>   (see examples/)" }
      { Name = "probe"; Summary = "run the headless probe peer (tools/Yession.Probe). Args pass through"; Run = probe }
      { Name = "frames"
        Summary = "photograph a page's frames (tools/Yession.Frames). [--boot] starts a scratch Manager. [--harness lines|replies[=<n>]|state=<name>] serves the harness"
        Run = frames }
      { Name = "brand"; Summary = "regenerate src/Yession.App/Brand.fs from assets/logo"; Run = fun _ -> brand () }
      { Name = "site"
        Summary = "render the landing page (tools/Yession.Site) into dist/site"
        Run = fun _ -> withBuildSlot "site" (fun () -> make [ Target.Site ]) }
      { Name = "crash-repro"
        Summary = "run the Fable SIGSEGV until it happens. regex|fable [args]"
        Run = fun args -> withBuildSlot "crash-repro" (fun () -> crashRepro args) }
      { Name = "help"; Summary = "list the verbs and capabilities"; Run = fun _ -> listing (verbs ()) } ]

// --- dispatch --------------------------------------------------------------------------------

match fsi.CommandLineArgs |> Array.toList |> List.tail with
| [] -> package (defaultVersion ())
| name :: args ->
    match verbs () |> List.tryFind (fun verb -> verb.Name = name) with
    | Some verb -> verb.Run args
    // A bare version is `package`'s shorthand, spelled as a version so that a mistyped verb is
    // refused rather than packaged.
    | None when Regex.IsMatch (name, @"^\d+\.\d+\.\d+") -> package name
    | None ->
        eprintfn "tasks: `%s` is not a verb. Run `help` for the verbs and capabilities." name
        exit 2
