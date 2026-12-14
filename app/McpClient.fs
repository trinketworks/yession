module Yession.Host.McpClient

// The session as an MCP client (Plan 17, step 3).
//
// Plan 16 settled that the SESSION talks to a declared server, not the Manager, and this is
// that half. It is an ordinary MCP client over Streamable HTTP — deliberately ordinary,
// because the point of the whole plan is that a provider can be anyone's. Nothing here is
// Yession-shaped except which servers it is pointed at.
//
// The split follows the repo's existing one: the envelopes are Thoth codecs in the Domain
// (testable with no socket), and what lives here is the POSTing, the header bookkeeping and
// the connection lifecycle. That is the same division `Sse.fs` draws.

open System
open Fable.Core
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Terminals
open Yession.Domain.Tools
open Yession.Domain.Access
open Yession.Session

/// What one POST came back as.
type private PostOutcome =
    { /// Did the request REACH the server? `false` is a transport failure (nothing
      /// listening, DNS, a socket dropped); an HTTP error status is `Reached = true` with
      /// that status.
      Reached : bool
      Status : int
      /// `mcp-session-id` off the reply, or "" when it carried none.
      Session : string
      Body : string
      Reason : string }

/// The headers one JSON-RPC POST carries.
///
/// `accept` names both content types the spec allows a Streamable HTTP server to answer
/// with — a server picks, and a client that offered only one would work against half of
/// them.
///
/// The session and protocol headers are sent only when there is one to send: a server that
/// has not named a session is not quoted an empty one back.
let postHeaders (session: string) (protocol: string) : (string * string) list =
    [ yield "content-type", "application/json"
      yield "accept", "application/json, text/event-stream"
      if not (String.IsNullOrEmpty session) then yield "mcp-session-id", session
      if not (String.IsNullOrEmpty protocol) then yield "mcp-protocol-version", protocol ]

/// Why a POST produced no frame to read, or `None` when it did.
///
/// `"404"` is addressed to the caller rather than to a person: a 404 is a RESTARTED
/// provider rather than a failure, and only a caller in the middle of a request knows
/// whether re-handshaking and retrying is the right response to that.
let postFailure (reached: bool) (status: int) (reason: string) : string option =
    if not reached then Some reason
    elif status = 404 then Some "404"
    elif status < 200 || status >= 300 then Some (sprintf "the server answered %d" status)
    else None

/// One request to a server, by the route decided for it: as the url is written, which is
/// every host server and a person's whose host is an address or whose request a proxy
/// carries, or pinned to the addresses a person's server's name was judged at
/// (`McpRoute.decide`). What `post` sends a frame over, and what `McpConnect` asks a server
/// it has not connected to yet with.
let sendOver
    (route: McpRoute)
    (verb: Fetch.Types.HttpMethod)
    (url: string)
    (headers: (string * string) list)
    (body: string option)
    : Async<Http.Attempt<string>> =
    match route with
    | McpRoute.AsWritten ->
        Http.text
            url
            [ yield Fetch.Types.RequestProperties.Method verb
              yield Http.headers headers
              match body with
              | Some text -> yield Fetch.Types.RequestProperties.Body (U3.Case3 text)
              | None -> () ]
    | McpRoute.Pinned addresses ->
        Http.textOver
            (Http.Transport.Pinned addresses)
            url
            ({ Method = verb
               Headers = headers
               Body = body
               Signal = None }
             : Http.Request)

/// POST one JSON-RPC frame and hand back the status, the response headers we care about,
/// and the body. Distinct from `Interop.postText` because all three matter: a `404` is a
/// restarted provider rather than a failure, and `mcp-session-id` is what a stateful server
/// asks us to quote back. `route` is how the request reaches its server (`sendOver`).
let private post (route: McpRoute) (url: string) (auth: (string * string) option) (session: string) (protocol: string) (body: string) : Async<PostOutcome> =
    async {
        let headers = postHeaders session protocol @ Option.toList auth
        let! attempt = sendOver route Fetch.Types.HttpMethod.POST url headers (Some body)
        match attempt with
        | Http.Answered (response, text) ->
            return
                { Reached = true
                  Status = response.Status
                  Session = Http.headerOf "mcp-session-id" response
                  Body = text
                  Reason = "" }
        | Http.Unreachable reason ->
            return { Reached = false; Status = 0; Session = ""; Body = ""; Reason = reason }
    }

/// Streamable HTTP lets a server answer a POST with either `application/json` or an SSE
/// stream. A JSON body is the one frame; a stream is one frame per event, and the response
/// is not necessarily the first — notifications and server requests may precede it.
let private framesOf (body: string) : string list =
    let trimmed = body.Trim ()
    if trimmed.StartsWith "{" || trimmed.StartsWith "[" then [ trimmed ]
    else
        trimmed.Replace("\r\n", "\n").Split ([| "\n\n" |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose Sse.dataOf
        |> Array.toList

/// The response to request `id` out of a POST's body, or an `Error` naming `method` when the
/// body held none — never a guess at some other frame. We do not open the optional GET
/// stream (see below), so the response rides this body or does not exist.
let replyTo (id: int) (method: string) (body: string) : Result<JsonRpcResponse, string> =
    match McpRpc.replyTo id (framesOf body) with
    | Some found -> Ok found
    | None -> Error (sprintf "the reply to %s held no response to request %d" method id)

/// A live connection to one server. Everything mutable about talking to it lives here, so
/// the connection map below holds values rather than coordinating state.
type private Connection =
    { Server : McpServerRef
      /// The header a person's credential rides in, as this turn resolved it
      /// (`McpAuthHeader.carry`), or `None` for the host's servers, which take none. Set at
      /// the start of each turn that reaches it (`people`), so it is never older than the
      /// last resolve.
      mutable Auth : (string * string) option
      /// How this turn's requests reach the server (`McpRoute.decide`): as written for the
      /// host's servers, and for a person's whatever this turn's dial decided, set with
      /// `Auth`, so a request never goes by a route older than the last check.
      mutable Route : McpRoute
      /// The status of the last POST that reached the server, so a refusal of the credential
      /// (401, 403) can be told from any other failure without reading prose.
      mutable LastStatus : int
      mutable SessionId : string
      mutable NextId : int
      mutable Tools : ToolDescriptor list
      mutable Status : McpServerStatus }

/// Every server this session currently has, and the tools they answer with. One value the
/// composition holds; a set frame goes in, and what a turn's registry is built from comes
/// out.
type McpConnections =
    { /// Reconcile against a newly resolved set. Unchanged servers keep their connection
      /// (and their `Mcp-Session-Id`); new ones are handshaked; removed ones are dropped.
      Apply : McpServerSet -> Async<unit>
      /// The foreign registries, one per CONNECTED server, ready for
      /// `ToolRegistry.mergeAll`. A server that is down contributes nothing and fails
      /// nothing — the agent simply does not have those tools.
      Registries : unit -> ToolRegistry list
      /// How each declared server is doing, in declaration order. What the `mcp_servers`
      /// query reports.
      Health : unit -> McpServerHealth list
      /// Re-ask every declared server what it has. `true` when anything moved — a server
      /// came up, went away, or changed its tool list — so a caller knows to invalidate
      /// the query and nothing redraws on a tick where nothing happened.
      ///
      /// This is the whole liveness story, and it replaces the GET stream the plan
      /// considered. Two things it buys that a one-shot connect cannot:
      ///
      ///   * a provider that is not there when its declaration arrives — started later,
      ///     restarted, or a device host that came back — is picked up. A bounded backoff
      ///     gives up; hardware does not stay gone on a schedule.
      ///   * a tool list that CHANGES while attached is noticed, which is what a provider
      ///     needs to be able to grow tools as devices are plugged in.
      Poll : unit -> Async<bool> }

module McpConnections =

    /// A session that was given no servers, and the composition default. Not an error
    /// state: a host with nothing declared is the ordinary host.
    let none : McpConnections =
        { Apply = fun _ -> async { return () }
          Registries = fun () -> []
          Health = fun () -> []
          Poll = fun () -> async { return false } }

/// How often a session re-asks its servers what they have.
///
/// One mechanism rather than two: an earlier draft retried the FIRST connect on a
/// `Resilience` backoff and left everything after it to a GET stream we did not open, which
/// meant a provider that appeared thirty seconds late was unreachable for the rest of the
/// session. The poll is that backoff's steady state and the stream's replacement at once, so
/// there is one answer to "when does this notice" instead of two that can disagree.
///
/// Ten seconds is chosen against a HUMAN plugging something in: long enough that a handful
/// of sessions do not hammer a provider, short enough that "I plugged it in, ask again"
/// is not advice anyone has to give.
///
/// And the GET stream stays unopened, not merely unbuilt. `list_changed` lands within one
/// interval anyway, resources and prompts are unused, a long call's progress notifications
/// ride the POST's own SSE response, and server→client requests are unsupported — so a
/// stream alongside this poll would be two mechanisms noticing one fact. Nor can it replace
/// the poll, which is also reachability, reconnect and the provider that appears thirty
/// seconds late, and which a conforming server may refuse outright. Skipping the poll for a
/// streamed connection is the only route back to one mechanism and is worse: it assumes
/// every provider counts an open stream as liveness, which is exactly the assumption
/// `examples/jumpstarter` had to be fixed for.
let PollInterval = System.TimeSpan.FromSeconds 10.0

// ---- talking to one server ------------------------------------------------------------
//
// Each takes the connection it talks over and holds nothing else, so the host's servers
// (`create`) and a person's (`people`) are talked to by the same code: the only difference
// between them is whether a credential rides along, and that is on the connection.

let private urlOf (server: McpServerRef) =
    match server.Transport with
    | McpHttp url -> url

// ---- one request ----------------------------------------------------------------
//
// Answers `Error` for anything that is not a decoded JSON-RPC result: a transport
// failure, a non-2xx status, a body with no response to THIS request, or a JSON-RPC
// error frame. The 404-means-restarted case is handled a level up, because only a caller
// that is in the middle of a request knows whether re-handshaking and retrying is the
// right response.
let private request (connection: Connection) (method: string) (parameters: string option) : Async<Result<string, string>> =
    async {
        let id = connection.NextId
        connection.NextId <- id + 1
        let body = Codec.toString McpRpc.request { Id = id; Method = method; Params = parameters }
        let! outcome = post connection.Route (urlOf connection.Server) connection.Auth connection.SessionId McpProtocol.Version body
        if outcome.Reached then connection.LastStatus <- outcome.Status
        match postFailure outcome.Reached outcome.Status outcome.Reason with
        | Some failure -> return Error failure
        | None ->
            // A server that names a session wants it quoted on everything after.
            if outcome.Session <> "" then connection.SessionId <- outcome.Session
            match replyTo id method outcome.Body with
            | Error e -> return Error e
            | Ok (JsonRpcFailure (_, code, message)) ->
                return Error (sprintf "%s failed (%d): %s" method code message)
            | Ok (JsonRpcResult (_, result)) -> return Ok result
    }

/// A notification: a method with no id, so the server does not answer. Its outcome is
/// not inspected beyond reachability — there is nothing to inspect.
let private notify (connection: Connection) (method: string) : Async<unit> =
    async {
        let! _ =
            post connection.Route (urlOf connection.Server) connection.Auth connection.SessionId McpProtocol.Version (McpRpc.notification method)
        return ()
    }

// ---- the lifecycle ----------------------------------------------------------------

/// One of a server's tools as a descriptor. `foreign`, which is what suppresses argument
/// recording: we did not write this schema and cannot trust it to mark its own secrets.
let private foreignOf (connection: Connection) (tool: McpTool) : ToolDescriptor =
    ToolDescriptor.foreign
        (McpServerName.value connection.Server.Name)
        tool.Name
        (Option.toObj tool.Description)
        tool.InputSchema

/// MCP's lifecycle, unmodified: `initialize`, then `notifications/initialized` (the
/// spec requires it before ordinary requests, and a provider that enforces it will
/// reject `tools/list` without one), then the tools.
///
/// We declare NO client capabilities. A client that declared `sampling` would be
/// offering the provider a way to drive the model, which is the opposite of what a
/// proxied server is for.
let private handshake (connection: Connection) : Async<Result<ToolDescriptor list, string>> =
    async {
        connection.SessionId <- ""
        let initialize = McpRpc.initializeParams Version.current
        match! request connection "initialize" (Some initialize) with
        | Error e -> return Error e
        | Ok result ->
            match Codec.fromString McpRpc.handshake result with
            | Error e -> return Error (sprintf "could not read the handshake: %s" e)
            | Ok handshake when handshake.ProtocolVersion <> McpProtocol.Version ->
                // A refusal, recorded as this server's status — not an exception, and
                // not a session that fails to boot.
                return
                    Error (
                        sprintf
                            "the server speaks MCP %s and we speak %s"
                            handshake.ProtocolVersion
                            McpProtocol.Version)
            | Ok _ ->
                do! notify connection "notifications/initialized"
                match! request connection "tools/list" None with
                | Error e -> return Error e
                | Ok listed ->
                    match Codec.fromString McpRpc.toolList listed with
                    | Error e -> return Error (sprintf "could not read the tool list: %s" e)
                    | Ok list -> return Ok (list.Tools |> List.map (foreignOf connection))
    }

/// One tool call, with the one retry the plan allows. A `404` on a session id is the
/// provider saying it RESTARTED, which is a handshake rather than an outage: re-run the
/// lifecycle once and retry the call. A second `404` is a failure and is reported as
/// one, so a genuinely broken provider cannot loop.
let private callTool (connection: Connection) (name: string) (arguments: string) : Async<Result<ToolAnswer, string>> =
    let parameters = McpRpc.callParams name arguments
    let read (result: string) =
        match Codec.fromString McpRpc.callResult result with
        | Error e -> Error (sprintf "could not read what %s answered: %s" name e)
        // A tool that RAN and went badly is `Ok` with text saying so — the model is
        // meant to read it and choose differently. Only a call that never reached a
        // tool is an `Error`.
        | Ok answer ->
            let text = McpRpc.toolText answer
            // A stream the provider offered (Plan 19). Admitted HERE because this is
            // where the server's declared url is known — the thing an offered url has
            // to agree with — and never in the terminal manager, which would have to be
            // told which server an offer came from to ask the same question.
            match answer.Meta |> Option.bind McpRpc.streamOffer with
            | None -> Ok (ToolAnswer.text text)
            | Some offer ->
                let fallback = sprintf "%s/%s" (McpServerName.value connection.Server.Name) name
                match StreamOffer.admit (McpTransport.describe connection.Server.Transport) (StreamOffer.named fallback offer) with
                | Ok admitted -> Ok { ToolAnswer.text text with Stream = Some admitted }
                | Error reason ->
                    // Said in the answer rather than logged: a stream that will not open
                    // is a fact the model has to act on, and silence would read as a
                    // terminal that simply has not appeared yet.
                    Ok (ToolAnswer.text (text + "\n\nThis session refused the stream that was offered: " + reason))
    async {
        match! request connection "tools/call" (Some parameters) with
        | Ok result -> return read result
        | Error "404" ->
            match! handshake connection with
            | Error e ->
                connection.Status <- McpUnreachable e
                return Error e
            | Ok tools ->
                connection.Tools <- tools
                connection.Status <- McpConnected (List.length tools)
                match! request connection "tools/call" (Some parameters) with
                | Ok result -> return read result
                | Error "404" -> return Error "the server keeps forgetting its session; giving up on this call"
                | Error e -> return Error e
        | Error e -> return Error e
    }

/// Bring one connection up, or record why not. ONE attempt: a failure is not terminal
/// because the poll comes back, so retrying here would be the same waiting done twice.
/// Every outcome updates the status rather than logging — what an operator sees is the
/// `mcp_servers` query.
///
/// Returns whether the registry moved, which is what the poll reports upward.
let private connect (connection: Connection) : Async<bool> =
    async {
        let before = connection.Tools
        match! handshake connection with
        | Ok tools ->
            connection.Tools <- tools
            connection.Status <- McpConnected (List.length tools)
            return tools <> before
        | Error e ->
            connection.Tools <- []
            connection.Status <- McpUnreachable e
            return not (List.isEmpty before)
    }

/// Re-ask a server that is already connected. Cheaper than `connect` — no re-handshake,
/// so its `Mcp-Session-Id` survives — and a `404` means it restarted underneath us,
/// which is the one case that does re-handshake.
let private refresh (connection: Connection) : Async<bool> =
    async {
        let before = connection.Tools
        match! request connection "tools/list" None with
        | Error "404" -> return! connect connection
        | Error e ->
            connection.Tools <- []
            connection.Status <- McpUnreachable e
            return not (List.isEmpty before)
        | Ok listed ->
            match Codec.fromString McpRpc.toolList listed with
            | Error e ->
                connection.Tools <- []
                connection.Status <- McpUnreachable (sprintf "could not read the tool list: %s" e)
                return not (List.isEmpty before)
            | Ok list ->
                let tools = list.Tools |> List.map (foreignOf connection)
                connection.Tools <- tools
                connection.Status <- McpConnected (List.length tools)
                return tools <> before
    }

/// The foreign registries of the connections that answered with tools: one per server, its
/// name the namespace. A server that is down contributes nothing and fails nothing.
let private registriesOf (connections: Connection list) : ToolRegistry list =
    connections
    |> List.filter (fun c -> not (List.isEmpty c.Tools))
    |> List.map (fun connection ->
        ToolRegistry.ofNamespace
            (McpServerName.value connection.Server.Name)
            connection.Tools
            (fun call -> callTool connection call.Name call.Arguments))

/// A connection not yet talked to.
let private fresh (server: McpServerRef) : Connection =
    { Server = server
      Auth = None
      Route = McpRoute.AsWritten
      LastStatus = 0
      SessionId = ""
      NextId = 1
      Tools = []
      Status = McpUnreachable "not connected yet" }

/// Build the connection manager.
let create () : McpConnections =
    // Declaration order is the set's order, which is the operator's order — preserved so
    // the query's rows do not shuffle between reads.
    let mutable connections : Connection list = []

    /// One tick. Every declared server, connected or not — a server that is down is asked
    /// again (it may have come back) and one that is up is re-listed (its tools may have
    /// grown). Sequential rather than parallel: a handful of loopback servers is not worth
    /// the concurrency, and one slow provider delaying the next tick is the correct
    /// backpressure.
    let poll () : Async<bool> =
        async {
            let mutable moved = false
            for connection in connections do
                let! changed =
                    match connection.Status with
                    | McpConnected _ -> refresh connection
                    | McpUnreachable _ -> connect connection
                if changed then moved <- true
            return moved
        }

    // ---- reconciling a set frame ------------------------------------------------------

    let apply (set: McpServerSet) : Async<unit> =
        async {
            let existing = connections
            // Unchanged servers KEEP their connection. Rebuilding every client because one
            // was added would drop `Mcp-Session-Id`s and re-run handshakes for servers
            // nothing happened to — and a device claim behind one of them is not something
            // to churn. A server counts as unchanged only if its whole ref matches: a url
            // an operator corrected IS a different server.
            let arrived = ResizeArray ()
            // Rebuilt in the SET's order, which is the operator's order, so the query's rows
            // do not shuffle between reads.
            connections <-
                set.Servers
                |> List.map (fun server ->
                    match existing |> List.tryFind (fun c -> c.Server = server) with
                    | Some connection -> connection
                    | None ->
                        let connection = fresh server
                        arrived.Add connection
                        connection)
            // A removed server's connection is simply dropped, and its tools leave the
            // registry at the next turn. There is nothing to close: Streamable HTTP holds no
            // socket between requests, and we open no GET stream — and nothing closes a
            // terminal. The control leg and a data leg a provider offered have separate
            // lifetimes, joined one way by the attach ticket: withdrawing a server means no
            // NEW stream can be acquired from it, never that bytes already flowing stop. A
            // terminal outlives the declaration that produced it, and closing one does not
            // disturb this connection.
            for connection in arrived do
                let! _ = connect connection
                ()
        }

    let registries () : ToolRegistry list = registriesOf connections

    { Apply = apply
      Registries = registries
      Health = fun () -> connections |> List.map (fun c -> { Server = c.Server; Status = c.Status })
      Poll = poll }

// ---------------------------------------------------------------------------------------
// A person's own servers.
//
// The host's servers are everyone's and are polled for the session's life. A person's are
// theirs, and are talked to only inside a turn that person starts: the credential is
// released for one agent turn (`/control/connections/resolve`, docs/technical-design.md §3),
// and a poll between turns would be spending it with nobody's turn running. So a person's
// server is resolved, dialled and listed at the start of each of their turns, and its tools
// are that turn's alone (`McpResolution.resolve`). They are not in the `mcp_servers` query
// either, which every person in the session reads: Alice's servers are not Bob's to see.
// ---------------------------------------------------------------------------------------

/// One of a person's servers as a turn resolved it: the connection it is stored as, the
/// server (its name, its url), and the header its credential rides in for this turn, or
/// `None` for an open server.
type PersonServer =
    { Connection : ConnectionId
      Server : McpServerRef
      Auth : (string * string) option }

/// Why a person's server gave a turn nothing: one line for the session's log, naming the
/// server and never its credential.
type PersonServerFault = { Server : McpServerName; Reason : string }

module PersonServerFault =

    let describe (fault: PersonServerFault) : string =
        sprintf "%s: %s" (McpServerName.value fault.Server) fault.Reason

/// A person's servers, talked to turn by turn.
type McpPeople =
    { /// Bring each of a turn's servers up, reusing the client an earlier turn made for the
      /// same connection at the same url (and so its `Mcp-Session-Id`), and answer the
      /// registries of those that answered with tools, and why each of the rest did not.
      ForTurn : PersonServer list -> Async<ToolRegistry list * PersonServerFault list> }

module McpPeople =

    /// A session with no way to resolve a connection: nobody's servers.
    let none : McpPeople = { ForTurn = fun _ -> async { return [], [] } }

/// Build the person-server clients.
///
/// `mayDial` is asked before every turn's first word to a server: the url passed the policy
/// when it was resolved (`McpPeoplePolicy.judge`), and this is where what its name RESOLVES
/// to is judged (`McpPeopleDial.judge`), which only a lookup can know, and where the route
/// the turn's requests take is decided (`McpRoute`): pinned to what was judged, so nothing
/// resolves the name a second time. `refused` is told when
/// a server answers a credential with 401 or 403, the one fact about its health only the
/// side spending it learns, so the person is asked to sign in again rather than finding
/// their tools gone without a word.
let people
    (mayDial: string -> Async<Result<McpRoute, string>>)
    (refused: ConnectionId -> string -> Async<unit>)
    : McpPeople =
    // By connection, not by server name: two people may each have a `linear`, and their
    // clients are two clients with two credentials.
    let mutable clients : Map<ConnectionId, Connection> = Map.empty

    let forTurn (servers: PersonServer list) : Async<ToolRegistry list * PersonServerFault list> =
        async {
            let registries = ResizeArray ()
            let faults = ResizeArray ()
            for server in servers do
                // The same connection at a url its owner has since changed is a different
                // server, as a host server whose url an operator corrected is.
                let client =
                    match Map.tryFind server.Connection clients with
                    | Some client when client.Server = server.Server -> client
                    | _ ->
                        let client = fresh server.Server
                        clients <- Map.add server.Connection client clients
                        client
                client.Auth <- server.Auth
                client.LastStatus <- 0
                let fault reason = faults.Add { Server = server.Server.Name; Reason = reason }
                match! mayDial (urlOf server.Server) with
                | Error reason ->
                    client.Tools <- []
                    client.Status <- McpUnreachable reason
                    fault reason
                | Ok route ->
                    client.Route <- route
                    let! _ =
                        match client.Status with
                        | McpConnected _ -> refresh client
                        | McpUnreachable _ -> connect client
                    match client.Status with
                    | McpConnected _ -> registries.AddRange (registriesOf [ client ])
                    | McpUnreachable reason ->
                        fault reason
                        if server.Auth.IsSome && (client.LastStatus = 401 || client.LastStatus = 403) then
                            do!
                                refused
                                    server.Connection
                                    (sprintf "%s refused this credential (%d)" (McpServerName.value server.Server.Name) client.LastStatus)
            return List.ofSeq registries, List.ofSeq faults
        }

    { ForTurn = forTurn }

/// Whether a person's server may be dialled now, and how (`McpRoute.decide`). Its name is
/// looked up (`lookup`) and every address it answers is judged (`McpPeopleDial.judge`), so a
/// public name that points at this host's own network is refused unless the operator opened
/// it. A dial no proxy carries (`proxied`) is then pinned to the addresses judged, and a name
/// that does not resolve here is refused rather than left to the dial to resolve: the dial
/// would be asking the resolver again, and its second answer is the one nobody judged.
///
/// Through a proxy the proxy resolves the name, so the request goes as written. An answer
/// here is still judged when there is one, but the proxy's own resolver decides what it
/// reaches; what its networks hold is the operator's to keep it from, as srt's does.
let routeFor
    (policy: McpPeoplePolicy)
    (proxied: string -> bool)
    (lookup: string -> Async<Result<string list, string>>)
    (url: string)
    : Async<Result<McpRoute, McpUrlRefusal>> =
    async {
        match McpPeopleDial.nameToResolve url with
        | None -> return Ok McpRoute.AsWritten
        | Some name ->
            let! looked = lookup name
            return McpRoute.decide policy url (proxied url) looked
    }

/// `routeFor`, with why it refused said as a person reads it: what a turn's dial is told.
let mayDial
    (policy: McpPeoplePolicy)
    (proxied: string -> bool)
    (lookup: string -> Async<Result<string list, string>>)
    (url: string)
    : Async<Result<McpRoute, string>> =
    async {
        let! routed = routeFor policy proxied lookup url
        return routed |> Result.mapError McpUrlRefusal.describe
    }

/// What one resolve of an MCP connection holds, as the entry it stands for. A key or an open
/// server was put as the whole entry, so the value is the entry. A sign-in's value is the
/// grant's access token, and the entry (its address, `Credential = None`) is the note the
/// sign-in was begun with (`McpConnect.beginSignIn`), so the token is that entry's credential.
let entryOfResolved (value: string) (note: string option) : Result<McpConnectionEntry<string>, string> =
    match note with
    | None -> Codec.fromString (Codec.mcpConnectionEntry Codec.string) value
    | Some note ->
        Codec.fromString (Codec.mcpConnectionEntry Codec.string) note
        |> Result.map (fun entry -> { entry with Credential = Some value })

/// A turn's person servers: the MCP connections in `stored` that `party` reaches in
/// `sessionId`, each resolved through `resolve` (the per-turn route) and read as the entry it
/// was stored as (`entryOfResolved`), then admitted beside the host's (`McpResolution.resolve`),
/// with the header each one's credential rides in.
///
/// Only the connections the party reaches are resolved. Another person's are never asked
/// for: the Manager would refuse them, and asking would be this session trying.
///
/// Answers the servers and, for the session's log, why each connection the party reaches
/// and does not get was left out: unreadable, or refused by the resolve (a name already
/// taken, a url the operator has since closed).
let turnServers
    (policy: McpPeoplePolicy)
    (sessionId: SessionId)
    (party: CredentialFor)
    (host: McpServerRef list)
    (stored: ConnectionId list)
    (resolve: ConnectionId -> Async<Result<ConnectionKind * string * string option, string>>)
    : Async<PersonServer list * PersonServerFault list> =
    async {
        let scopes = McpConnection.scopesFor sessionId party
        let reached =
            stored
            |> List.filter (fun id -> List.contains id.Scope scopes)
            |> List.choose (fun id -> McpConnection.serverOfName id.Name |> Option.map (fun server -> id, server))
        let opened = ResizeArray ()
        let faults = ResizeArray ()
        for id, server in reached do
            match! resolve id with
            | Error reason -> faults.Add { Server = server; Reason = sprintf "could not be read: %s" reason }
            | Ok (_, value, note) ->
                match entryOfResolved value note with
                | Error reason -> faults.Add { Server = server; Reason = sprintf "is not a server this session can read: %s" reason }
                | Ok entry -> opened.Add ({ Scope = id.Scope; Server = server; Endpoint = entry.Endpoint }, entry.Credential)
        let credentials = opened |> Seq.map (fun (connection, credential) -> McpConnection.id connection, credential) |> Map.ofSeq
        let resolution = McpResolution.resolve policy sessionId party host (opened |> Seq.map fst |> List.ofSeq)
        let servers =
            resolution.Servers
            |> List.choose (fun resolved ->
                match resolved.Source with
                | McpSource.Host -> None
                | McpSource.Connection (id, header) ->
                    Some
                        { Connection = id
                          Server = resolved.Server
                          Auth = Map.tryFind id credentials |> Option.flatten |> Option.map (McpAuthHeader.carry header) })
        let refused =
            resolution.Refused
            |> List.map (fun (connection, refusal) -> { Server = connection.Server; Reason = McpRefusal.describe refusal })
        return servers, List.ofSeq faults @ refused
    }

// ---------------------------------------------------------------------------------------
// Observability, for free (Plan 17, step 4).
//
// A QUERY, so registering it IS the UI change: `queriesSection` maps over whatever the
// session declared, and the WCAG floor is already held once in `queryValueView` for every
// query that will ever exist. No panel to write, no route to add.
//
// It is also the answer to "how does an operator find out they typo'd a url" — which is
// why there is no add-time reachability probe. A probe would be a second MCP client
// answering, worse, a question the process that is actually connected answers exactly.
// ---------------------------------------------------------------------------------------

let queryName : QueryName =
    match QueryName.create "mcp_servers" with
    | Ok name -> name
    | Error e -> failwithf "mcp servers query name: %s" e

let private queryDef : QueryDef =
    { Name = queryName
      Title = "MCP servers"
      Description =
        "The MCP servers this session was given. Each row shows where the server is, whether \
         this session is connected to it, and how many tools it contributes. The rows come from \
         the connections themselves. An unreachable server is thus a row that says so. It is not absent."
      Shape =
        Rows
            [ QueryColumn.create "name" "name"
              QueryColumn.create "transport" "address"
              QueryColumn.create "status" "status"
              QueryColumn.create "tools" "tools"
              QueryColumn.create "description" "description" ]
      Legend = [] }

/// Register the session's servers as a query. It takes a GETTER for the same reason the
/// sandboxes query does: the query surface is composed before the Host is started, and the
/// Host is what builds the connections.
let query (current: unit -> McpConnections) : Queries.QueryRegistration =
    { Def = queryDef
      Read =
        fun () ->
            async {
                return
                    Ok (RowsOf (
                        (current ()).Health ()
                        |> List.map (fun health ->
                            [ "name", CellText (McpServerName.value health.Server.Name)
                              "transport", CellText (McpTransport.describe health.Server.Transport)
                              // The STATUS word, and — when it is bad news — why. An
                              // operator reading "unreachable" learns nothing they can act
                              // on; "unreachable: ECONNREFUSED" names the typo.
                              "status",
                              CellText (
                                  match health.Status with
                                  | McpConnected _ -> "connected"
                                  | McpUnreachable reason -> sprintf "unreachable: %s" reason)
                              "tools", CellText (string (McpServerStatus.toolCount health.Status))
                              "description",
                              (match health.Server.Description with
                               | None -> CellAbsent
                               | Some description -> CellText description) ])))
            } }
