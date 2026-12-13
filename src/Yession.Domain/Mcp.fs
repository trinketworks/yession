namespace Yession.Domain.Tools

open Yession.Domain

/// MCP (Model Context Protocol) tool descriptors, in the standard `Tool` / `ListToolsResult`
/// shapes. What the SESSION's MCP client decodes a server's `tools/list` into (Plan 17): the
/// session is the client, so this is a reply it receives, not a payload the Manager pushes.
/// Pagination (`nextCursor`) is intentionally omitted — a device provider's tool list is
/// short and static, and paging it would be machinery with no producer.
///
/// Qualified because these are MCP's own field names: anything else modelling the same spec
/// carries the same four, and the serial example does — as any provider written against the
/// spec would. The suite references that example, so both label sets reach one file, and a
/// bare construction there would silently build whichever was declared last.
[<RequireQualifiedAccess>]
type McpTool =
    { /// The tool's unique name — the MCP call target (`Tool.name`).
      Name : string
      /// Human-readable title (`Tool.title`), when the server provides one.
      Title : string option
      /// Human-readable description (`Tool.description`).
      Description : string option
      /// The tool's input JSON Schema — verbatim MCP `Tool.inputSchema` (a JSON object). Kept
      /// as raw JSON text so any schema passes the boundary losslessly; the wire codec embeds
      /// it as a real JSON object, not a quoted string.
      InputSchema : string }

/// The MCP tool list — the standard `ListToolsResult` (its `tools` array).
type McpToolList = { Tools : McpTool list }

module McpToolList =
    let empty : McpToolList = { Tools = [] }

// ---------------------------------------------------------------------------------------
// Declaring a server.
//
// The operator declares one in the host's profile (`mcp:` in the file that
// `YESSION_SESSION_RESOURCES` names), and every session on the host gets it from boot. The
// session reads that file itself, as it reads the resources beside it: a server is a fact
// about this host, like a path or a device, and only the operator names one. Neither an agent
// nor a peer can.
//
// There is no per-session audience. A session id is not a thing an operator writes in a file,
// and a server one person wants in one session is that person's to connect, not the host's.
// ---------------------------------------------------------------------------------------

/// How to reach it. One case, because HTTP is the only transport this round. A DU rather than
/// a bare url because a stdio server (deliberately later) changes who owns the PROCESS rather
/// than merely where it is.
type McpTransport =
    | McpHttp of url: string

module McpTransport =

    let describe =
        function
        | McpHttp url -> url

/// One server, as the operator described it.
///
/// There is deliberately no `Headers` or credential field. A profile is a file on the host in
/// the clear, and a credential belongs in Connections/Secrets, which already own who may read
/// one and inject it. The absence is the point: a field that exists gets filled in.
type McpServerRef =
    { Name : McpServerName
      Transport : McpTransport
      /// One sentence, for the humans, or None when the operator gave none. NOT sent to the
      /// model — the model reads the tool descriptions the server itself supplies, which is a
      /// separate trust problem.
      Description : string option }

/// The servers one session has. Names are unique by construction: the profile keys them by
/// name, so two servers cannot claim one tool namespace (`ToolRegistry.merge` refuses that
/// as a bug).
type McpServerSet = { Servers : McpServerRef list }

module McpServerSet =

    let empty : McpServerSet = { Servers = [] }

    let names (set: McpServerSet) : McpServerName list = set.Servers |> List.map (fun s -> s.Name)

// ---------------------------------------------------------------------------------------
// Talking to one (Plan 17, step 3).
//
// The envelopes, and only the envelopes. Everything below is a value with a codec and no
// idea a socket exists, which is what lets the whole protocol be tested without one — the
// Host supplies the POSTing, the retry policy and the connection bookkeeping.
// ---------------------------------------------------------------------------------------

module McpProtocol =

    /// The revision we speak. Sent on `initialize`; a server that answers with one we do
    /// not know is recorded as unreachable rather than argued with.
    [<Literal>]
    let Version = "2025-06-18"

    /// The header a server uses to name a session it wants us to keep quoting, and the one
    /// we echo the negotiated revision back on.
    [<Literal>]
    let SessionIdHeader = "mcp-session-id"

    [<Literal>]
    let VersionHeader = "mcp-protocol-version"

/// One JSON-RPC request. `Params` is raw JSON text for the same reason a tool's arguments
/// are: what is inside is the callee's business, and a per-method record would make this
/// module know every method there will ever be.
type JsonRpcRequest =
    { Id : int
      Method : string
      Params : string option }

/// What came back. `JsonRpcResult`'s payload is raw JSON text, decoded by whoever knows
/// what the method answers.
///
/// A NOTIFICATION gets no response at all, which is why `notifications/initialized` is a
/// separate call on the client rather than a request with an id nobody answers.
type JsonRpcResponse =
    | JsonRpcResult of id: int * result: string
    | JsonRpcFailure of id: int option * code: int * message: string

/// What `initialize` answered, reduced to what we use.
///
/// `capabilities` is dropped because we ask for nothing conditional on it — we call
/// `tools/list` and find out. `instructions` is dropped DELIBERATELY: MCP lets a server
/// return prose intended for the model's system prompt, and that is a prompt-injection
/// surface in its most direct form — a string from an external process, concatenated ahead
/// of everything the operator wrote. Tool descriptions we cannot avoid (the model must read
/// them to call anything); this we can, so we do.
type McpHandshake =
    { ProtocolVersion : string
      ServerName : string option
      ServerVersion : string option }

/// What `tools/call` answered, flattened. MCP returns a list of content blocks; the model
/// reads text, so text is what is kept and anything else is named rather than dropped
/// silently.
///
/// `IsError` is the TOOL's own failure flag — a call that reached a tool and went badly.
/// That is `ToolCallOk` in our record with text saying so, and it is not the same thing as
/// a JSON-RPC error, which means the call never reached a tool at all.
type McpCallResult =
    { Text : string
      IsError : bool
      /// The result's `_meta`, verbatim, when it had one — raw JSON text, carried the way
      /// `McpTool.InputSchema` is carried, so a boundary type does not have to know what
      /// every key in it means. Exactly one key is read (Plan 19's stream offer); the rest
      /// crosses and is ignored.
      Meta : string option }

/// How one declared server is actually doing, from the process that is actually connected
/// to it. What the `mcp_servers` query reports, and the reason there is no add-time
/// reachability probe: a second MCP client answering this question worse.
type McpServerStatus =
    | McpConnected of tools: int
    /// Not there, or not speaking. Retried on a backoff forever — a device unplugged now
    /// may be plugged in later — so this is a state, never a terminal failure.
    | McpUnreachable of reason: string

module McpServerStatus =

    let describe =
        function
        | McpConnected _ -> "connected"
        | McpUnreachable _ -> "unreachable"

    let toolCount =
        function
        | McpConnected count -> count
        | McpUnreachable _ -> 0

/// One row of what a session can see about its servers.
type McpServerHealth =
    { Server : McpServerRef
      Status : McpServerStatus }

// ---------------------------------------------------------------------------------------
// A set that changes is a fact a later turn needs (Plan 17, step 4).
// ---------------------------------------------------------------------------------------

module McpNotes =

    /// What this session was LAST TOLD it had, folded from its own events.
    ///
    /// The comparison basis is the log rather than an in-memory previous set, and that is
    /// the whole design of this: a boot emits nothing (the registry is simply built), a
    /// reconnect emits nothing, a process restart emits nothing — and only a genuine change
    /// by the operator produces a note. Comparing against memory would re-announce
    /// everything after every restart, which is exactly the noise that teaches people to
    /// stop reading the timeline.
    let announced (events: SessionEvent seq) : Set<string> =
        events
        |> Seq.fold
            (fun known event ->
                match event with
                | SessionEvent.McpServerAvailable m -> Set.add (McpServerName.value m.Name) known
                | SessionEvent.McpServerUnavailable m -> Set.remove (McpServerName.value m.Name) known
                | _ -> known)
            Set.empty

    /// The notes a newly resolved set owes, given what was announced before. Names only,
    /// in a stable order, so a caller mints one `MessageId` per note and appends.
    ///
    /// Note that this is about the DECLARATION, not the connection: a server that is
    /// declared but unreachable is still announced, because the declaration is what
    /// changed and its reachability is the query's business. A provider that dies
    /// mid-session moves a status and produces no note at all.
    let delta (announced: Set<string>) (resolved: McpServerSet) : McpServerName list * McpServerName list =
        let now = resolved.Servers |> List.map (fun s -> s.Name)
        let nowNames = now |> List.map McpServerName.value |> Set.ofList
        let gained = now |> List.filter (fun name -> not (Set.contains (McpServerName.value name) announced))
        let lost =
            Set.difference announced nowNames
            |> Set.toList
            |> List.choose (fun name ->
                match McpServerName.create name with
                | Ok name -> Some name
                // A name in the log that no longer parses can only mean the charset was
                // tightened under a live session. There is nothing to announce about a
                // server nobody can declare any more, so it is dropped rather than crashing
                // a fold that every client runs.
                | Error _ -> None)
        gained, lost
