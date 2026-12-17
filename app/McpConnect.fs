module Yession.Host.McpConnect

// A person adding their own MCP server, from the address they typed: the session's half of
// docs/decisions/2026-12-14-a-person-may-name-an-mcp-url.md.
//
// Four writes, each about the caller's own server. `probe` asks the server what it wants
// (nothing, a key, or a sign-in) and says so; `connect` declares an open server or one that
// takes a key; `signIn` declares one that signs in by OAuth and begins the broker's flow for
// it; `disconnect` removes it. A server is two things the Manager keeps apart: its
// declaration (`McpConnection`: where it answers, stored unencrypted and sent on the status
// leg) and, if it has one, its credential, an ordinary connection under the same id. The
// Manager drops the credential when the address changes, takes both on a disconnect, and
// keeps a sign-in's grant only while the declaration still says the address it began for
// (`McpConnection.boundUrl`).
//
// Every address is held to the rule a turn's dial is (`McpPeoplePolicy.judge`, then what the
// name resolves to, `McpDial.routeFor`), and every request goes by the route that judged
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
/// address, or why it may not be dialled (`McpDial.routeFor`).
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
            match! McpDial.sendOver routed Fetch.Types.HttpMethod.GET url [ "accept", "application/json" ] None with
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
                match! McpDial.sendOver routed Fetch.Types.HttpMethod.POST url headers (Some body) with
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

/// The scope choice a declared server is listed under for this caller, or `None` for one
/// that is not theirs nor this session's: this session's own is "session", theirs is "mine".
let private scopeChoiceOf (sessionId: SessionId) (owner: CredentialOwner) (scope: SecretScope) : string option =
    if scope = SessionScope sessionId then Some "session"
    elif scope = CredentialOwner.scope owner then Some "mine"
    else None

/// The caller's own MCP servers and this session's, as the Connections page lists them: each
/// declaration (`ConnectionStatusList.McpServers`), with the health of the credential stored
/// under its id, if it has one. The host is shown and the rest of the address is not: a
/// query can hold a key (`McpEndpoint.hasQuery`), and the host is what a person recognises.
/// A peer has none.
///
/// With them, how the reader's one grant for their open servers reads from here
/// (`ConnectionStatusList.OpenAway`): only a person's own reach has anybody to be away.
let panelFor
    (sessionId: SessionId)
    (declared: unit -> McpConnection list)
    (openAway: unit -> Map<UserId, OfflineChoice>)
    (statuses: unit -> ConnectionStatus list)
    (identity: CookieIdentity)
    : McpPanel =
    match ownerOf identity with
    | None -> { Rows = []; Owner = OwnedByUser; OpenAway = None }
    | Some owner ->
        let held = statuses ()
        { Rows =
            declared ()
            |> List.choose (fun server ->
                scopeChoiceOf sessionId owner server.Scope
                |> Option.map (fun scope ->
                    let id = McpConnection.id server
                    { McpRow.Server = server.Server
                      Host = McpEndpoint.hostOf server.Endpoint.Url |> Option.defaultValue server.Endpoint.Url
                      Scope = scope
                      Auth = server.Auth
                      Credential = held |> List.tryFind (fun status -> status.Id = id) |> CredentialRow.ofStatus }))
            // By name, then this session's before theirs: the order a turn's precedence
            // reads them in (`McpConnection.scopesFor`).
            |> List.sortBy (fun row -> McpServerName.value row.Server, (if row.Scope = "session" then 0 else 1))
          Owner = SharedOwner.ofCredentialOwner owner
          OpenAway =
            match owner with
            | UserOwner user -> Some (openAway () |> Map.tryFind user |> Option.defaultValue OfflineChoice.Off)
            | LocalOwner -> None }

/// What a server would join, for `McpResolution.admit`: the host's servers, and the servers
/// declared in the other scopes the caller's turns here reach. The same name at the same
/// scope is the same server, replaced.
let taken
    (sessionId: SessionId)
    (party: CredentialFor)
    (host: McpServerRef list)
    (declared: McpConnection list)
    (target: ConnectionId)
    : McpResolvedServer list =
    let scopes = McpConnection.scopesFor sessionId party
    let others =
        declared
        |> List.filter (fun held -> McpConnection.id held <> target && List.contains held.Scope scopes)
        |> List.map (fun held ->
            { Server = { Name = held.Server; Transport = McpHttp held.Endpoint.Url; Description = None }
              Source = McpSource.Connection (McpConnection.id held, held.Endpoint.Header) })
    (host |> List.map (fun server -> { Server = server; Source = McpSource.Host })) @ others

/// What the session needs to act on a person's server. Injected, so a test drives it
/// against fake servers and a recording broker.
type Deps =
    { SessionId : SessionId
      Policy : McpPeoplePolicy
      Route : Route
      /// The operator's servers, whose names a person's cannot take.
      Host : McpServerRef list
      /// The servers declared in the scopes this session reads (the status leg's
      /// `ConnectionStatusList.McpServers`).
      Declared : unit -> McpConnection list
      Connections : ControlClient.SessionConnections }

/// The id a write names: its server's name under the reach it asks for.
let private targetOf (deps: Deps) (owner: CredentialOwner) (body: McpRequest) : Result<McpServerName * McpReach, string> =
    match body.Name with
    | None -> Error "missing name"
    | Some rawName ->
        match McpServerName.create rawName, reachOf deps.SessionId body.Scope with
        | Error e, _
        | _, Error e -> Error e
        | Ok server, Ok reach -> Ok (server, reach)

/// The server a write names as it is declared now, if it is: what a write with no address is
/// about. A row's "sign in again" and a new key for a server already added send the name and
/// the reach and no address, so the page is never asked for, nor sent, an address it has.
let private declaredOf (deps: Deps) (owner: CredentialOwner) (server: McpServerName) (reach: McpReach) : McpConnection option =
    let target = McpConnection.id (McpConnection.add owner reach server { Url = ""; Header = McpAuthHeader.authorization } McpAuth.Open)
    deps.Declared () |> List.tryFind (fun held -> McpConnection.id held = target)

/// The connection a write names, admitted: a name, an address the rule allows, and a name
/// nobody this person reaches holds. The address is the one written, or with none, the one
/// the server is declared at.
let private admitted
    (deps: Deps)
    (owner: CredentialOwner)
    (party: CredentialFor)
    (body: McpRequest)
    (header: McpAuthHeader option)
    (auth: McpAuth)
    : Result<McpConnection, string> =
    targetOf deps owner body
    |> Result.bind (fun (server, reach) ->
        let held = declaredOf deps owner server reach
        let endpoint =
            match body.Url |> Option.map (fun url -> url.Trim ()), held with
            | Some url, _ -> Ok { Url = url; Header = header |> Option.defaultValue McpAuthHeader.authorization }
            | None, Some held -> Ok { held.Endpoint with Header = header |> Option.defaultValue held.Endpoint.Header }
            | None, None -> Error "missing url"
        endpoint
        |> Result.bind (fun endpoint ->
            let connection = McpConnection.add owner reach server endpoint auth
            let target = McpConnection.id connection
            McpResolution.admit deps.Policy (taken deps.SessionId party deps.Host (deps.Declared ()) target) connection
            |> Result.mapError McpRefusal.describe
            |> Result.map (fun () -> connection)))

/// Declare an open server, or one that takes a key, and store the key as its credential. The
/// declaration goes first: a changed address drops the credential stored for the old one, and
/// the key given here is for the new. With a key it is declared as one that takes a key, and
/// with none as open: the page sends none only for a server that answered without one. With
/// no address, it is a new key for the server as declared, so a key is required.
let connect (deps: Deps) (owner: CredentialOwner) (party: CredentialFor) (body: McpRequest) : Async<Result<unit, string>> =
    async {
        let header =
            match body.Header |> Option.map (fun h -> h.Trim ()) with
            | None
            | Some "" -> Ok None
            | Some raw -> McpAuthHeader.create raw |> Result.map Some
        let key =
            match body.Key |> Option.map (fun k -> k.Trim ()) with
            | None -> Ok None
            | Some "" -> Error "the key is blank"
            | Some k -> Ok (Some k)
        match header, key with
        | Error e, _
        | _, Error e -> return Error e
        | Ok _, Ok None when body.Url.IsNone -> return Error "missing key"
        | Ok header, Ok key ->
            match admitted deps owner party body header (if key.IsSome then McpAuth.Key else McpAuth.Open) with
            | Error e -> return Error e
            | Ok connection ->
                match! deps.Connections.PutMcpServer connection with
                | Error e -> return Error e
                | Ok () ->
                    match key with
                    | None -> return Ok ()
                    | Some key -> return! deps.Connections.Put (McpConnection.id connection) key
    }

/// Declare a server that signs in by OAuth, and begin signing in to it: at the address written,
/// or with none, at the one it is declared at (a row's "sign in again"). The server is asked
/// again here, not taken from the page: what is begun is what this session found. It is
/// declared before the flow begins, because the broker binds the flow to the address the
/// declaration says (`McpConnection.boundUrl`) and keeps the grant only while it says it.
/// The two endpoints the broker posts to are dial-checked first, as the server is, so one
/// that resolves inward is refused before the person is sent to sign in rather than after.
/// The broker judges them again by the same hosts at every post it makes and dials only what
/// it judged (`ConnectionBeginRequest.People`), so this is the early answer, not the guard.
let signIn
    (deps: Deps)
    (owner: CredentialOwner)
    (party: CredentialFor)
    (body: McpRequest)
    : Async<Result<ControlWire.ConnectionBeginResponse, string>> =
    async {
        match admitted deps owner party body (Some McpAuthHeader.authorization) McpAuth.SignIn with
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
                    match! deps.Connections.PutMcpServer connection with
                    | Error e -> return Error e
                    | Ok () -> return! deps.Connections.Begin (McpSignIn.beginRequest deps.Policy (McpConnection.id connection) plan)
            | Probed.Open -> return Error "this server is open: it needs no sign-in"
            | Probed.KeyNeeded reason -> return Error (sprintf "this server cannot be signed in to from here: %s" reason)
            | Probed.Unreachable reason
            | Probed.Refused reason -> return Error reason
    }

/// Remove a person's server: the Manager takes its declaration and its credential together.
let disconnect (deps: Deps) (owner: CredentialOwner) (body: McpRequest) : Async<Result<bool, string>> =
    async {
        match targetOf deps owner body with
        | Error e -> return Error e
        | Ok (server, reach) ->
            let connection = McpConnection.add owner reach server { Url = ""; Header = McpAuthHeader.authorization } McpAuth.Open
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

/// Where all of a person's open servers may be used while they are away. Only a person has
/// anybody to be away: the deployment's servers work with nobody signed in already.
let openAway (deps: Deps) (owner: CredentialOwner) (body: McpRequest) : Async<Result<unit, string>> =
    async {
        match owner, body.Offline with
        | _, None -> return Error "missing offline choice"
        | LocalOwner, Some _ -> return Error "only a person's own open servers can be used while they are away"
        | UserOwner user, Some choice -> return! deps.Connections.SetMcpOpenAway user choice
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
                                            let url = url.Trim ()
                                            let! probed = probe deps.Policy deps.Route url
                                            answer (
                                                Ok (
                                                    Codec.toString
                                                        McpProbeReport.codec
                                                        { McpProbeReport.Answered = Probed.answered probed
                                                          McpProbeReport.KeyInAddress = McpEndpoint.hasQuery url }
                                                ))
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
                                    | McpAction.OpenAway ->
                                        let! outcome = openAway deps owner body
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
