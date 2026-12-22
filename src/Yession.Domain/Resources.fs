namespace Yession.Domain.Sandboxes

open Yession.Domain

// The operator's vocabulary, and the algebra that flattens it.
//
// A sandbox is granted things. This module is about WHICH things, said in a way that has
// exactly two authors and no third: the operator NAMES what this host can offer, and a repo
// SELECTS from those names. Nothing here knows what npm is, or nix, or a toolchain — the
// five primitives below are the whole vocabulary, and a sixth ecosystem is a change to an
// operator's file rather than a release of this program.
//
// The point of separating it is that flattening a selection is where the interesting
// mistakes live — a cycle, a diamond, two grants that cannot both hold, a dangerous grant
// hidden inside a friendly name — and every one of them is decidable without touching a
// filesystem. So this module has no IO, no env, no paths it resolves, and no backend. It
// runs in the cheap tier on both runtimes, which is what lets the properties below be the
// thing that is believed rather than a later end-to-end run.
//
// What flattening PRODUCES is used three ways, and it matters that it is one set and not
// three: it is bound-checked against what the operator declared, shown to a human who is
// deciding whether to allow it, and handed to a backend to materialise. A prompt that shows
// one thing while a backend materialises another is the failure this shape exists to make
// unrepresentable.

/// How a mount is attached.
///
/// Deliberately NOT `MountMode`, which this namespace already owns (`Environment.fs`) for a
/// container's volumes. Those have no overlay, and a second type wearing the same case names
/// would silently re-point every unqualified `ReadOnly` in the namespace — the hazard
/// `NamespaceShadowing` exists to catch.
[<RequireQualifiedAccess>]
type ResourceMountMode =
    | Read
    | Write
    /// A writable layer over a read-only source. What a package cache actually needs: the
    /// host's copy stays untouched and the sandbox still gets somewhere to put things.
    | Overlay

/// `At` is total, though a surface syntax may let it default to `From`. The conflict rule
/// keys on the target, and a rule that has to first work out what the target WAS is a rule
/// with two answers.
type ResourceMount =
    { From : string
      At : string
      Mode : ResourceMountMode }

/// What one granted variable holds. Text is set as written; the other two are things only
/// the session can supply, and supplies through the same machinery a repo's declaration uses
/// (`WorkSandboxes`): a composed value has its `${proxy.…}` provided before the sandbox is
/// built, and a token is lent to each command for the act it runs as.
///
/// Typed rather than left as text that happens to contain `${`, so nothing downstream decides
/// what a value MEANS by looking inside it: a policy is handed text and only text.
[<RequireQualifiedAccess>]
type VariableValue =
    | Text of string
    /// `${env.NAME}` / `${proxy.…}` composed with text (`EnvTemplate`).
    | Composed of EnvTemplate
    /// `${<connection>.token}` as the whole value.
    | Token of connection: string

module VariableValue =

    /// As a file writes it.
    let render (value: VariableValue) : string =
        match value with
        | VariableValue.Text text -> EnvTemplate.escape text
        | VariableValue.Composed template -> EnvTemplate.render template
        | VariableValue.Token connection -> sprintf "${%s.token}" connection

/// One rule of a Seatbelt profile in the operator's own text: one `(allow ...)` form.
///
/// Private, so `parse` is the only way to hold one. A profile here is the denies at its
/// head and then allows (`Seatbelt.fs`). A rule that could deny would make the order of
/// the rules mean something.
///
/// `parse` checks the shape of the text and not its meaning. `sandbox-exec` says what an
/// operation is, and which filter fits it, when it reads the profile. It reads a rule as
/// version 3 of the language, which is the version of each profile (`SeatbeltProfile.head`).
type SeatbeltAllow = private SeatbeltAllow of string

module SeatbeltAllow =

    /// The rule as its operator wrote it, without the space around it.
    let text (SeatbeltAllow text) : string = text

    /// One `(allow ...)` form, or why the text is not one.
    ///
    /// Each refusal is a way for one entry to become more than one rule, or to end the
    /// profile early: text that does not open with `(allow `, a `(deny` inside it, a
    /// comment, a control character, a string or a parenthesis that does not close, and
    /// text after the form closes.
    ///
    /// A measurement is the reason for the `(deny` refusal. `sandbox-exec` evaluates a
    /// form inside a filter, and it accepted `(allow file-read* (begin (deny default) ...))`.
    let parse (raw: string) : Result<SeatbeltAllow, string> =
        let text = raw.Trim ()
        let refused (fault: string) : Result<SeatbeltAllow, string> =
            Error (sprintf "the Seatbelt rule '%s' %s" text fault)
        if text = "" then
            Error "a Seatbelt rule is one `(allow ...)` form. This one is empty"
        elif text |> Seq.exists (fun c -> c < ' ' || c = '\127') then
            Error "a Seatbelt rule has a control character in it. Write each rule on one line"
        elif not (text.StartsWith "(allow ") then
            refused "does not start with `(allow `. A profile denies at its head and then allows only"
        else
            // `depth` counts the parentheses that are open. `quoted` is true inside a
            // string, and `escaped` is true for the character after a backslash there.
            let rec scan (index: int) (depth: int) (quoted: bool) (escaped: bool) : Result<SeatbeltAllow, string> =
                if index = text.Length then
                    if quoted then refused "has a string that does not end"
                    else refused "has a parenthesis that does not close"
                else
                    let c = text.[index]
                    if quoted then
                        if escaped then scan (index + 1) depth true false
                        elif c = '\\' then scan (index + 1) depth true true
                        else scan (index + 1) depth (c <> '"') false
                    else
                        match c with
                        | '"' -> scan (index + 1) depth true false
                        | ';' ->
                            refused "has a `;` outside a string. A `;` starts a comment, and a comment hides the end of the rule"
                        | '(' when text.Substring(index).StartsWith "(deny" ->
                            refused "has a `(deny` in it. A rule only allows"
                        | '(' -> scan (index + 1) (depth + 1) false false
                        | ')' when depth > 1 -> scan (index + 1) (depth - 1) false false
                        | ')' when index = text.Length - 1 -> Ok (SeatbeltAllow text)
                        | ')' -> refused "has text after its last parenthesis. One entry is one rule"
                        | _ -> scan (index + 1) depth false false
            scan 0 0 false false

    /// The rule that lets a sandbox dial a listener of this host at `port` on the loopback,
    /// and nothing else. Yession writes it for a door of its own (the credential proxy's), so
    /// no operator writes it. The port is a listener's own, so it is a port.
    let dialLoopback (port: int) : SeatbeltAllow =
        SeatbeltAllow (sprintf "(allow network-outbound (remote ip \"localhost:%d\"))" port)

/// One capability of the Linux kernel, by the name that docker takes: `SETUID`, not
/// `CAP_SETUID`.
///
/// Private, so `parse` is the only way to hold one. `parse` checks the shape of the name
/// and not its meaning. The daemon knows the names of its kernel, and it refuses one that
/// it does not know when it makes the container.
type LinuxCapability = private LinuxCapability of string

module LinuxCapability =

    /// The name as docker takes it.
    let text (LinuxCapability name) : string = name

    /// One name, or why the text is not one.
    ///
    /// `ALL` is refused. A grant names what it gives, and `ALL` gives each capability that a
    /// later kernel adds.
    let parse (raw: string) : Result<LinuxCapability, string> =
        let name = raw.Trim ()
        let allowed (c: char) : bool = (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c = '_'
        if name = "" then
            Error "a capability is a name, like SETUID. This one is empty"
        elif name.StartsWith "CAP_" then
            Error (sprintf "the capability '%s' has the prefix CAP_. Remove the prefix: write %s" name (name.Substring 4))
        elif not (name |> Seq.forall allowed) then
            Error (
                sprintf
                    "the capability '%s' is not a name. A name has upper case letters, digits and '_' only, like SYS_CHROOT"
                    name)
        elif name = "ALL" then
            Error "the capability 'ALL' is refused. Name each capability that the sandbox needs"
        else Ok (LinuxCapability name)

/// The eleven primitives.
type ResourceLeaf =
    | Mount of ResourceMount
    | Socket of path: string
    | Endpoint of host: string
    /// A named volume, mounted into the sandbox at `at`. The SHARING is the point and the
    /// hazard at once: a named volume outlives every sandbox and is the same volume in
    /// every container on this host that holds it, so one session's writes reach the next
    /// session's build. That is exactly the kind of grant only an operator may put on the
    /// table — a warm store on a machine whose sessions all answer to one person — and
    /// never something a repo's file may reach for on its own (`Config.fs` refuses it
    /// there). Only a container backend can hold one; everywhere else it is withheld.
    ///
    /// `mode` is `Read` or `Write` and never `Overlay`: a volume is already the shared
    /// thing, and the decoder refuses an overlay on one. `Read` is how an operator offers
    /// a warm store to a repository that should not write the next session's build.
    | Volume of name: string * at: string * mode: ResourceMountMode
    /// ONE variable. A declared `env` map is normalised to one leaf per entry before it
    /// reaches here, and that is load-bearing rather than tidy: a set of MAPS has no useful
    /// dedup — `{A=1}` and `{A=1,B=2}` are two elements that both grant `A` — and the
    /// conflict rule would need a special case for "same key, two values" instead of falling
    /// out of the one rule every other primitive uses.
    | Variable of name: string * value: VariableValue
    /// Something to put on PATH.
    | Exec of path: string
    /// A credential this session forwards into the sandbox, by name (`github`) — the route
    /// and the per-block loan the session's own source for it provisions, and never its
    /// value. A NAME here because the value is not the operator's to write either: it is
    /// whoever's act a block runs as, resolved each time the sandbox spends it.
    ///
    /// A leaf like any other so a repo selects it the way it selects everything else, under
    /// `uses` (refused where the operator offers none) or `wants` (nothing where it offers
    /// none), and an operator can grant it `always` or declare a sandbox around it.
    ///
    /// ONE route of it, for the reason a declared `env` map is one leaf per variable: two
    /// resources granting `github` by different routes are two grants that add up, where a
    /// leaf carrying a set of routes would be two different leaves on one target — a
    /// conflict, for asks that do not disagree.
    | Connection of name: string * route: ConnectionRoute
    /// One rule of a Seatbelt profile, as the operator wrote it. Only a sandbox that
    /// Seatbelt confines takes it. A host withholds it from every other sandbox.
    ///
    /// The one grant in a backend's own language, and that is deliberate. A Mac's kernel
    /// allows things that a container host has no equal for: a Mach service, the loopback
    /// of the host itself. One name for both would promise the same grant on two hosts
    /// that cannot give the same thing. So the operator writes the rule, and a repository
    /// selects it by name like every other grant.
    ///
    /// ONE rule, for the reason a variable is one leaf: a set of rule lists does not
    /// deduplicate.
    | Seatbelt of SeatbeltAllow
    /// A device of the host, passed into the sandbox at the same path: `/dev/kvm`, so a
    /// repository's tests can boot a VM. Only a container backend passes one through; every
    /// other backend withholds it, because none of them has a place to put it.
    ///
    /// The operator's alone, as a volume is. A device is a door into the host's kernel and
    /// the hardware under it, shared with every sandbox that holds it, and a repository
    /// cannot write a host path in its file. The session's user is not asked
    /// (`ResourceClosure.asksItsUser`): the harm lands on the host, not on them.
    ///
    /// The same path on both sides, so there is no `at`: a tool looks for a device where the
    /// kernel puts it, and a device somewhere else is one nothing finds.
    | Device of path: string
    /// One capability of the Linux kernel, added to a container sandbox. Only a container
    /// backend takes it. Every other backend withholds it, because none of them drops and
    /// adds capabilities.
    ///
    /// The operator's alone, as a device is. A container starts with the capabilities that
    /// the backend chose, and each one more is a decision about the kernel of the host. A
    /// repository cannot write one in its file. The session's user is not asked
    /// (`ResourceClosure.asksItsUser`): the harm lands on the host, not on them.
    ///
    /// ONE name, for the reason a variable is one leaf: a set of name lists does not
    /// deduplicate.
    | Capability of LinuxCapability
    /// A token from the Manager's OIDC issuer that names the sandbox's repository, for one
    /// audience (`sts.amazonaws.com`). The session keeps it in a file and renews it, and
    /// `${identity.token-file}` names that file. A service that trusts the issuer (a cloud's
    /// token service) exchanges it for short credentials, so the sandbox holds no long key.
    ///
    /// The operator's alone, as every leaf is. It asks nobody (`asksItsUser`): the token
    /// speaks for the repository, not for the session's user.
    ///
    /// A sandbox that reads the token file holds at most one, because
    /// `${identity.token-file}` names one file. The session refuses a second when it
    /// provides the file (`WorkSandboxes`).
    | Identity of audience: string

/// One resource as the operator declared it: either a thing, or a name for several things.
[<RequireQualifiedAccess>]
type ResourceDecl =
    /// Primitives declared directly. A LIST, because the things that make one resource work
    /// are usually several — a cache is a mount and an endpoint and the variable that points
    /// a tool at it — and splitting those into three names an operator then has to compose
    /// would be three names for one idea, none of which means anything alone.
    ///
    /// Composition is for combining resources that DO mean something alone.
    | Leaf of leaves: ResourceLeaf list
    | Composition of ResourceName list

/// What two leaves can collide ON. Same target, different leaf, is not a resource.
type ResourceTarget =
    | MountTarget of at: string
    | SocketTarget of path: string
    | EndpointTarget of host: string
    | VariableTarget of name: string
    | ExecTarget of path: string
    | ConnectionTarget of name: string * route: ConnectionRoute
    /// A rule occupies itself. A profile is the union of its allows, so two rules that
    /// differ never collide.
    | RuleTarget of SeatbeltAllow
    | DeviceTarget of path: string
    /// A capability occupies itself. A container holds the union of its capabilities, so
    /// two names that differ never collide.
    | CapabilityTarget of LinuxCapability
    /// An audience occupies itself. Two that differ never collide here, and the session
    /// refuses a sandbox that reads a token file and holds both.
    | IdentityTarget of audience: string

module ResourceLeaf =

    /// What this leaf occupies. Two leaves conflict exactly when they share one of these and
    /// are not equal — which is the whole rule, for every primitive, with no per-kind
    /// special case.
    let target (leaf: ResourceLeaf) : ResourceTarget =
        match leaf with
        | Mount mount -> MountTarget mount.At
        | Socket path -> SocketTarget path
        | Endpoint host -> EndpointTarget host
        | Variable (name, _) -> VariableTarget name
        | Exec path -> ExecTarget path
        | Connection (name, route) -> ConnectionTarget (name, route)
        | Seatbelt rule -> RuleTarget rule
        | Device path -> DeviceTarget path
        | Capability name -> CapabilityTarget name
        | Identity audience -> IdentityTarget audience
        // A volume occupies the same axis a mount does — a container path — so a volume
        // and a mount at one target collide like two mounts would.
        | Volume (_, at, _) -> MountTarget at

    /// A variable's value is the one part of a grant that is arbitrary text, so it is the
    /// one part that can carry whatever a reader is splitting a list of grants on. Quoted
    /// exactly when it would otherwise be ambiguous, so the ordinary `env:CI=1` stays bare
    /// and only the line that needs the ceremony pays for it.
    let private quotedValue (value: string) : string =
        let awkward c = System.Char.IsWhiteSpace c || c = '"' || c = '\\' || c = ';'
        if value |> Seq.exists awkward then
            "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
        else value

    /// One grant, in the notation. Every leaf is `kind:rest`, and the kind is the first
    /// thing a reader — or a model — matches on, before it knows anything else about the
    /// line.
    ///
    /// It was a sentence, and the sentence was doing two jobs at once: naming this grant,
    /// and explaining what its kind means, on every line, forever. What a kind MEANS is said
    /// once, in the legend beside the surface (`GrantNotation`), which is also where the
    /// words only ever true of ONE kind now live — a volume's sharing is what a person
    /// weighs, and it is a fact about volumes rather than about this volume. What a line has
    /// to carry is which grant this is, and a list of forty of them is read down its kinds.
    ///
    /// `path:` covers a file and a directory alike, deliberately. Telling them apart needs a
    /// stat, this module has no IO by rule, and a cache directory a tool has yet to create is
    /// an ordinary grant — while the kernel does not make the distinction either. Two
    /// prefixes would be a claim about the filesystem that nothing here can back.
    let describe (leaf: ResourceLeaf) : string =
        // The mode is written even when it is the operator's default, because a reader
        // works out what a grant allows from the line rather than from what is missing
        // off the end of it.
        let mode (mode: ResourceMountMode) =
            match mode with
            | ResourceMountMode.Read -> "ro"
            | ResourceMountMode.Write -> "rw"
            | ResourceMountMode.Overlay -> "ovl"
        match leaf with
        | Mount mount ->
            if mount.At = mount.From then sprintf "path:%s:%s" mount.From (mode mount.Mode)
            else sprintf "path:%s>%s:%s" mount.From mount.At (mode mount.Mode)
        | Socket path -> sprintf "sock:%s" path
        | Endpoint host -> sprintf "net:%s" host
        | Variable (name, value) -> sprintf "env:%s=%s" name (quotedValue (VariableValue.render value))
        | Exec path -> sprintf "exec:%s" path
        | Volume (name, at, access) -> sprintf "vol:%s>%s:%s" name at (mode access)
        | Connection (name, route) -> sprintf "conn:%s/%s" name (ConnectionRoute.name route)
        // The text of the rule, with no quotes around it. A rule opens with a
        // parenthesis, and the parenthesis that closes it says where the grant ends.
        | Seatbelt rule -> sprintf "sb:%s" (SeatbeltAllow.text rule)
        | Device path -> sprintf "dev:%s" path
        | Capability name -> sprintf "cap:%s" (LinuxCapability.text name)
        | Identity audience -> sprintf "id:%s" audience

    /// Every colliding pair in a set of leaves.
    ///
    /// REPORTS, and never refuses. The sentence belongs to whoever knows whose mistake it
    /// was — an operator writing one resource, or a repo selecting two — and that is why
    /// this returns pairs instead of a `Result`.
    let conflicts (leaves: Set<ResourceLeaf>) : (ResourceLeaf * ResourceLeaf) list =
        leaves
        |> Set.toList
        |> List.groupBy target
        |> List.collect (fun (_, sharing) ->
            match sharing with
            | [] | [ _ ] -> []
            // Sorted by `Set.toList` already, so the pair is the same on both runtimes and
            // the sentence built from it does not depend on iteration order.
            | first :: rest -> rest |> List.map (fun other -> first, other))

/// What a selection resolves to: the leaves it grants, and the names it reached on the way.
///
/// A SET of leaves, so a grant reached through two names is one grant, shown once. Nothing
/// rides beside a leaf, because nothing about a grant depends on the name it was reached
/// through: even whether it asks anybody is a fact about its kind (`asksItsUser`).
type ResourceClosure =
    private
        { Grants : Set<ResourceLeaf>
          Reached : Set<ResourceName> }

module ResourceClosure =

    let empty : ResourceClosure = { Grants = Set.empty; Reached = Set.empty }

    let leaves (closure: ResourceClosure) : Set<ResourceLeaf> = closure.Grants

    let names (closure: ResourceClosure) : Set<ResourceName> = closure.Reached

    /// The join: leaves union, names union. The ONLY combiner in this module.
    let union (left: ResourceClosure) (right: ResourceClosure) : ResourceClosure =
        { Grants = Set.union left.Grants right.Grants
          Reached = Set.union left.Reached right.Reached }

    let internal single (name: ResourceName) (leaves: ResourceLeaf list) : ResourceClosure =
        { Grants = Set.ofList leaves; Reached = Set.singleton name }

    /// Whether a grant of this kind asks (`asksItsUser`). A match over every kind rather than
    /// a test for one, so a new primitive does not compile until somebody has said whose
    /// decision it is.
    let private asks (leaf: ResourceLeaf) : bool =
        match leaf with
        | Connection _ -> true
        | Volume _
        | Socket _
        | Mount _
        | Endpoint _
        | Variable _
        | Exec _
        | Seatbelt _
        | Device _
        | Capability _
        | Identity _ -> false

    /// Whether this selection waits for a person to approve it: exactly when it holds a
    /// connection.
    ///
    /// A connection is spent as the session's user, whoever each command runs for, so it is
    /// theirs to approve. Everything else a profile grants is the OPERATOR's, decided by
    /// granting it or not. A volume and a socket reach past the sandbox (a volume is shared
    /// with every session on the host, a socket is a door into a host process), but the harm
    /// lands on other sessions, not on the person who would be asked, who does not own them
    /// and will say yes (security review, finding 9c). So the operator decides them in the
    /// profile, a volume with its mode (`OperatorProfile`), and the session's user is not
    /// asked (invariant 25).
    ///
    /// Read off the leaves' kinds and nothing else, so no name a connection is reached
    /// through can quiet it, and no declaration can make anything else ask.
    let asksItsUser (closure: ResourceClosure) : bool = closure.Grants |> Set.exists asks

    /// One grant as a person is shown it: its notation (`ResourceLeaf.describe`), opened by
    /// `!` when it is a grant that asks (`asksItsUser`).
    ///
    /// One function for both renderers, the selection's own words below and what a host
    /// makes of them (`RealisedClosure.describeOn`), because a surface that renders a leaf
    /// without the mark is a surface that under-states. The mark belongs to the leaf, not to
    /// the sentence around it.
    ///
    /// A PREFIX. A grant can be followed by what this host made of it (`~>`, below), and a
    /// mark at the end of that would land on the host's answer rather than on the grant it
    /// is about. It also sorts: `!` precedes every character a grant can start with, so any
    /// list of these opens with the grants somebody has to decide about.
    let mark (leaf: ResourceLeaf) : string =
        let line = ResourceLeaf.describe leaf
        if asks leaf then "!" + line else line

    /// What a selection NAMES, one line per leaf, each as `mark` writes it.
    ///
    /// Here rather than in a view, because "a leaf that materialises is a leaf that was
    /// shown" is the invariant this module exists for, and a view cannot be reached by the
    /// cheap tier. Sorted, so two runs of one closure read identically.
    ///
    /// The naming is the whole of what this says. A host is the third author of a grant and
    /// the only one that can WIDEN it, so a person consenting reads
    /// `RealisedClosure.describeOn` instead — this is the right answer for an operator
    /// reading their own vocabulary and the wrong one to consent against.
    let describe (closure: ResourceClosure) : string list =
        closure.Grants |> Set.toList |> List.map mark |> List.sort

/// A distinction a host is able to MAKE about a grant.
///
/// Not a list of platform quirks, which is what a per-backend special case would become. A
/// grant is scoped by some property — which socket, which host, which layering — and a
/// backend either can express that property or cannot. When it cannot, it does not refuse the
/// grant: it gives the coarsest thing it has, and the difference is what somebody has to be
/// told.
///
/// Measured, and the reason this exists: srt scopes a unix socket by path on macOS
/// (`network-outbound` on the path) and cannot on Linux, where the filter is seccomp-bpf and
/// cannot read a socket path out of user-space memory. So one `Socket` leaf is a grant on one
/// host and, on the other, either every socket or none. Nothing said so.
[<RequireQualifiedAccess>]
type HostDistinction =
    /// Which unix socket, rather than merely whether any.
    | SocketsByPath
    /// Which host may be reached, rather than merely whether anything may.
    | EgressByHost
    /// A writable layer over a read-only source, rather than one or the other.
    | OverlayMounts
    /// A named volume as a thing the backend HAS, not a bound it enforces. The one
    /// distinction on this list that is a provision rather than a confinement — which is
    /// why the unconfining host backend, whose "everything is allowed" answers every
    /// confinement question, still does not claim it: allowing everything does not
    /// conjure a volume.
    | NamedVolumes
    /// A rule in Seatbelt's own language, which a sandbox holds as the operator wrote it.
    /// A backend that writes no Seatbelt profile has no place to put one.
    | SeatbeltRules
    /// A device of the host passed into the sandbox. A provision, as `NamedVolumes` is:
    /// the host backend allows everything and still has no device node to give a sandbox
    /// that the host does not already show it.
    | Devices
    /// A capability of the Linux kernel added to the sandbox. A provision, as `Devices` is:
    /// only a backend that makes a container has a set of capabilities to add to.
    | KernelCapabilities

/// What this host can express. The THIRD author of a grant, after the operator who named it
/// and the repo that selected it, and the only one that is not a person.
///
/// Private for the reason `ResourceProfile` is: a caller that could build one could claim a
/// distinction the backend underneath does not have, and the whole point is that this is the
/// backend's own statement about itself.
type HostLimits = private HostLimits of Set<HostDistinction>

module HostLimits =

    /// A host that can express everything. What the algebra's properties compare against.
    /// NOT what the unconfining host backend claims any more: allowing everything answers
    /// every confinement distinction, but `NamedVolumes` is a provision, and the host
    /// backend has no volumes to provide — its limits are named in `Sandboxes.limitsFor`.
    let unlimited : HostLimits =
        HostLimits (
            Set.ofList
                [ HostDistinction.SocketsByPath
                  HostDistinction.EgressByHost
                  HostDistinction.OverlayMounts
                  HostDistinction.NamedVolumes
                  HostDistinction.SeatbeltRules
                  HostDistinction.Devices
                  HostDistinction.KernelCapabilities ])

    let of' (distinctions: HostDistinction list) : HostLimits = HostLimits (Set.ofList distinctions)

    let can (distinction: HostDistinction) (HostLimits distinctions) : bool =
        Set.contains distinction distinctions

/// What a host actually does with a leaf it was asked for.
///
/// Three outcomes and no fourth, because there are only three things a host can do with a
/// grant it cannot express exactly: give it, give something wider, or give nothing.
[<RequireQualifiedAccess>]
type LeafRealisation =
    /// The host can express this exactly.
    | AsAsked
    /// The host cannot scope it this finely, so the sandbox holds something WIDER than the
    /// resource named. A widening, and the direction that matters most: nobody is stopped,
    /// and what they hold is more than what they were shown.
    | Coarsened of got: string
    /// The host cannot provide it at all. Narrower than asked, so nothing is over-granted —
    /// but a tool that needed it will fail, and whoever reads this is the one who can say
    /// whether that is fatal.
    | Withheld of because: string

/// What one host makes of a set of leaves: what is actually held, and every place that
/// differs from what was asked.
///
/// LEAVES and not a closure, which applying this is what settled. The copy of the closure
/// that used to live here was a second answer to "what was asked for" that nothing kept equal
/// to the first, and a policy builder has only leaves in hand anyway.
type RealisedClosure =
    private { Outcomes : Map<ResourceLeaf, LeafRealisation> }

module RealisedClosure =

    /// What scopes a leaf, and what a host that cannot make that distinction gives instead.
    ///
    /// ONE table, returning both halves together, because they are two halves of one fact and
    /// a version of this with two tables had a hole in exactly the shape this layer exists to
    /// remove: a leaf could name a distinction in one and be missing from the other, and the
    /// answer was silently `AsAsked` — an exact grant claimed on a host that cannot express
    /// it. The regression that should have caught it stayed green, because there was nothing
    /// to be red about. Paired, that state has no representation.
    ///
    /// `None` is a leaf that needs no distinction: a path to read, a variable, a binary on
    /// PATH are the same grant on every backend, and this is the whole platform knowledge in
    /// the module.
    ///
    /// What a coarsening SAYS is what the sandbox ends up holding, in the same notation the
    /// grant was written in and widened by `*` — `sock:*` is what a person weighs, and
    /// "seccomp-bpf cannot read a path out of user-space memory" is not. A withholding says
    /// a reason instead, because there is no grant left to name.
    let private scoping (leaf: ResourceLeaf) : (HostDistinction * LeafRealisation) option =
        match leaf with
        | Socket _ ->
            Some (HostDistinction.SocketsByPath, LeafRealisation.Coarsened "sock:*")
        | Endpoint _ ->
            Some (HostDistinction.EgressByHost, LeafRealisation.Coarsened "net:*")
        | Mount mount ->
            match mount.Mode with
            | ResourceMountMode.Overlay ->
                Some (
                    HostDistinction.OverlayMounts,
                    LeafRealisation.Withheld
                        "no backend on this host has a union mount. Declare it read or write. Do not let it silently become one of them")
            | ResourceMountMode.Read
            | ResourceMountMode.Write -> None
        | Volume _ ->
            Some (
                HostDistinction.NamedVolumes,
                LeafRealisation.Withheld
                    "only a container backend has named volumes. Grant this where the sandbox is a container, not here")
        | Seatbelt _ ->
            Some (
                HostDistinction.SeatbeltRules,
                LeafRealisation.Withheld
                    "only the seatbelt backend takes a Seatbelt rule. Grant this where Seatbelt confines the sandbox, not here")
        | Device _ ->
            Some (
                HostDistinction.Devices,
                LeafRealisation.Withheld
                    "only a container backend passes a device through. Grant this where the sandbox is a container, not here")
        | Capability _ ->
            Some (
                HostDistinction.KernelCapabilities,
                LeafRealisation.Withheld
                    "only a container backend adds a capability. Grant this where the sandbox is a container, not here")
        | Variable _
        | Exec _
        // Whether this backend can be reached by the connection's route is the credential
        // source's to say when it provisions, in words (`Unforwardable`), not a distinction
        // of the host's confinement.
        | Connection _ -> None
        // Whether this backend can hold the token file is the identity provider's to say
        // when it provisions, in words, as the credential proxy says for `${proxy.ca-file}`.
        | Identity _ -> None

    /// Put a selection through a host. The third narrowing, after the operator's vocabulary
    /// and the repo's selection — except that it is the one narrowing that can also WIDEN,
    /// which is exactly why it has to be said out loud rather than folded into the closure.
    let of' (limits: HostLimits) (asked: Set<ResourceLeaf>) : RealisedClosure =
        { Outcomes =
            asked
            |> Set.toList
            |> List.map (fun leaf ->
                match scoping leaf with
                | None -> leaf, LeafRealisation.AsAsked
                | Some (distinction, _) when HostLimits.can distinction limits -> leaf, LeafRealisation.AsAsked
                | Some (_, otherwise) -> leaf, otherwise)
            |> Map.ofList }

    /// The leaves this host will actually put in a policy: everything it did not withhold.
    ///
    /// A coarsened leaf is still HERE, because the sandbox does still get it — wider than
    /// asked, and a materialiser that dropped it would give the sandbox less than the person
    /// approved rather than more.
    let held (realised: RealisedClosure) : Set<ResourceLeaf> =
        realised.Outcomes
        |> Map.toList
        |> List.filter (fun (_, outcome) ->
            match outcome with
            | LeafRealisation.Withheld _ -> false
            | LeafRealisation.AsAsked
            | LeafRealisation.Coarsened _ -> true)
        |> List.map fst
        |> Set.ofList

    /// Every leaf whose grant is not what was asked for, with what happened to it. Empty when
    /// this host can express the whole selection, which is the case worth having: a session on
    /// a host that can do everything says nothing, rather than saying "no degradations".
    let differences (realised: RealisedClosure) : (ResourceLeaf * LeafRealisation) list =
        realised.Outcomes
        |> Map.toList
        |> List.filter (fun (_, outcome) -> outcome <> LeafRealisation.AsAsked)
        |> List.sortBy (fun (leaf, _) -> ResourceLeaf.describe leaf)

    /// One line for one leaf, saying what the sandbox ACTUALLY ends up holding.
    ///
    /// Private, and the two surfaces below are the whole reason: the differences alone and
    /// the whole selection are two questions, and a coarsened socket that read one way in a
    /// consent prompt and another in the timeline would be two answers to the one that
    /// matters.
    /// Takes the leaf ALREADY described, so that a mark put on the grant stays on the grant
    /// (`ResourceClosure.mark`), never stranded past what the host had to say.
    ///
    /// ONE operator for both outcomes, reading "so the sandbox gets": what follows it is
    /// either the wider grant, or `nothing` and why. Two operators would be two things to
    /// learn for one question — what does this host actually give — and the answer to it is
    /// always whatever is to the right of the arrow.
    let private line (described: string) (outcome: LeafRealisation) : string =
        match outcome with
        | LeafRealisation.AsAsked -> described
        | LeafRealisation.Coarsened got -> sprintf "%s ~> %s" described got
        | LeafRealisation.Withheld because -> sprintf "%s ~> nothing: %s" described because

    /// One difference, said. Public because a policy carries its differences as pairs — the
    /// backend has to act on them, not read them — and whoever reports one is holding the
    /// pair rather than the closure it came out of.
    let describeDifference (leaf: ResourceLeaf, outcome: LeafRealisation) : string =
        line (ResourceLeaf.describe leaf) outcome

    /// One line per difference, for a person. The same rendering wherever it is shown, for the
    /// reason `ResourceClosure.describe` is here rather than in a view.
    let describeDifferences (realised: RealisedClosure) : string list =
        differences realised |> List.map describeDifference

    /// What a human approves, one line per leaf, as THIS host will actually grant it.
    ///
    /// `ResourceClosure.describe` renders what the selection NAMED, which is what the
    /// operator wrote and the repo picked. Consent is a different question, because the host
    /// is a third author and the only one that can widen: a person shown `sock:/run/docker.sock`
    /// on a host that cannot scope one has consented to a scope that does not exist there,
    /// and the sandbox holds every socket. So the lines a person says yes to
    /// are these, and what they bind to changes when the host does.
    ///
    /// Each grant is named as the selection's own lines name it (`ResourceClosure.mark`),
    /// mark included, and then followed by whatever this host made of it.
    let describeOn (limits: HostLimits) (closure: ResourceClosure) : string list =
        (of' limits (ResourceClosure.leaves closure)).Outcomes
        |> Map.toList
        |> List.map (fun (leaf, outcome) -> line (ResourceClosure.mark leaf) outcome)
        |> List.sort

/// The legend for the notation the three renderers above write: what a kind is, said once,
/// wherever grants are shown.
///
/// A token can be short because the words a sentence used to spend on its kind are HERE
/// instead — including the ones that were only ever true of one kind and were being paid for
/// on every line of every other. The volume is what decides it: "persistent, and shared with
/// every sandbox on this host that holds it" is exactly what somebody weighing that grant
/// needs, and it is a fact about volumes, so it belongs beside the list and not inside the
/// forty lines that are not volumes.
///
/// Exhaustive by construction: an entry is a `match` on a leaf of that kind, so a seventh
/// primitive does not compile until somebody has written what its token means (warnings are
/// errors, repo-wide). A legend a kind can go quietly missing from is a decoder ring with a
/// hole in it — and the hole would be in the surface a person consents on.
module GrantNotation =

    /// One kind's shape and meaning. `[..]` is optional, `A|B` is a choice, and the capitals
    /// are what the operator wrote.
    let private kind (leaf: ResourceLeaf) : string * string =
        match leaf with
        | Mount _ ->
            "path:PATH[>AT]:ro|rw|ovl",
            "a file or directory. ro is read-only. rw is writable. ovl is writable over a \
             read-only copy. >AT is the place the sandbox sees it"
        | Socket _ -> "sock:PATH", "a unix socket"
        | Endpoint _ -> "net:HOST", "that host may be reached over the network"
        | Volume _ ->
            "vol:NAME>AT:ro|rw",
            "a named volume at AT. It persists. It is shared with every sandbox on this \
             host that holds it. ro is read-only. rw is writable"
        | Variable _ ->
            "env:NAME=VALUE",
            "an environment variable, its value quoted where it carries anything that could \
             read as the end of the grant"
        | Exec _ -> "exec:PATH", "an executable, on PATH"
        | Connection _ ->
            "conn:NAME/ROUTE",
            "a connection this session forwards by one route. git goes through the gateway. \
             api goes through the credential proxy. It is spent as whoever each command runs \
             for. It is never spent as its credential"
        | Seatbelt _ ->
            "sb:RULE",
            "a rule of a Seatbelt profile, as the operator wrote it. Only a sandbox that \
             Seatbelt confines holds it"
        | Device _ ->
            "dev:PATH",
            "a device of the host, at the same path in the sandbox. It reaches the host's \
             kernel, and every sandbox that holds it shares it. Only a container holds it"
        | Capability _ ->
            "cap:NAME",
            "a capability of the Linux kernel, added to the sandbox. Root in the sandbox can \
             then do what the name allows. Only a container holds it"
        | Identity _ ->
            "id:AUDIENCE",
            "a token from the Manager that names this sandbox's repository, for one service. \
             The service exchanges it for short credentials. Each command in the sandbox can \
             read it"

    /// One leaf per kind. What makes `kind` a total match over the vocabulary rather than a
    /// list somebody keeps in step with it.
    let private kinds : ResourceLeaf list =
        [ Mount { From = "/nix"; At = "/nix"; Mode = ResourceMountMode.Read }
          Socket "/run/docker.sock"
          Endpoint "registry.npmjs.org"
          Volume ("yession-nix", "/nix", ResourceMountMode.Write)
          Variable ("CI", VariableValue.Text "1")
          Exec "/usr/bin/git"
          Connection ("github", ConnectionRoute.Git)
          Seatbelt (SeatbeltAllow "(allow mach-lookup (global-name \"com.apple.sysmond\"))")
          Device "/dev/kvm"
          Capability (LinuxCapability "SYS_CHROOT")
          Identity "sts.amazonaws.com" ]

    /// Whether a written grant is of this kind, by the token the RENDERER emits for it —
    /// everything up to its first colon, read off `describe` rather than off the shape
    /// beside it. Derived, so the legend cannot come to promise a token nothing writes.
    ///
    /// The leading `!` comes off first: a marked grant is still a grant of its kind, and an
    /// entry that stopped applying to a marked line would be missing from exactly the line
    /// somebody is deciding about.
    let private writes (line: string) (leaf: ResourceLeaf) : bool =
        let written = ResourceLeaf.describe leaf
        let token = written.Substring (0, written.IndexOf ':' + 1)
        (line.TrimStart '!').StartsWith token

    /// The two marks, which are not kinds: one is who decides a grant, the other what this
    /// host made of it. Last, because that is the order a line is read in.
    let private marks : ((string -> bool) * (string * string)) list =
        [ (fun (line: string) -> line.StartsWith "!"),
          ("!GRANT",
           "spent as whoever each command runs for, which only a connection is. A repository \
            that asks for it waits for a person to approve it. The operator decides every \
            other grant")
          (fun (line: string) -> line.Contains " ~> "),
          ("GRANT ~> OTHER",
           "this host cannot scope GRANT. The sandbox gets OTHER instead. * is any grant of \
            that kind. \"~> nothing\" means not granted here. The reason follows it") ]

    /// Every entry, in reading order, beside the question "does this line use it".
    let private entries : ((string -> bool) * (string * string)) list =
        (kinds |> List.map (fun leaf -> (fun line -> writes line leaf), kind leaf)) @ marks

    /// The whole vocabulary. What a surface shows beside a list somebody may come back to —
    /// the operator's own resources, where the question is what this host can offer at all.
    let legend : (string * string) list = entries |> List.map snd

    /// The entries these particular lines need, and no others.
    ///
    /// What a consent prompt shows, and the difference from `legend` is the difference
    /// between the two surfaces: a settings panel is a reference, and a prompt is a decision
    /// about the four lines above the button. Eight entries over a socket and a path is a
    /// wall of text somebody scrolls past to reach the button, which is how a legend stops
    /// being read at the one place it was worth having.
    let legendFor (lines: string list) : (string * string) list =
        entries
        |> List.filter (fun (applies, _) -> lines |> List.exists applies)
        |> List.map snd

/// An operator's whole vocabulary, AFTER validation.
///
/// Private, so `load` is the only way to hold one. A caller that could build the map itself
/// would be a caller that could skip the cycle, dangling-name and self-conflict checks — and
/// an invariant that holds only because everybody remembered to call something first is a
/// convention, not an invariant.
type ResourceProfile =
    private ResourceProfile of Map<ResourceName, ResourceDecl>

module ResourceProfile =

    let private render (name: ResourceName) = ResourceName.value name

    let private listed (names: ResourceName seq) =
        names |> Seq.map render |> Seq.toList |> List.sort |> String.concat ", "

    /// A sentence about two leaves that cannot both hold, in the words of whichever author
    /// can fix it.
    let private conflictSentence (whose: string) (left: ResourceLeaf) (right: ResourceLeaf) =
        match left, right with
        | Mount a, Mount b when a.At = b.At ->
            sprintf
                "%s mounts %s two ways at once (%s and %s). One target has one mode"
                whose
                a.At
                (ResourceLeaf.describe (Mount a))
                (ResourceLeaf.describe (Mount b))
        | Variable (name, a), Variable (_, b) ->
            sprintf
                "%s sets %s to '%s' and to '%s' at once. A variable has one value"
                whose
                name
                (VariableValue.render a)
                (VariableValue.render b)
        | a, b -> sprintf "%s asks for %s and %s at once. They cannot both hold" whose (ResourceLeaf.describe a) (ResourceLeaf.describe b)

    /// Depth-first walk yielding either every name reachable from `start`, or the path of a
    /// cycle. The path, not the fact: "there is a cycle" is a refusal nobody can act on by
    /// reading it.
    let private walk (declarations: Map<ResourceName, ResourceDecl>) (start: ResourceName) : Result<ResourceName list, string> =
        let rec go (path: ResourceName list) (seen: Set<ResourceName>) (name: ResourceName) =
            if List.contains name path then
                let cycle = (path |> List.rev |> List.skipWhile (fun step -> step <> name)) @ [ name ]
                Error (
                    sprintf
                        "the resource '%s' contains itself: %s. A resource may not compose a resource that composes it"
                        (render name)
                        (cycle |> List.map render |> String.concat " -> "))
            elif Set.contains name seen then Ok seen
            else
                match Map.tryFind name declarations with
                | None ->
                    Error (
                        sprintf
                            "the resource '%s' composes '%s'. This profile does not declare it. A composition may only name resources declared beside it (declared: %s)"
                            (path |> List.tryHead |> Option.map render |> Option.defaultValue (render name))
                            (render name)
                            (listed (declarations |> Map.toList |> List.map fst)))
                | Some (ResourceDecl.Leaf _) -> Ok (Set.add name seen)
                | Some (ResourceDecl.Composition children) ->
                    children
                    |> List.fold
                        (fun acc child -> acc |> Result.bind (fun seen -> go (name :: path) seen child))
                        (Ok seen)
                    |> Result.map (Set.add name)
        go [] Set.empty start |> Result.map Set.toList

    /// The closure of one name, on a profile already known to be acyclic and closed.
    let rec private closureOf (declarations: Map<ResourceName, ResourceDecl>) (name: ResourceName) : ResourceClosure =
        match Map.tryFind name declarations with
        // Unreachable after `load`: every name was walked, so a missing one would already
        // have been refused. Total rather than an exception, because a partial function here
        // is a crash in a fold every client runs.
        | None -> ResourceClosure.empty
        | Some (ResourceDecl.Leaf leaves) -> ResourceClosure.single name leaves
        | Some (ResourceDecl.Composition children) ->
            children
            |> List.fold
                (fun acc child -> ResourceClosure.union acc (closureOf declarations child))
                { ResourceClosure.empty with Reached = Set.singleton name }

    /// Validate a vocabulary.
    ///
    /// Three refusals, and each is a mistake the operator can fix while they are standing in
    /// the file that has it: a name declared twice, a composition naming something nobody
    /// declared, and a resource that contains itself. Then a fourth — a resource whose OWN
    /// closure holds two grants that cannot both hold, which is the operator contradicting
    /// themselves and must go red when their file is read rather than months later when some
    /// repo first selects it.
    ///
    /// What is deliberately NOT refused here: two resources that each load and cannot be
    /// selected together. An operator may declare `nix-ro` and `nix-rw` as alternatives, and
    /// a vocabulary that could not hold both would be a vocabulary that cannot express a
    /// choice. That conflict is a REPO's, and it appears in `resolve`.
    ///
    /// And a fifth: a resource lending a connection's token (`${github.token}`) that does not
    /// itself forward that connection by `api`. The token is lent through the credential
    /// proxy, so a sandbox holding the variable and not the route would find nothing there on
    /// every command — and whatever selects the resource holds at least its own closure, so
    /// the resource is where that is decided.
    let load (declarations: (ResourceName * ResourceDecl) list) : Result<ResourceProfile, string> =
        let duplicates =
            declarations
            |> List.countBy fst
            |> List.filter (fun (_, n) -> n > 1)
            |> List.map fst
        if not (List.isEmpty duplicates) then
            Error (sprintf "these resources are declared twice: %s. A name has one meaning in a profile" (listed duplicates))
        else

        let byName = Map.ofList declarations
        let walked =
            declarations
            |> List.fold
                (fun acc (name, _) -> acc |> Result.bind (fun () -> walk byName name |> Result.map ignore))
                (Ok ())

        walked
        |> Result.bind (fun () ->
            declarations
            |> List.fold
                (fun acc (name, _) ->
                    acc
                    |> Result.bind (fun () ->
                        let leaves = ResourceClosure.leaves (closureOf byName name)
                        match ResourceLeaf.conflicts leaves with
                        | (left, right) :: _ ->
                            Error (conflictSentence (sprintf "the resource '%s'" (render name)) left right)
                        | [] ->
                            let unlent =
                                leaves
                                |> Set.toList
                                |> List.choose (function
                                    | Variable (variable, VariableValue.Token connection) when
                                        not (Set.contains (Connection (connection, ConnectionRoute.Api)) leaves)
                                        ->
                                        Some (variable, connection)
                                    | _ -> None)
                            match unlent with
                            | [] -> Ok ()
                            | (variable, connection) :: _ ->
                                Error (
                                    sprintf
                                        "the resource '%s' lends %s '${%s.token}' but does not forward %s by api. A token is lent through the api route. Grant `connection: { %s: [ api ] }` beside it"
                                        (render name)
                                        variable
                                        connection
                                        connection
                                        connection
                                )))
                (Ok ()))
        |> Result.map (fun () -> ResourceProfile byName)

    let empty : ResourceProfile = ResourceProfile Map.empty

    let declared (ResourceProfile declarations) : Set<ResourceName> =
        declarations |> Map.toList |> List.map fst |> Set.ofList

    /// Every leaf this vocabulary can grant — the bound every selection is under, by
    /// construction rather than by comparison.
    ///
    /// A leaf SET and deliberately not a closure: the whole vocabulary may hold alternatives
    /// that cannot be materialised together, so it is a ceiling that is not itself a policy
    /// and is never realised.
    let ceiling (ResourceProfile declarations as profile) : Set<ResourceLeaf> =
        declared profile
        |> Set.toList
        |> List.map (fun name -> ResourceClosure.leaves (closureOf declarations name))
        |> List.fold Set.union Set.empty

    /// What a sandbox's two-posture selection comes to on THIS profile: everything it
    /// USES — a name missing from the profile refuses in `resolve`, and that refusal is
    /// the ceiling — plus whatever it WANTS that the profile declares. A want is an
    /// optimisation by declaration: selected where offered, silently absent where not,
    /// which is what lets a repo name a warm cache without breaking on every host that
    /// offers none. Written HERE because two callers resolve selections (the policy and
    /// the approval prompt), and a filter they each wrote is a filter that drifts.
    let selected (ResourceProfile declarations) (uses: ResourceName list) (wants: ResourceName list) : ResourceName list =
        uses @ (wants |> List.filter (fun name -> Map.containsKey name declarations))
        |> List.distinct

    /// A repo's selection, flattened.
    ///
    /// Total after `load` but for the two things load could not see: a name the repo
    /// invented, and a pair of names that each hold and cannot hold together.
    let resolve (ResourceProfile declarations) (selection: ResourceName list) : Result<ResourceClosure, string> =
        let unknown = selection |> List.filter (fun name -> not (Map.containsKey name declarations))
        match unknown with
        | missing :: _ ->
            Error (
                sprintf
                    "this asks for the resource '%s'. This session's operator does not declare it. The resources are: %s"
                    (render missing)
                    (listed (declarations |> Map.toList |> List.map fst)))
        | [] ->
            let closure =
                selection
                |> List.fold (fun acc name -> ResourceClosure.union acc (closureOf declarations name)) ResourceClosure.empty
            match ResourceLeaf.conflicts (ResourceClosure.leaves closure) with
            | [] -> Ok closure
            | (left, right) :: _ -> Error (conflictSentence "this selection" left right)

    /// The whole of one sandbox's grant: what this host ALWAYS grants, plus what the sandbox
    /// selected — resolved as ONE closure, so a conflict between any two of them refuses
    /// exactly as it always has. Beside the leaves comes the subset held through `wants:`
    /// ALONE, which the policy may drop where the HOST cannot realise it: a want's promise
    /// is "warm where the host makes it so and silently absent where not", `selected`
    /// honours the first half of "not" (a name nobody declared selects nothing), and this
    /// set is what lets the realisation honour the second (a declared name this host
    /// cannot express). A leaf also reachable through `uses:` or always granted is not in
    /// the set — something NEEDS it, so withholding it still refuses.
    ///
    /// Written HERE rather than at the composition root because it computes: two resolves
    /// and a set difference are exactly the arithmetic a root cannot have tested cheaply.
    let grants
        (profile: ResourceProfile)
        (always: ResourceLeaf list)
        (uses: ResourceName list)
        (wants: ResourceName list)
        : Result<ResourceLeaf list * Set<ResourceLeaf>, string> =
        match selected profile uses wants with
        | [] -> Ok (always, Set.empty)
        | selection ->
            match resolve profile selection with
            | Error e -> Error e
            | Ok closure ->
                let all = (ResourceClosure.leaves closure |> Set.toList) @ always |> List.distinct
                match resolve profile (List.distinct uses) with
                | Error e -> Error e
                | Ok required ->
                    let held = Set.union (ResourceClosure.leaves required) (Set.ofList always)
                    Ok (all, Set.difference (Set.ofList all) held)

/// What a grant forwards: the `Connection` leaves in it, split the way the grant is. A
/// connection something NEEDS (under `uses`, or granted `always`) is forwarded or the
/// sandbox refuses; one held through `wants` alone is forwarded where it can be and left
/// out where the backend cannot be reached by its route — a want's promise, applied to the
/// one kind of leaf whose realisation is the credential source's to decide rather than the
/// host's confinement.
[<RequireQualifiedAccess>]
type ForwardedConnections =
    { Needed : (string * ConnectionRoute) list
      Wanted : (string * ConnectionRoute) list }

module ForwardedConnections =

    let none : ForwardedConnections = { Needed = []; Wanted = [] }

    /// Out of `ResourceProfile.grants`' answer.
    let ofGrant (leaves: ResourceLeaf list, wantedOnly: Set<ResourceLeaf>) : ForwardedConnections =
        let named (leaf: ResourceLeaf) =
            match leaf with
            | Connection (name, route) -> Some (name, route)
            | _ -> None
        { Needed = leaves |> List.filter (fun leaf -> not (Set.contains leaf wantedOnly)) |> List.choose named
          Wanted = wantedOnly |> Set.toList |> List.choose named }
