namespace Yession.Domain.Access

open System
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Tools

// ---------------------------------------------------------------------------------------
// A person's own MCP servers.
//
// The host's servers are the operator's (`mcp:` in the profile, `McpServerRef`), and every
// turn on the host has them. A person may also connect a server of their own, by its url and
// with their own credential: Linear, Notion, one their team runs. That is a CONNECTION, kept
// in the store's connection partition like a Claude or GitHub sign-in
// (docs/decisions/2026-10-26-secrets-and-connections-are-two-families.md), not a new store.
//
// Three rules, each a type or one function here:
//
//   * Only somebody verified adds one (`McpConnection.add` takes a `CredentialOwner`, which a
//     peer never has: `CredentialOwner.ofPrincipal`).
//   * A turn sees the host's servers and the connections its own party reaches, and no one
//     else's (`McpResolution.resolve`). Alice's server is never in Bob's turn.
//   * A person names a public https server. A loopback, link-local or private address is the
//     operator's to open, by host (`McpPeoplePolicy`): otherwise a person could use the
//     session process to reach what only this host can.
//
// Nothing here talks to a server or a store. The session's per-turn registry, the broker's
// sign-in and the page that adds one are their own changes, and they call these.
// ---------------------------------------------------------------------------------------

/// The request header a credential rides in to a server: `Authorization` unless the server
/// asks for another (an `X-Api-Key`). A field NAME, so it is held to what HTTP lets a name be
/// (RFC 9110 §5.6.2, a token), and never a header a client cannot set for itself.
type McpAuthHeader = private McpAuthHeader of string

module McpAuthHeader =

    /// Where a bearer token goes, and what an OAuth sign-in always uses.
    let authorization : McpAuthHeader = McpAuthHeader "Authorization"

    let private tchar (c: char) =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || "!#$%&'*+-.^_`|~".IndexOf c >= 0

    /// Headers the transport owns. A credential written over one of these would be the
    /// session's request saying something else about itself, not a credential.
    let private owned =
        [ "host"; "content-length"; "content-type"; "transfer-encoding"; "connection"; "accept"
          McpProtocol.SessionIdHeader; McpProtocol.VersionHeader ]

    let create (raw: string) : Result<McpAuthHeader, string> =
        match Option.ofObj raw |> Option.map (fun r -> r.Trim ()) with
        | None | Some "" -> Error "a header name cannot be empty"
        | Some name when not (name |> Seq.forall tchar) -> Error (sprintf "'%s' is not a header name" name)
        | Some name when List.contains (name.ToLowerInvariant ()) owned ->
            Error (sprintf "'%s' is a header the connection itself sets, not one a credential can ride in" name)
        | Some name -> Ok (McpAuthHeader name)

    let value (McpAuthHeader name) = name

    /// What a credential is sent as in this header. A credential is the token as the person
    /// holds it, so in `Authorization` it is a bearer token and goes after `Bearer`, and in any
    /// other header (an `X-Api-Key`) it is the whole value. One rule, so the page that stores
    /// a key and the client that sends it cannot disagree about where the scheme goes.
    let carry (header: McpAuthHeader) (credential: string) : string * string =
        let (McpAuthHeader name) = header
        if String.Equals (name, "Authorization", StringComparison.OrdinalIgnoreCase) then name, "Bearer " + credential
        else name, credential

/// Where a person's server answers, and the header its credential rides in. The url is the
/// one the person wrote; whether it may be used is `McpPeoplePolicy.judge`'s, asked again on
/// every resolve, so an operator who closes a host closes it for connections already made.
type McpEndpoint = { Url : string; Header : McpAuthHeader }

module McpEndpoint =

    /// The authority of a url: what is between `://` and the path, query or fragment.
    let private authorityOf (url: string) : string option =
        match url.IndexOf "://" with
        | -1 -> None
        | at ->
            let rest = url.Substring (at + 3)
            match rest.IndexOfAny [| '/'; '?'; '#'; '\\' |] with
            | -1 -> Some rest
            | ends -> Some (rest.Substring (0, ends))

    /// The authority's host in a url, as a url parser would take it: after any user info,
    /// before any port.
    let hostOf (url: string) : string option =
        authorityOf url
        |> Option.bind (fun authority ->
            let hostPort =
                match authority.LastIndexOf '@' with
                | -1 -> authority
                | userinfo -> authority.Substring (userinfo + 1)
            if hostPort.StartsWith "[" then
                match hostPort.IndexOf ']' with
                | -1 -> None
                | close -> Some (hostPort.Substring (0, close + 1))
            else
                match hostPort.IndexOf ':' with
                | -1 -> Some hostPort
                | port -> Some (hostPort.Substring (0, port)))

    /// Whether the address names a user or a password before its host
    /// (`https://user:secret@host`). A declaration is stored unencrypted and goes to every
    /// launch that reads its scope, so an address that carries a credential is refused, and
    /// the credential goes in as a key, which is sealed.
    let hasUserinfo (url: string) : bool =
        authorityOf url |> Option.exists (fun authority -> authority.Contains "@")

    /// Whether the address has a query. Some servers take their key there, and an address is
    /// stored unencrypted, so the page is told before it stores one; a query is not refused,
    /// because most say nothing secret.
    let hasQuery (url: string) : bool =
        let beforeFragment =
            match url.IndexOf '#' with
            | -1 -> url
            | at -> url.Substring (0, at)
        match beforeFragment.IndexOf '?' with
        | -1 -> false
        | at -> at < beforeFragment.Length - 1

/// Why a url is not one a person may connect.
[<RequireQualifiedAccess>]
type McpUrlRefusal =
    /// Not an absolute url, or a host written in a form this does not read (a number for an
    /// address, a percent escape, a character no host name has). Refused rather than guessed
    /// at, because what the session would dial is what a browser's url parser makes of it,
    /// and `0x7f.1` is 127.0.0.1 to that parser.
    | NotAUrl of url: string
    | NotHttps of url: string
    /// It names a user or a password before its host (`McpEndpoint.hasUserinfo`). Not
    /// repeated in the refusal: it is the credential.
    | HoldsCredentials
    /// Loopback, link-local, private or unspecified, and not a host the operator opened.
    | PrivateHost of host: string
    /// A name that resolved to nothing here, on a dial no proxy carries. Nothing was judged,
    /// so nothing is dialled: a dial left to resolve it again would reach whatever that
    /// second answer named.
    | Unresolved of host: string * reason: string

module McpUrlRefusal =

    let describe (refusal: McpUrlRefusal) : string =
        match refusal with
        | McpUrlRefusal.NotAUrl url -> sprintf "'%s' is not a server address (an absolute https url)" url
        | McpUrlRefusal.NotHttps url -> sprintf "'%s' is not https. A server you connect is reached over https" url
        | McpUrlRefusal.HoldsCredentials ->
            "this address has a user name or password in it. An address is stored unencrypted: give the credential as a key instead"
        | McpUrlRefusal.PrivateHost host ->
            sprintf "%s is an address on this host's own network. Only the operator can open one (mcp-people in the profile)" host
        | McpUrlRefusal.Unresolved (host, reason) -> sprintf "%s did not resolve here (%s)" host reason

/// A host as the policy judges it: a name, or an address in its one canonical spelling.
type private HostAddress =
    | HostName of string
    | HostV4 of byte * byte * byte * byte
    | HostV6 of uint16 list

module private HostAddress =

    let private digits (s: string) = s <> "" && s |> Seq.forall Char.IsDigit

    let private hexDigit (c: char) : int option =
        if c >= '0' && c <= '9' then Some (int c - int '0')
        elif c >= 'a' && c <= 'f' then Some (int c - int 'a' + 10)
        elif c >= 'A' && c <= 'F' then Some (int c - int 'A' + 10)
        else None

    let private isHex (s: string) = s |> Seq.forall (hexDigit >> Option.isSome)

    /// A dotted quad in decimal, each part 0-255 with no leading zero. Anything else that
    /// ends in a number is an address in a spelling a url parser reads differently from how
    /// it looks (`010` octal, `0x7f` hex, `2130706433` one number), and is refused.
    let private v4 (s: string) : (byte * byte * byte * byte) option =
        match s.Split '.' with
        | [| a; b; c; d |] ->
            let part (p: string) =
                if digits p && p.Length <= 3 && (p = "0" || not (p.StartsWith "0")) then
                    let n = int p
                    if n <= 255 then Some (byte n) else None
                else None
            match part a, part b, part c, part d with
            | Some a, Some b, Some c, Some d -> Some (a, b, c, d)
            | _ -> None
        | _ -> None

    let private hexGroup (g: string) : uint16 option =
        if g.Length >= 1 && g.Length <= 4 && isHex g then
            Some (g |> Seq.fold (fun n c -> n * 16 + (hexDigit c |> Option.defaultValue 0)) 0 |> uint16)
        else None

    /// Eight groups, with `::` expanded and a trailing dotted quad read as the last two.
    let private v6 (s: string) : uint16 list option =
        let groups (part: string) : uint16 list option =
            if part = "" then Some []
            else
                let pieces = part.Split ':' |> List.ofArray
                let last = List.last pieces
                let head = pieces |> List.take (pieces.Length - 1)
                let tail =
                    match v4 last with
                    | Some (a, b, c, d) -> Some [ uint16 a * 256us + uint16 b; uint16 c * 256us + uint16 d ]
                    | None -> hexGroup last |> Option.map List.singleton
                let read = head |> List.map hexGroup
                if read |> List.forall Option.isSome then tail |> Option.map (fun t -> (read |> List.choose id) @ t)
                else None
        match s.IndexOf "::" with
        | -1 -> groups s |> Option.filter (fun g -> g.Length = 8)
        | at when s.IndexOf ("::", at + 1) >= 0 -> None
        | at ->
            match groups (s.Substring (0, at)), groups (s.Substring (at + 2)) with
            | Some front, Some back when front.Length + back.Length < 8 ->
                Some (front @ List.replicate (8 - front.Length - back.Length) 0us @ back)
            | _ -> None

    let private nameChar (c: char) = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '-' || c = '.'

    /// A host as written in a url's authority or an operator's list: lowercased, without a
    /// trailing dot or IPv6 brackets. `None` for one this does not read.
    let parse (raw: string) : HostAddress option =
        let host = raw.ToLowerInvariant ()
        if host.StartsWith "[" && host.EndsWith "]" then
            v6 (host.Substring (1, host.Length - 2)) |> Option.map HostV6
        else
            let host = if host.EndsWith "." then host.Substring (0, host.Length - 1) else host
            let labels = host.Split '.'
            let lastIsNumber =
                let last = Array.last labels
                digits last || (last.StartsWith "0x" && isHex (last.Substring 2))
            if host = "" || not (host |> Seq.forall nameChar) || labels |> Array.exists ((=) "") then
                // An operator may write a bare IPv6 address; a url never can.
                if host.Contains ":" then v6 host |> Option.map HostV6 else None
            elif lastIsNumber then v4 host |> Option.map HostV4
            else Some (HostName host)

    let private v4Private (a: byte, b: byte, _: byte, _: byte) : bool =
        a = 0uy                                     // this network, and 0.0.0.0
        || a = 10uy                                 // RFC 1918
        || a = 127uy                                // loopback
        || (a = 100uy && b >= 64uy && b <= 127uy)   // carrier-grade NAT, RFC 6598
        || (a = 169uy && b = 254uy)                 // link-local
        || (a = 172uy && b >= 16uy && b <= 31uy)    // RFC 1918
        || (a = 192uy && b = 168uy)                 // RFC 1918

    /// Whether this is an address on the host's own networks rather than one a person can
    /// name to anybody. An address that carries an IPv4 one (mapped, compatible, NAT64) is
    /// judged by the address it carries.
    let isPrivate (host: HostAddress) : bool =
        match host with
        | HostName name -> name = "localhost" || name.EndsWith ".localhost"
        | HostV4 (a, b, c, d) -> v4Private (a, b, c, d)
        | HostV6 groups ->
            let g = Array.ofList groups
            let embedded () =
                v4Private (byte (g.[6] >>> 8), byte (g.[6] &&& 0xffus), byte (g.[7] >>> 8), byte (g.[7] &&& 0xffus))
            let zeros n = g |> Array.take n |> Array.forall ((=) 0us)
            if zeros 7 && (g.[7] = 0us || g.[7] = 1us) then true                // unspecified, loopback
            elif zeros 5 && g.[5] = 0xffffus then embedded ()                   // IPv4-mapped
            elif zeros 6 then embedded ()                                       // IPv4-compatible
            elif g.[0] = 0x64us && g.[1] = 0xff9bus && g.[2..5] |> Array.forall ((=) 0us) then embedded () // NAT64
            elif g.[0] &&& 0xffc0us = 0xfe80us then true                        // link-local
            elif g.[0] &&& 0xfe00us = 0xfc00us then true                        // unique local
            else false

/// The operator's say over which servers a person may connect: the hosts on this host's own
/// networks that a person may name anyway (`mcp-people: { hosts: [...] }` in the profile). A
/// host named here is the operator vouching for it, so it is admitted over `http` too, which
/// is what a server on the loopback almost always speaks.
type McpPeoplePolicy = { Hosts : string list }

module McpPeoplePolicy =

    /// No host opened: public https servers only.
    let none : McpPeoplePolicy = { Hosts = [] }

    /// Whether an operator's host entry is one this reads, and so one that can ever match.
    /// Refused at the profile's boot, with its key path, rather than matching nothing.
    let checkHost (raw: string) : Result<string, string> =
        match Option.ofObj raw |> Option.map (fun r -> r.Trim ()) with
        | Some host when (HostAddress.parse host).IsSome -> Ok host
        | _ -> Error (sprintf "'%s' is not a host name or an address" raw)

    let private opens (policy: McpPeoplePolicy) (host: HostAddress) : bool =
        policy.Hosts |> List.exists (fun named -> HostAddress.parse named = Some host)

    /// Whether a person may connect a server at this url. Asked when one is added and on
    /// every resolve after.
    ///
    /// It judges the address as WRITTEN. A public name whose DNS answers with a private
    /// address is the dial's to refuse, where the address is known; this is the check that
    /// costs nothing and needs no network.
    let judge (policy: McpPeoplePolicy) (url: string) : Result<unit, McpUrlRefusal> =
        let scheme =
            match url.IndexOf "://" with
            | -1 -> None
            | at -> Some (url.Substring(0, at).ToLowerInvariant ())
        let absolute, _ = Uri.TryCreate (url, UriKind.Absolute)
        match scheme, McpEndpoint.hostOf url |> Option.bind (fun raw -> HostAddress.parse raw |> Option.map (fun h -> raw, h)) with
        // First, so no refusal below repeats a url that carries a credential.
        | _ when McpEndpoint.hasUserinfo url -> Error McpUrlRefusal.HoldsCredentials
        | Some scheme, Some (raw, host) when absolute && (scheme = "https" || scheme = "http") ->
            if opens policy host then Ok ()
            elif scheme <> "https" then Error (McpUrlRefusal.NotHttps url)
            elif HostAddress.isPrivate host then Error (McpUrlRefusal.PrivateHost raw)
            else Ok ()
        | Some scheme, _ when absolute && scheme <> "https" && scheme <> "http" -> Error (McpUrlRefusal.NotHttps url)
        | _ -> Error (McpUrlRefusal.NotAUrl url)

module McpPeopleDial =

    /// The name a dial to this url looks up, or `None` when there is nothing to look up: the
    /// host is written as an address, which `McpPeoplePolicy.judge` has already judged, or
    /// the url is not one.
    let nameToResolve (url: string) : string option =
        McpEndpoint.hostOf url
        |> Option.bind (fun raw ->
            match HostAddress.parse raw with
            | Some (HostName name) -> Some name
            | _ -> None)

    /// Whether a server may be dialled at the addresses its name resolved to, which is the
    /// half of the policy `McpPeoplePolicy.judge` leaves to the dial: a public name whose DNS
    /// answers with an address on this host's own networks is refused unless the operator
    /// opened the host. Every address is judged, because a dial may take any of them.
    ///
    /// An address this cannot read is refused rather than let through: what comes back from
    /// a resolver is an address, and one that is not is not something to dial.
    let judge (policy: McpPeoplePolicy) (url: string) (addresses: string list) : Result<unit, McpUrlRefusal> =
        match McpEndpoint.hostOf url |> Option.bind (fun raw -> HostAddress.parse raw |> Option.map (fun h -> raw, h)) with
        | None -> Error (McpUrlRefusal.NotAUrl url)
        | Some (_, host) when policy.Hosts |> List.exists (fun named -> HostAddress.parse named = Some host) -> Ok ()
        | Some (raw, _) ->
            match addresses |> List.tryFind (fun address -> HostAddress.parse address |> Option.forall HostAddress.isPrivate) with
            | Some address -> Error (McpUrlRefusal.PrivateHost (sprintf "%s (%s)" raw address))
            | None -> Ok ()

/// The proxy variables the host's own requests follow (`Http.followEnvironmentProxy`), as
/// they stood when read. Each is the lower-case spelling where set, else the upper, as Node
/// reads them; empty is unset.
type ProxyEnvironment =
    { HttpProxy : string option
      HttpsProxy : string option
      NoProxy : string option }

module ProxyEnvironment =

    let none : ProxyEnvironment = { HttpProxy = None; HttpsProxy = None; NoProxy = None }

    /// The port a url names, or its scheme's.
    let private portOf (url: string) : int option =
        match url.IndexOf "://" with
        | -1 -> None
        | at ->
            let scheme = url.Substring(0, at).ToLowerInvariant ()
            let rest = url.Substring (at + 3)
            let authority =
                match rest.IndexOfAny [| '/'; '?'; '#'; '\\' |] with
                | -1 -> rest
                | ends -> rest.Substring (0, ends)
            let hostPort =
                match authority.LastIndexOf '@' with
                | -1 -> authority
                | userinfo -> authority.Substring (userinfo + 1)
            let afterHost =
                if hostPort.StartsWith "[" then
                    match hostPort.IndexOf ']' with
                    | -1 -> ""
                    | close -> hostPort.Substring (close + 1)
                else
                    match hostPort.IndexOf ':' with
                    | -1 -> ""
                    | colon -> hostPort.Substring colon
            match afterHost with
            | "" | ":" when scheme = "https" -> Some 443
            | "" | ":" when scheme = "http" -> Some 80
            | written when written.StartsWith ":" ->
                match Int32.TryParse (written.Substring 1) with
                | true, port -> Some port
                | _ -> None
            | _ -> None

    /// Whether `fetch`, following this environment, sends a request for `url` through a proxy.
    /// Node's `fetch` is undici, and `setGlobalProxyFromEnv` hands it an `EnvHttpProxyAgent`,
    /// so this is THAT agent's rule, as Node 24 bundles it: an https url takes the https proxy,
    /// else the http one; `NO_PROXY` splits on commas and spaces, `*` alone exempts every host,
    /// a leading `.` or `*.` is dropped, and an entry exempts its host and every name under it,
    /// on any port or on the one it names. `node:http`'s own agent reads `NO_PROXY` a little
    /// differently; this is the one the requests in question go through.
    let carries (environment: ProxyEnvironment) (url: string) : bool =
        let lower = url.ToLowerInvariant ()
        let proxy =
            if lower.StartsWith "https://" then Option.orElse environment.HttpProxy environment.HttpsProxy
            elif lower.StartsWith "http://" then environment.HttpProxy
            else None
        match proxy |> Option.filter (fun p -> p <> ""), McpEndpoint.hostOf url, portOf url with
        | None, _, _ -> false
        | Some _, None, _ -> true
        | Some _, Some host, port ->
            let host = host.ToLowerInvariant ()
            match environment.NoProxy with
            | None -> true
            | Some "*" -> false
            | Some noProxy ->
                let entries =
                    noProxy.Split ([| ','; ' '; '\t'; '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun entry ->
                        let named, entryPort =
                            match entry.LastIndexOf ':' with
                            | at when at > 0 && at < entry.Length - 1 && entry.Substring (at + 1) |> Seq.forall Char.IsDigit ->
                                entry.Substring (0, at), Some (int (entry.Substring (at + 1)))
                            | _ -> entry, None
                        let named =
                            if named.StartsWith "*." then named.Substring 2
                            elif named.StartsWith "." then named.Substring 1
                            else named
                        named.ToLowerInvariant (), entryPort)
                let exempt (named: string, entryPort: int option) =
                    (entryPort.IsNone || entryPort = port) && (host = named || host.EndsWith ("." + named))
                not (Array.exists exempt entries)

/// How a person's server is reached on this turn's dial.
[<RequireQualifiedAccess>]
type McpRoute =
    /// As its url is written. Its host is an address, which the policy already judged and
    /// which nothing resolves; or a proxy carries the request and resolves the name itself,
    /// and this host's own networks are not behind it.
    | AsWritten
    /// To these addresses and no others: the ones the check admitted. The url's name is still
    /// the request's `host` and the name TLS checks the certificate against; it is only not
    /// looked up again, so a resolver cannot answer the check one way and the dial another.
    | Pinned of addresses: string list

module McpRoute =

    /// The route a dial takes, from what the name resolved to (`looked`) and whether a proxy
    /// carries the request (`ProxyEnvironment.carries`). Ask only for a url whose host is a
    /// name (`McpPeopleDial.nameToResolve`).
    ///
    /// Every answer is judged either way (`McpPeopleDial.judge`). Direct, the dial is then
    /// pinned to the answers judged, and a name that resolves to nothing is refused, because
    /// letting the dial resolve it would be dialling an answer nobody judged. Through a proxy
    /// the proxy resolves the name, so a name that does not resolve here is the proxy's to
    /// reach or not, and the request goes as written.
    let decide (policy: McpPeoplePolicy) (url: string) (proxied: bool) (looked: Result<string list, string>) : Result<McpRoute, McpUrlRefusal> =
        let host = McpEndpoint.hostOf url |> Option.defaultValue url
        let opened =
            HostAddress.parse host
            |> Option.exists (fun parsed -> policy.Hosts |> List.exists (fun named -> HostAddress.parse named = Some parsed))
        match looked with
        | Ok (_ :: _ as addresses) ->
            McpPeopleDial.judge policy url addresses
            |> Result.map (fun () -> if proxied then McpRoute.AsWritten else McpRoute.Pinned addresses)
        | Ok [] when proxied || opened -> Ok McpRoute.AsWritten
        | Ok [] -> Error (McpUrlRefusal.Unresolved (host, "no address"))
        | Error _ when proxied || opened -> Ok McpRoute.AsWritten
        | Error reason -> Error (McpUrlRefusal.Unresolved (host, reason))

/// Where a person's server applies: every session they are in, or only the one they added it
/// in. What a person chooses; the scope it is stored under follows from it and their owner.
[<RequireQualifiedAccess>]
type McpReach =
    | AllMySessions
    | ThisSession of SessionId

/// What a person's server asks for, as it was added: nothing (it answers as it is), a key, or
/// a sign-in by OAuth. Kept on the declaration because a server with no credential is
/// otherwise two things nobody can tell apart: an open server, which works, and one whose
/// sign-in was begun and never approved, which does not. It is also how the page knows what
/// "sign in again" means for a row without asking the person for the address again.
[<RequireQualifiedAccess>]
type McpAuth =
    | Open
    | Key
    | SignIn

module McpAuth =

    /// The word for each, on the wire and in the store.
    let word (auth: McpAuth) : string =
        match auth with
        | McpAuth.Open -> "open"
        | McpAuth.Key -> "key"
        | McpAuth.SignIn -> "sign-in"

    let ofWord (word: string) : McpAuth option =
        match word with
        | "open" -> Some McpAuth.Open
        | "key" -> Some McpAuth.Key
        | "sign-in" -> Some McpAuth.SignIn
        | _ -> None

    /// What a server with this credential asks for: the credential says, when there is one (a
    /// sign-in's grant or a key), and the declaration says when there is none.
    let ofCredential (declared: McpAuth) (kind: ConnectionKind option) : McpAuth =
        match kind with
        | Some OAuthConnection -> McpAuth.SignIn
        | Some StaticConnection -> McpAuth.Key
        | None -> declared

/// One of a person's MCP servers, value-free: the scope it is declared in, the name its tools
/// are prefixed with, where it answers, and what it asks for. The Manager keeps it unencrypted, apart from any
/// credential, and every launch reading its scope is sent it on the status leg
/// (`ConnectionStatusList.McpServers`), so where a server answers is known without a turn.
/// The credential, if it has one (an open server has none), is an ordinary connection under
/// `McpConnection.id`, resolved per call as a Claude or GitHub credential is, and never
/// travels with this.
type McpConnection =
    { Scope : SecretScope
      Server : McpServerName
      Endpoint : McpEndpoint
      Auth : McpAuth }

module McpConnection =

    /// What every MCP connection's storage name starts with. `/` cannot occur in a server
    /// name (`McpServerName.create` admits lowercase letters, digits and underscores), nor in
    /// the names Claude and GitHub are stored under (`claude-code`, `github`), so `mcp/<name>`
    /// is never another connection's name, nor one server's another's.
    [<Literal>]
    let StoragePrefix = "mcp/"

    /// The storage name: `mcp/<name>`.
    let storageName (server: McpServerName) : SecretName =
        match SecretName.create (StoragePrefix + McpServerName.value server) with
        | Ok name -> name
        | Error e -> failwithf "mcp storage name invariant violated: %s" e

    /// The server a storage name is for, or `None` for a name that is not an MCP connection's.
    /// Only the exact spelling `storageName` writes is one: `McpServerName.create` trims, and
    /// a padded name read back would be a different entry's.
    let serverOfName (name: SecretName) : McpServerName option =
        let raw = SecretName.value name
        if raw.StartsWith (StoragePrefix, StringComparison.Ordinal) then
            match McpServerName.create (raw.Substring StoragePrefix.Length) with
            | Ok server when storageName server = name -> Some server
            | _ -> None
        else None

    let id (connection: McpConnection) : ConnectionId =
        { ConnectionId.Scope = connection.Scope; ConnectionId.Name = storageName connection.Server }

    /// A connection a verified owner adds. There is no way to add one without an owner, which
    /// is what keeps a peer from naming a url at all: `CredentialOwner.ofPrincipal` gives a peer
    /// none. "This session only" is stored under the session's scope, which is the session's
    /// rather than the person's, the same as a session-scoped Claude or GitHub sign-in.
    let add (owner: CredentialOwner) (reach: McpReach) (server: McpServerName) (endpoint: McpEndpoint) (auth: McpAuth) : McpConnection =
        { Scope =
            match reach with
            | McpReach.AllMySessions -> CredentialOwner.scope owner
            | McpReach.ThisSession sessionId -> SessionScope sessionId
          Server = server
          Endpoint = endpoint
          Auth = auth }

    /// The scopes a party's turn in a session reaches, most specific first: the session's own,
    /// then the party's own if they are somebody verified, then the deployment's. The order
    /// `ClaudeConnection.turnTargets` dispatches a turn by.
    ///
    /// `LocalScope` is named on every turn, as there: only a launch the Manager granted
    /// unattributed access ever reads a `LocalScope` connection, so on an attributed deployment
    /// none is ever among what a session can read, and nothing needs to ask here.
    let scopesFor (sessionId: SessionId) (party: CredentialFor) : SecretScope list =
        [ Some (SessionScope sessionId)
          CredentialFor.person party |> Option.bind CredentialOwner.ofPrincipal |> Option.map CredentialOwner.scope
          Some LocalScope ]
        |> List.choose (fun scope -> scope)

    /// The address a sign-in for `target` is bound to, from the servers declared in its scope:
    /// `Ok None` for a target that is not an MCP server's (a Claude or GitHub sign-in is bound
    /// to nothing), the declared url for one that is, and a refusal for an MCP server nobody
    /// declared. The broker reads it when a sign-in begins and again before it stores the
    /// grant, and stores nothing if the two differ: a token got for the address a server had
    /// would otherwise be sent to the address it has now.
    let boundUrl (declared: McpConnection list) (target: ConnectionId) : Result<string option, string> =
        match serverOfName target.Name with
        | None -> Ok None
        | Some server ->
            match declared |> List.tryFind (fun held -> held.Scope = target.Scope && held.Server = server) with
            | Some held -> Ok (Some held.Endpoint.Url)
            | None -> Error (sprintf "%s is not a declared server here" (McpServerName.value server))

/// Where a server in a turn's set came from.
[<RequireQualifiedAccess>]
type McpSource =
    /// The operator's, from the profile. No credential.
    | Host
    /// A connection, whose credential (if it has one) is resolved per call by its id and sent
    /// in its header.
    | Connection of ConnectionId * McpAuthHeader

/// One server a turn has, and where it came from.
type McpResolvedServer = { Server : McpServerRef; Source : McpSource }

/// Why a connection is not in a turn's set.
[<RequireQualifiedAccess>]
type McpRefusal =
    /// Its name is already the namespace of a server earlier in the set: the host's, or a more
    /// specific scope's. Two servers cannot share a tool prefix (`ToolRegistry.merge`).
    | NameTaken of McpServerName * heldBy: McpSource
    | UrlRefused of McpUrlRefusal

module McpRefusal =

    let describe (refusal: McpRefusal) : string =
        match refusal with
        | McpRefusal.NameTaken (name, McpSource.Host) ->
            sprintf "%s is already a server this host provides" (McpServerName.value name)
        | McpRefusal.NameTaken (name, McpSource.Connection _) ->
            sprintf "%s is already the name of another server here" (McpServerName.value name)
        | McpRefusal.UrlRefused refusal -> McpUrlRefusal.describe refusal

/// A turn's servers, and the connections it could read and did not take, with why.
type McpResolution =
    { Servers : McpResolvedServer list
      Refused : (McpConnection * McpRefusal) list }

module McpResolution =

    let private hostServer (server: McpServerRef) : McpResolvedServer = { Server = server; Source = McpSource.Host }

    let private connectionServer (connection: McpConnection) : McpResolvedServer =
        { Server =
            { Name = connection.Server
              Transport = McpHttp connection.Endpoint.Url
              Description = None }
          Source = McpSource.Connection (McpConnection.id connection, connection.Endpoint.Header) }

    /// Whether a connection may join a set that already holds `taken`: its url passes the
    /// policy, and its name is nobody's yet. The check a page makes before it adds one, and the
    /// one each connection meets in a resolve.
    let admit
        (policy: McpPeoplePolicy)
        (taken: McpResolvedServer list)
        (connection: McpConnection)
        : Result<unit, McpRefusal> =
        match McpPeoplePolicy.judge policy connection.Endpoint.Url with
        | Error refusal -> Error (McpRefusal.UrlRefused refusal)
        | Ok () ->
            match taken |> List.tryFind (fun held -> held.Server.Name = connection.Server) with
            | Some held -> Error (McpRefusal.NameTaken (connection.Server, held.Source))
            | None -> Ok ()

    /// The servers a party's turn in `sessionId` has: the host's, then each connection the
    /// party reaches (`McpConnection.scopesFor`), most specific scope first. `readable` is what
    /// the session can read, which may hold other sessions' and other people's: those are not
    /// this party's, and are passed over without a word. A connection this party does reach
    /// and that cannot join is refused, with why, and the rest of the set stands.
    ///
    /// The host's servers come first and keep their names: a person cannot put their tools
    /// behind a prefix the operator's server answers to.
    let resolve
        (policy: McpPeoplePolicy)
        (sessionId: SessionId)
        (party: CredentialFor)
        (host: McpServerRef list)
        (readable: McpConnection list)
        : McpResolution =
        let scopes = McpConnection.scopesFor sessionId party
        let reached =
            scopes
            |> List.collect (fun scope ->
                readable
                |> List.filter (fun connection -> connection.Scope = scope)
                |> List.sortBy (fun connection -> McpServerName.value connection.Server))
        let start = { Servers = host |> List.map hostServer; Refused = [] }
        reached
        |> List.fold
            (fun resolution connection ->
                match admit policy resolution.Servers connection with
                | Ok () -> { resolution with Servers = resolution.Servers @ [ connectionServer connection ] }
                | Error refusal -> { resolution with Refused = resolution.Refused @ [ connection, refusal ] })
            start
