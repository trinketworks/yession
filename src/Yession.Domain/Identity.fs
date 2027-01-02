namespace Yession.Domain

open System

/// Shared identity vocabulary. Every type below uses a private constructor; construct
/// values through the companion module's `create` smart constructor so validation and
/// normalisation always run, and read the underlying value with `value`.
/// See docs/technical-design.md §6.

[<AutoOpen>]
module private IdString =

    /// Validate and normalise a string-based identifier: reject null/blank, trim the rest.
    let normalize (label: string) (raw: string) : Result<string, string> =
        if isNull (box raw) then Error (label + " cannot be null")
        elif String.IsNullOrWhiteSpace raw then Error (label + " cannot be empty or whitespace")
        else Ok (raw.Trim())

/// Crockford base32 — the encoding that turns a session id into a value that is also a
/// legal Docker object name with no transformation. The alphabet is a strict subset of
/// Docker's `[a-zA-Z0-9]`; a value of n bytes encodes to a fixed ceil(8n/5) chars. Pure integer
/// arithmetic so it compiles the same under .NET and Fable.
module private Base32Crockford =

    [<Literal>]
    let private Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"

    /// Encode bytes as Crockford base32, no padding. 16 bytes -> 26 chars.
    let encode (bytes: byte[]) : string =
        let sb = System.Text.StringBuilder()
        let mutable buffer = 0
        let mutable bits = 0
        for b in bytes do
            buffer <- (buffer <<< 8) ||| int b
            bits <- bits + 8
            while bits >= 5 do
                bits <- bits - 5
                sb.Append(Alphabet.[(buffer >>> bits) &&& 0x1F]) |> ignore
                // Keep only the still-unconsumed low bits so `buffer` never overflows an int.
                buffer <- buffer &&& ((1 <<< bits) - 1)
        if bits > 0 then
            sb.Append(Alphabet.[(buffer <<< (5 - bits)) &&& 0x1F]) |> ignore
        sb.ToString()

    let private hexNibble (c: char) : int =
        if c >= '0' && c <= '9' then int c - int '0'
        elif c >= 'a' && c <= 'f' then int c - int 'a' + 10
        elif c >= 'A' && c <= 'F' then int c - int 'A' + 10
        else 0

    /// 16 random bytes from a fresh v4 GUID, parsed from its hex form (portable across
    /// .NET and Fable — no reliance on `Guid.ToByteArray` byte ordering).
    let guidBytes () : byte[] =
        let hex = (Guid.NewGuid().ToString()).Replace("-", "")
        Array.init 16 (fun i -> byte ((hexNibble hex.[i * 2] <<< 4) ||| hexNibble hex.[i * 2 + 1]))

type SessionId = private SessionId of string

module SessionId =
    let private isNameChar (c: char) =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
        || c = '_' || c = '.' || c = '-'
    let private isNameStart (c: char) =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')

    /// A session id is always a valid Docker object name: the container and its named
    /// workspace volume are named by the id verbatim (Plan 03). `mint` produces one;
    /// `create` parses one off the wire/env and rejects anything Docker could not name.
    let create (raw: string) : Result<SessionId, string> =
        normalize "SessionId" raw
        |> Result.bind (fun s ->
            if s.Length >= 2 && isNameStart s.[0] && String.forall isNameChar s then Ok (SessionId s)
            else Error "SessionId must be a valid container name ([A-Za-z0-9][A-Za-z0-9_.-]+)")

    /// Mint a fresh id: 48 random bits, Crockford base32-encoded (10 chars, Docker-safe).
    ///
    /// SHORT, because the id is a directory name and everything a session runs puts its
    /// temporary files beneath it. A unix socket's path has to fit in `sun_path` — 104 bytes
    /// on macOS, 108 on Linux — and a tool that binds one under `$TMPDIR` has whatever this
    /// leaves. At 26 chars the AWS session-manager-plugin's socket came to 104 and was
    /// refused: `bind: invalid argument`.
    ///
    /// 48 bits is enough because the id is a NAME and not a secret, and because
    /// `ManagerState.addSession` refuses one that is taken: a collision is a create that
    /// fails, never two sessions in one directory. The bytes are the GUID's first six, which
    /// stop short of its fixed version and variant bits.
    ///
    /// Ids minted before this are 26 chars and stay valid: `create` holds no length.
    let mint () : SessionId =
        SessionId (Base32Crockford.encode (Array.truncate 6 (Base32Crockford.guidBytes ())))

    /// The id a Session runs under when nobody minted one for it: a bare
    /// `yession-session`, the test harness, and the Manager's own default session.
    ///
    /// Named here, beside the rule it satisfies, rather than spelled as a string literal at
    /// each of the three boundaries that wanted it — each of which had to `create` it and
    /// then decide what to do with an `Error` that cannot happen. Constructed directly, so
    /// it is a `SessionId` and not a `Result` nobody knows how to fail.
    let local : SessionId = SessionId "local-session"

    let value (SessionId s) = s

type PeerId = private PeerId of string

module PeerId =
    let create (raw: string) : Result<PeerId, string> =
        normalize "PeerId" raw |> Result.map PeerId
    let value (PeerId s) = s

type QueueId = private QueueId of string

module QueueId =
    let create (raw: string) : Result<QueueId, string> =
        normalize "QueueId" raw |> Result.map QueueId
    let value (QueueId s) = s

/// One file a person attached to a message, named by the browser that picked it before a
/// byte has gone anywhere — so the doc entry, the bytes on their way, and a retry of them
/// all agree on what they are about without asking the session first.
///
/// Stricter than the other ids because it is also a FILE NAME in the staging directory and a
/// segment of the URL that uploads it: letters, digits and `-`, at most 64, which is a GUID
/// with room to spare and nothing a path or a URL has to escape.
type UploadId = private UploadId of string

module UploadId =
    let create (raw: string) : Result<UploadId, string> =
        let s = if isNull (box raw) then "" else raw.Trim ()
        if s <> "" && s.Length <= 64
           && String.forall (fun c -> (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c = '-') s then
            Ok (UploadId s)
        else Error "an upload id has 1 to 64 characters. Each is a letter, a digit or '-'"
    let value (UploadId s) = s

type MessageId = private MessageId of string

module MessageId =
    let create (raw: string) : Result<MessageId, string> =
        normalize "MessageId" raw |> Result.map MessageId
    let value (MessageId s) = s

type AgentTurnId = private AgentTurnId of string

module AgentTurnId =
    let create (raw: string) : Result<AgentTurnId, string> =
        normalize "AgentTurnId" raw |> Result.map AgentTurnId
    let value (AgentTurnId s) = s

type EventId = private EventId of Guid

module EventId =
    let create (id: Guid) : Result<EventId, string> =
        if id = Guid.Empty then Error "EventId cannot be the empty guid"
        else Ok (EventId id)
    /// Generate a fresh, unique event id.
    let fresh () : EventId = EventId (Guid.NewGuid())
    let value (EventId id) = id

type RequestId = private RequestId of Guid

module RequestId =
    let create (id: Guid) : Result<RequestId, string> =
        if id = Guid.Empty then Error "RequestId cannot be the empty guid"
        else Ok (RequestId id)
    /// Generate a fresh, unique request id.
    let fresh () : RequestId = RequestId (Guid.NewGuid())
    let value (RequestId id) = id

type EventOffset = private EventOffset of int64

module EventOffset =
    let create (n: int64) : Result<EventOffset, string> =
        if n < 0L then Error "EventOffset cannot be negative"
        else Ok (EventOffset n)
    /// The first offset in any event log.
    let zero = EventOffset 0L
    let value (EventOffset n) = n
    /// The later of two optional offsets (`None` = nothing known/processed yet).
    let maxOption (a: EventOffset option) (b: EventOffset option) : EventOffset option =
        match a, b with
        | Some (EventOffset x), Some (EventOffset y) -> Some (EventOffset (max x y))
        | Some x, None -> Some x
        | None, b -> b

type CommandId = private CommandId of string

module CommandId =
    let create (raw: string) : Result<CommandId, string> =
        normalize "CommandId" raw |> Result.map CommandId
    let value (CommandId s) = s

/// One terminal on the session's WorkSandbox (Plan 12). Constrained to the same
/// filename-safe alphabet as `SessionId` for the same reason: a terminal's transcript is a
/// sidecar file named after it, and an id that cannot be a filename would be discovered at
/// the first append rather than at parse.
type TerminalId = private TerminalId of string

module TerminalId =
    let private isNameChar (c: char) =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c = '-'

    let create (raw: string) : Result<TerminalId, string> =
        normalize "TerminalId" raw
        |> Result.bind (fun s ->
            if s.Length >= 2 && String.forall isNameChar s then Ok (TerminalId s)
            else Error "TerminalId must be filename-safe ([A-Za-z0-9-], at least 2 characters)")

    /// Mint a fresh id: 128 random bits, Crockford base32-encoded (26 chars), and legal in
    /// a filename by construction.
    let mint () : TerminalId = TerminalId (Base32Crockford.encode (Base32Crockford.guidBytes ()))

    let value (TerminalId s) = s

/// One executed command in a terminal: the command, its output range, and its exit code.
/// Minted by the Session when it starts the run — never by a client, because a
/// block is a durable fact about something that actually happened.
type BlockId = private BlockId of string

module BlockId =
    let create (raw: string) : Result<BlockId, string> =
        normalize "BlockId" raw |> Result.map BlockId
    let value (BlockId s) = s

/// One call the agent made to one tool (Plan 16, part C). Minted by the Session
/// when the call starts, for the same reason `BlockId` is: a fact that will be ADDRESSED —
/// a chip you can tap, a link you can send someone — must not be identified by something a
/// reader has to derive, because the derivation rule then lives nowhere in the data.
type ToolUseId = private ToolUseId of string

module ToolUseId =
    let create (raw: string) : Result<ToolUseId, string> =
        normalize "ToolUseId" raw |> Result.map ToolUseId
    let value (ToolUseId s) = s

/// A Manager-verified user identity — the OIDC `sub` claim the Manager itself issued
/// (Plan 04). Under the localhost strategy this is the
/// single "local" user; a BYO strategy (Plan 07) mints real subjects.
type UserId = private UserId of string

module UserId =
    let create (raw: string) : Result<UserId, string> =
        normalize "UserId" raw |> Result.map UserId
    let value (UserId s) = s

/// A GitHub repository, named `owner/repo` (Plan 14). Validated at the boundary so the
/// clone URL is CONSTRUCTED from it — there is no free-form remote anywhere downstream,
/// which is what keeps the repo surface free of arbitrary-URL fetches. The charset is
/// GitHub's own (word characters, `.`/`-`; no leading dot or hyphen abuse is worth
/// modelling beyond what the API itself enforces), and both halves are length-capped.
type RepoRef = private RepoRef of owner: string * repo: string

module RepoRef =

    let private segmentOk (maxLen: int) (s: string) : bool =
        s <> ""
        && s.Length <= maxLen
        && s |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '-' || c = '_' || c = '.')
        && s <> "." && s <> ".."

    /// Parse `owner/repo`. A trailing `.git` is stripped rather than refused — it is how
    /// people paste repo names, and the canonical form should win. So is a leading
    /// `github:`, which is how the session's own prose spells a repo (`EntityRef.said`):
    /// the agent reads that prose and quotes it back into `add_repo`, and a spelling this
    /// repository chose must not be one its own tools refuse.
    let create (raw: string) : Result<RepoRef, string> =
        let trimmed = raw |> Option.ofObj |> Option.map (fun r -> r.Trim ()) |> Option.defaultValue ""
        let trimmed = if trimmed.StartsWith "github:" then trimmed.Substring 7 else trimmed
        match trimmed.Split '/' with
        | [| owner; repo |] ->
            let repo = if repo.EndsWith ".git" then repo.Substring (0, repo.Length - 4) else repo
            if segmentOk 39 owner && segmentOk 100 repo then Ok (RepoRef (owner, repo))
            else Error (sprintf "'%s' is not an owner/repo name" trimmed)
        | _ -> Error (sprintf "'%s' is not an owner/repo name (expected exactly one '/')" trimmed)

    let owner (RepoRef (o, _)) = o
    let repo (RepoRef (_, r)) = r

    /// The canonical `owner/repo` rendering — also the codec's wire form.
    let value (RepoRef (o, r)) = sprintf "%s/%s" o r

    /// The one place a clone URL is spelled.
    let cloneUrl (ref: RepoRef) : string = sprintf "https://github.com/%s.git" (value ref)

    /// Where the checkout lives under the session's repos directory.
    let relativePath (RepoRef (o, r)) : string = sprintf "%s/%s" o r

/// One pull request, named the way `add_repo` names a repo: owner/repo plus number. Beside
/// `RepoRef` because it is an identity — a thing a sentence points at (`EntityRef.Pr`) —
/// and the facts a watch records (`PrFacts.fs`) are built on it, not the other way round.
/// Provider-lean like `RepoRef`: "pull request" is a term every forge speaks.
type PrRef = { Repo : RepoRef; Number : int }

module PrRef =

    /// Numbers are provider-assigned and start at 1; zero or negative is a paste mistake
    /// worth refusing before it becomes a watch that can never resolve.
    let create (repo: RepoRef) (number: int) : Result<PrRef, string> =
        if number >= 1 then Ok { Repo = repo; Number = number }
        else Error (sprintf "%d is not a pull request number" number)

    /// The canonical rendering — "owner/repo#12" — used by notes, gates and queries alike.
    let render (pr: PrRef) : string = sprintf "%s#%d" (RepoRef.value pr.Repo) pr.Number

    /// The pull request's page on its host: the one place that URL is spelled.
    let url (pr: PrRef) : string = sprintf "https://github.com/%s/pull/%d" (RepoRef.value pr.Repo) pr.Number

/// The name of a connection — an external-service credential a person signed in to from a
/// session (`Yession.Domain.Access`): `github`, `claude`. It is what a sandbox declares it
/// forwards, what a status stream reports on, and what a sentence in the timeline points at
/// when it says whose key rode in.
///
/// Case-folded and trimmed on construction, because a name is compared: `["github"]` and
/// `["GitHub", "github"]` are one ask, and a registry that held both spellings would refuse
/// the second for a difference nobody could see. That rule lived in the sandbox registry as
/// a normalising pass over raw strings; a value of this type has already had it applied,
/// which is the difference between a rule and a convention.
type ConnectionName = private ConnectionName of string

module ConnectionName =
    let create (raw: string) : Result<ConnectionName, string> =
        normalize "ConnectionName" raw |> Result.map (fun s -> ConnectionName (s.ToLowerInvariant ()))
    let value (ConnectionName s) = s

    /// A forwarding list as WRITTEN becomes the list as ASKED: each name constructed (so
    /// case-folded and trimmed), a blank dropped rather than refused — an empty entry in a
    /// file is nothing to forward, not a reason to refuse the sandbox — then deduplicated
    /// and sorted, so two asks that mean the same thing compare equal. Without this,
    /// `["github"]` and `["GitHub", "github"]` would be a configuration CHANGE, and the
    /// second ask would be refused for no reason a caller could see. It lived in the
    /// sandbox registry as a pass over raw strings; a `ConnectionName list` has had it.
    let normalise (raw: string list) : ConnectionName list =
        raw
        |> List.choose (fun name -> match create name with Ok n -> Some n | Error _ -> None)
        |> List.distinct
        |> List.sortBy value

/// How a forwarded connection reaches a sandbox — the MECHANISM, which is the session's and
/// not the provider's: `Git` is the git gateway (a sandbox's git sends its requests there,
/// and each block's are answered with its act's credential), `Api` is the credential proxy (a
/// sandbox's HTTPS to the provider's API is answered there, with a stand-in swapped for the
/// credential). Two, because those are the two ways this session has of lending a credential
/// without handing it over; a provider offers whichever of them it has hosts for.
///
/// Closed, so a route an operator misspells is refused where the file is read rather than
/// quietly forwarding nothing — and named rather than implied, so a sandbox that needs a
/// repository's git is not also a sandbox whose every API call carries somebody's token.
[<RequireQualifiedAccess>]
type ConnectionRoute =
    | Git
    | Api

module ConnectionRoute =

    let all : ConnectionRoute list = [ ConnectionRoute.Git; ConnectionRoute.Api ]

    /// The word a file writes and a grant prints.
    let name (route: ConnectionRoute) : string =
        match route with
        | ConnectionRoute.Git -> "git"
        | ConnectionRoute.Api -> "api"

    let parse (raw: string) : Result<ConnectionRoute, string> =
        match all |> List.tryFind (fun route -> name route = raw.Trim().ToLowerInvariant ()) with
        | Some route -> Ok route
        | None ->
            Error (
                sprintf
                    "'%s' is not a route. A connection is forwarded by %s"
                    raw
                    (all |> List.map name |> String.concat " or ")
            )

/// Who an event or action is attributed to. `UserRef` is a durable human identity the
/// Manager verified; `PeerRef` is a client connection — the fallback attribution when no
/// authentication strategy binds a user to the connection.
type ActorRef =
    | UserRef of UserId
    | PeerRef of PeerId
    | Agent
    | Session
    | System
    /// A repository's own `yession.yaml` (Plan 27), as the party that asked for something.
    ///
    /// Not decoration. A file is authored by whoever can push to the repo, which is neither
    /// the operator nor anybody in the session, and freshly-cloned code is LESS trusted than
    /// the agent rather than more. So the acts a fold performs are attributed to the file
    /// that asked for them, and a classifier that wants to treat them differently has the
    /// fact it needs — as does a person reading the timeline, who would otherwise see the
    /// session process start sandboxes nobody asked it to.
    | Configured of RepoRef

module ActorRef =

    /// An actor as ONE string. The events' wire format is a tagged object (Yession.Codecs)
    /// and stays that way; this exists for the places that need a value a CRDT register can
    /// hold — a terminal queue entry's author, which may be the agent and so cannot be the
    /// bare `PeerId` the message queue gets away with.
    ///
    /// The `:` separator is safe because neither a `UserId` nor a `PeerId` is parsed out of
    /// the remainder — `ofToken` splits on the FIRST colon only, so a subject containing one
    /// round-trips.
    let token (actor: ActorRef) : string =
        match actor with
        | UserRef u -> "user:" + UserId.value u
        | PeerRef p -> "peer:" + PeerId.value p
        | Agent -> "agent"
        | Session -> "process"
        | System -> "system"
        | Configured repo -> "configured:" + RepoRef.value repo

    /// Parse a token back. Total by returning an option: the doc is shared with peers we do
    /// not control, so an unreadable actor is an entry to skip, never a crash.
    let ofToken (raw: string) : ActorRef option =
        if isNull (box raw) then None
        else
            match raw with
            | "agent" -> Some Agent
            | "process" -> Some Session
            | "system" -> Some System
            | _ ->
                let idx = raw.IndexOf ':'
                if idx <= 0 then None
                else
                    let rest = raw.Substring (idx + 1)
                    match raw.Substring (0, idx) with
                    | "user" -> (match UserId.create rest with Ok u -> Some (UserRef u) | Error _ -> None)
                    | "peer" -> (match PeerId.create rest with Ok p -> Some (PeerRef p) | Error _ -> None)
                    | "configured" -> (match RepoRef.create rest with Ok r -> Some (Configured r) | Error _ -> None)
                    | _ -> None

/// A party a turn can run AS: somebody whose credential a call on a provider resolves to,
/// or falls through from. The two attributed-or-not shapes a person takes in a session, and
/// nothing else — an agent, a process, a deployment and a repo's file are all actors, and
/// none of them can hold a connection credential (`CredentialOwner.ofPrincipal` is the one
/// rule that says which of THESE does).
///
/// Exists because `ActorRef` was doing this job by convention. Every credential path took an
/// actor and answered "nothing" for the ones it could not resolve, and the fold that names
/// whom a woken turn runs as took its answer from a field that was recorded as the agent —
/// so a pull request watched by the agent on a person's behalf woke a turn AS THE AGENT,
/// which dispatched on nobody's credential and failed saying "sign in". A turn's actor is a
/// `Principal` now, and there is no constructor that gets the agent into one.
[<RequireQualifiedAccess>]
type Principal =
    | User of UserId
    | Peer of PeerId

module Principal =

    /// The actor a principal is, where attribution is what is being said.
    let toActor (principal: Principal) : ActorRef =
        match principal with
        | Principal.User u -> UserRef u
        | Principal.Peer p -> PeerRef p

    /// The principal an actor is, if it is one. The only place the narrowing is decided.
    let ofActor (actor: ActorRef) : Principal option =
        match actor with
        | UserRef u -> Some (Principal.User u)
        | PeerRef p -> Some (Principal.Peer p)
        | Agent | Session | System | Configured _ -> None

    /// One string, for the same registers `ActorRef.token` serves.
    let token (principal: Principal) : string = ActorRef.token (toActor principal)

    let ofToken (raw: string) : Principal option = ActorRef.ofToken raw |> Option.bind ofActor

/// Whose credential a call on a provider runs on: a person's, or the deployment's own.
///
/// This was `Principal option`, and `None` meant the deployment — the boot fold that runs
/// before anybody has arrived, an unattributed browser asking for itself, a repo file's
/// sandbox start. Real states, all of them, and the deployment is one party with one set
/// of credentials (the session's own and `LocalScope`), so it deserves a name. What an
/// option let happen is a caller writing `None` without meaning any of that; a case has to
/// be written, and reads as what it is at every site.
///
/// `Person` and `Deployment` resolve to the same secret-store targets when the person is an
/// unverified peer (`CredentialOwner.ofPrincipal` owns nothing for a peer) — but they are
/// different parties in every sentence that names one, and a peer under an attributed
/// deployment is somebody, not the deployment.
[<RequireQualifiedAccess>]
type CredentialFor =
    | Person of Principal
    | Deployment

module CredentialFor =

    /// The person, when there is one — for a sentence that names them, or a wake that needs
    /// somebody to run as.
    let person (credential: CredentialFor) : Principal option =
        match credential with
        | CredentialFor.Person principal -> Some principal
        | CredentialFor.Deployment -> None

    /// A principal that may be absent: the deployment's own when it is. The one place that
    /// reading is made, so an `option` from a boundary (an attribution, a token) becomes a
    /// credential here and nowhere else.
    let ofOption (principal: Principal option) : CredentialFor =
        match principal with
        | Some principal -> CredentialFor.Person principal
        | None -> CredentialFor.Deployment

    /// One string, for logs and the sentences git prints.
    let token (credential: CredentialFor) : string =
        match credential with
        | CredentialFor.Person principal -> Principal.token principal
        | CredentialFor.Deployment -> "this deployment"

/// On whose authority an act happens, and who is behind it: the three parties an audit asks
/// about, as ONE value (Plan 20).
///
/// They were three loose fields that every site re-spelled — `PendingAct` spelled them,
/// `TerminalBlockStarted` spelled them, the refusal events spelled their share — and one site
/// drifted. Agent terminal commands recorded no `OnBehalfOf` at all, so Plan 08's no-borrowing
/// rule ("the agent is the acting party; the credential is the turn human's") held in two
/// places and was silently absent in a third. An invariant that holds only because a caller
/// remembered to set a field is a convention with a good reputation.
///
/// It is a sum, not a record: the three ways an act can be authorised are the three cases,
/// and each carries exactly what that way needs. A person acts for themselves; the agent acts
/// on a person's authority and cannot be built without one; a repo's file acts on whoever
/// triggered the fold, which at boot is the deployment itself. There is no case for the agent
/// with nobody behind it — the record this replaced could hold one, "recovered" from a stored
/// event whose owner did not read back, and every reader then had a degraded state to answer
/// for. Now a stored act that names nobody fails to decode, which is the honest outcome: it
/// was never an act this version can run.
///
/// It is a triple, not a chain: three parties for ONE act, with no lineage and no history of
/// delegation. What a later act inherits, it inherits by being constructed with it.
[<RequireQualifiedAccess>]
type Authority =
    /// A party acting for themselves. There is no authority to borrow, so there is none to
    /// state — which is why a person's act cannot accidentally carry somebody else's.
    | Own of Principal
    /// The agent, acting on a turn human's authority (Plan 08). The rule that was missing from
    /// one call site, as the ONLY way an agent-authored act exists.
    | AgentFor of Principal
    /// A repo's own `yession.yaml`, acting on the authority of whoever asked for the fold
    /// (Plan 27). The file is the AUTHOR — it is what asked for the sandbox — and the
    /// credential is never its own: a `forward:` resolves for the human by Plan 08
    /// precedence, exactly as the agent's does. The deployment's own is a fold nobody
    /// triggered: the one at boot, where there is no turn and no caller.
    | ConfiguredBy of RepoRef * CredentialFor

module Authority =

    let ofAuthor (principal: Principal) : Authority = Authority.Own principal

    let agentFor (turnActor: Principal) : Authority = Authority.AgentFor turnActor

    let configuredBy (repo: RepoRef) (credential: CredentialFor) : Authority =
        Authority.ConfiguredBy (repo, credential)

    /// Recover what somebody else already wrote — a doc entry, a stored event — from the two
    /// fields the wire carries. A decoding path, not an authoring one, and it REFUSES what the
    /// cases above cannot say: an agent act naming nobody, a person borrowing, a process or
    /// the system as an author. Those are not facts to recover; they are entries this version
    /// cannot act on, and a decoder that answered something else for one would put the
    /// degraded state back that the sum took out.
    let recover (author: ActorRef) (onBehalfOf: Principal option) : Result<Authority, string> =
        match author, onBehalfOf with
        | (UserRef _ | PeerRef _), Some _ -> Error (sprintf "%s acts for themselves and borrows nobody's authority" (ActorRef.token author))
        | UserRef u, None -> Ok (Authority.Own (Principal.User u))
        | PeerRef p, None -> Ok (Authority.Own (Principal.Peer p))
        | Agent, Some owner -> Ok (Authority.AgentFor owner)
        | Agent, None -> Error "an act by the agent names nobody whose authority it ran on"
        | Configured repo, credential -> Ok (Authority.ConfiguredBy (repo, CredentialFor.ofOption credential))
        | (Session | System), _ -> Error (sprintf "%s does not author acts" (ActorRef.token author))

    /// Who acted, as the log records it.
    let author (authority: Authority) : ActorRef =
        match authority with
        | Authority.Own principal -> Principal.toActor principal
        | Authority.AgentFor _ -> ActorRef.Agent
        | Authority.ConfiguredBy (repo, _) -> ActorRef.Configured repo

    /// Whose authority this runs on, when that is not the author's own. `None` on a person's
    /// act means there is nothing borrowed; on a file's, that the fold was the boot one.
    let onBehalfOf (authority: Authority) : Principal option =
        match authority with
        | Authority.Own _ -> None
        | Authority.AgentFor owner -> Some owner
        | Authority.ConfiguredBy (_, credential) -> CredentialFor.person credential

    /// Whose credentials this resolves to — the borrowed authority when there is one, the
    /// author's own otherwise. The question every dispatch actually asks, answered once
    /// instead of by a `defaultArg` at each site that asks it.
    let credential (authority: Authority) : CredentialFor =
        match authority with
        | Authority.Own principal -> CredentialFor.Person principal
        | Authority.AgentFor owner -> CredentialFor.Person owner
        | Authority.ConfiguredBy (_, credential) -> credential

    /// The same act with every party re-read through `f` — how an authority written by a
    /// peer (the doc knows connections, nothing more) becomes the one the log records, with
    /// the peer resolved to the user their join was attributed to. Every case, including the
    /// credential a file's fold ran on: a rule that upgraded the author and left the
    /// borrowed party alone would resolve an agent's command to nobody.
    let map (f: Principal -> Principal) (authority: Authority) : Authority =
        match authority with
        | Authority.Own principal -> Authority.Own (f principal)
        | Authority.AgentFor owner -> Authority.AgentFor (f owner)
        | Authority.ConfiguredBy (repo, CredentialFor.Person principal) ->
            Authority.ConfiguredBy (repo, CredentialFor.Person (f principal))
        | Authority.ConfiguredBy (_, CredentialFor.Deployment) -> authority

/// Why something happened, when it is not the author's own idea: the thing a timeline can
/// point back to. `Authority` says whose act this is and is deliberately not a chain; this is
/// the one link back that a reader is shown, and nothing is inherited through it.
[<RequireQualifiedAccess>]
type Cause =
    /// Something earlier in the conversation: the message a turn answers, the repo added
    /// that a sandbox came up for.
    | Item of MessageId
    /// The session started, and re-read what its repos declare. What a log written before
    /// a boot was an item says; a boot now is one (`Item`), named by `FoldCause.Booted`.
    | Booted
    /// A person's credential became readable here — they verified into this launch, or
    /// connected something — and the repos' declarations were re-read for them.
    | Connected of Principal

/// Why the repos' declarations were re-read, which decides why each sandbox that re-read
/// starts came up. Decided here, per repo, so the fold only asks.
[<RequireQualifiedAccess>]
type FoldCause =
    /// The session started or resumed, recorded as this item (`SessionStarted` /
    /// `SessionResumed`), so what the boot brings up points at the boot it came up in.
    | Booted of MessageId
    /// A credential became readable here: a person's, or one nobody is named behind.
    | Connected of CredentialFor
    /// Something was done to one repo, recorded as this item — or as nothing, when it
    /// changed nothing (a repeated add).
    | Changed of RepoRef * MessageId option
    /// A person added this repo, or answered whether they trust it: `Changed`, and one thing
    /// more. When their own record already answers everything the repo asks of their GitHub,
    /// its sandboxes may now run with it. Only these two acts offer that. Opening the session,
    /// joining it or switching a branch never does
    /// (docs/decisions/2026-11-01-a-repo-runs-with-the-github-of-somebody-who-trusts-it.md).
    | Offered of RepoRef * MessageId option * Principal

module FoldCause =

    /// Why a sandbox of this repo came up in this fold. A change to one repo explains that
    /// repo's sandboxes and nobody else's: a second repo's sandbox that happens to come up
    /// in the same fold was not caused by it, and saying so would be a false link.
    let causeFor (repo: RepoRef) (fold: FoldCause) : Cause option =
        match fold with
        | FoldCause.Booted boot -> Some (Cause.Item boot)
        | FoldCause.Connected (CredentialFor.Person principal) -> Some (Cause.Connected principal)
        // Nobody is named behind it, so there is nobody to point to.
        | FoldCause.Connected CredentialFor.Deployment -> None
        | FoldCause.Changed (changed, Some item) when changed = repo -> Some (Cause.Item item)
        | FoldCause.Changed _ -> None
        | FoldCause.Offered (changed, Some item, _) when changed = repo -> Some (Cause.Item item)
        | FoldCause.Offered _ -> None

/// The name of one of the session's WorkSandboxes (Plan 15, stage 2). A session used to
/// have exactly one, so it needed no name; now the agent can ask for a `test` sandbox
/// beside the `default` one and get the SAME sandbox back on the second ask — which is
/// the whole point of naming them, and the property the declarative form will lean on
/// when it folds a file into these commands at boot.
///
/// The charset is the intersection of everything a name has to survive: a Docker
/// container/volume name component, a directory under the session's data dir, and a
/// terminal's label. Lowercase alphanumerics plus `-`/`_`, starting with a letter or
/// digit — narrow enough that no downstream consumer needs to escape it.
type SandboxName = private SandboxName of string

module SandboxName =

    /// The sandbox a session has always had. Terminals opened without naming one land
    /// here, so every pre-Plan-15 session behaves exactly as it did.
    let defaultName = SandboxName "default"

    let create (raw: string) : Result<SandboxName, string> =
        let charOk c = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '-' || c = '_'
        let startOk c = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
        match Option.ofObj raw |> Option.map (fun r -> r.Trim ()) with
        | None | Some "" -> Error "sandbox name cannot be empty"
        | Some name ->
            if name.Length > 40 then Error (sprintf "'%s' is too long for a sandbox name (40 characters)" name)
            elif not (startOk name.[0]) then
                Error (sprintf "'%s' is not a sandbox name (it must start with a lowercase letter or digit)" name)
            elif name |> Seq.forall charOk then Ok (SandboxName name)
            else Error (sprintf "'%s' is not a sandbox name. Use only lowercase letters, digits, '-' and '_'" name)

    let value (SandboxName name) = name

/// A name the OPERATOR gave to a resource — one thing a sandbox may be granted, or a name
/// for several of them together.
///
/// The same charset as `SandboxName`, and that is not laziness: a refusal lists names, and
/// a list is only reproducible across runtimes if it sorts the same under .NET's ordinal
/// compare and JavaScript's code-unit compare. Lowercase ASCII, digits, `-` and `_` sort
/// identically under both.
type ResourceName = private ResourceName of string

module ResourceName =

    let create (raw: string) : Result<ResourceName, string> =
        let charOk c = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '-' || c = '_'
        let startOk c = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
        match Option.ofObj raw |> Option.map (fun r -> r.Trim ()) with
        | None | Some "" -> Error "a resource name cannot be empty"
        | Some name ->
            if name.Length > 40 then Error (sprintf "'%s' is too long for a resource name (40 characters)" name)
            elif not (startOk name.[0]) then
                Error (sprintf "'%s' is not a resource name (it must start with a lowercase letter or digit)" name)
            elif name |> Seq.forall charOk then Ok (ResourceName name)
            else Error (sprintf "'%s' is not a resource name. Use only lowercase letters, digits, '-' and '_'" name)

    let value (ResourceName name) = name

/// WHO declared a sandbox (Plan 27).
///
/// The session has always had its own — `default`, and whatever the agent starts. A repo
/// that carries a `yession.yaml` declares its own, and the scope is what keeps the two
/// apart: two repos may both want a sandbox called `dev`, and neither is wrong.
///
/// This is what makes the union of several repos' files TOTAL. The key is a pair, the
/// repos are disjoint, so there is no precedence rule to invent and nothing can shadow
/// anything — a clash is only possible INSIDE one file, where it is refused at the point
/// somebody can still pick another name.
type SandboxScope =
    /// The session's own — `default`, and whatever the agent started. No file declares one.
    | SessionOwned
    /// Declared by a repo's `yession.yaml`.
    | RepoOwned of RepoRef

/// One sandbox, named within its scope.
///
/// The scope rides BESIDE the name rather than inside it, because `SandboxName`'s charset
/// is the intersection of everything a name has to survive — a Docker object-name
/// component, a directory, a terminal label — and `owner/repo:name` is none of those.
/// Smuggling the scope into the string would put a `/` and a `:` through every one of
/// those consumers.
///
/// A pair in a single-case union rather than a record, following `RepoRef`: the two
/// obvious field names (`Scope`, `Name`) are `SecretId`'s and `ConnectionId`'s, and a third
/// record wearing them would capture every unannotated `{ Scope = …; Name = … }` in the
/// codebase.
type SandboxRef = private SandboxRef of scope: SandboxScope * name: SandboxName

module SandboxRef =

    let create (scope: SandboxScope) (name: SandboxName) : SandboxRef = SandboxRef (scope, name)

    /// The sandbox a terminal that names nothing lands in. Unchanged by scoping: it is the
    /// session's, and no file may declare it.
    let defaultRef : SandboxRef = SandboxRef (SessionOwned, SandboxName.defaultName)

    /// One a repo declared.
    let inScope (repo: RepoRef) (name: SandboxName) : SandboxRef = SandboxRef (RepoOwned repo, name)

    let scope (SandboxRef (s, _)) = s
    let name (SandboxRef (_, n)) = n

    /// How it is written for a person and for the agent's tools: `dev` for the session's
    /// own, `octo/hello:dev` for a repo's. Unambiguous because neither half's charset
    /// admits a `:`.
    let render (SandboxRef (scope, name)) : string =
        match scope with
        | SessionOwned -> SandboxName.value name
        | RepoOwned repo -> sprintf "%s:%s" (RepoRef.value repo) (SandboxName.value name)

    /// A 28-bit hash of a string, as seven lowercase hex characters.
    ///
    /// Pure shift-and-add integer arithmetic, for `Base32Crockford`'s reason: it has to
    /// compute the SAME value under .NET and Fable, and a multiply would differ the moment an
    /// intermediate left JavaScript's exactly-representable range. Both runtimes shift as
    /// 32-bit signed, and the mask keeps the result non-negative and inside 28 bits.
    let private hex7 (raw: string) : string =
        let mutable h = 17
        for c in raw do
            h <- ((h <<< 5) - h + int c) &&& 0xFFFFFFF
        let digits = "0123456789abcdef"
        String (Array.init 7 (fun i -> digits.[(h >>> ((6 - i) * 4)) &&& 0xF]))

    /// What identifies this sandbox WITHIN its session, in a charset a Docker object name
    /// and a directory both accept.
    ///
    /// The scope cannot be spelled out here: `owner/repo` carries a `/`, and `SandboxName`'s
    /// charset is narrow exactly because these two consumers are. Slugifying it would be
    /// worse than a hash rather than better — `a/b-c` and `a-b/c` both flatten to `a-b-c`,
    /// and two repos quietly sharing one container is the failure this segment exists to
    /// prevent.
    ///
    /// So a repo's sandboxes carry a hash of the scope. It is 28 bits, which is a bound worth
    /// stating rather than a guarantee: two DIFFERENT repos declaring the SAME sandbox name
    /// could collide, at roughly one in 268 million. The readable answer to "which repo is
    /// this" is the `work_sandboxes` query, which carries the scope itself; this is the part
    /// that has to survive being a container name.
    let slug (ref: SandboxRef) : string =
        match scope ref with
        | SessionOwned -> SandboxName.value (name ref)
        | RepoOwned repo -> sprintf "%s-%s" (SandboxName.value (name ref)) (hex7 (RepoRef.value repo))

    /// The name this sandbox's BACKEND objects take — a container, a volume, a docker label.
    ///
    /// Lives here, beside the type, rather than in the composition root that used to compute
    /// it: a rule about what a `SandboxRef` may be called is a property of `SandboxRef`, and
    /// one a cheap test should be able to reach without building a session.
    ///
    /// The session's own `default` keeps the bare session id it has always had, so nothing
    /// about an existing session moves.
    let objectName (session: SessionId) (ref: SandboxRef) : string =
        if ref = defaultRef then SessionId.value session
        else sprintf "%s-%s" (SessionId.value session) (slug ref)

    /// Read one back. Total by returning a `Result`: this parses agent input.
    let parse (raw: string) : Result<SandboxRef, string> =
        let trimmed = raw |> Option.ofObj |> Option.map (fun r -> r.Trim ()) |> Option.defaultValue ""
        match trimmed.Split ':' with
        // A lone `owner/repo` is a repo, not a sandbox — the agent named the scope and
        // forgot the name. Said as that, because the name branch below would otherwise
        // refuse the `/` as a bad character, which is true and beside the point.
        | [| repo |] when repo.Contains '/' ->
            Error (sprintf "'%s' is a repo, not a sandbox. A repo's sandbox is 'owner/repo:name'" trimmed)
        | [| name |] -> SandboxName.create name |> Result.map (fun n -> SandboxRef (SessionOwned, n))
        | [| repo; name |] ->
            RepoRef.create repo
            |> Result.bind (fun r -> SandboxName.create name |> Result.map (fun n -> inScope r n))
        | _ -> Error (sprintf "'%s' is not a sandbox (expected 'name' or 'owner/repo:name')" trimmed)

/// What a server is called — and, because Plan 16 part A made a namespace the SDK MCP
/// server's NAME, the namespace every one of its tools lands in.
///
/// So this is not a label: it is the prefix of every wire name the model sees
/// (`mcp__serial__acquire_device`) and the word the tool-use record shows. Constrained to
/// what a tool name can carry, which is why the charset is `QueryName`'s rather than
/// `SandboxName`'s — a name reaching the model has to survive the SDK's wire name, not a
/// Docker volume.
type McpServerName = private McpServerName of string

module McpServerName =

    /// The session's own namespace. Reserved, because the session's verbs are not something
    /// a provider may impersonate: a server called `yession` would put foreign tools behind
    /// the wire names `execute_command` and `set_secret` already answer to.
    [<Literal>]
    let Reserved = "yession"

    let create (raw: string) : Result<McpServerName, string> =
        let charOk c = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '_'
        match Option.ofObj raw |> Option.map (fun r -> r.Trim ()) with
        | None | Some "" -> Error "server name cannot be empty"
        | Some name ->
            if name.Length > 64 then Error (sprintf "'%s' is too long for a server name" name)
            elif name = Reserved then
                Error (sprintf "'%s' is the session's own namespace and cannot be a server name" name)
            elif name.StartsWith "_" || name.EndsWith "_" then
                Error (sprintf "'%s' is not a server name (no leading or trailing underscore)" name)
            elif name |> Seq.forall charOk then Ok (McpServerName name)
            else Error (sprintf "'%s' is not a server name. Use only lowercase letters, digits and underscores" name)

    let value (McpServerName name) = name
