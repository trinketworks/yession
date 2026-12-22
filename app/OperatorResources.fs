module Yession.Host.OperatorResources

// The operator's vocabulary, read off disk and shown back to them.
//
// Two halves of one story, deliberately in one file: the bridge that turns a file into a
// `ResourceProfile`, and the query that says what that profile MEANS. A profile is the first
// thing in this system an operator authors that has a non-obvious consequence — a name can
// reach other names, and what it finally grants is a closure rather than what is written
// beside it — so being able to read the answer back is not a nicety.
//
// Nothing consumes the profile yet. That is the point of it landing this way round: an
// operator can write one, see its closures, and find the cycle or the contradiction, before
// anything at all depends on what it says.
//
// The bridge is the thinnest thing that can work, for the reason `RepoConfig` gives: the
// schema lives in `Yession.Domain.Sandboxes.OperatorProfile`, decodes an already-parsed tree,
// and runs in the cheap tier on both runtimes. This part reads a file and calls a JS parser,
// and it is kept small enough that its own failure modes are all that is left to get wrong.

open Fable.Core
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Tools
open Yession.Session

/// Every path a resource names must be the one the KERNEL will check.
///
/// A grant is not addressed to the operator, it is addressed to a sandbox — and the two do
/// not read a path the same way. srt canonicalises an allow-list entry, and the OS then
/// denies reading the symlink NODES that an access traverses on the way in: macOS's escape
/// hatch is `file-read-metadata` on DIRECTORIES only, and `/etc`, `/tmp` and `/run` are all
/// symlinks there. So `/etc/ssl/cert.pem` is granted at `/private/etc/ssl/cert.pem` and
/// denied at the path it was written as. Measured, not deduced: a sandbox holding exactly
/// that resource reads the canonical path and is refused the written one.
///
/// Refused rather than rewritten, and that is the whole decision. Silently canonicalising
/// would fix the mount and leave the `SSL_CERT_FILE` beside it pointing at the denied path —
/// a resource half-corrected is worse than one that failed, because the failure moves to
/// whatever reads the variable. The operator writes both lines, so the refusal has to reach
/// the operator, naming the form to write.
///
/// A path that does not resolve is left alone. A cache directory a tool has yet to create is
/// ordinary, and refusing it here would be an existence check wearing this rule's name.
let private canonicalPaths (file: ProfileFile) : Result<ProfileFile, string> =
    let offence (kind: string) (written: string) (real: string) =
        sprintf
            "%s %s is reached through a symlink. A sandbox is granted %s and denied %s. Write %s here (and in anything that points at it)."
            kind written real written real
    ResourceProfile.ceiling file.Resources
    |> Set.toList
    |> List.tryPick (fun leaf ->
        let check kind written =
            match Fs.canonical written with
            | Some real when real <> written -> Some (offence kind written real)
            | _ -> None
        match leaf with
        // Endpoints and variables name no path, and a mount's `At` is where the sandbox
        // SEES it — on a backend that cannot remount, `At` follows `From` and checking it
        // twice would say the same thing twice.
        | Mount mount -> check "the mount" mount.From
        | Socket path -> check "the socket" path
        | Exec path -> check "the executable" path
        // A volume's name is docker's, not a filesystem path; its `at` is a container
        // path, which no host symlink can reach through.
        // A rule is the operator's own Seatbelt text. A path in it is theirs to write in
        // the spelling the kernel checks, and nothing here reads the rule to find one.
        | Endpoint _
        | Variable _
        | Volume _
        | Connection _
        | Seatbelt _ -> None
        // A device is a path of the host, and docker refuses one that is not a device
        // node. A symlink to one is still one, so there is nothing for this check to add.
        | Device _ -> None
        // A capability is a name of the kernel's, not a path.
        | Capability _ -> None
        // An audience is a name a service gives itself, not a path.
        | Identity _ -> None)
    |> function
        | Some reason -> Error reason
        | None -> Ok file

/// Read and decode the operator's profile.
///
/// Three outcomes, and the middle one is why this is not a `Result` of two: a deployment
/// with NO profile is ordinary and declares nothing, while a profile that cannot be read is
/// an operator's mistake and must be said out loud. Folding the second into the first is how
/// a host silently stops offering everything the day somebody mistypes a key.
/// The profile as it was read, and what the analyzers had to say about the sandboxes it
/// declares — the same analyzers a repo's file is read with, since it is the same form.
[<RequireQualifiedAccess>]
type ProfileRead =
    { Profile : ProfileFile
      Findings : LocatedFinding list }

let read (path: string) : Result<ProfileRead option, string> =
    if not (Fs.exists path) then Ok None
    else
        let saying (reason: string) = sprintf "%s: %s" path reason
        try
            YamlSource.parse (Fs.readText path)
            |> Result.bind (fun parsed ->
                OperatorProfile.parse parsed.Json
                |> Result.bind canonicalPaths
                |> Result.map (fun profile ->
                    { ProfileRead.Profile = profile
                      ProfileRead.Findings = ConfigAnalysis.run Analyzers.all parsed.Index profile.Sandboxes }))
            |> Result.map Some
            |> Result.mapError saying
        with e -> Error (saying e.Message)

let queryName : QueryName =
    match QueryName.create "resources" with
    | Ok name -> name
    | Error e -> failwithf "resources query name: %s" e

let private queryDef : QueryDef =
    { Name = queryName
      Title = "resources"
      Description =
        "What this host offers a sandbox, as the operator declared it. Each row is a name that a \
         repo may select. The row shows all that selecting the name grants in the end: the whole \
         closure, not only the line written beside the name."
      Shape =
        Rows
            [ QueryColumn.create "resource" "resource"
              QueryColumn.create "grants" "grants"
              QueryColumn.create "always" "always granted" ]
      // The WHOLE vocabulary, because this is the surface an operator comes to in order to
      // learn what this host can offer at all — the one place the kinds nobody has selected
      // yet are still worth reading.
      Legend = GrantNotation.legend }

/// The declared names and what each one comes to.
///
/// Every name, not only the composites: a leaf's closure is itself, and an operator scanning
/// for "what does this host allow at all" should not have to know which of their own names
/// are which.
///
/// What a NAME grants, and deliberately not what a sandbox would end up holding. Those differ
/// — a host is the third author of a grant and can only widen it — and an approval prompt
/// shows the second, through `RealisedClosure.describeOn`. This surface cannot: a session
/// runs sandboxes on more than one backend, they do not scope the same things, and a row per
/// name has nowhere to put two answers. The per-leaf wording is shared either way, so the
/// two readings differ by the host's sentence and never by how a grant is spelled.
let rows (file: ProfileFile) : (string * QueryCell) list list =
    let profile = file.Resources
    ResourceProfile.declared profile
    |> Set.toList
    |> List.map (fun name ->
        let grants =
            match ResourceProfile.resolve profile [ name ] with
            | Ok closure -> ResourceClosure.describe closure |> String.concat "; "
            // Unreachable for a loaded profile — `load` refused everything that could fail
            // here. Said rather than swallowed, because a row that quietly showed nothing
            // would read as a resource that grants nothing.
            | Error reason -> reason
        [ "resource", CellText (ResourceName.value name)
          "grants", CellText grants
          // Whether every sandbox on this host holds it without asking. Declared and not
          // granted is a real state, and one an operator cannot see any other way.
          "always", (if List.contains name file.Always then CellText "yes" else CellAbsent) ])

/// Register it. Takes a thunk rather than a value for the reason the other registrations do:
/// what a session holds is settled during composition, and a value read here would be the
/// one that existed before the composition finished.
let query (profile: unit -> ProfileFile option) : Queries.QueryRegistration =
    { Def = queryDef
      Read =
        fun () ->
            async {
                return
                    Ok (RowsOf (
                        match profile () with
                        | Some file -> rows file
                        | None -> []))
            } }
