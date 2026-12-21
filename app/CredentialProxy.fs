module Yession.Host.CredentialProxy

// The credential proxy: how a tool in a sandbox spends a provider's credential WITHOUT holding
// one. What the sandbox is given is a STAND-IN — a value in `GH_TOKEN`, shaped like a token and
// worth nothing anywhere else — and its HTTPS to the provider's hosts is routed here, where TLS
// is terminated with a certificate authority this process minted, the stand-in in
// `authorization` is swapped for the lender's credential, and the request goes on to the real
// host. So `gh`, `curl` and anything else that reads a token from its environment work
// unchanged, and the credential itself never enters the sandbox, its terminal, or the log.
//
// It is the git gateway's idea (`GitGateway.fs`) moved down a layer. The gateway's own
// listener takes git's URLs rewritten to a plain-HTTP route of its own, which only works for a
// client that can be told a different URL and does not refuse one; a proxy works for any
// client that honours a proxy. So a container's git reaches the gateway's handler through here
// too (`HandledRoute` below).
//
// Nothing here knows a provider. A provider DECLARES a route — its name for sentences, the
// hosts its credential is spent on, the variables its tools read one from — and
// `GitHubAccess.fs` is the first. A stand-in is lent FOR a route and swapped only on that
// route's hosts, so a stand-in carried to another provider's host goes out as the worthless
// value it is, and never as the credential behind it.
//
// A provider can also HANDLE a host (`HandledRoute`): TLS is terminated for it as for a declared
// host, and each request is offered to the provider's own handler, with the sandbox its
// admission names. What the handler leaves goes up as it came, with no credential and no
// stand-in swapped. `GitHubAccess.gitRoute` is the one: github.com, whose three git requests
// go to the git gateway's handler, so a container's git keeps github.com's own address.
//
// It has one door, a TCP port. It binds where a sandbox reaches this host, as the git gateway
// does and for its reason (`Interop.Doors`): loopback, and a native daemon's session network
// gateway. It admits a client only by a capability minted for its sandbox (`Admit`), which the
// proxy URL carries as its credentials. The sandbox's `Carriage` says how far the door carries
// an admitted client:
//
// - A container, or the unconfined host, reaches the network directly. The door carries it to
//   the INTERNET. This proxy answers its `CONNECT` to a declared or handled host. It TUNNELS
//   a `CONNECT` to any other host, untouched. A sandbox that reaches the internet anyway loses
//   nothing by going this way, and a tool that honours `HTTPS_PROXY` for every host needs a
//   proxy that carries every host. The door refuses this host and its networks
//   (`refusedTunnel`): a name that resolves to loopback, link-local, a private or CGNAT range,
//   a ULA, or one of this host's own addresses. This process reaches what a container must
//   not reach — the Manager, every session's port, the tailnet.
// - A seatbelt sandbox's egress IS its policy, which its own filtering proxy holds. A tunnel
//   here would be a way round that policy. So the door carries it to the HANDLED hosts alone,
//   and on them only to what the handler takes: git's three requests on github.com. The door
//   refuses each other `CONNECT`, and each other request on a handled host, in words. The
//   sandbox dials the door on loopback, past its own proxy, because its profile holds a rule
//   for this door's port (`provide`) and for no other.
// - A seatbelt sandbox can have this door as its one way out, in place of srt's proxy
//   (`Carriage.Confined`, `YESSION_SESSION_SEATBELT_EGRESS=yession`). Then this proxy holds
//   its policy. The door tunnels a host that the policy allows, and refuses each other host
//   in words. For a sandbox that trusts this authority (`Intercept`), the door terminates a
//   route's host as it does for a container. So such a sandbox gets the api route, and `gh`
//   works there. The policy is the backend's to give and not the backend's to hold, so a
//   sandbox on another backend can have it later.
// - The door never admits an srt sandbox. Its egress is its policy too, and its one way out is
//   srt's proxy. It has no rule to dial this door. srt does not get the api route at all
//   (`forwardApi`). srt once had a door of its own, a UNIX socket that srt's `mitmProxy` handed
//   declared hosts to, and that door went with the route.
//
// What this does NOT do: a stand-in is in the environment `env` prints, and every process in a
// sandbox shares one uid — so a stand-in read out of a neighbour's environment spends the
// neighbour's loan. That is the trust boundary a sandbox already is (docs/GAPS.md), the same
// one the git gateway states; what is held is that a stand-in is worth nothing outside this
// proxy, is returned with its block, and is recorded nowhere a durable event could replay it.

open System
open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Fable.NodeForge
open Node.Api
open Node.Buffer
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Terminals
open Yession.Host.Interop

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

/// What a provider declares about spending its credential over HTTPS. Data, so a second
/// provider is a second declaration and not a second proxy.
type CredentialRoute =
    { /// Who, in a sentence a person reads — "github". Lower case: it is mid-sentence far more
      /// often than it starts one.
      Provider : string
      /// The hosts a stand-in for this route is swapped on — and, across every route, the
      /// only hosts this proxy carries.
      ///
      /// No variables: which ones a block is lent a stand-in in is said where it is wanted —
      /// `${<connection>.token}`, in a resource the operator wrote or a repo's declaration —
      /// and never by the provider on everybody's behalf.
      Hosts : string list }

/// A host a provider answers itself, in part: TLS terminated here as for a declared host, and
/// each request offered to the provider's own handler first. What the handler does not take
/// goes up to the host as it came, with NO credential added and no stand-in swapped, so the
/// handler's scope is the whole of what a credential reaches on this host. Data, as a
/// `CredentialRoute` is: the proxy knows that a provider handles a host, and nothing of how.
type HandledRoute =
    { /// The one host, compared as DNS names are.
      Host : string
      /// Answer one decrypted request from the admitted sandbox: `true` when the handler took
      /// it (and answers on `res`), `false` to leave it to the proxy.
      Serve : SandboxRef -> IncomingMessage -> ServerResponse -> bool
      /// Headers that mean something only to `Serve`, and never go up on what it leaves.
      Withheld : string list }

/// Whose credential answers a stand-in, resolved PER REQUEST — never captured, so a refresh
/// reaches a sandbox already running.
type Lender =
    { /// Whose it is, for the sentences a refusal prints.
      Owner : CredentialFor
      /// The credential now. `None` = the owner has none (any more).
      Resolve : unit -> Async<string option>
      /// The provider refused it: tell whoever tracks the credential's health.
      Refused : unit -> Async<unit> }

// --- what is carried, and how ---------------------------------------------------------------

/// The route that declares `host`, if one does. Hosts compare case-insensitively, as DNS
/// names do.
let routeFor (routes: CredentialRoute list) (host: string) : CredentialRoute option =
    routes
    |> List.tryFind (fun route -> route.Hosts |> List.exists (fun h -> String.Equals (h, host, StringComparison.OrdinalIgnoreCase)))

/// A `CONNECT`'s target, split: `host:port`, or `[v6]:port`. None for anything else.
let authority (target: string) : (string * int) option =
    let at = target.LastIndexOf ':'
    if at <= 0 then None
    else
        let host = target.Substring(0, at).Trim ([| '['; ']' |])
        match Int32.TryParse (target.Substring (at + 1)) with
        | true, port when port > 0 && port < 65536 && host <> "" -> Some (host, port)
        | _ -> None

// --- where a tunnel may go ------------------------------------------------------------------

/// An address as numbers: four octets, or eight 16-bit groups. Parsed here rather than by
/// `System.Net`, which Fable does not carry, and only as far as judging one needs.
[<RequireQualifiedAccess>]
type Address =
    | V4 of byte[]
    | V6 of int[]

module Address =

    let private v4 (text: string) : byte[] option =
        match text.Split '.' with
        | [| _; _; _; _ |] as parts ->
            let octets = parts |> Array.choose (fun p -> match Byte.TryParse p with | true, b when p <> "" && p.Length <= 3 -> Some b | _ -> None)
            if octets.Length = 4 then Some octets else None
        | _ -> None

    let private groups (text: string) : int[] option =
        let hex (part: string) =
            if part.Length >= 1 && part.Length <= 4 && part |> Seq.forall (fun c -> "0123456789abcdefABCDEF".IndexOf c >= 0) then Some (Convert.ToInt32 (part, 16))
            else None
        // A dotted tail is the last two groups: `::ffff:10.0.0.1`.
        let tail, body =
            match text.LastIndexOf ':' with
            | -1 -> None, text
            | at ->
                match v4 (text.Substring (at + 1)) with
                | Some octets -> Some [| (int octets.[0] <<< 8) ||| int octets.[1]; (int octets.[2] <<< 8) ||| int octets.[3] |], text.Substring (0, at + 1) + "0"
                | None -> None, text
        let parse (side: string) =
            if side = "" then Some [||]
            else
                let parts = side.Split ':' |> Array.map hex
                if parts |> Array.forall Option.isSome then Some (parts |> Array.map Option.get) else None
        let whole =
            match body.Split ([| "::" |], StringSplitOptions.None) with
            | [| only |] -> parse only |> Option.filter (fun g -> g.Length = 8)
            | [| left; right |] ->
                match parse left, parse right with
                | Some l, Some r when l.Length + r.Length < 8 -> Some (Array.concat [ l; Array.zeroCreate (8 - l.Length - r.Length); r ])
                | _ -> None
            | _ -> None
        match whole, tail with
        | Some g, Some t -> Some (Array.append g.[0..5] t)
        | g, None -> g
        | None, _ -> None

    /// An address literal, without brackets or a zone (`fe80::1%en0` is `fe80::1`).
    let parse (text: string) : Address option =
        let bare = text.Trim([| '['; ']' |]).Split('%').[0]
        match v4 bare with
        | Some octets -> Some (Address.V4 octets)
        | None -> if bare.Contains ":" then groups bare |> Option.map Address.V6 else None

    /// The IPv4 address an IPv6 one carries, where it carries one: mapped (`::ffff:0:0/96`),
    /// compatible (`::/96`), NAT64 (`64:ff9b::/96`) and 6to4 (`2002::/16`). Each reaches the
    /// IPv4 address inside it, so each is judged as that address.
    let embedded (g: int[]) : byte[] option =
        let octets (hi: int) (lo: int) = [| byte (hi >>> 8); byte (hi &&& 0xff); byte (lo >>> 8); byte (lo &&& 0xff) |]
        if g.[0..4] |> Array.forall ((=) 0) && (g.[5] = 0xffff || g.[5] = 0) && not (g.[5] = 0 && g.[6] = 0) then Some (octets g.[6] g.[7])
        elif g.[0] = 0x64 && g.[1] = 0xff9b && g.[2..5] |> Array.forall ((=) 0) then Some (octets g.[6] g.[7])
        elif g.[0] = 0x2002 then Some (octets g.[1] g.[2])
        else None

    let private privateV4 (o: byte[]) : bool =
        let a, b = int o.[0], int o.[1]
        a = 0 // this network
        || a = 10 // RFC 1918
        || (a = 100 && b >= 64 && b < 128) // CGNAT, which holds the tailnet
        || a = 127 // loopback
        || (a = 169 && b = 254) // link-local, and the cloud metadata address
        || (a = 172 && b >= 16 && b < 32) // RFC 1918
        || (a = 192 && b = 0 && int o.[2] = 0) // IETF protocol assignments
        || (a = 192 && b = 168) // RFC 1918
        || (a = 198 && (b = 18 || b = 19)) // benchmarking
        || a >= 224 // multicast, reserved, broadcast

    /// Whether a tunnel may NOT go here whoever's it is: an address that names this host, its
    /// networks, or nothing routable. Loopback, link-local, RFC 1918, CGNAT (100.64.0.0/10,
    /// which holds a tailnet), ULA (fc00::/7), multicast, and an IPv6 address carrying one of
    /// those in IPv4.
    let isInternal (address: Address) : bool =
        match address with
        | Address.V4 octets -> privateV4 octets
        | Address.V6 g ->
            match embedded g with
            | Some octets -> privateV4 octets
            | None ->
                g |> Array.forall ((=) 0) // unspecified
                || (g.[0..6] |> Array.forall ((=) 0) && g.[7] = 1) // loopback
                || (g.[0] &&& 0xfe00) = 0xfc00 // ULA
                || (g.[0] &&& 0xffc0) = 0xfe80 // link-local
                || (g.[0] &&& 0xff00) = 0xff00 // multicast

/// Why a tunnel to `host` is refused, given the addresses it resolved to and this host's own;
/// `None` when every one is on the internet and none is this host's. Every address is judged,
/// not the first: a name that answers one public and one internal address is a name whose
/// next lookup may pick the second.
let refusedTunnel (host: string) (resolved: string list) (own: string list) : string option =
    let ownParsed = own |> List.choose Address.parse
    let judged =
        resolved
        |> List.tryPick (fun text ->
            match Address.parse text with
            | None -> Some (sprintf "%s resolved to %s, which is not an address" host text)
            | Some address when Address.isInternal address ->
                Some (sprintf "%s is %s, on this host or a network beside it" host text)
            | Some address when List.contains address ownParsed -> Some (sprintf "%s is %s, an address of this host" host text)
            | Some _ -> None)
    match resolved, judged with
    | [], _ -> Some (sprintf "%s resolved to no address" host)
    | _, reason -> reason

/// Where the TCP door may tunnel a host no route declares: how a name is resolved, and
/// which resolved addresses are refused. A value, so a suite judges a tunnel to its own
/// loopback upstream without the policy that refuses every loopback.
type Egress =
    { Resolve : string -> Async<Result<string list, string>>
      /// Why a tunnel to the host with these addresses is refused; `None` admits it.
      Refuse : string -> string list -> string option
      /// The addresses of this host now. A confined sandbox's policy refuses them
      /// (`EgressPolicy.denial`).
      Own : unit -> string list }

module Egress =

    /// The internet, and nothing of this host's (`refusedTunnel`): what a session runs.
    let internet : Egress =
        { Resolve =
            fun host ->
                async {
                    try
                        let! addresses = Fable.NodeExtras.Dns.addressesOf host |> Interop.awaitPromise
                        return Ok (List.ofArray addresses)
                    with e -> return Error e.Message
                }
          Refuse = fun host addresses -> refusedTunnel host addresses (NetworkInterfaces.addresses ())
          Own = NetworkInterfaces.addresses }

// --- the policy of a confined sandbox ---------------------------------------------------------

/// One entry of the allowlist of a sandbox. The form is the form that srt's `allowedDomains`
/// reads, so an operator's list keeps its meaning when this proxy holds it and not srt.
[<RequireQualifiedAccess>]
type EgressEntry =
    /// One host by its name. `localhost` is a name too.
    | Named of name: string * port: int option
    /// Each name below this name, at any depth, and not the name itself: `*.example.com`.
    | Below of name: string * port: int option
    /// One address, as the entry wrote it.
    | Literal of address: Address * port: int option

/// The hosts that a confined sandbox can reach through this proxy, and nothing else. srt held
/// this list for a seatbelt sandbox. This proxy holds it when the sandbox's egress is its door
/// (`Carriage.Confined`), on each backend that sends a sandbox to it.
type EgressPolicy = { Allowed : EgressEntry list }

module EgressPolicy =

    let private port (text: string) : int option =
        let digits = text <> "" && text.Length <= 5 && text.[0] <> '0' && text |> Seq.forall Char.IsDigit
        if digits then (let n = int text in if n <= 65535 then Some n else None) else None

    /// The rule of srt for a host part: a name with at least one dot, `localhost`, or `*.`
    /// and a name with at least two labels. No scheme, path, port or other `*`.
    let private validName (name: string) : bool =
        let labels (text: string) = text.Split '.' |> Array.forall (fun label -> label <> "")
        if name = "localhost" then true
        elif name.Contains "://" || name.Contains "/" || name.Contains ":" then false
        elif name.StartsWith "*." then
            let below = name.Substring 2
            below.Contains "." && labels below && not (below.Contains "*")
        else not (name.Contains "*") && name.Contains "." && labels name

    /// One entry from what an operator wrote, or the sentence that says why it is not one.
    let entry (raw: string) : Result<EgressEntry, string> =
        let text = raw.Trim().ToLowerInvariant ()
        let refused () =
            Error (
                sprintf
                    "'%s' is not a host for an allowlist. Write a name (example.com), a name under '*.' (*.example.com) or an address, with an optional :port"
                    raw
            )
        // An IPv6 address is in brackets, so that its colons are not read as the port.
        if text.StartsWith "[" then
            match text.IndexOf ']' with
            | -1 -> refused ()
            | close ->
                let inside = text.Substring(1, close - 1).Split('%').[0]
                let rest = text.Substring (close + 1)
                let given =
                    if rest = "" then Some None
                    elif rest.StartsWith ":" then port (rest.Substring 1) |> Option.map Some
                    else None
                match Address.parse inside, given with
                | Some (Address.V6 _ as address), Some at -> Ok (EgressEntry.Literal (address, at))
                | _ -> refused ()
        else
            let colons = text |> Seq.filter ((=) ':') |> Seq.length
            if colons > 1 then refused ()
            else
                let host, at =
                    match text.LastIndexOf ':' with
                    | -1 -> text, Some None
                    | at -> text.Substring (0, at), port (text.Substring (at + 1)) |> Option.map Some
                match at with
                | None -> refused ()
                | Some at ->
                    match Address.parse host with
                    | Some (Address.V4 _ as address) -> Ok (EgressEntry.Literal (address, at))
                    | _ when not (validName host) -> refused ()
                    | _ when host.StartsWith "*." -> Ok (EgressEntry.Below (host.Substring 2, at))
                    | _ -> Ok (EgressEntry.Named (host, at))

    /// A policy from the entries of a `SandboxPolicy`, or the sentence for the first entry
    /// that is not a host.
    let ofEntries (entries: string list) : Result<EgressPolicy, string> =
        entries
        |> List.fold
            (fun acc raw -> acc |> Result.bind (fun held -> entry raw |> Result.map (fun one -> one :: held)))
            (Ok [])
        |> Result.map (fun held -> { Allowed = List.rev held })

    let private onPort (wanted: int option) (port: int) = wanted |> Option.forall ((=) port)

    /// Whether the policy lets the sandbox dial `host` at `port`. The name decides, before a
    /// lookup. An address is let only by an entry for that address.
    let admits (policy: EgressPolicy) (host: string) (port: int) : bool =
        let name = host.Trim([| '['; ']' |]).ToLowerInvariant ()
        let address = Address.parse name
        policy.Allowed
        |> List.exists (fun entry ->
            match entry, address with
            | EgressEntry.Literal (allowed, at), Some given -> allowed = given && onPort at port
            | EgressEntry.Literal _, None -> false
            | _, Some _ -> false
            | EgressEntry.Named (allowed, at), None -> allowed = name && onPort at port
            | EgressEntry.Below (below, at), None -> name.EndsWith ("." + below) && onPort at port)

    /// The cloud metadata addresses that are not link-local, as srt lists them.
    let private metadata (address: Address) : bool =
        match address with
        | Address.V4 o -> [ [| 100uy; 100uy; 100uy; 200uy |]; [| 168uy; 63uy; 129uy; 16uy |]; [| 192uy; 0uy; 0uy; 192uy |] ] |> List.contains o
        | Address.V6 g ->
            (g.[0] = 0xfd00 && g.[1] = 0xec2)
            || g = [| 0xfd20; 0xce; 0; 0; 0; 0; 0; 0x254 |]
            || g = [| 0xfd00; 0xc1; 0; 0; 0; 0; 0xa9fe; 0xa9fe |]
            || g = [| 0xfd00; 0x42; 0; 0; 0; 0; 0; 0x42 |]
            || g = [| 0xfd00; 0xa9fe; 0xa9fe; 0; 0; 0; 0; 1 |]
            || g = [| 0xfd00; 0x100; 0; 0; 0; 0; 0x100; 0x200 |]

    let private loopback (address: Address) : bool =
        match address with
        | Address.V4 o -> o.[0] = 127uy
        | Address.V6 g -> g.[0..6] |> Array.forall ((=) 0) && g.[7] = 1

    /// The classes of address that a name may not resolve to, in the order that a refusal
    /// names them. Private ranges are not here: srt lets a name of an intranet resolve to one.
    let private classes : (string * (Address -> bool)) list =
        [ "a loopback address", loopback
          "an unspecified address",
          (function
           | Address.V4 o -> o.[0] = 0uy
           | Address.V6 g -> g |> Array.forall ((=) 0))
          "a link-local address",
          (function
           | Address.V4 o -> o.[0] = 169uy && o.[1] = 254uy
           | Address.V6 g -> (g.[0] &&& 0xffc0) = 0xfe80)
          "a multicast address",
          (function
           | Address.V4 o -> o.[0] >= 224uy && o.[0] < 240uy
           | Address.V6 g -> (g.[0] &&& 0xff00) = 0xff00)
          "the broadcast address",
          (function
           | Address.V4 o -> o |> Array.forall ((=) 255uy)
           | Address.V6 _ -> false)
          "a cloud metadata address", metadata ]

    /// The address in IPv4 that an IPv6 address carries, if it carries one.
    let private carried (address: Address) : Address option =
        match address with
        | Address.V6 g -> Address.embedded g |> Option.map Address.V4
        | Address.V4 _ -> None

    /// Why the sandbox may not dial `resolved`, an address that the name `host` resolved to,
    /// at `port`. `None` lets it. This is srt's check of a resolved address, so that an
    /// allowed name cannot send the sandbox to this host or to a metadata service.
    ///
    /// 1. An address that an entry lets, at that port, is let.
    /// 2. `localhost` and each name below it can resolve to loopback and to nothing else.
    /// 3. A class above refuses the address, or the address in IPv4 that it carries.
    /// 4. The check refuses an address of this host (`own`), as a service on each interface answers there.
    let denial (policy: EgressPolicy) (host: string) (port: int) (own: string list) (resolved: string) : string option =
        let name = host.ToLowerInvariant ()
        match Address.parse resolved with
        | None -> Some "an unparsable address"
        | Some address ->
            let listed =
                policy.Allowed
                |> List.exists (function
                    | EgressEntry.Literal (allowed, at) -> allowed = address && onPort at port
                    | _ -> false)
            let both = address :: Option.toList (carried address)
            let ownParsed = own |> List.choose Address.parse
            if listed then None
            elif name = "localhost" || name.EndsWith ".localhost" then
                if loopback address then None else Some "a non-loopback address"
            else
                match classes |> List.tryFind (fun (_, is) -> both |> List.exists is) with
                | Some (why, _) -> Some why
                | None when both |> List.exists (fun a -> List.contains a ownParsed) -> Some "one of this host's addresses"
                | None -> None

    /// The addresses that the sandbox may dial, of those that `host` resolved to, and the
    /// reasons for the others, each reason once and in the order of `classes`.
    let judge (policy: EgressPolicy) (host: string) (port: int) (own: string list) (resolved: string list) : string list * string list =
        let verdicts = resolved |> List.map (fun address -> address, denial policy host port own address)
        let kept = verdicts |> List.choose (fun (address, why) -> if why.IsNone then Some address else None)
        let whys = verdicts |> List.choose snd |> List.distinct
        let order = (classes |> List.map fst) @ [ "one of this host's addresses"; "a non-loopback address"; "an unparsable address" ]
        kept, order |> List.filter (fun why -> List.contains why whys)

/// The credential an `authorization` header carries: its last word. That is the token under
/// both schemes a provider's API takes it in — `token <t>` and `Bearer <t>` — and it is the
/// word a stand-in replaces, so the scheme the client chose goes up as it chose it.
let presented (authorization: string) : string option =
    match authorization.Trim().Split ' ' |> Array.filter (fun word -> word <> "") with
    | [||] -> None
    | words -> Some (Array.last words)

/// What a request does NOT carry up. `host`, because Node names the upstream's own from the
/// URL it dials; `authorization`, because the one that goes up is decided here; and the rest
/// because they describe a connection — the client's to this proxy — that is not forwarded.
let private droppedUpstream =
    set
        [ "host"
          "authorization"
          "connection"
          "expect"
          "keep-alive"
          "proxy-authorization"
          "proxy-connection"
          "te"
          "trailer"
          "transfer-encoding"
          "upgrade" ]

/// What the answer does NOT carry back down: the three that describe the upstream connection
/// this process terminated, and that Node decides for itself on the response it writes.
let private droppedDownstream = set [ "connection"; "keep-alive"; "transfer-encoding" ]

/// The headers carried UP: what the client sent, less the set above and less what a handled
/// route withholds (`HandledRoute.Withheld`), then `authorization` as decided — the client's
/// own, the stand-in swapped, or none.
let upstreamHeaders (withheld: string list) (sent: (string * HeaderValue)[]) (authorization: string option) : (string * HeaderValue)[] =
    Array.append
        (sent
         |> Array.filter (fun (name, _) ->
             not (Set.contains name droppedUpstream)
             && not (withheld |> List.exists (fun w -> String.Equals (w, name, StringComparison.OrdinalIgnoreCase)))))
        (authorization |> Option.map (fun value -> "authorization", HeaderValue.Single value) |> Option.toArray)

/// The headers carried back DOWN: the upstream's, less the three above.
let downstreamHeaders (received: (string * HeaderValue)[]) : (string * HeaderValue)[] =
    received |> Array.filter (fun (name, _) -> not (Set.contains name droppedDownstream))

/// A refusal as a provider's API client prints one: JSON with a `message`, which `gh` shows
/// as `HTTP 401: <message>`.
let refusalBody (message: string) : string =
    Encode.object [ "message", Encode.string message ] |> Encode.toString 0

// --- the certificate authority --------------------------------------------------------------

/// A serial nobody else minted: random, and positive — the leading `01` keeps the first byte
/// below 0x80, where a strict parser would read a negative number.
let private serial () : string = "01" + randomSecret().Replace ("-", "")

/// A validity starting a day ago, so a client whose clock runs behind this one's still
/// accepts it, and running a year — longer than a session process lives.
let private validFor (certificate: Certificate) =
    certificate.validity.notBefore <- DateTime.UtcNow.AddDays -1.0
    certificate.validity.notAfter <- DateTime.UtcNow.AddDays 365.0

let private commonName (name: string) : Attribute array =
    [| jsOptions<Attribute> (fun a ->
           a.name <- "commonName"
           a.value <- name) |]

/// What this authority signs as.
let private authorityName = "yession credential proxy"

/// The authority this process signs with, and the one key every leaf it mints shares. Minted
/// per process and never written anywhere but the trust bundle: it dies with the session, and
/// a sandbox trusts it only because it was told to.
type private Authority =
    { Certificate : Certificate
      Key : PrivateKey
      LeafKeys : KeyPair }

let private mintAuthority () : Authority =
    let pki = forge.pki
    let keys = pki.rsa.generateKeyPair 2048
    let ca = pki.createCertificate ()
    ca.publicKey <- keys.publicKey
    ca.serialNumber <- serial ()
    validFor ca
    let name = commonName authorityName
    ca.setSubject name
    ca.setIssuer name
    ca.setExtensions
        [| jsOptions<Extension> (fun e ->
               e.name <- "basicConstraints"
               e.cA <- true
               e.critical <- true)
           jsOptions<Extension> (fun e ->
               e.name <- "keyUsage"
               e.keyCertSign <- true
               e.cRLSign <- true
               e.critical <- true) |]
    ca.sign (keys.privateKey, forge.md.sha256.create ())
    { Certificate = ca; Key = keys.privateKey; LeafKeys = pki.rsa.generateKeyPair 2048 }

/// A leaf for one host, signed by the authority: the name in its SAN, and good for serving
/// TLS and nothing else.
let private mintLeaf (authority: Authority) (host: string) : SecureContext =
    let pki = forge.pki
    let leaf = pki.createCertificate ()
    leaf.publicKey <- authority.LeafKeys.publicKey
    leaf.serialNumber <- serial ()
    validFor leaf
    leaf.setSubject (commonName host)
    leaf.setIssuer authority.Certificate.subject.attributes
    leaf.setExtensions
        [| jsOptions<Extension> (fun e ->
               e.name <- "basicConstraints"
               e.cA <- false)
           jsOptions<Extension> (fun e ->
               e.name <- "keyUsage"
               e.digitalSignature <- true
               e.keyEncipherment <- true)
           jsOptions<Extension> (fun e ->
               e.name <- "extKeyUsage"
               e.serverAuth <- true)
           jsOptions<Extension> (fun e ->
               e.name <- "subjectAltName"
               e.altNames <-
                   [| jsOptions<AltName> (fun n ->
                          n.``type`` <- 2
                          n.value <- host) |]) |]
    leaf.sign (authority.Key, forge.md.sha256.create ())
    Tls.secureContext (
        jsOptions<SecureContextOptions> (fun o ->
            o.cert <- pki.certificateToPem leaf
            o.key <- pki.privateKeyToPem authority.LeafKeys.privateKey)
    )

/// The name OpenSSL looks a certificate up by in a directory store (`SSL_CERT_DIR`): the
/// subject's hash, then `.0`. OpenSSL's `X509_NAME_hash` is SHA-1 over the canonical subject —
/// each RDN's DER, its value lowercased with runs of spaces made one — and names the file by
/// the first four bytes read little-endian. Go reads every file in the directory whatever its
/// name, so this is the spelling that serves both.
///
/// For a subject of one common name short enough that no length needs a second byte, which is
/// the only subject this authority has; `commonName` below is what it signs as.
let subjectHashName (commonName: string) : string =
    let value =
        Text.Encoding.UTF8.GetBytes (String.Join (" ", commonName.ToLowerInvariant().Split ([| ' ' |], StringSplitOptions.RemoveEmptyEntries)))
    let tagged (tag: byte) (content: byte[]) = Array.concat [ [| tag; byte content.Length |]; content ]
    let attribute = Array.append [| 0x06uy; 0x03uy; 0x55uy; 0x04uy; 0x03uy |] (tagged 0x0Cuy value)
    let canonical = tagged 0x31uy (tagged 0x30uy attribute)
    let hex = canonical |> Array.map (fun b -> b.ToString "x2") |> String.concat ""
    let digest = (Digests.hash "sha1").update(buffer.Buffer.from (hex, BufferEncoding.Hex)).digest BinaryToTextEncoding.Hex
    // The first four bytes, last first.
    String.concat "" [ digest.Substring (6, 2); digest.Substring (4, 2); digest.Substring (2, 2); digest.Substring (0, 2) ] + ".0"

/// What a sandbox is told to trust: this authority, then every root this process trusts.
/// Whole rather than the authority alone, because `SSL_CERT_FILE` and its kin REPLACE a
/// tool's trust store rather than add to it — a bundle of one would verify this proxy and
/// nothing else on the internet.
let private trustBundle (authority: Authority) : string =
    let roots = Array.append (Tls.caCertificates CaStore.Default) (Tls.caCertificates CaStore.System) |> Array.distinct
    String.Join ("\n", Array.append [| forge.pki.certificateToPem authority.Certificate |] roots)

// --- the proxy ------------------------------------------------------------------------------

/// Where a declared host is really reached: over HTTPS, at its own name. A parameter of
/// `start` for the reason every provider endpoint here is — a suite needs somewhere to point
/// it that is not the live provider.
let direct (host: string) : string = "https://" + host

/// How far the TCP door carries a sandbox it admitted.
[<RequireQualifiedAccess>]
type Carriage =
    /// To the internet: this proxy answers a declared or handled host, and tunnels any other
    /// (`refusedTunnel`). For a sandbox that reaches the internet anyway.
    | Internet
    /// To what a handled route's handler takes, and nothing else. For a sandbox whose egress
    /// is its policy, which another proxy holds.
    | Handled
    /// To the hosts that the sandbox's policy allows, and to what a handled route's handler
    /// takes. For a sandbox whose egress is this door and no other, so this proxy holds its
    /// policy. The proxy tunnels an allowed host and does not read it.
    | Confined of EgressPolicy

module Carriage =

    /// How far the TCP door carries a sandbox on `backend`, or why it does not admit one.
    let forBackend (backend: SandboxBackend) : Result<Carriage, string> =
        match backend with
        | DockerBackend
        | HostBackend -> Ok Carriage.Internet
        | SeatbeltBackend -> Ok Carriage.Handled
        | SrtBackend ->
            Error
                "an srt sandbox has no way to this proxy's door. Its one way out is srt's own proxy, and its egress is its policy."

type Proxy =
    { /// The TCP port the door at an address listens on (`Interop.Doors`) — the door for a
      /// sandbox with direct egress, which a client passes only with a capability from `Admit`.
      /// Ask it with `Sandboxes.hostDoorFrom`.
      PortAt : string -> int option
      /// Answer at one more address: where a session's containers reach this host on its
      /// Docker network (`DockerSandbox.Network.Reached`).
      Open : string -> Async<Result<unit, string>>
      /// Admit a sandbox on a backend through the TCP door: the capability its proxy URL
      /// carries, live until `Dismiss`. The door carries the sandbox as far as its backend's
      /// `Carriage` says. Asked again, it gives the same sandbox the same capability. It
      /// refuses an srt sandbox.
      Admit : SandboxBackend -> SandboxRef -> Result<string, string>
      /// Make the door the one way out of a sandbox: from now on the door carries the sandbox
      /// as far as `policy` allows (`Carriage.Confined`). The capability does not change if the
      /// sandbox has one.
      Confine : SandboxRef -> EgressPolicy -> string
      /// The sandbox trusts this proxy's authority (it asked for `${proxy.ca-file}`). From now
      /// on the door terminates a confined sandbox's `CONNECT` to a host that a route declares,
      /// and swaps a stand-in there, as it does for a container.
      Intercept : SandboxRef -> unit
      /// The sandbox's capability stops opening the door.
      Dismiss : SandboxRef -> unit
      /// PEM: the authority, and every root this process trusts besides.
      TrustBundle : string
      /// Where `TrustBundle` is written — what a sandbox's `SSL_CERT_FILE` names.
      TrustFile : string
      /// A directory holding this authority ALONE, under the name OpenSSL looks it up by
      /// (`subjectHashName`) — for a store to add it to rather than be replaced by it.
      AuthorityDir : string
      /// Lend a block's requests a route's credential: the stand-in its line exports, live
      /// until the terminal's next loan for that route or `Retire`.
      Lend : CredentialRoute -> TerminalId -> Lender -> string
      /// Every loan on a terminal is returned. A request still carrying one is refused in
      /// words; the last returned stand-in per terminal and route is kept for that sentence.
      Retire : TerminalId -> unit
      Close : unit -> Async<unit> }

/// One block's loan: the route it spends, the terminal it was lent on, who answers it.
type private Loan =
    { Route : CredentialRoute
      Terminal : TerminalId
      Lender : Lender }

/// What a `CONNECT` through the TCP door presents: the capability in its
/// `proxy-authorization`, which a client sends as `Basic` over the proxy URL's `user:password`
/// — the password is the capability, and the user is whatever the URL said. `None` for no
/// header, another scheme, or something that does not decode.
let presentedCapability (proxyAuthorization: string) : string option =
    match proxyAuthorization.Trim().Split ([| ' ' |], 2, StringSplitOptions.RemoveEmptyEntries) with
    | [| scheme; encoded |] when scheme.Equals ("Basic", StringComparison.OrdinalIgnoreCase) ->
        try
            let decoded = Text.Encoding.UTF8.GetString (Convert.FromBase64String (encoded.Trim ()))
            match decoded.IndexOf ':' with
            | -1 -> None
            | at -> Some (decoded.Substring (at + 1)) |> Option.filter (fun secret -> secret <> "")
        with _ -> None
    | _ -> None

/// Start the proxy on a TCP port of its own, with its trust bundle written to `trustFile`.
/// `egress` is where a host no route declares may be tunnelled (`Egress.internet`, outside a
/// suite). `upstream` is where a declared host is reached (`direct`, outside a suite);
/// `report` is where a fault goes that no client can be told about any more — once an
/// answer's head is out there is nothing left to say it on.
let start
    (addresses: string list list)
    (routes: CredentialRoute list)
    (handled: HandledRoute list)
    (egress: Egress)
    (upstream: string -> string)
    (trustFile: string)
    (report: string -> unit)
    : Async<Proxy> =
    let signer = mintAuthority ()
    let bundle = trustBundle signer
    // Written before anything can be told where it is, and replaced whole: a sandbox that
    // read half a bundle would trust half the internet.
    Fs.writeTextAtomic trustFile bundle
    let authorityDir = path.join (path.dirname trustFile, "proxy-authority")
    Fs.ensureDir authorityDir
    Fs.writeTextAtomic (path.join (authorityDir, subjectHashName authorityName)) (forge.pki.certificateToPem signer.Certificate)
    let mutable contexts : Map<string, SecureContext> = Map.empty
    let contextFor (host: string) =
        match Map.tryFind host contexts with
        | Some context -> context
        | None ->
            let context = mintLeaf signer host
            contexts <- Map.add host context contexts
            context

    /// Live loans, by stand-in.
    let mutable live : Map<string, Loan> = Map.empty
    /// Returned loans, by stand-in — one per terminal and route, so the table stays the size
    /// of the session's terminals and not of its history.
    let mutable returned : Map<string, Loan> = Map.empty

    let retireWhere (returning: Loan -> bool) =
        let back = live |> Map.filter (fun _ loan -> returning loan)
        returned <-
            returned
            |> Map.filter (fun _ held ->
                not (back |> Map.exists (fun _ loan -> loan.Terminal = held.Terminal && loan.Route = held.Route)))
        for KeyValue (standIn, loan) in back do
            returned <- Map.add standIn loan returned
        live <- live |> Map.filter (fun _ loan -> not (returning loan))

    let answer (res: ServerResponse) (status: int) (message: string) =
        res.writeHead (status, [ ResponseHeader.ContentType "application/json"; ResponseHeader.CacheControl "no-store" ])
        res.``end`` (refusalBody message)

    let owner (lender: Lender) = CredentialFor.token lender.Owner

    /// Carry one request up and its answer back, with `authorization` as decided. Answers
    /// the upstream's status, or `None` when no answer came and nothing has been written.
    let forward (host: string) (withheld: string list) (req: IncomingMessage) (res: ServerResponse) (authorization: string option) : Async<int option> =
        Async.FromContinuations (fun (cont, _, _) ->
            // ONE answer, whatever arrives first: an upstream that errors after its response
            // ended would otherwise resume the caller twice.
            let mutable settled = false
            let finish outcome =
                if not settled then
                    settled <- true
                    cont outcome
            let up =
                httpRequest
                    (upstream host + req.url)
                    req.``method``
                    (upstreamHeaders withheld (req.headerEntries ()) authorization)
                    (fun reply ->
                        res.relayHead (reply.statusCode, downstreamHeaders (reply.headerEntries ()))
                        reply.pipe res
                        reply.onEnd (fun () -> finish (Some reply.statusCode))
                        reply.onError (fun _ ->
                            res.destroy ()
                            finish (Some reply.statusCode)))
            up.onError (fun error ->
                if res.headersSent then
                    res.destroy ()
                    report (sprintf "the credential proxy lost %s mid-answer: %s" host (StreamError.describe error))
                    finish (Some 0)
                else
                    finish None)
            req.onError (fun _ -> up.destroy ())
            req.pipe up)

    /// Carry one request up with `authorization` as decided, then `after` its status; a host
    /// that did not answer is said in words.
    let carry (host: string) (withheld: string list) (req: IncomingMessage) (res: ServerResponse) (authorization: string option) (after: int -> Async<unit>) =
        async {
            match! forward host withheld req res authorization with
            | None -> answer res 502 (sprintf "%s could not be reached from this session" host)
            | Some status -> do! after status
        }

    /// One carry, its fault said to the client while it still can be, and reported after.
    let run (host: string) (res: ServerResponse) (work: Async<unit>) =
        Async.StartImmediate (
            async {
                try
                    do! work
                with e ->
                    if not res.headersSent then answer res 502 (sprintf "the credential proxy failed: %s" e.Message)
                    else report (sprintf "the credential proxy failed after answering a request to %s: %s" host e.Message)
            }
        )

    /// One decrypted request to `host`, on `route`.
    let handle (host: string) (route: CredentialRoute) (req: IncomingMessage) (res: ServerResponse) =
        let authorization = headerOf req "authorization"
        let carry = carry host [] req res
        let run = run host res
        // A stand-in counts only on the route it was lent for: carried anywhere else it is the
        // worthless value it looks like, and goes up as one.
        let onRoute (loan: Loan) = loan.Route = route
        let standIn = authorization |> Option.bind presented
        let lent = standIn |> Option.bind (fun s -> Map.tryFind s live) |> Option.filter onRoute
        let given = standIn |> Option.bind (fun s -> Map.tryFind s returned) |> Option.filter onRoute
        match lent, given with
        | Some loan, _ ->
            run (
                async {
                    match! loan.Lender.Resolve () with
                    | None ->
                        answer
                            res
                            401
                            (sprintf
                                "%s has not connected %s. Connect it on the settings panel, then run the command again."
                                (owner loan.Lender)
                                route.Provider)
                    | Some token ->
                        let swapped = authorization |> Option.map (fun header -> header.Replace (standIn.Value, token))
                        do! carry swapped (fun status -> if status = 401 then loan.Lender.Refused () else async.Zero ())
                }
            )
        | None, Some loan ->
            answer
                res
                401
                (sprintf
                    "the %s credential lent to %s for that command has been returned. Run it as its own command."
                    route.Provider
                    (owner loan.Lender))
        // Nothing lent here: the client's own credential, or none, carried as it came.
        | None, None -> run (carry authorization (fun _ -> async.Zero ()))

    let refuseConnect (client: Duplex) (status: string) (extra: string) (message: string) =
        client.writeText (
            sprintf "HTTP/1.1 %s\r\ncontent-type: text/plain\r\n%sconnection: close\r\n\r\n%s\n" status extra message
        )
        client.finish ()

    /// A handled host's request from `sandbox`: the provider's. When the provider leaves it,
    /// a sandbox that the door carries to the internet sends it up as it came, with no
    /// credential and without what the provider withholds. The door refuses it for a sandbox
    /// that it carries to the handled routes alone.
    let handOver (host: string) (handled: HandledRoute) (carriage: Carriage) (sandbox: SandboxRef) (req: IncomingMessage) (res: ServerResponse) =
        if not (handled.Serve sandbox req res) then
            match carriage with
            | Carriage.Internet -> run host res (carry host handled.Withheld req res (headerOf req "authorization") (fun _ -> async.Zero ()))
            | Carriage.Confined policy when EgressPolicy.admits policy host 443 ->
                run host res (carry host handled.Withheld req res (headerOf req "authorization") (fun _ -> async.Zero ()))
            | Carriage.Confined _ ->
                answer
                    res
                    403
                    (sprintf
                        "this proxy carries sandbox '%s' to git on %s. The policy of the sandbox does not allow the rest of %s."
                        (SandboxRef.render sandbox)
                        host
                        host)
            | Carriage.Handled ->
                answer
                    res
                    403
                    (sprintf
                        "this proxy carries sandbox '%s' to git on %s and to nothing else there. Its own proxy carries it to the hosts that its policy allows."
                        (SandboxRef.render sandbox)
                        host)

    /// A declared or handled host's `CONNECT`: terminated here, and each request inside it
    /// answered by `serve`.
    let intercept (host: string) (serve: IncomingMessage -> ServerResponse -> unit) (client: Duplex) (head: Buffer) =
        client.writeText "HTTP/1.1 200 Connection Established\r\n\r\n"
        if head.length > 0 then client.unshift head
        let tls = Tls.terminate client (contextFor host)
        tls.onError ignore
        // One server per tunnel, so the host a request is answered for is the one the
        // CONNECT named — never the `Host` header the client put inside it.
        (createServer serve).serve tls

    /// Carry the bytes both ways to `address`, the one `host` was judged by. Answered only
    /// once the upstream is open, so an address that cannot be reached is a refusal the client
    /// can print rather than a tunnel that dies.
    let carryTo (address: string) (host: string) (port: int) (client: Duplex) (head: Buffer) =
        let upstream = connectTcp (port, address)
        let mutable opened = false
        upstream.onError (fun error ->
            if opened then client.destroy ()
            else refuseConnect client "502 Bad Gateway" "" (sprintf "%s:%d could not be reached: %s" host port (StreamError.describe error)))
        client.onError (fun _ -> upstream.destroy ())
        upstream.onceConnect (fun () ->
            opened <- true
            client.writeText "HTTP/1.1 200 Connection Established\r\n\r\n"
            if head.length > 0 then upstream.sink.writeBytes head |> ignore
            upstream.pipe client.sink
            client.pipe upstream.sink)

    /// Any other host's `CONNECT`, from a client that reaches the internet anyway: the bytes
    /// both ways, read by nobody.
    ///
    /// The internet, and only the internet. The name is resolved ONCE, every address it
    /// answers is judged (`egress.Refuse`), and the tunnel dials the first address that was
    /// judged, never the name again — so a second lookup cannot answer differently. Without
    /// this the door was a way from a container to anything this process can reach: the
    /// Manager, a session's port, a tailnet, the cloud metadata address.
    let tunnel (host: string) (port: int) (client: Duplex) (head: Buffer) =
        Async.StartImmediate (
            async {
                match! egress.Resolve host with
                | Error reason -> refuseConnect client "502 Bad Gateway" "" (sprintf "%s:%d could not be resolved: %s" host port reason)
                | Ok addresses ->
                    match egress.Refuse host addresses, addresses with
                    | Some reason, _ ->
                        refuseConnect
                            client
                            "403 Forbidden"
                            ""
                            (sprintf "this proxy carries a sandbox to the internet, not to this host or its networks: %s." reason)
                    | None, first :: _ -> carryTo first host port client head
                    | None, [] -> refuseConnect client "502 Bad Gateway" "" (sprintf "%s resolved to no address" host)
            })

    /// Where a confined sandbox may dial `host`: the address itself for an address, and for a
    /// name the addresses that its policy lets of those the name resolved to
    /// (`EgressPolicy.judge`). The proxy resolves the name ONCE, and dials an address that it
    /// judged.
    let confinedAddress (policy: EgressPolicy) (sandbox: SandboxRef) (host: string) (port: int) : Async<Result<string, int * string>> =
        async {
            if not (EgressPolicy.admits policy host port) then
                return
                    Error (
                        403,
                        sprintf
                            "the policy of sandbox '%s' does not allow %s:%d. Ask for the host in the sandbox's resources."
                            (SandboxRef.render sandbox)
                            host
                            port
                    )
            else
                let bare = host.Trim ([| '['; ']' |])
                match Address.parse bare with
                | Some _ -> return Ok bare
                | None ->
                    match! egress.Resolve host with
                    | Error reason -> return Error (502, sprintf "%s:%d could not be resolved: %s" host port reason)
                    | Ok addresses ->
                        match EgressPolicy.judge policy host port (egress.Own ()) addresses with
                        | first :: _, _ -> return Ok first
                        | [], [] -> return Error (502, sprintf "%s resolved to no address" host)
                        | [], whys ->
                            return
                                Error (
                                    403,
                                    sprintf
                                        "the policy of sandbox '%s' allows %s, but %s resolved to %s. This proxy does not dial it."
                                        (SandboxRef.render sandbox)
                                        host
                                        host
                                        (String.concat " / " whys)
                                )
        }

    /// A confined sandbox's `CONNECT` to a host that no handler takes: a tunnel to the address
    /// that its policy lets, or a refusal in words.
    let confinedTunnel (policy: EgressPolicy) (sandbox: SandboxRef) (host: string) (port: int) (client: Duplex) (head: Buffer) =
        Async.StartImmediate (
            async {
                match! confinedAddress policy sandbox host port with
                | Ok address -> carryTo address host port client head
                | Error (403, reason) -> refuseConnect client "403 Forbidden" "" reason
                | Error (_, reason) -> refuseConnect client "502 Bad Gateway" "" reason
            })

    let handledFor (host: string) =
        handled |> List.tryFind (fun h -> String.Equals (h.Host, host, StringComparison.OrdinalIgnoreCase))

    /// Capabilities admitted through the TCP door, and how far the door carries each, by sandbox.
    let mutable admitted : Map<SandboxRef, string * Carriage> = Map.empty
    /// The confined sandboxes that trust this authority (`Intercept`).
    let mutable trusting : Set<SandboxRef> = Set.empty

    let onPortConnect (request: ConnectRequest) (client: Duplex) (head: Buffer) =
        client.onError ignore
        let capability =
            request.headerEntries ()
            |> Array.tryPick (fun (name, value) ->
                match value with
                | HeaderValue.Single text when name = "proxy-authorization" -> presentedCapability text
                | _ -> None)
        let sandbox =
            capability
            |> Option.bind (fun held -> admitted |> Map.tryPick (fun sandbox (capability, carriage) -> if capability = held then Some (sandbox, carriage) else None))
        match sandbox with
        | Some (sandbox, carriage) ->
            match authority request.url with
            | None -> refuseConnect client "400 Bad Request" "" (sprintf "not a CONNECT target: %s" request.url)
            | Some (host, port) ->
                match carriage, routeFor routes host, handledFor host with
                | Carriage.Internet, Some route, _ -> intercept host (handle host route) client head
                | _, None, Some handled -> intercept host (handOver host handled carriage sandbox) client head
                | Carriage.Internet, None, None -> tunnel host port client head
                // A confined sandbox that trusts this authority has a route's host terminated,
                // and its stand-in swapped, as a container does. The route is its grant, so the
                // allowlist does not have to name the host.
                | Carriage.Confined _, Some route, None when Set.contains sandbox trusting -> intercept host (handle host route) client head
                // A host that a route declares goes as each other host: the sandbox is lent no
                // stand-in that this door swaps.
                | Carriage.Confined policy, _, _ -> confinedTunnel policy sandbox host port client head
                | Carriage.Handled, _, _ ->
                    refuseConnect
                        client
                        "403 Forbidden"
                        ""
                        (sprintf
                            "this proxy carries sandbox '%s' to %s and to no other host. Its own proxy carries it to the hosts that its policy allows."
                            (SandboxRef.render sandbox)
                            (handled |> List.map (fun h -> h.Host) |> String.concat ", "))
        | _ ->
            refuseConnect
                client
                "407 Proxy Authentication Required"
                "proxy-authenticate: Basic realm=\"yession\"\r\n"
                "this proxy admits a sandbox by the capability in the proxy URL it was given. This request carried no live capability."

    /// The host and the port of a request in absolute form (`http://host:port/path`), which a
    /// client sends to its proxy for plain HTTP. `None` for any other target.
    let absoluteTarget (url: string) : (string * int) option =
        if not (url.StartsWith "http://") then None
        else
            let rest = url.Substring 7
            let ends = rest.IndexOfAny [| '/'; '?'; '#' |]
            let named = if ends < 0 then rest else rest.Substring (0, ends)
            let withPort = if named.EndsWith "]" || not (named.Contains ":") then named + ":80" else named
            authority withPort

    /// A request that is not a `CONNECT`. A confined sandbox sends plain HTTP this way, and the
    /// door carries it as far as the sandbox's policy allows, to the address that it judged.
    /// The door refuses each other request: each other sandbox sends HTTPS alone.
    let onPortRequest (req: IncomingMessage) (res: ServerResponse) =
        let carriage =
            headerOf req "proxy-authorization"
            |> Option.bind presentedCapability
            |> Option.bind (fun held -> admitted |> Map.tryPick (fun sandbox (capability, carriage) -> if capability = held then Some (sandbox, carriage) else None))
        match carriage, absoluteTarget req.url with
        | Some (sandbox, Carriage.Confined policy), Some (host, port) ->
            Async.StartImmediate (
                async {
                    match! confinedAddress policy sandbox host port with
                    | Error (status, reason) -> answer res status reason
                    | Ok address ->
                        let up =
                            httpRequestPinned
                                req.url
                                [| address |]
                                req.``method``
                                (upstreamHeaders [] (req.headerEntries ()) (headerOf req "authorization"))
                                None
                                (fun reply ->
                                    res.relayHead (reply.statusCode, downstreamHeaders (reply.headerEntries ()))
                                    reply.pipe res
                                    reply.onError (fun _ -> res.destroy ()))
                        up.onError (fun error ->
                            if res.headersSent then res.destroy ()
                            else answer res 502 (sprintf "%s:%d could not be reached: %s" host port (StreamError.describe error)))
                        req.onError (fun _ -> up.destroy ())
                        req.pipe up
                }
            )
        | Some (_, Carriage.Confined _), None -> answer res 400 (sprintf "not a request in absolute form: %s" req.url)
        | None, _ -> answer res 407 "this proxy admits a sandbox by the capability in the proxy URL it was given. This request carried no live capability."
        | Some _, _ -> answer res 405 "this proxy carries only HTTPS, through CONNECT."
    let serve () =
        let server = createServer onPortRequest
        server.onConnect (Func<_, _, _, _> onPortConnect)
        server
    async {
        let! doors = openDoors "the credential proxy" serve addresses
        return
            { PortAt = doors.PortAt
              Open = doors.Open
              Admit =
                fun backend sandbox ->
                    match Carriage.forBackend backend, Map.tryFind sandbox admitted with
                    | Error reason, _ -> Error (sprintf "sandbox '%s' is not admitted: %s" (SandboxRef.render sandbox) reason)
                    | Ok _, Some (capability, _) -> Ok capability
                    | Ok carriage, None ->
                        let capability = randomSecret().Replace ("-", "")
                        admitted <- Map.add sandbox (capability, carriage) admitted
                        Ok capability
              Confine =
                fun sandbox policy ->
                    let capability =
                        match Map.tryFind sandbox admitted with
                        | Some (capability, _) -> capability
                        | None -> randomSecret().Replace ("-", "")
                    admitted <- Map.add sandbox (capability, Carriage.Confined policy) admitted
                    capability
              Intercept = fun sandbox -> trusting <- Set.add sandbox trusting
              Dismiss =
                fun sandbox ->
                    admitted <- Map.remove sandbox admitted
                    trusting <- Set.remove sandbox trusting
              TrustBundle = bundle
              TrustFile = trustFile
              AuthorityDir = authorityDir
              Lend =
                fun route terminal lender ->
                    retireWhere (fun loan -> loan.Terminal = terminal && loan.Route = route)
                    let standIn = "ysn_" + randomSecret().Replace ("-", "")
                    live <- Map.add standIn { Route = route; Terminal = terminal; Lender = lender } live
                    standIn
              Retire = fun terminal -> retireWhere (fun loan -> loan.Terminal = terminal)
              Close = doors.Close }
    }

// --- what a sandbox and a block are given ------------------------------------------------------

/// What a connection's `api` route forwards into a sandbox on `backend`. Docker and the
/// unconfined host reach the internet directly, and reach this proxy only through the TCP door
/// by a URL their declaration asks for (`${proxy.https}`, `Admit`) — so there is nothing to
/// set up for them here, and what they are lent is what they declared.
///
/// srt is refused. Its sandbox is the session's `default`: a minimal place to check a repo out
/// and commit, which takes GitHub by `git` through the gateway and nothing more. Under srt a
/// Go client such as `gh` failed every request on macOS, because srt blocks the trust service
/// that Go asks when `SSL_CERT_FILE` is not set. Node there cannot resolve `localhost`, the
/// name in srt's own proxy URL. Refused in words, so a `uses:` says why at the start, and a
/// `wants:` is had by its other routes and goes without this one, as a want does.
///
/// A seatbelt sandbox gets the route when this proxy is its egress (`seatbeltEgress`,
/// `Carriage.Confined`). Its clients then reach a route's host through the door, and the door
/// swaps a stand-in there for a sandbox that trusts this authority (`Proxy.Intercept`). `gh`
/// works there when `SSL_CERT_FILE` names the trust bundle. Measured on macOS 26 with gh
/// 2.103.3: with the variable, Go reads the file and not the trust service. Without the
/// variable, Go asks the trust service, which the profile blocks. When srt's proxy is its
/// egress, this function refuses the route, because srt's proxy cannot reach this door.
let forwardApi (seatbeltEgress: bool) (backend: SandboxBackend) : WorkSandboxes.CredentialForwarding =
    match backend with
    | SrtBackend ->
        WorkSandboxes.CredentialForwarding.Unforwardable
            "an srt sandbox takes a connection by git alone. The api route (gh, the credential proxy) is for a container sandbox. A container sandbox reaches the proxy by '${proxy.https}'."
    | SeatbeltBackend when not seatbeltEgress ->
        WorkSandboxes.CredentialForwarding.Unforwardable
            "a seatbelt sandbox takes the api route only when the credential proxy is its egress. The operator sets YESSION_SESSION_SEATBELT_EGRESS=yession for that. Until then it takes a connection by git alone."
    | SeatbeltBackend
    | HostBackend
    | DockerBackend -> WorkSandboxes.CredentialForwarding.Forwarded WorkSandboxes.Provision.empty

/// What one block is lent on `route`: a fresh stand-in, in each of `variables` — the same
/// stand-in in each, so the block's requests are one loan whichever variable a tool happened
/// to read. Nothing at all for no variables: a loan nobody could read is one not worth minting.
let lend (proxy: Proxy) (route: CredentialRoute) (variables: string list) (terminal: TerminalId) (lender: Lender) : BlockEnv =
    match List.distinct variables with
    | [] -> BlockEnv.none
    | variables ->
        let standIn = proxy.Lend route terminal lender
        { BlockEnv.GitConfig = None
          BlockEnv.Vars = variables |> List.map (fun name -> name, Some standIn) }

/// Where a container sees what the proxy gives it to trust: the bundle and the authority's
/// directory, mounted read-only. Fixed rather than following the host's paths, because a
/// container's filesystem is its image's and the session's data directory means nothing there.
let private inContainer = "/run/yession/proxy"

/// Where a seatbelt sandbox dials the proxy: its door on loopback. Not the name that
/// `Sandboxes.hostAddressFrom` gives seatbelt, which is for a listener its own proxy carries
/// it to. The sandbox dials this door directly, past that proxy, and a profile admits a
/// loopback port (`SeatbeltAllow.dialLoopback`) and not a name.
let private loopbackDoor (proxy: Proxy) : Sandboxes.HostDoor option =
    proxy.PortAt "127.0.0.1" |> Option.map (fun port -> { Sandboxes.HostDoor.Host = "127.0.0.1"; Sandboxes.HostDoor.Port = port })

/// What the proxy provides a sandbox on `backend` that asked for `asked`, reaching the proxy at
/// `door` (`Sandboxes.hostDoorFrom`) — each value as THIS sandbox sees it, and what it needs
/// to use them. A seatbelt sandbox reaches it at `loopbackDoor` instead. It gets the rule its
/// profile must hold to dial it, and the reads of the files it must trust. An srt sandbox is
/// refused, saying why: it does not get the api route (`forwardApi`), so nothing should ask
/// on its behalf. One that did is told so rather than handed paths to a proxy it has no way to.
let provide
    (proxy: Proxy)
    (backend: SandboxBackend)
    (door: Sandboxes.HostDoor option)
    (sandbox: SandboxRef)
    (asked: ProxyValue list)
    : Result<Map<ProxyValue, EnvTemplate> * WorkSandboxes.Provision, string> =
    let seen (hostPath: string) (containerPath: string) : string * WorkSandboxes.Provision =
        match backend with
        | DockerBackend ->
            containerPath,
            { WorkSandboxes.Provision.empty with
                Binds = [ { From = hostPath; At = containerPath; Mode = ResourceMountMode.Read } ] }
        // Its profile confines reads, so it gets the read.
        | SeatbeltBackend -> hostPath, { WorkSandboxes.Provision.empty with Reads = [ hostPath ] }
        | HostBackend
        | SrtBackend -> hostPath, WorkSandboxes.Provision.empty
    let text (written: string, given: WorkSandboxes.Provision) : EnvTemplate * WorkSandboxes.Provision =
        [ TemplatePart.Literal written ], given
    let one (value: ProxyValue) : Result<EnvTemplate * WorkSandboxes.Provision, string> =
        match value with
        | ProxyValue.CaFile ->
            // A seatbelt sandbox told to trust the authority has its route hosts terminated
            // when the proxy is its egress (`Proxy.Intercept`). A container's always are.
            if backend = SeatbeltBackend then proxy.Intercept sandbox
            Ok (text (seen proxy.TrustFile (inContainer + "/bundle.pem")))
        | ProxyValue.CaDir -> Ok (text (seen proxy.AuthorityDir (inContainer + "/authority")))
        | ProxyValue.Https ->
            let door, dial =
                match backend with
                | SeatbeltBackend ->
                    let door = loopbackDoor proxy
                    door, (door |> Option.map (fun door -> [ SeatbeltAllow.dialLoopback door.Port ]) |> Option.defaultValue [])
                | DockerBackend
                | HostBackend
                | SrtBackend -> door, []
            match door with
            | None ->
                Error (sprintf "sandbox '%s' has no way to reach this host. No proxy URL can work from it." (SandboxRef.render sandbox))
            | Some door ->
                // A container's backend writes in the address of this host when it starts the
                // container (`DockerSandbox.hostAlias`). The door's host is a name, which a
                // client that resolves by DNS alone cannot find.
                let host =
                    match backend with
                    | DockerBackend -> TemplatePart.ThisHost
                    | SeatbeltBackend
                    | HostBackend
                    | SrtBackend -> TemplatePart.Literal door.Host
                proxy.Admit backend sandbox
                |> Result.map (fun capability ->
                    [ TemplatePart.Literal (sprintf "http://yession:%s@" capability)
                      host
                      TemplatePart.Literal (sprintf ":%d" door.Port) ],
                    { WorkSandboxes.Provision.empty with SeatbeltRules = dial })
    match backend with
    | SrtBackend ->
        Error (
            sprintf
                "sandbox '%s' is confined by srt. srt takes a connection by git alone. The credential proxy is for a container sandbox."
                (SandboxRef.render sandbox)
        )
    | SeatbeltBackend
    | HostBackend
    | DockerBackend ->
        asked
        |> List.distinct
        |> List.fold
            (fun acc value ->
                acc
                |> Result.bind (fun (values, provision) ->
                    one value
                    |> Result.map (fun (text, given) -> Map.add value text values, WorkSandboxes.Provision.merge provision given)))
            (Ok (Map.empty, WorkSandboxes.Provision.empty))

/// The session's proxy, as a sandbox registry asks it: `provide` for each sandbox's backend and
/// the door that sandbox reaches the proxy at, of the proxy's ports (`doorOf`), and a sandbox
/// forgotten through the TCP door when it leaves.
let provider
    (proxy: Proxy)
    (backendOf: SandboxRef -> SandboxBackend)
    (doorOf: (string -> int option) -> SandboxRef -> Sandboxes.HostDoor option)
    : WorkSandboxes.ProxyProvider =
    { Provide = fun sandbox asked -> provide proxy (backendOf sandbox) (doorOf proxy.PortAt sandbox) sandbox asked
      Release = proxy.Dismiss
      Confine =
        fun sandbox entries ->
            match EgressPolicy.ofEntries entries, loopbackDoor proxy with
            | Error reason, _ -> Error (sprintf "sandbox '%s' has an allowlist that this proxy cannot hold: %s" (SandboxRef.render sandbox) reason)
            | Ok _, None -> Error "the credential proxy has no door on loopback. A seatbelt sandbox dials it there."
            | Ok policy, Some door -> Ok { SeatbeltProxy.Port = door.Port; SeatbeltProxy.Token = proxy.Confine sandbox policy } }
