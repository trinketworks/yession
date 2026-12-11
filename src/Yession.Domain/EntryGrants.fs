namespace Yession.Domain.Sandboxes

open Yession.Domain

/// Who may enter which sandbox through the door of a session: the grants that a deployment's
/// identity provider gives a person, and the rule that admits an entry by them.
///
/// The authenticator of the deployment asserts a subject and a claims object
/// (`yession-enter --as --claims`). The operator names one key of that object
/// (`YESSION_SESSION_GRANT_CLAIM`), and the value at that key is a list of grants. yession
/// knows the key and the shape, and nothing of the provider: a Tailscale app capability has
/// this shape, and so can any other.
///
/// The JSON of a grant is read in `Yession.Session` (`EntryClaims`). This module holds the
/// types and the rule.
/// See docs/decisions/2026-12-11-an-entry-is-admitted-by-a-grant-in-its-claims.md.

/// The sandboxes that one item of a grant's `enter` list names.
///
/// Three forms, and no other: `*`, `owner/repo:*`, and one sandbox as its announcement
/// names it (`default`, `owner/repo:dev`). A `*` anywhere else is refused, not read as a
/// glob: a pattern that a build reads in a way its writer did not mean grants what nobody
/// granted.
[<RequireQualifiedAccess>]
type SandboxPattern =
    /// `*`: each sandbox of the session.
    | Any
    /// `owner/repo:*`: each sandbox that this repo declares.
    | EachOf of RepoRef
    /// One sandbox.
    | One of SandboxRef

module SandboxPattern =

    /// Read one item of an `enter` list. The error is a sentence for the operator.
    let parse (raw: string) : Result<SandboxPattern, string> =
        let text = if isNull raw then "" else raw.Trim ()
        if text = "*" then Ok SandboxPattern.Any
        elif text.EndsWith ":*" then
            let repo = text.Substring (0, text.Length - 2)
            match RepoRef.create repo with
            | Ok owned -> Ok (SandboxPattern.EachOf owned)
            | Error _ -> Error (sprintf "'%s' is not a pattern of sandboxes. A pattern is '*', 'owner/repo:*' or the name of one sandbox." raw)
        elif text.Contains "*" then
            Error (sprintf "'%s' is not a pattern of sandboxes. A pattern is '*', 'owner/repo:*' or the name of one sandbox." raw)
        else
            match SandboxRef.parse text with
            | Ok sandbox -> Ok (SandboxPattern.One sandbox)
            | Error reason -> Error (sprintf "'%s' is not a pattern of sandboxes: %s" raw reason)

    /// The pattern as a grant writes it. `parse` reads it back as it was.
    let render (pattern: SandboxPattern) : string =
        match pattern with
        | SandboxPattern.Any -> "*"
        | SandboxPattern.EachOf repo -> RepoRef.value repo + ":*"
        | SandboxPattern.One sandbox -> SandboxRef.render sandbox

    /// True when the pattern names this sandbox.
    let matches (sandbox: SandboxRef) (pattern: SandboxPattern) : bool =
        match pattern with
        | SandboxPattern.Any -> true
        | SandboxPattern.EachOf repo -> SandboxRef.scope sandbox = RepoOwned repo
        | SandboxPattern.One one -> one = sandbox

/// One grant: the sandboxes that it opens, and the labels that it opens them through.
type EntryGrant =
    { /// The sandboxes. An empty list opens none.
      Enter : SandboxPattern list
      /// `None`: each label. `Some labels`: only these (`yession-enter --via`). An empty
      /// list opens no label.
      Via : string list option }

/// Why the session admitted an entry.
[<RequireQualifiedAccess>]
type EntryAllowance =
    /// The session has no grant policy (`YESSION_SESSION_GRANT_CLAIM` is unset). Each entry
    /// that the door can serve is admitted, as before grants.
    | NoPolicy
    /// This grant, at this key of the claims, admitted the entry.
    | Granted of claim: string * grant: EntryGrant

/// The policy of one session's door.
[<RequireQualifiedAccess>]
type EntryPolicy =
    /// No grant policy: the claims are carried and recorded, and decide nothing.
    | NoPolicy
    /// An entry needs a grant in the list at this key of its claims.
    | GrantsAt of claim: string

module EntryGrant =

    /// True when the grant admits an entry into this sandbox through this label.
    let admits (sandbox: SandboxRef) (label: string) (grant: EntryGrant) : bool =
        grant.Enter |> List.exists (SandboxPattern.matches sandbox)
        && (match grant.Via with
            | None -> true
            | Some labels -> labels |> List.contains label)

    /// The first grant that admits the entry, or the refusal in words. `claim` is the key
    /// that the grants came from, for the record and for the refusal.
    let admit (claim: string) (grants: EntryGrant list) (sandbox: SandboxRef) (label: string) : Result<EntryAllowance, string> =
        match grants |> List.tryFind (admits sandbox label) with
        | Some grant -> Ok (EntryAllowance.Granted (claim, grant))
        | None when List.isEmpty grants ->
            Error (
                sprintf
                    "The claims of this entry hold no grant at '%s', and this session admits an entry only by a grant. Ask the operator for a grant to enter '%s'."
                    claim
                    (SandboxRef.render sandbox))
        | None ->
            Error (
                sprintf
                    "No grant at '%s' admits an entry into '%s' through '%s'. Ask the operator for a grant to enter it."
                    claim
                    (SandboxRef.render sandbox)
                    label)

module EntryPolicy =

    /// The policy that the operator's setting names (`YESSION_SESSION_GRANT_CLAIM`). An
    /// empty setting is no policy. A setting with a blank or a control character in it is
    /// refused: a key of a claims object that a person wrote has neither, and a stray blank
    /// would name a key that no grant has, so each entry would be refused with no word why.
    let ofSetting (setting: string) : Result<EntryPolicy, string> =
        match if isNull setting then "" else setting with
        | "" -> Ok EntryPolicy.NoPolicy
        | claim when claim |> Seq.exists (fun letter -> System.Char.IsWhiteSpace letter || System.Char.IsControl letter) ->
            Error (sprintf "YESSION_SESSION_GRANT_CLAIM is '%s', which has a blank or a control character. Give the key of the claims that holds the grants, for example kry10.com/cap/yession." claim)
        | claim -> Ok (EntryPolicy.GrantsAt claim)
