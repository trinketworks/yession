module Yession.Host.McpConnect

// A person adding their own MCP server, from the address they typed: the session's half of
// docs/decisions/2026-12-14-a-person-may-name-an-mcp-url.md.
//
// Four writes, each about the caller's own connection. `probe` asks the server what it wants
// (nothing, a key, or a sign-in) and says so; `connect` stores an open server or one that
// takes a key; `signIn` begins the broker's flow for one that signs in by OAuth; `disconnect`
// removes it. The address and the credential are one connection entry (`McpConnectionEntry`),
// so one disconnect takes both. A sign-in's entry is the NOTE the flow was begun with, which
// the broker keeps beside the grant and gives back on every resolve
// (`ControlWire.ConnectionBeginRequest.Note`, read by `McpClient.entryOfResolved`): the
// token alone does not say what server it is for.
//
// Every address is held to the rule a turn's dial is (`McpPeoplePolicy.judge`, then what the
// name resolves to, `McpClient.routeFor`), and every request goes by the route that judged
// it. Who may: the cookie's owner (`ownerOf`), never a peer.

open Fable.Core
open Fable.NodeExtras
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Tools
open Yession.Domain.Access
open Yession.Manager
open Yession.Session
open Yession.App
open Yession.App.Codecs
open Yession.Host.Interop

/// What a probe found. `McpProbeAnswered` is what the page is told; this keeps the plan a
/// sign-in is begun from, which the page is never sent.
[<RequireQualifiedAccess>]
type Probed =
    | Open
    | KeyNeeded of reason: string
    | SignInNeeded of McpSignInPlan
    | Unreachable of reason: string
    | Refused of reason: string

module Probed =

    let answered (probed: Probed) : McpProbeAnswered =
        match probed with
        | Probed.Open -> McpProbeAnswered.Open
        | Probed.KeyNeeded reason -> McpProbeAnswered.KeyNeeded reason
        | Probed.SignInNeeded plan -> McpProbeAnswered.SignInNeeded plan.Issuer
        | Probed.Unreachable reason -> McpProbeAnswered.Unreachable reason
        | Probed.Refused reason -> McpProbeAnswered.Refused reason

/// How a person's server, and every address it leads to, is reached: the route for an
/// address, or why it may not be dialled (`McpClient.routeFor`).
type Route = string -> Async<Result<McpRoute, McpUrlRefusal>>

/// A refusal of the route as the page reads it. A name that does not resolve is a server
/// that cannot be reached, which another try may change; the rest are the rule's, which no
/// key or sign-in does.
let private refusedOrUnreached (refusal: McpUrlRefusal) : Probed =
    match refusal with
    | McpUrlRefusal.Unresolved _ -> Probed.Unreachable (McpUrlRefusal.describe refusal)
    | _ -> Probed.Refused (McpUrlRefusal.describe refusal)

/// A document fetch for discovery (`McpSignIn.discover`'s `get`), by the route its address
/// is judged to.
let private getBy (route: Route) (url: string) : Async<Result<int * string, string>> =
    async {
        match! route url with
        | Error refusal -> return Error (McpUrlRefusal.describe refusal)
        | Ok routed ->
            match! McpClient.sendOver routed Fetch.Types.HttpMethod.GET url [ "accept", "application/json" ] None with
            | Http.Answered (response, body) -> return Ok (response.Status, body)
            | Http.Unreachable reason -> return Error reason
    }

/// What a person's server wants, from an unauthenticated `initialize`: an answer is an open
/// server; a 401 or 403 is one that wants a credential, and its challenge and metadata say
/// whether it signs in by OAuth (`McpSignIn.discover`) or wants a key. Asked once, and never
/// left open: no session is kept with a server nobody has added yet.
let probe (policy: McpPeoplePolicy) (route: Route) (url: string) : Async<Probed> =
    async {
        match McpPeoplePolicy.judge policy url with
        | Error refusal -> return Probed.Refused (McpUrlRefusal.describe refusal)
        | Ok () ->
            match! route url with
            | Error refusal -> return refusedOrUnreached refusal
            | Ok routed ->
                let body =
                    Codec.toString
                        McpRpc.request
                        { Id = 0
                          Method = "initialize"
                          Params = Some (McpRpc.initializeParams Version.current) }
                let headers = McpClient.postHeaders "" McpProtocol.Version
                match! McpClient.sendOver routed Fetch.Types.HttpMethod.POST url headers (Some body) with
                | Http.Unreachable reason -> return Probed.Unreachable reason
                | Http.Answered (response, said) when response.Status >= 200 && response.Status < 300 ->
                    match McpClient.replyTo 0 "initialize" said with
                    | Ok (JsonRpcResult _) -> return Probed.Open
                    | Ok (JsonRpcFailure (_, code, message)) ->
                        return Probed.Unreachable (sprintf "initialize failed (%d): %s" code message)
                    | Error reason -> return Probed.Unreachable (sprintf "did not answer as an MCP server: %s" reason)
                | Http.Answered (response, _) when response.Status = 401 || response.Status = 403 ->
                    let challenge =
                        match Http.headerOf "www-authenticate" response with
                        | "" -> None
                        | header -> Some header
                    match! McpSignIn.discover policy (getBy route) url challenge with
                    | Ok plan -> return Probed.SignInNeeded plan
                    | Error failure -> return Probed.KeyNeeded (McpSignInFailure.describe failure)
                | Http.Answered (response, _) -> return Probed.Unreachable (sprintf "the server answered %d" response.Status)
    }

/// The credential owner behind a browser request, or `None` for a peer, who adds nothing
/// (`CredentialOwner.ofPrincipal`). A deployment that attributes nobody is its own owner, as
/// for every other connection (`ClaudeConnection.ownerOf`).
let ownerOf (identity: CookieIdentity) : CredentialOwner option =
    match PeerAttribution.credential identity.Attribution with
    | CredentialFor.Person principal -> CredentialOwner.ofPrincipal principal
    | CredentialFor.Deployment -> Some LocalOwner

/// Where a choice of scope puts a person's server: "mine", every session of theirs; or
/// "session", this one.
let reachOf (sessionId: SessionId) (choice: string) : Result<McpReach, string> =
    match choice with
    | "mine" -> Ok McpReach.AllMySessions
    | "session" -> Ok (McpReach.ThisSession sessionId)
    | other -> Error (sprintf "unknown scope choice '%s' (expected 'session' or 'mine')" other)

/// The scope choice a stored connection is listed under for this caller, or `None` for one
/// that is not theirs nor this session's: this session's own is "session", theirs is "mine".
let private scopeChoiceOf (sessionId: SessionId) (owner: CredentialOwner) (scope: SecretScope) : string option =
    if scope = SessionScope sessionId then Some "session"
    elif scope = CredentialOwner.scope owner then Some "mine"
    else None

/// The caller's own MCP servers and this session's, as the Connections page lists them, from
/// the statuses the Manager streams. Names and health only: what each one's address is and
/// what tools it offers are in the stored value, which is spent by a turn and by nothing
/// else. A peer has none.
let panelFor
    (sessionId: SessionId)
    (statuses: unit -> ConnectionStatus list)
    (identity: CookieIdentity)
    : McpPanel =
    match ownerOf identity with
    | None -> { Rows = []; Owner = OwnedByUser }
    | Some owner ->
        { Rows =
            statuses ()
            |> List.choose (fun status ->
                match McpConnection.serverOfName status.Id.Name, scopeChoiceOf sessionId owner status.Id.Scope with
                | Some server, Some scope ->
                    CredentialRow.ofStatus (Some status)
                    |> Option.map (fun row -> { McpRow.Server = server; Scope = scope; Credential = row })
                | _ -> None)
            // By name, then this session's before theirs: the order a turn's precedence
            // reads them in (`McpConnection.scopesFor`).
            |> List.sortBy (fun row -> McpServerName.value row.Server, (if row.Scope = "session" then 0 else 1))
          Owner = SharedOwner.ofCredentialOwner owner }

/// What a connection would join, for `McpResolution.admit`: the host's servers, and the
/// caller's other connections that their turns here reach under a different scope. The same
/// name at the same scope is the same connection, replaced. Only a name is asked of what is
/// taken, so a stored connection stands in without its address being read.
let taken
    (sessionId: SessionId)
    (party: CredentialFor)
    (host: McpServerRef list)
    (stored: ConnectionId list)
    (target: ConnectionId)
    : McpResolvedServer list =
    let scopes = McpConnection.scopesFor sessionId party
    let others =
        stored
        |> List.filter (fun id -> id <> target && List.contains id.Scope scopes)
        |> List.choose (fun id ->
            McpConnection.serverOfName id.Name
            |> Option.map (fun server ->
                { Server = { Name = server; Transport = McpHttp ""; Description = None }
                  Source = McpSource.Connection (id, McpAuthHeader.authorization) }))
    (host |> List.map (fun server -> { Server = server; Source = McpSource.Host })) @ others

/// What the session needs to act on a person's server. Injected, so a test drives it
/// against fake servers and a recording broker.
type Deps =
    { SessionId : SessionId
      Policy : McpPeoplePolicy
      Route : Route
      /// The operator's servers, whose names a person's cannot take.
      Host : McpServerRef list
      /// The connections this session can see, by id (the Manager's status stream).
      Stored : unit -> ConnectionId list
      Connections : ControlClient.SessionConnections }

/// The connection a write names, admitted: a name, an address the rule allows, and a name
/// nobody this person reaches holds.
let private admitted
    (deps: Deps)
    (owner: CredentialOwner)
    (party: CredentialFor)
    (body: McpRequest)
    (header: McpAuthHeader)
    : Result<McpConnection, string> =
    match body.Name, body.Url with
    | None, _ -> Error "missing name"
    | _, None -> Error "missing url"
    | Some rawName, Some url ->
        match McpServerName.create rawName, reachOf deps.SessionId body.Scope with
        | Error e, _ -> Error e
        | _, Error e -> Error e
        | Ok server, Ok reach ->
            let connection = McpConnection.add owner reach server { Url = url.Trim (); Header = header }
            let target = McpConnection.id connection
            McpResolution.admit deps.Policy (taken deps.SessionId party deps.Host (deps.Stored ()) target) connection
            |> Result.mapError McpRefusal.describe
            |> Result.map (fun () -> connection)

let private entryJson (endpoint: McpEndpoint) (credential: string option) : string =
    Codec.toString (Codec.mcpConnectionEntry Codec.string) { Endpoint = endpoint; Credential = credential }

/// Store an open server, or one that takes a key: the whole entry, as the value.
let connect (deps: Deps) (owner: CredentialOwner) (party: CredentialFor) (body: McpRequest) : Async<Result<unit, string>> =
    async {
        let header =
            match body.Header |> Option.map (fun h -> h.Trim ()) with
            | None
            | Some "" -> Ok McpAuthHeader.authorization
            | Some raw -> McpAuthHeader.create raw
        let key =
            match body.Key |> Option.map (fun k -> k.Trim ()) with
            | None -> Ok None
            | Some "" -> Error "the key is blank"
            | Some k -> Ok (Some k)
        match header, key with
        | Error e, _
        | _, Error e -> return Error e
        | Ok header, Ok key ->
            match admitted deps owner party body header with
            | Error e -> return Error e
            | Ok connection ->
                return! deps.Connections.Put (McpConnection.id connection) (entryJson connection.Endpoint key)
    }

/// Begin signing in to a server that signs in by OAuth. The server is asked again here, not
/// taken from the page: what is begun is what this session found. The two endpoints the
/// broker posts to are dialled-checked first, as the server is, so what they resolve to now
/// is judged; the broker's own post is not yet pinned (the ADR's consequences).
let signIn
    (deps: Deps)
    (owner: CredentialOwner)
    (party: CredentialFor)
    (body: McpRequest)
    : Async<Result<ControlWire.ConnectionBeginResponse, string>> =
    async {
        match admitted deps owner party body McpAuthHeader.authorization with
        | Error e -> return Error e
        | Ok connection ->
            match! probe deps.Policy deps.Route connection.Endpoint.Url with
            | Probed.SignInNeeded plan ->
                let! token = deps.Route plan.TokenUrl
                let! registration = deps.Route plan.RegistrationUrl
                match token, registration with
                | Error refusal, _
                | _, Error refusal -> return Error (McpUrlRefusal.describe refusal)
                | Ok _, Ok _ ->
                    let request =
                        { McpSignIn.beginRequest (McpConnection.id connection) plan with
                            Note = Some (entryJson connection.Endpoint None) }
                    return! deps.Connections.Begin request
            | Probed.Open -> return Error "this server is open: it needs no sign-in"
            | Probed.KeyNeeded reason -> return Error (sprintf "this server cannot be signed in to from here: %s" reason)
            | Probed.Unreachable reason
            | Probed.Refused reason -> return Error reason
    }

/// Remove a person's server: its address and its credential are one entry.
let disconnect (deps: Deps) (owner: CredentialOwner) (body: McpRequest) : Async<Result<bool, string>> =
    async {
        match body.Name |> Option.map McpServerName.create, reachOf deps.SessionId body.Scope with
        | None, _ -> return Error "missing name"
        | Some (Error e), _
        | _, Error e -> return Error e
        | Some (Ok server), Ok reach ->
            let connection = McpConnection.add owner reach server { Url = ""; Header = McpAuthHeader.authorization }
            return! deps.Connections.Disconnect (McpConnection.id connection)
    }

/// Whether a person's own server may be used while they are away. Only "mine" takes a grant,
/// as for every connection: this session's own works with nobody signed in already.
let offline (deps: Deps) (owner: CredentialOwner) (body: McpRequest) : Async<Result<unit, string>> =
    async {
        match body.Name |> Option.map McpServerName.create, body.Offline with
        | None, _ -> return Error "missing name"
        | Some (Error e), _ -> return Error e
        | _, None -> return Error "missing offline choice"
        | Some (Ok server), Some choice ->
            let target : ConnectionId =
                { Scope = CredentialOwner.scope owner; Name = McpConnection.storageName server }
            return! deps.Connections.SetOffline target choice
    }

let private respondJson (res: ServerResponse) (status: int) (json: string) =
    res.writeHead (status, [ ResponseHeader.ContentType "application/json"; ResponseHeader.CacheControl "no-store" ])
    res.``end`` json

let private respondText (res: ServerResponse) (status: int) (text: string) =
    res.writeHead (status, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
    res.``end`` text

/// Build the /mcp/* route handler. Composes into `Signalling.start` extra routes.
let routes
    (deps: Deps)
    (auth: SessionAuth.Auth)
    // The path this session is served under (`""` at an origin root).
    (mount: string)
    : IncomingMessage -> ServerResponse -> bool =
    fun req res ->
        match SessionRoute.parseUnder mount req.``method`` (req.url.Split('?').[0]) with
        | Some (Mcp action) ->
            match auth.IdentityOf req with
            | None -> respondText res 401 "unauthorized"
            | Some identity ->
                match ownerOf identity with
                | None -> respondText res 403 "only a signed-in person may connect a server"
                | Some owner ->
                    let party = PeerAttribution.credential identity.Attribution
                    let answer (outcome: Result<string, string>) =
                        match outcome with
                        | Ok json -> respondJson res 200 json
                        | Error e -> respondText res 400 e
                    readBody req (fun raw ->
                        match Codec.fromString McpRequest.codec (if raw.Trim () = "" then "{}" else raw) with
                        | Error e -> respondText res 400 (sprintf "malformed request: %s" e)
                        | Ok body ->
                            Async.StartImmediate (
                                async {
                                    match action with
                                    | McpAction.Probe ->
                                        match body.Url with
                                        | None -> respondText res 400 "missing url"
                                        | Some url ->
                                            let! probed = probe deps.Policy deps.Route (url.Trim ())
                                            answer (Ok (Codec.toString McpProbeAnswered.codec (Probed.answered probed)))
                                    | McpAction.Connect ->
                                        let! outcome = connect deps owner party body
                                        answer (outcome |> Result.map (fun () -> Codec.toString WriteAccepted.codec WriteAccepted))
                                    | McpAction.SignIn ->
                                        let! outcome = signIn deps owner party body
                                        answer (
                                            outcome
                                            |> Result.map (fun begun ->
                                                Codec.toString
                                                    AuthorizeBegun.codec
                                                    { AuthorizeBegun.AuthorizeUrl = begun.AuthorizeUrl
                                                      AuthorizeBegun.State = begun.State }))
                                    | McpAction.Offline ->
                                        let! outcome = offline deps owner body
                                        answer (outcome |> Result.map (fun () -> Codec.toString WriteAccepted.codec WriteAccepted))
                                    | McpAction.Disconnect ->
                                        let! outcome = disconnect deps owner body
                                        answer (
                                            outcome
                                            |> Result.map (fun existed ->
                                                Codec.toString DisconnectAnswered.codec { DisconnectAnswered.Existed = existed }))
                                }))
            true
        | Some _
        | None -> false
