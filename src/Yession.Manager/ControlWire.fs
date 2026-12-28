namespace Yession.Manager

open System
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Sandboxes
open Yession.Domain.Access
open Yession.Domain.Hooks
open Yession.Domain.Standings
open Yession.Domain.Tools

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

/// The control-RPC wire shapes (Phase 4, Step 24): the supervision and custody traffic
/// between a Session and its Manager. Hand-written codecs like every boundary;
/// NO session content crosses this channel — environments and commands are
/// session-owned (the sandbox seam) and never appear here.
module ControlWire =

    let private secretName : Codec<SecretName> =
        { Encode = SecretName.value >> Encode.string
          Decode =
            Decode.string
            |> Decode.andThen (fun raw ->
                match SecretName.create raw with
                | Ok v -> Decode.succeed v
                | Error e -> Decode.fail e) }

    /// A session's self-assigned display name, reported child→Manager. The one piece of
    /// non-environment traffic on the control channel: a label (metadata), never
    /// conversation or event content.
    let sessionNameReport : Codec<string> =
        { Encode = fun name -> Encode.object [ "name", Encode.string name ]
          Decode = Decode.field "name" Decode.string }

    /// Whether a session is IN USE, reported child→Manager (Plan 11). Like the name report
    /// this is metadata — one boolean, never who is connected or what they are doing.
    ///
    /// The session is the only process that can answer: peers hold data channels straight
    /// to it, and the running turn lives in its scheduler. The Manager supplies the policy
    /// (how long idle is too long) and the CLOCK — it timestamps each report on arrival, so
    /// a child's idea of the time never enters the decision.
    let sessionActivityReport : Codec<bool> =
        { Encode = fun busy -> Encode.object [ "busy", Encode.bool busy ]
          Decode = Decode.field "busy" Decode.bool }

    let private standing : Codec<Standing> =
        { Encode =
            fun (s: Standing) ->
                Encode.object
                    [ "facet", Encode.string s.Facet
                      "word", Encode.string s.Word
                      "attention", Encode.string (Attention.name s.Attention) ]
          Decode =
            Decode.object (fun get ->
                { Standing.Facet = get.Required.Field "facet" Decode.string
                  Standing.Word = get.Required.Field "word" Decode.string
                  Standing.Attention =
                    get.Required.Field
                        "attention"
                        (Decode.string
                         |> Decode.andThen (fun raw ->
                             match Attention.parse raw with
                             | Some attention -> Decode.succeed attention
                             | None -> Decode.fail (sprintf "Unknown attention: %s" raw))) }) }

    /// An output, and its `attention` beside `underWay` for one release: a Manager from before
    /// outputs had their own shape requires it, and a session from before sends only it, whose
    /// `pending` was the one way it said under way. Both branches go once no such peer can run.
    let private outputOfStanding (s: Standing) : Output =
        { Output.Facet = s.Facet; Output.Word = s.Word; Output.UnderWay = s.Attention = Pending }

    let private output : Codec<Output> =
        { Encode =
            fun (o: Output) ->
                Encode.object
                    [ "facet", Encode.string o.Facet
                      "word", Encode.string o.Word
                      "underWay", Encode.bool o.UnderWay
                      "attention", Encode.string (Attention.name (Output.attention o)) ]
          Decode =
            Decode.oneOf
                [ Decode.object (fun get ->
                      { Output.Facet = get.Required.Field "facet" Decode.string
                        Output.Word = get.Required.Field "word" Decode.string
                        Output.UnderWay = get.Required.Field "underWay" Decode.bool })
                  standing.Decode |> Decode.map outputOfStanding ] }

    let private taskGauge : Codec<TaskGauge> =
        { Encode =
            fun (g: TaskGauge) ->
                Encode.object
                    [ "done", Encode.int g.Done
                      "total", Encode.int g.Total
                      "current", Encode.option Encode.string g.Current ]
          Decode =
            Decode.object (fun get ->
                { TaskGauge.Done = get.Required.Field "done" Decode.int
                  TaskGauge.Total = get.Required.Field "total" Decode.int
                  TaskGauge.Current = get.Optional.Field "current" Decode.string }) }

    /// What a session says about ITSELF, reported child→Manager so the roster can show it:
    /// every line it holds, the whole set each time, so an empty report clears them.
    /// Metadata like the name and the activity beat. The Manager learns what a status IS —
    /// a word, how loudly to say it and which role it plays — and never what it is about
    /// (`Standing`, `StatusReport`).
    ///
    /// `tasks` is how far the session's task list has got (`TaskGauge`). Optional both ways:
    /// absent is a session with no gauge to show, and a session from before the field sends
    /// none, which reads the same.
    ///
    /// A session from before roles sends one `standings` list, its agent first and then what
    /// it watches, so its first line reads as the activity and the rest as outputs. That
    /// branch goes once no such session can still run under a Manager that reads this.
    let sessionStatusReport : Codec<StatusReport> =
        { Encode =
            fun report ->
                Encode.object
                    [ "activity", Encode.option standing.Encode report.Activity
                      "outputs", report.Outputs |> List.map output.Encode |> Encode.list
                      "tasks", Encode.option taskGauge.Encode report.Tasks ]
          Decode =
            Decode.object (fun get ->
                let activity, outputs =
                    match get.Optional.Field "outputs" (Decode.list output.Decode),
                          get.Optional.Field "standings" (Decode.list standing.Decode) with
                    | Some outputs, _ -> get.Optional.Field "activity" standing.Decode, outputs
                    | None, Some (first :: rest) ->
                        Some first, rest |> List.map outputOfStanding
                    | None, _ -> None, []
                { StatusReport.Activity = activity
                  StatusReport.Outputs = outputs
                  StatusReport.Tasks = get.Optional.Field "tasks" taskGauge.Decode }) }

    /// A JSON object, and nothing else. The decoder refuses an array, a bare value and a `null`.
    let private anObject : Decoder<JsonValue> = Decode.keys |> Decode.andThen (fun _ -> Decode.value)

    /// One announcement. `data` is a JSON object on the wire and text in the type: the
    /// Manager keeps the text and does not read it. Text that is not an object cannot come
    /// in through `Decode`, and `Encode` writes an empty object for it.
    let announcement : Codec<Announcement> =
        { Encode =
            fun (a: Announcement) ->
                Encode.object
                    [ "kind", Encode.string a.Kind
                      "name", Encode.string a.Name
                      "data",
                      (match Decode.fromString anObject a.Data with
                       | Ok value -> value
                       | Error _ -> Encode.object []) ]
          Decode =
            Decode.object (fun get ->
                { Announcement.Kind = get.Required.Field "kind" Decode.string
                  Announcement.Name = get.Required.Field "name" Decode.string
                  Announcement.Data = get.Required.Field "data" anObject |> Encode.toString 0 }) }

    /// What a session tells the hosts of the deployment, reported child→Manager: the whole
    /// set each time, so an empty list clears it. The Manager checks the limits
    /// (`Announcement.check`), stores the set for the launch and relays it in the registry
    /// stream. The Manager does not read the data of an announcement.
    let sessionAnnounceReport : Codec<Announcement list> =
        { Encode =
            fun announcements ->
                Encode.object [ "announcements", announcements |> List.map announcement.Encode |> Encode.list ]
          Decode = Decode.field "announcements" (Decode.list announcement.Decode) }

    /// The `sandbox` kind: one sandbox that a session has. The session writes it and a
    /// follower of the registry stream reads it. The Manager relays it and knows nothing
    /// about it.
    type SandboxAnnouncement =
        { /// The sandbox, as `SandboxRef.render` writes it: `default`, `owner/repo:dev`.
          Sandbox : string
          /// False for a sandbox that the session has and that does not run now.
          Running : bool
          /// The backend that the sandbox runs on.
          Backend : string
          /// The names of the operator's resources that the sandbox holds.
          Resources : string list
          /// The socket of the session's door, when the session has one: the `--door` of
          /// `yession-enter`, which runs a command in this sandbox.
          Door : string option }

    module SandboxAnnouncement =

        let kind = "sandbox"

        let private running = "running"
        let private notRunning = "not-running"

        /// The announcement of one sandbox. The name of the announcement is the sandbox.
        /// A field that a later build adds goes into `data` here, and a reader that does
        /// not know the field ignores it.
        let announce (sandbox: SandboxAnnouncement) : Announcement =
            { Announcement.Kind = kind
              Announcement.Name = sandbox.Sandbox
              Announcement.Data =
                Encode.object
                    ([ "state", Encode.string (if sandbox.Running then running else notRunning)
                       "backend", Encode.string sandbox.Backend
                       "resources", sandbox.Resources |> List.map Encode.string |> Encode.list ]
                     // A session with no door writes no field, as each build before the door did.
                     @ (sandbox.Door |> Option.map (fun door -> "door", Encode.string door) |> Option.toList))
                |> Encode.toString 0 }

        /// Read one announcement as a sandbox. `None` for a different kind. A state that
        /// this build does not know is a sandbox that does not run.
        let read (announcement: Announcement) : Result<SandboxAnnouncement, string> option =
            if announcement.Kind <> kind then None
            else
                let data =
                    Decode.object (fun get ->
                        { Sandbox = announcement.Name
                          Running = get.Required.Field "state" Decode.string = running
                          Backend = get.Required.Field "backend" Decode.string
                          Resources = get.Required.Field "resources" (Decode.list Decode.string)
                          Door = get.Optional.Field "door" Decode.string })
                Some (Decode.fromString data announcement.Data)

    /// A Manager→Session notification (the reverse leg, Manager-pushed): the payload of the
    /// `/control/notifications` SSE stream. Tagged by `kind` like every other control shape,
    /// so new cases extend it without breaking older decoders. See `SessionNotification`.
    let private headerPairs : Codec<(string * string) list> =
        { Encode = List.map (fun (k, v) -> k, Encode.string v) >> Encode.object
          Decode = Decode.keyValuePairs Decode.string }

    let sessionNotification : Codec<SessionNotification> =
        { Encode =
            (fun n ->
                match n with
                | WebhookDelivered (subscription, endpoint, headers, body) ->
                    Encode.object
                        [ "kind", Encode.string "webhookDelivered"
                          "subscription", Encode.string subscription
                          "endpoint", Encode.string endpoint
                          "headers", headerPairs.Encode headers
                          "body", Encode.string body ])
          Decode =
            Decode.field "kind" Decode.string
            |> Decode.andThen (function
                | "webhookDelivered" ->
                    Decode.map4
                        (fun subscription endpoint headers body ->
                            WebhookDelivered (subscription, endpoint, headers, body))
                        (Decode.field "subscription" Decode.string)
                        (Decode.field "endpoint" Decode.string)
                        (Decode.field "headers" headerPairs.Decode)
                        (Decode.field "body" Decode.string)
                | other -> Decode.fail (sprintf "Unknown notification: %s" other)) }

    // --- hook subscriptions (the hook relay) ------------------------------------------
    // A session declares WHAT it wants forwarded and the Manager keeps the declaration,
    // never reading a delivery itself. The filter is data all the way down — see
    // `Yession.Domain.Hooks` for why it is not code.

    /// `Wake` names the person the session would run for, and makes the subscription a
    /// doorbell (`HookWake`): a delivery it matches starts the session while it is stopped,
    /// and is not forwarded. Without it, the subscription forwards deliveries to this launch
    /// and dies with it. A Manager from before doorbells ignores the field, and forwards
    /// what matches to the launch, which holds no subscription by that id and drops it.
    type SubscribeHookRequest = { Filter : DeliveryFilter; Wake : UserId option }

    // Both of these carry a lone `Id`, so a bare `{ Id = … }` would build whichever was
    // declared last. Qualified, and YES004 is what says so.
    [<RequireQualifiedAccess>]
    type SubscribeHookResponse = { Id : string }

    [<RequireQualifiedAccess>]
    type UnsubscribeHookRequest = { Id : string }

    type UnsubscribeHookResponse = { Dropped : bool }

    /// `{"filter":[...]}`, and `"wake":{"as":"<user>"}` beside it for a doorbell.
    let subscribeHookRequest : Codec<SubscribeHookRequest> =
        { Encode =
            fun r ->
                Encode.object
                    ([ "filter", HookCodec.deliveryFilter.Encode r.Filter ]
                     @ (match r.Wake with
                        | Some user -> [ "wake", Encode.object [ "as", Codec.userId.Encode user ] ]
                        | None -> []))
          Decode =
            Decode.object (fun get ->
                { Filter = get.Required.Field "filter" HookCodec.deliveryFilter.Decode
                  Wake = get.Optional.At [ "wake"; "as" ] Codec.userId.Decode }) }

    let subscribeHookResponse : Codec<SubscribeHookResponse> =
        { Encode = fun (r: SubscribeHookResponse) -> Encode.object [ "id", Encode.string r.Id ]
          Decode = Decode.field "id" Decode.string |> Decode.map (fun id -> { SubscribeHookResponse.Id = id }) }

    let unsubscribeHookRequest : Codec<UnsubscribeHookRequest> =
        { Encode = fun (r: UnsubscribeHookRequest) -> Encode.object [ "id", Encode.string r.Id ]
          Decode = Decode.field "id" Decode.string |> Decode.map (fun id -> { UnsubscribeHookRequest.Id = id }) }

    let unsubscribeHookResponse : Codec<UnsubscribeHookResponse> =
        { Encode = fun r -> Encode.object [ "dropped", Encode.bool r.Dropped ]
          Decode = Decode.field "dropped" Decode.bool |> Decode.map (fun d -> { Dropped = d }) }

    // --- secrets (Plan 06; resolve reworked with session-owned sandboxes) -----------------
    // Requests carry an explicit scope: the wire is self-describing and deny paths are
    // testable, even though v1 policy only ever permits a session's own scope for writes.
    // `set` answers with metadata, `list` with metadata, `delete` with a flag. `resolve`
    // is the ONE value-returning secrets shape: with sandboxes spawned by the session,
    // env injection happens there, so the referenced values cross at sandbox spawn over
    // this authenticated channel — gated by the same readable-scope walk injection always
    // used — and never reach the agent loop or the transcript.

    type SetSecretRequest = { Scope : SecretScope; Name : SecretName; Value : string }
    type ListSecretsRequest = { Scope : SecretScope }
    [<RequireQualifiedAccess>]
    type DeleteSecretRequest = { Scope : SecretScope; Name : SecretName }
    type ResolveSecretRequest = { Name : SecretName }
    type ListSecretsResponse = { Secrets : SecretMetadata list }
    type DeleteSecretResponse = { Deleted : bool }
    type ResolveSecretResponse = { Value : string }

    let secretMetadata : Codec<SecretMetadata> = SecretsCodec.secretMetadata

    let setSecretRequest : Codec<SetSecretRequest> =
        { Encode =
            fun (r: SetSecretRequest) ->
                Encode.object
                    [ "scope", SecretsCodec.secretScope.Encode r.Scope
                      "name", secretName.Encode r.Name
                      "value", Encode.string r.Value ]
          Decode =
            Decode.object (fun get ->
                { SetSecretRequest.Scope = get.Required.Field "scope" SecretsCodec.secretScope.Decode
                  SetSecretRequest.Name = get.Required.Field "name" secretName.Decode
                  SetSecretRequest.Value = get.Required.Field "value" Decode.string }) }

    let listSecretsRequest : Codec<ListSecretsRequest> =
        { Encode = fun (r: ListSecretsRequest) -> Encode.object [ "scope", SecretsCodec.secretScope.Encode r.Scope ]
          Decode =
            Decode.object (fun get ->
                { ListSecretsRequest.Scope = get.Required.Field "scope" SecretsCodec.secretScope.Decode }) }

    let deleteSecretRequest : Codec<DeleteSecretRequest> =
        { Encode =
            fun (r: DeleteSecretRequest) ->
                Encode.object
                    [ "scope", SecretsCodec.secretScope.Encode r.Scope
                      "name", secretName.Encode r.Name ]
          Decode =
            Decode.object (fun get ->
                { DeleteSecretRequest.Scope = get.Required.Field "scope" SecretsCodec.secretScope.Decode
                  DeleteSecretRequest.Name = get.Required.Field "name" secretName.Decode }) }

    let listSecretsResponse : Codec<ListSecretsResponse> =
        { Encode =
            fun (r: ListSecretsResponse) ->
                Encode.object [ "secrets", r.Secrets |> List.map SecretsCodec.secretMetadata.Encode |> Encode.list ]
          Decode =
            Decode.object (fun get ->
                { ListSecretsResponse.Secrets =
                    get.Required.Field "secrets" (Decode.list SecretsCodec.secretMetadata.Decode) }) }

    let deleteSecretResponse : Codec<DeleteSecretResponse> =
        { Encode = fun (r: DeleteSecretResponse) -> Encode.object [ "deleted", Encode.bool r.Deleted ]
          Decode =
            Decode.object (fun get ->
                { DeleteSecretResponse.Deleted = get.Required.Field "deleted" Decode.bool }) }

    let resolveSecretRequest : Codec<ResolveSecretRequest> =
        { Encode = fun (r: ResolveSecretRequest) -> Encode.object [ "name", secretName.Encode r.Name ]
          Decode =
            Decode.object (fun get ->
                { ResolveSecretRequest.Name = get.Required.Field "name" secretName.Decode }) }

    let resolveSecretResponse : Codec<ResolveSecretResponse> =
        { Encode = fun (r: ResolveSecretResponse) -> Encode.object [ "value", Encode.string r.Value ]
          Decode =
            Decode.object (fun get ->
                { ResolveSecretResponse.Value = get.Required.Field "value" Decode.string }) }

    // --- connections (Plan 08) -----------------------------------------------------------
    // The Manager-brokered external-service credentials. The wire is service-agnostic BY
    // DESIGN: a begin request carries the provider's endpoints as data, so the Manager
    // never learns which service it brokered. Exactly ONE response shape can carry a
    // credential value — `ConnectionResolveResponse`, the answer to the per-turn resolve —
    // and NO shape can carry a refresh token (that type lives in `BrokerState`, which has
    // no codec here).

    /// Everything the standards need to begin an authorization-code + PKCE flow, as data.
    /// `AuthorizeUrl` may already carry provider-specific query params; the broker appends
    /// only the standard ones. `RedirectUri` is where the provider sends the code:
    /// `None` = the Manager's own public callback (providers that can register it);
    /// `Some` = a provider-hosted code-display page (e.g. a client whose registered
    /// URIs cannot include this Manager) — completion then arrives as a paste.
    /// `TokenDialect` is how this provider's token endpoint wants its grant requests
    /// encoded — another provider fact the session supplies, defaulting to the standard
    /// form encoding for every provider that keeps to RFC 6749.
    ///
    /// `Resource` names the resource the grant is for (RFC 8707), where the provider wants one
    /// named: an MCP server's identifier. `Registration` is the authorization server's
    /// dynamic client registration endpoint (RFC 7591), for a provider this deployment has no
    /// client at: with an empty `ClientId`, the broker registers one there for its own
    /// redirect URI, which only it knows, and begins with that. Both absent for every
    /// provider that predates them.
    ///
    /// `People` is present when a PERSON named the endpoints, as a person's MCP server's
    /// metadata does: the operator's `mcp-people` hosts, which the Manager does not hold
    /// itself. The broker then judges the token and registration endpoints by them before
    /// every post, the exchange and each refresh included, and dials only the addresses it
    /// judged (`McpPeoplePolicy`, `McpRoute`). Absent for an endpoint the session names
    /// (Claude, GitHub), and on every request from a session that predates it.
    type ConnectionBeginRequest =
        { Target : ConnectionId
          AuthorizeUrl : string
          TokenUrl : string
          ClientId : string
          Scopes : string
          RedirectUri : string option
          TokenDialect : TokenRequestDialect
          Resource : string option
          Registration : string option
          People : McpPeoplePolicy option }

    [<RequireQualifiedAccess>]
    type ConnectionBeginResponse = { AuthorizeUrl : string; State : string }

    /// Manual completion (the paste path): the pasted payload is `code` or `code#state`.
    /// The target names which begun flow this completes — the broker checks it matches.
    type ConnectionCompleteRequest = { Target : ConnectionId; Code : string }

    /// Store a pasted static token/key verbatim.
    type ConnectionPutRequest = { Target : ConnectionId; Value : string }

    /// Store a grant the SESSION obtained itself, as a grant — the device flow (RFC 8628)
    /// is a whole authorization the session runs end to end, and there is no code for the
    /// broker to exchange by the time it finishes. Put next to `ConnectionPutRequest`
    /// rather than instead of it, because the difference is the point: a pasted token is
    /// static and cannot rotate, and this one can.
    ///
    /// It carries what a later refresh needs and what the session is the only one to know:
    /// the provider's token endpoint, the client id the grant was minted for, and the
    /// dialect that endpoint speaks. The lifetimes arrive as the provider states them
    /// (seconds from now), because that is what an OAuth token response says and the clock
    /// that matters for storing an absolute expiry is the Manager's.
    type ConnectionPutGrantRequest =
        { Target : ConnectionId
          AccessToken : string
          RefreshToken : string option
          ExpiresIn : int option
          RefreshTokenExpiresIn : int option
          TokenUrl : string
          ClientId : string
          TokenDialect : TokenRequestDialect }

    [<RequireQualifiedAccess>]
    type ConnectionDisconnectRequest = { Target : ConnectionId }
    type ConnectionDisconnectResponse = { Disconnected : bool }

    [<RequireQualifiedAccess>]
    type ConnectionResolveRequest = { Target : ConnectionId }
    type ConnectionResolveResponse = { Kind : ConnectionKind; Value : string }

    /// A session reporting that the PROVIDER refused this credential — the one fact about a
    /// credential's health that the Manager can never work out for itself. A static token
    /// carries no expiry at all, so "it stopped working" only ever arrives from whoever
    /// spent it. `Reason` is what to show a person, not a status code.
    type ConnectionRejectRequest = { Target : ConnectionId; Reason : string }
    /// Whether this changed anything — false if the credential was already known refused,
    /// so a verb retried three times does not report three fresh faults.
    type ConnectionRejectResponse = { Recorded : bool }

    /// A person changing, from inside a session, where one of their connections may be used
    /// while they are away (`OfflineGrant.choose` with this session).
    type ConnectionOfflineRequest = { Target : ConnectionId; Choice : OfflineChoice }

    /// A person changing, from inside a session, where all their open MCP servers may be used
    /// while they are away (`OpenServersAway`, `OfflineGrant.choose` with this session).
    type McpOpenAwayRequest = { Owner : UserId; Choice : OfflineChoice }

    /// A person declaring one of their MCP servers, or changing where it answers, from inside
    /// a session: the server is the request (`McpConnection`), permitted where connecting its
    /// credential is (`McpConnection.id`).
    type McpServerPutRequest = { Server : McpConnection }

    /// A connection target, as `{scope, name}`: the shape a `SecretId` had on this wire
    /// before the store split its families, kept so neither end has to move together.
    let private connectionId : Codec<ConnectionId> =
        { Encode =
            fun (id: ConnectionId) ->
                Encode.object
                    [ "scope", SecretsCodec.secretScope.Encode id.Scope
                      "name", secretName.Encode id.Name ]
          Decode =
            Decode.object (fun get ->
                { ConnectionId.Scope = get.Required.Field "scope" SecretsCodec.secretScope.Decode
                  ConnectionId.Name = get.Required.Field "name" secretName.Decode }) }

    let connectionKind : Codec<ConnectionKind> =
        { Encode =
            (fun k ->
                match k with
                | OAuthConnection -> Encode.string "oauth"
                | StaticConnection -> Encode.string "static")
          Decode =
            Decode.string
            |> Decode.andThen (function
                | "oauth" -> Decode.succeed OAuthConnection
                | "static" -> Decode.succeed StaticConnection
                | other -> Decode.fail (sprintf "Unknown connection kind: %s" other)) }

    /// `"off"` | `"session"` | `"all"`: how a grant reads from one session, and what a
    /// person there chooses it to be.
    let offlineChoice : Codec<OfflineChoice> =
        { Encode =
            fun choice ->
                match choice with
                | OfflineChoice.Off -> Encode.string "off"
                | OfflineChoice.ThisSession -> Encode.string "session"
                | OfflineChoice.AllMySessions -> Encode.string "all"
          Decode =
            Decode.string
            |> Decode.andThen (function
                | "off" -> Decode.succeed OfflineChoice.Off
                | "session" -> Decode.succeed OfflineChoice.ThisSession
                | "all" -> Decode.succeed OfflineChoice.AllMySessions
                | other -> Decode.fail (sprintf "Unknown offline choice: %s" other)) }

    /// Health rides as an OPTIONAL `signInRequired` reason rather than a tagged union:
    /// present means `SignInRequired`, absent means usable. A frame minted before this
    /// field existed therefore decodes as healthy, which is what it meant — the same
    /// additive move `refreshExpiresAt` and `dialect` made in the credential envelope.
    let connectionStatus : Codec<ConnectionStatus> =
        { Encode =
            fun (s: ConnectionStatus) ->
                Encode.object
                    [ "id", connectionId.Encode s.Id
                      "kind", connectionKind.Encode s.Kind
                      "signInRequired",
                        (match s.Health with
                         | ConnectionUsable -> Encode.nil
                         | SignInRequired reason -> Encode.string reason)
                      "updatedAt", Codec.timestamp.Encode s.UpdatedAt
                      "offline", offlineChoice.Encode s.Offline ]
          Decode =
            Decode.object (fun get ->
                { ConnectionStatus.Id = get.Required.Field "id" connectionId.Decode
                  ConnectionStatus.Kind = get.Required.Field "kind" connectionKind.Decode
                  ConnectionStatus.Health =
                    get.Optional.Field "signInRequired" Decode.string
                    |> Option.map SignInRequired
                    |> Option.defaultValue ConnectionUsable
                  ConnectionStatus.UpdatedAt = get.Required.Field "updatedAt" Codec.timestamp.Decode
                  // Optional, like `signInRequired`: a Manager from before offline grants
                  // sends no such field, and every connection it lists is bound by sign-in.
                  // A word this build does not know reads as off too, which claims less.
                  ConnectionStatus.Offline =
                    get.Optional.Field "offline" (Decode.oneOf [ offlineChoice.Decode; Decode.succeed OfflineChoice.Off ])
                    |> Option.defaultValue OfflineChoice.Off }) }

    /// One signed-in person's choice for their open servers, `{"sub":...,"choice":...}`.
    let private openAwayChoice : Codec<UserId * OfflineChoice> =
        { Encode =
            fun (user, choice) ->
                Encode.object [ "sub", SecretsCodec.userSubject.Encode user; "choice", offlineChoice.Encode choice ]
          Decode =
            Decode.object (fun get ->
                get.Required.Field "sub" SecretsCodec.userSubject.Decode,
                get.Required.Field "choice" offlineChoice.Decode) }

    /// The `/control/connections` SSE frame: every connection the receiving launch may
    /// currently read, and the MCP servers declared in its scopes. Metadata only — the type
    /// cannot carry a value. `mcpServers` is optional on the way in (`SecretsCodec.mcpServers`):
    /// a Manager from before declarations sends none. `openAway` likewise, and one entry this
    /// build cannot read is passed over: absent, a person's open servers read as off.
    let connectionStatusList : Codec<ConnectionStatusList> =
        { Encode =
            fun (l: ConnectionStatusList) ->
                Encode.object
                    [ "connections", l.Connections |> List.map connectionStatus.Encode |> Encode.list
                      "mcpServers", l.McpServers |> List.map SecretsCodec.mcpServer.Encode |> Encode.list
                      "openAway", l.OpenAway |> Map.toList |> List.map openAwayChoice.Encode |> Encode.list ]
          Decode =
            Decode.object (fun get ->
                { ConnectionStatusList.Connections =
                    get.Required.Field "connections" (Decode.list connectionStatus.Decode)
                  ConnectionStatusList.McpServers = SecretsCodec.mcpServers get
                  ConnectionStatusList.OpenAway =
                    get.Optional.Field "openAway" (Decode.list (Decode.oneOf [ openAwayChoice.Decode |> Decode.map Some; Decode.succeed None ]))
                    |> Option.defaultValue []
                    |> List.choose id
                    |> Map.ofList }) }

    let connectionBeginRequest : Codec<ConnectionBeginRequest> =
        { Encode =
            fun (r: ConnectionBeginRequest) ->
                Encode.object
                    [ "target", connectionId.Encode r.Target
                      "authorizeUrl", Encode.string r.AuthorizeUrl
                      "tokenUrl", Encode.string r.TokenUrl
                      "clientId", Encode.string r.ClientId
                      "scopes", Encode.string r.Scopes
                      "redirectUri", Encode.option Encode.string r.RedirectUri
                      "tokenDialect", TokenRequestDialect.codec.Encode r.TokenDialect
                      "resource", Encode.option Encode.string r.Resource
                      "registration", Encode.option Encode.string r.Registration
                      "mcpPeople", Encode.option Codec.mcpPeoplePolicy.Encode r.People ]
          Decode =
            Decode.object (fun get ->
                { ConnectionBeginRequest.Target = get.Required.Field "target" connectionId.Decode
                  ConnectionBeginRequest.AuthorizeUrl = get.Required.Field "authorizeUrl" Decode.string
                  ConnectionBeginRequest.TokenUrl = get.Required.Field "tokenUrl" Decode.string
                  ConnectionBeginRequest.ClientId = get.Required.Field "clientId" Decode.string
                  ConnectionBeginRequest.Scopes = get.Required.Field "scopes" Decode.string
                  ConnectionBeginRequest.RedirectUri = get.Optional.Field "redirectUri" Decode.string
                  ConnectionBeginRequest.TokenDialect = TokenRequestDialect.field "tokenDialect" get
                  ConnectionBeginRequest.Resource = get.Optional.Field "resource" Decode.string
                  ConnectionBeginRequest.Registration = get.Optional.Field "registration" Decode.string
                  // A session that predates declarations sends a `note` too, which is ignored:
                  // where a sign-in is for is the declaration's now (`McpConnection.boundUrl`).
                  ConnectionBeginRequest.People = get.Optional.Field "mcpPeople" Codec.mcpPeoplePolicy.Decode }) }

    let connectionBeginResponse : Codec<ConnectionBeginResponse> =
        { Encode =
            fun (r: ConnectionBeginResponse) ->
                Encode.object
                    [ "authorizeUrl", Encode.string r.AuthorizeUrl
                      "state", Encode.string r.State ]
          Decode =
            Decode.object (fun get ->
                { ConnectionBeginResponse.AuthorizeUrl = get.Required.Field "authorizeUrl" Decode.string
                  ConnectionBeginResponse.State = get.Required.Field "state" Decode.string }) }

    let connectionCompleteRequest : Codec<ConnectionCompleteRequest> =
        { Encode =
            fun (r: ConnectionCompleteRequest) ->
                Encode.object [ "target", connectionId.Encode r.Target; "code", Encode.string r.Code ]
          Decode =
            Decode.object (fun get ->
                { ConnectionCompleteRequest.Target = get.Required.Field "target" connectionId.Decode
                  ConnectionCompleteRequest.Code = get.Required.Field "code" Decode.string }) }

    let connectionPutRequest : Codec<ConnectionPutRequest> =
        { Encode =
            fun (r: ConnectionPutRequest) ->
                Encode.object [ "target", connectionId.Encode r.Target; "value", Encode.string r.Value ]
          Decode =
            Decode.object (fun get ->
                { ConnectionPutRequest.Target = get.Required.Field "target" connectionId.Decode
                  ConnectionPutRequest.Value = get.Required.Field "value" Decode.string }) }

    let connectionPutGrantRequest : Codec<ConnectionPutGrantRequest> =
        { Encode =
            fun (r: ConnectionPutGrantRequest) ->
                Encode.object
                    [ "target", connectionId.Encode r.Target
                      "accessToken", Encode.string r.AccessToken
                      "refreshToken", Encode.option Encode.string r.RefreshToken
                      "expiresIn", Encode.option Encode.int r.ExpiresIn
                      "refreshTokenExpiresIn", Encode.option Encode.int r.RefreshTokenExpiresIn
                      "tokenUrl", Encode.string r.TokenUrl
                      "clientId", Encode.string r.ClientId
                      "tokenDialect", TokenRequestDialect.codec.Encode r.TokenDialect ]
          Decode =
            Decode.object (fun get ->
                { ConnectionPutGrantRequest.Target = get.Required.Field "target" connectionId.Decode
                  ConnectionPutGrantRequest.AccessToken = get.Required.Field "accessToken" Decode.string
                  // Every lifetime is optional because a provider states them only when it
                  // means them: a GitHub App with user-token expiration turned off answers
                  // an access token and nothing else, and that grant is simply one that
                  // never comes due.
                  ConnectionPutGrantRequest.RefreshToken = get.Optional.Field "refreshToken" Decode.string
                  ConnectionPutGrantRequest.ExpiresIn = get.Optional.Field "expiresIn" Decode.int
                  ConnectionPutGrantRequest.RefreshTokenExpiresIn =
                    get.Optional.Field "refreshTokenExpiresIn" Decode.int
                  ConnectionPutGrantRequest.TokenUrl = get.Required.Field "tokenUrl" Decode.string
                  ConnectionPutGrantRequest.ClientId = get.Required.Field "clientId" Decode.string
                  ConnectionPutGrantRequest.TokenDialect = TokenRequestDialect.field "tokenDialect" get }) }

    let connectionDisconnectRequest : Codec<ConnectionDisconnectRequest> =
        { Encode = fun (r: ConnectionDisconnectRequest) -> Encode.object [ "target", connectionId.Encode r.Target ]
          Decode =
            Decode.object (fun get ->
                { ConnectionDisconnectRequest.Target = get.Required.Field "target" connectionId.Decode }) }

    let connectionDisconnectResponse : Codec<ConnectionDisconnectResponse> =
        { Encode = fun (r: ConnectionDisconnectResponse) -> Encode.object [ "disconnected", Encode.bool r.Disconnected ]
          Decode =
            Decode.object (fun get ->
                { ConnectionDisconnectResponse.Disconnected = get.Required.Field "disconnected" Decode.bool }) }

    let connectionResolveRequest : Codec<ConnectionResolveRequest> =
        { Encode = fun (r: ConnectionResolveRequest) -> Encode.object [ "target", connectionId.Encode r.Target ]
          Decode =
            Decode.object (fun get ->
                { ConnectionResolveRequest.Target = get.Required.Field "target" connectionId.Decode }) }

    let connectionRejectRequest : Codec<ConnectionRejectRequest> =
        { Encode =
            fun (r: ConnectionRejectRequest) ->
                Encode.object
                    [ "target", connectionId.Encode r.Target
                      "reason", Encode.string r.Reason ]
          Decode =
            Decode.object (fun get ->
                { ConnectionRejectRequest.Target = get.Required.Field "target" connectionId.Decode
                  ConnectionRejectRequest.Reason = get.Required.Field "reason" Decode.string }) }

    let connectionRejectResponse : Codec<ConnectionRejectResponse> =
        { Encode = fun (r: ConnectionRejectResponse) -> Encode.object [ "recorded", Encode.bool r.Recorded ]
          Decode =
            Decode.object (fun get ->
                { ConnectionRejectResponse.Recorded = get.Required.Field "recorded" Decode.bool }) }

    let connectionOfflineRequest : Codec<ConnectionOfflineRequest> =
        { Encode =
            fun (r: ConnectionOfflineRequest) ->
                Encode.object [ "target", connectionId.Encode r.Target; "choice", offlineChoice.Encode r.Choice ]
          Decode =
            Decode.object (fun get ->
                { ConnectionOfflineRequest.Target = get.Required.Field "target" connectionId.Decode
                  ConnectionOfflineRequest.Choice = get.Required.Field "choice" offlineChoice.Decode }) }

    let mcpOpenAwayRequest : Codec<McpOpenAwayRequest> =
        { Encode =
            fun (r: McpOpenAwayRequest) ->
                Encode.object [ "owner", SecretsCodec.userSubject.Encode r.Owner; "choice", offlineChoice.Encode r.Choice ]
          Decode =
            Decode.object (fun get ->
                { McpOpenAwayRequest.Owner = get.Required.Field "owner" SecretsCodec.userSubject.Decode
                  McpOpenAwayRequest.Choice = get.Required.Field "choice" offlineChoice.Decode }) }

    let mcpServerPutRequest : Codec<McpServerPutRequest> =
        { Encode = fun (r: McpServerPutRequest) -> Encode.object [ "server", SecretsCodec.mcpServer.Encode r.Server ]
          Decode =
            Decode.object (fun get ->
                { McpServerPutRequest.Server = get.Required.Field "server" SecretsCodec.mcpServer.Decode }) }

    let connectionResolveResponse : Codec<ConnectionResolveResponse> =
        { Encode =
            fun (r: ConnectionResolveResponse) ->
                Encode.object [ "kind", connectionKind.Encode r.Kind; "value", Encode.string r.Value ]
          Decode =
            Decode.object (fun get ->
                { ConnectionResolveResponse.Kind = get.Required.Field "kind" connectionKind.Decode
                  ConnectionResolveResponse.Value = get.Required.Field "value" Decode.string }) }

    // --- records ---------------------------------------------------------------------------
    // Values session code keeps for a person across their sessions (`RecordId`). The value
    // crosses this channel both ways as text the Manager never parses: what it means is the
    // session's. A write names the revision it read, and the answer says whether it landed.

    [<RequireQualifiedAccess>]
    type ReadRecordRequest = { Target : RecordId }
    [<RequireQualifiedAccess>]
    type ReadRecordResponse = { Record : StoredRecord option }
    [<RequireQualifiedAccess>]
    type WriteRecordRequest =
        { Target : RecordId
          /// The revision the caller read, or `None` when it found no record.
          Expected : int option
          Value : string }

    let private storedRecord : Codec<StoredRecord> =
        { Encode =
            fun (r: StoredRecord) ->
                Encode.object
                    [ "value", Encode.string r.Value
                      "revision", Encode.int r.Revision
                      "updatedAt", Codec.timestamp.Encode r.UpdatedAt ]
          Decode =
            Decode.object (fun get ->
                { StoredRecord.Value = get.Required.Field "value" Decode.string
                  StoredRecord.Revision = get.Required.Field "revision" Decode.int
                  StoredRecord.UpdatedAt = get.Required.Field "updatedAt" Codec.timestamp.Decode }) }

    let readRecordRequest : Codec<ReadRecordRequest> =
        { Encode = fun (r: ReadRecordRequest) -> Encode.object [ "target", RecordsCodec.recordId.Encode r.Target ]
          Decode =
            Decode.object (fun get ->
                { ReadRecordRequest.Target = get.Required.Field "target" RecordsCodec.recordId.Decode }) }

    /// `{"record": null}` when there is none.
    let readRecordResponse : Codec<ReadRecordResponse> =
        { Encode = fun (r: ReadRecordResponse) -> Encode.object [ "record", Encode.option storedRecord.Encode r.Record ]
          Decode =
            Decode.object (fun get ->
                { ReadRecordResponse.Record = get.Required.Field "record" (Decode.option storedRecord.Decode) }) }

    let writeRecordRequest : Codec<WriteRecordRequest> =
        { Encode =
            fun (r: WriteRecordRequest) ->
                Encode.object
                    [ "target", RecordsCodec.recordId.Encode r.Target
                      "expected", Encode.option Encode.int r.Expected
                      "value", Encode.string r.Value ]
          Decode =
            Decode.object (fun get ->
                { WriteRecordRequest.Target = get.Required.Field "target" RecordsCodec.recordId.Decode
                  WriteRecordRequest.Expected = get.Required.Field "expected" (Decode.option Decode.int)
                  WriteRecordRequest.Value = get.Required.Field "value" Decode.string }) }

    /// `{"kind":"written","revision":n}` | `{"kind":"stale","current":n|null}`.
    let recordWrite : Codec<RecordWrite> =
        { Encode =
            fun outcome ->
                match outcome with
                | RecordWrite.Written revision ->
                    Encode.object [ "kind", Encode.string "written"; "revision", Encode.int revision ]
                | RecordWrite.Stale current ->
                    Encode.object [ "kind", Encode.string "stale"; "current", Encode.option Encode.int current ]
          Decode =
            Decode.field "kind" Decode.string
            |> Decode.andThen (function
                | "written" -> Decode.field "revision" Decode.int |> Decode.map RecordWrite.Written
                | "stale" -> Decode.field "current" (Decode.option Decode.int) |> Decode.map RecordWrite.Stale
                | other -> Decode.fail (sprintf "Unknown record write outcome: %s" other)) }

    /// One Running session in the registry stream: what an operator's
    /// serving binding needs to expose it — the OS-assigned port — plus identity for
    /// display and the pid for supervision-side correlation.
    type SessionRegistryEntry =
        { Id : SessionId
          Name : string
          Port : int
          Pid : int
          /// The build this launch reported on its readiness line. Optional on the wire as
          /// well as in the Manager: a consumer that meets a session from a bundle older
          /// than the field reads `None` and says nothing, rather than a placeholder it
          /// would then have to explain.
          Build : string option
          /// What the session tells the hosts of the deployment (`Announcement`). Empty for a
          /// session that announced nothing, and for a frame from a build older than the
          /// field.
          Announcements : Announcement list }

    /// A `/sessions/stream` SSE frame: the FULL current set of Running sessions.
    /// Snapshot semantics, never deltas — a consumer applies each frame wholesale, so
    /// reconnecting (whose first frame is the current snapshot) is the recovery path.
    type SessionRegistryFrame = { Sessions : SessionRegistryEntry list }

    let private sessionRegistryEntry : Codec<SessionRegistryEntry> =
        { Encode =
            fun (e: SessionRegistryEntry) ->
                Encode.object
                    [ yield "id", Codec.sessionId.Encode e.Id
                      yield "name", Encode.string e.Name
                      yield "port", Encode.int e.Port
                      yield "pid", Encode.int e.Pid
                      match e.Build with
                      | Some build -> yield "build", Encode.string build
                      | None -> ()
                      yield "announcements", e.Announcements |> List.map announcement.Encode |> Encode.list ]
          Decode =
            Decode.object (fun get ->
                { SessionRegistryEntry.Id = get.Required.Field "id" Codec.sessionId.Decode
                  SessionRegistryEntry.Name = get.Required.Field "name" Decode.string
                  SessionRegistryEntry.Port = get.Required.Field "port" Decode.int
                  SessionRegistryEntry.Pid = get.Required.Field "pid" Decode.int
                  SessionRegistryEntry.Build = get.Optional.Field "build" Decode.string
                  SessionRegistryEntry.Announcements =
                    get.Optional.Field "announcements" (Decode.list announcement.Decode)
                    |> Option.defaultValue [] }) }

    let sessionRegistryFrame : Codec<SessionRegistryFrame> =
        { Encode =
            fun (f: SessionRegistryFrame) ->
                Encode.object [ "sessions", f.Sessions |> List.map sessionRegistryEntry.Encode |> Encode.list ]
          Decode =
            Decode.object (fun get ->
                { SessionRegistryFrame.Sessions =
                    get.Required.Field "sessions" (Decode.list sessionRegistryEntry.Decode) }) }

    let toString (codec: Codec<'a>) (value: 'a) : string = codec.Encode value |> Encode.toString 0

    let fromString (codec: Codec<'a>) (json: string) : Result<'a, string> = Decode.fromString codec.Decode json
