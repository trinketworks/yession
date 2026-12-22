namespace Yession.Domain.Sandboxes

open Yession.Domain

// What a repo asks a session for (`yession.yaml`, Plan 27).
//
// The file is almost entirely SANDBOXES, and that is the design rather than a starting
// point. The constraint is a complete algebra: every key needs a defined answer for "two
// repos both said something", and a sandbox is the scope where that answer is TOTAL — it
// is named, and the name is scoped to its repo (`SandboxScope`), so the union of two files
// is disjoint by construction. No precedence rule, nothing shadows anything.
//
// So the rule for every future key: a key belongs here only if its scope is a sandbox, OR
// if "two repos said it" has an answer that is not precedence. `session.shell-profile` is
// the one key of the second kind: two repos that both declare it get NEITHER, and a
// warning each (`ConfiguredProfile`) — a refusal is an answer, and it does not depend on
// which repo arrived first. Anything session-wide without such an answer (approval gates,
// MCP servers, a dependency on another repo) stays the operator's.

// This file is the MODEL: what a declaration is. Reading one from the file is the
// Session's (`Yession.Session.ConfigFile`), because the Session is what reads a checkout.

/// What a sandbox runs IN, as its declaration names it.
///
/// Two bodies, and the rule for a third: a body is a case when the DECLARATION owns
/// different things for it. A container brings a userland, so it has an image, a process
/// and limits to state. A sandbox on the host's own userland brings none. It states what
/// makes that userland ready for it, and what its work runs behind.
///
/// What CONFINES a body is not a case, and no declaration names it. Seatbelt on a Mac,
/// bubblewrap on Linux and docker under a container are mechanism, the mechanism is the
/// operator's (`SandboxBackend`, chosen at boot), and a file that named one would be a file
/// that works on one kind of host for no reason of its own. The same rule keeps a host path
/// and a hostname out of this file (`SandboxDecl.Uses`).
type SandboxBody =
    /// `container:`.
    | ContainerBody of ContainerSpec
    /// `host:`.
    | HostBody of HostSpec

module SandboxBody =

    /// The runtime a declared body is, before a checkout gives its paths a meaning. Enough
    /// to say which BACKEND runs it (`SandboxRuntime.namedBackend`), which is all that a
    /// reader holding a name and its declaration, and no request, has to know. What a start
    /// is given is `SandboxDecl.toRequest`'s, which also resolves the paths.
    let runtime (body: SandboxBody option) : SandboxRuntime =
        match body with
        | None -> Confinement
        | Some (HostBody host) -> OnHost host
        | Some (ContainerBody container) -> Container container

/// One sandbox as a repo declares it. A serialization of `EnvironmentSpec` plus the three
/// things `start_work_sandbox` already takes, so nothing here is a new concept — the file
/// says what the commands could already be told.
type SandboxDecl =
    { /// What this sandbox runs IN.
      ///
      /// `None` is the declaration naming no body, and who wrote it decides what that
      /// means. The session's own sandboxes may say nothing: they run on the host under
      /// whatever the operator configured, which is the BACKEND's answer and not a file's.
      /// A repo's may not (`SandboxRuntime.backendFor`): its sandbox is one body or the
      /// other, and the repo is the only author who knows which its commands were written
      /// for.
      ///
      /// Nesting each body's own keys under its block is what makes `command` unwritable
      /// on a sandbox that has no container to run it: there is no flat `command` to
      /// mistype.
      Body : SandboxBody option
      /// Relative to THIS repo's checkout.
      WorkingDirectory : string option
      /// `SecretRef` values name a secret; they never carry one, and the type cannot.
      EnvironmentVariables : Map<string, EnvironmentVariableRef>
      /// The operator's resources this sandbox selects, by name.
      ///
      /// A repo can never write a host path or a hostname. It does not know this machine's
      /// layout, and the same file has to work on a laptop, in CI, and on a host that keeps
      /// its caches somewhere else — so it names what the operator declared, and the
      /// operator owns what those names come to.
      ///
      /// This replaced `net:` and `read:`, which were the opposite arrangement: a repo
      /// naming a hostname and a host path directly, bounded by an environment variable that
      /// was a ceiling AND an unconditional grant at once. A repo's `read:` could therefore
      /// never obtain anything, and an operator could not offer a path without forcing it on
      /// every sandbox.
      Uses : ResourceName list
      /// Resources selected IF the host offers them — `EnvironmentSpec.Wants` carries the
      /// posture: an optimisation the same file can name everywhere, warm where the
      /// operator made it so and silently absent where not. A misspelled want is
      /// therefore never caught, which is the cost of the posture; a thing the sandbox
      /// NEEDS goes in `uses`, where a missing name refuses.
      Wants : ResourceName list
      /// Files to write into the sandbox's own home before anything runs in it.
      ///
      /// The one thing here a repo may write freely that is not a name, and it is not an
      /// exception to the rule above — it is the rule's other side. A path, a hostname and
      /// an executable all reach out of the sandbox and so must be the operator's to offer.
      /// A file in a home this session made for this sandbox reaches nothing, so there is
      /// nothing for an operator to bound and no reason to make somebody else write it.
      ///
      /// `HomePath` is what keeps that true: it cannot be absolute and cannot contain `..`,
      /// so nothing declared here lands outside the home.
      Files : Map<HomePath, string>
      /// One command to run in this sandbox before anything else does — the repo's chance
      /// to make the environment ready rather than describe it and hope.
      ///
      /// NOT `container.command`, which is the container's own process and carries a service's
      /// semantics: a `command` that exits takes the sandbox down with it, so setup written
      /// there would end the thing it was preparing. This runs INSIDE a sandbox that is
      /// already up, as a recorded block like any other, and finishing is what it is for.
      ///
      /// Idempotence is the repo's business, for the reason it is everywhere else here: a
      /// sandbox is restarted by things this file cannot see, and a setup that only works
      /// once is a sandbox that only works once.
      Setup : string option
      /// What this sandbox is FOR, in the repo's own words — the one thing here that is not
      /// a name, a path or a command, and is not addressed to the session at all.
      ///
      /// A name cannot carry it. This repository once declared `dev` and `gate`, identical on
      /// every field a machine reads and different only in what a person meant; asked to run
      /// tests and shown both names, an agent picked `gate`, which is the one that holds a
      /// terminal for minutes. The repo knows why it declared two and had nowhere to say so.
      ///
      /// It reaches a reader wherever a sandbox is named — the start note, the queries — so
      /// whoever is choosing between them is choosing on the reason rather than the spelling.
      Description : string option }

module SandboxDecl =

    let empty : SandboxDecl =
        { Body = None
          WorkingDirectory = None
          EnvironmentVariables = Map.empty
          Uses = []
          Wants = []
          Files = Map.empty
          Setup = None
          Description = None }

    /// The container a declaration names, where its body is one.
    let container (decl: SandboxDecl) : ContainerSpec option =
        match decl.Body with
        | Some (ContainerBody container) -> Some container
        | Some (HostBody _)
        | None -> None

    /// One declaration, written back as the file would have written it.
    ///
    /// Everything a set of declarations selects, each list deduplicated — the ONE assembly
    /// of "what these sandboxes ask for", however many declarations a repo carries. It was
    /// hand-collected at three sites, which is the missing-abstraction smell: a third
    /// selection posture beside `uses`/`wants` would have had to find every copy, and the
    /// copy it missed would have silently asked for less. Now a new posture changes this
    /// function and the type it returns, and the compiler walks to the consumers.
    let selectionOf (decls: SandboxDecl list) : ResourceName list * ResourceName list =
        decls |> List.collect (fun decl -> decl.Uses) |> List.distinct,
        decls |> List.collect (fun decl -> decl.Wants) |> List.distinct

    /// What a declaration ASKS the session for, given where this repo's checkout is.
    ///
    /// A rename rather than a translation, and that is the design: the file is a
    /// serialization of a vocabulary `start_work_sandbox` already spoke, so there is no
    /// second policy engine here and nothing this can express that a command could not.
    ///
    /// The checkout is the one thing a file cannot know — a path in it is relative to a
    /// directory the SESSION chose — so it is supplied. It has ONE address
    /// (`Sandboxes.checkoutAt`): the same absolute path on the host, in an srt sandbox and
    /// inside a container, which binds it at that path. So `workdir` (acted on inside the
    /// sandbox) and a `build:` context (read by the daemon client on this filesystem)
    /// resolve against the same string, and nothing here can pick the wrong view of it.
    /// Each is already guaranteed inside the checkout by the decoder, which is where a path
    /// a person can fix is refused; resolving is all that is left.
    ///
    /// `None` is a sandbox NOBODY'S repo declared: the session's own, which has no checkout
    /// for a relative path to be relative to. A `workdir` there is refused rather than
    /// resolved against something invented, and the refusal says which verb does move where
    /// a session sandbox's terminals start; a `build:` there is refused for the same reason.
    ///
    /// A declaration that names no body becomes `Confinement`, and that is not the file
    /// saying "confine me". It is the file saying nothing, and what nothing means is the
    /// BACKEND's answer for the session's own sandboxes (docker starts its defaults, the
    /// others run on the host) and a refusal for a repo's (`SandboxRuntime.backendFor`).
    /// `Sandboxes.forBackend` is where the two authors meet.
    let toRequest (checkout: string option) (decl: SandboxDecl) : Result<SandboxRequest, string> =
        // Resolved rather than concatenated, and clamped at the checkout (`CheckoutPath`).
        let workingDirectory =
            match decl.WorkingDirectory, checkout with
            | None, _ -> Ok None
            | Some dir, Some checkout -> Ok (Some (CheckoutPath.under checkout dir))
            | Some dir, None ->
                Error (
                    sprintf
                        "'%s' is relative to a checkout. This sandbox is the session's own, not a repo's. set_shell_profile moves where its terminals start"
                        dir)
        // The context leaves here absolute — the address the daemon client will actually
        // read — under the same clamp as `workdir`: nothing this arithmetic can produce
        // sits above the checkout, whatever reached it.
        let runtime =
            match decl.Body with
            | None
            | Some (HostBody _) -> Ok (SandboxBody.runtime decl.Body)
            | Some (ContainerBody container) ->
                match container.Build, checkout with
                | None, _ -> Ok (Container container)
                | Some build, Some checkout ->
                    Ok (
                        Container
                            { container with
                                Build = Some { build with ContextPath = CheckoutPath.under checkout build.ContextPath } })
                | Some build, None ->
                    Error (
                        sprintf
                            "a build context ('%s') is relative to a checkout. This sandbox is the session's own, not a repo's"
                            build.ContextPath)
        match workingDirectory, runtime with
        | Error e, _ -> Error e
        | _, Error e -> Error e
        | Ok workingDirectory, Ok runtime ->
            Ok
                { Spec =
                    { WorkingDirectory = workingDirectory
                      EnvironmentVariables = decl.EnvironmentVariables
                      Uses = decl.Uses
                      Wants = decl.Wants
                      Files = decl.Files
                      Runtime = runtime
                      Setup = decl.Setup } }

/// What the session knows its checkouts declare: the files as the last fold read them, or
/// why it has nothing current to say.
///
/// A union and not a map, because "declares nothing" and "could not be read" were one value.
/// A fold whose listing failed kept the previous answer, and a session that had just booted
/// had none, so every reader got the empty map: `repo_config` answered `(none)` and
/// `start_work_sandbox dev` refused because the repo "declares no sandboxes", over a
/// `yession.yaml` that declared two. The agent believed it and went looking for a missing
/// checkout. Now a reader has to say what it does with each case, and the compiler walks to
/// the next one.
type Declarations =
    /// No fold has finished yet. The first runs right after the session starts.
    | NotYetRead
    /// The last fold read every checkout's file, and this is what they declare. An empty map
    /// is a real answer: no file declares anything.
    | Read of Map<SandboxRef, SandboxDecl>
    /// The last fold could not list the checkouts, for `reason`. `lastRead` is what the last
    /// fold that DID read them found, kept so that sandboxes already declared still start as
    /// declared; `None` when no fold has read them yet in this process.
    | Unreadable of reason: string * lastRead: Map<SandboxRef, SandboxDecl> option

module Declarations =

    /// The declarations a reader may act on: the last ones read, or none when nothing was.
    let known (declarations: Declarations) : Map<SandboxRef, SandboxDecl> =
        match declarations with
        | NotYetRead
        | Unreadable (_, None) -> Map.empty
        | Read declared
        | Unreadable (_, Some declared) -> declared

    /// A fold's result folded into what came before: a read replaces everything, and a
    /// failure keeps the last read beside its reason.
    let after (previous: Declarations) (listing: Result<Map<SandboxRef, SandboxDecl>, string>) : Declarations =
        match listing, previous with
        | Ok declared, _ -> Read declared
        | Error reason, Read declared
        | Error reason, Unreadable (_, Some declared) -> Unreadable (reason, Some declared)
        | Error reason, NotYetRead
        | Error reason, Unreadable (_, None) -> Unreadable (reason, None)

    /// Why `known` is not the whole truth, in a sentence that says what reads the files
    /// again. `None` when it is.
    let whyNotCurrent (declarations: Declarations) : string option =
        match declarations with
        | Read _ -> None
        | NotYetRead ->
            Some
                "this session has not read its checkouts' yession.yaml yet. The first read runs right after the session starts. Ask again shortly"
        | Unreadable (reason, lastRead) ->
            Some (
                sprintf
                    "this session could not read its checkouts' yession.yaml: %s.%s A start of a sandbox reads them again when a commit moved. add_repo, switch_branch, remove_repo and a relaunch also read them"
                    reason
                    (match lastRead with
                     | Some _ -> " What it knows comes from the last read that succeeded."
                     | None -> ""))

/// What a repo asks of the SESSION rather than of one of its own sandboxes (`session:`).
type SessionDecl =
    { /// Where the session's own `default` sandbox's terminals start, relative to THIS
      /// repo's checkout. Applied only while this is the one repo that declares it, and
      /// never over a profile a person chose (`ConfiguredProfile`).
      ShellProfile : string option }

module SessionDecl =

    let empty : SessionDecl = { ShellProfile = None }

/// One repo's whole file.
type ConfigFile =
    { /// Refused if it is not a version this build speaks. A file from the future says so
      /// rather than losing half its meaning to a decoder that skips what it cannot read.
      Version : int
      Sandboxes : Map<SandboxName, SandboxDecl>
      Session : SessionDecl }
