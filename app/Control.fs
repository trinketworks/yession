module Yession.Host.Control

// The Manager's control endpoint (Phase 4, Step 24): the supervision + custody surface
// for its child Sessions, across the process boundary. The child
// authenticates each call with its per-launch secret; 127.0.0.1 only. Environments and
// commands are session-owned (the sandbox seam) and never cross this channel — it
// carries secrets custody, connections, supervision reports, and ONE piece of session
// metadata: the session's self-assigned display name (a label, never conversation or
// event content), so the Manager's list reflects the title.
//
// Routes (secret in the `x-yession-control` header). Each is a `ControlRoute` case, which owns
// the method and path both ends use; what each carries and answers is below:
//   Name             { name }         -> "ok" (updates the registry display name)
//   Announce         { announcements } -> "ok" (replaces what this launch tells the hosts of
//        the deployment through the registry stream. The Manager checks the limits and
//        relays the set. It does not read the data of an announcement.)
//   RegisterClient   { redirectUri }  -> { clientId, clientSecret, issuer }
//   MintIdentityToken { sandbox, repository, audience } -> { token, expiresAt }
//        (a token from the Manager's issuer whose sub is repo:<repository>, for a sandbox's
//         identity resource. The session is the caller's.)
//   SetSecret        { scope, name, value } -> secret metadata (never a value)
//   ListSecrets      { scope }        -> { secrets: metadata[] } (never values)
//   DeleteSecret     { scope, name }  -> { deleted }
//   ResolveSecret    { name }         -> { value }
//        (the one value-returning SECRETS route: a session resolves the values its
//         sandbox spec references at sandbox spawn — gated by the caller's readable
//         scopes, the same walk Manager-side injection always used. The value crosses
//         only this authenticated loopback channel, only at sandbox spawn, and never
//         reaches the agent loop — there is still no agent-facing read capability.)
//   Notifications                          -> text/event-stream (the reverse leg:
//        the Manager pushing notifications DOWN to this session, multiplexed as SSE frames
//        of `ControlWire.sessionNotification` JSON — see NotificationHub / SessionNotification)
//   BeginConnection      ConnectionBeginRequest -> { authorizeUrl, state }
//   CompleteConnection   { target, code }       -> "ok" (manual paste completion)
//   PutConnection        { target, value }      -> "ok" (static token)
//   PutConnectionGrant   { target, accessToken, … } -> "ok" (refreshable)
//   DisconnectConnection { target }             -> { disconnected }
//   RejectConnection     { target, reason }     -> { recorded }
//   SetConnectionOffline { target, choice }     -> "ok" (the owner's offline grant, as
//        chosen from this session: "off" | "session" | "all"; a person's connections only)
//   PutMcpServer         { server }             -> "ok" (declare a person's MCP server, or
//        change where it answers: `McpConnection`, no value. A changed address drops the
//        credential stored for the old one.)
//   ResolveConnection    { target }             -> { kind, value }
//        (the ONE value-returning route (Plan 08): an agent turn needs the token
//         in-process; policy gates it to targets whose scope the caller is bound to)
//   ReadRecord       { target }                  -> { record: { value, revision, updatedAt } | null }
//   WriteRecord      { target, expected, value } -> { kind: written, revision } | { kind: stale, current }
//        (records: what session code keeps for a person across sessions, as text the
//         Manager stores and never parses. Policy gates both to owners the caller is bound
//         to, as it gates their connection credentials.)
//   SubscribeHook    { filter, wake? } -> { id }
//   UnsubscribeHook  { id }         -> { dropped }
//        (the hook relay: what this session wants forwarded from the Manager's hook
//         endpoints. A filter is DATA — a conjunction of equalities over paths — because
//         code would make the Manager a version ceiling on the sessions it supervises.
//         With `wake`, the subscription is a doorbell instead: it outlives the launch, and
//         a delivery it matches starts the session while it is stopped — `HookWake`.)
//   ConnectionStatuses                     -> text/event-stream (a second reverse leg:
//        the caller's readable connection statuses on subscribe, then a fresh list on every
//        change — metadata frames of `ControlWire.connectionStatusList`, never values)
//
// Every launch can call the channel: its secret resolves to WHICH session is calling,
// and the secrets/connections handlers apply their own policy per call.

open Fable.Core.JsInterop
open Fable.NodeExtras
open Yession.Domain
open Yession.Domain.Tools
open Yession.Domain.Standings
open Yession.Domain.Access
open Yession.Domain.Hooks
open Yession.Manager
open Yession.Oidc
open Yession.Host.Interop

/// What a control secret resolves to: WHICH launch is calling, and the users the Manager
/// verified into the launch at ID-token issuance (empty until a login completes).
/// Manager-verified, never self-asserted — this is the ABAC composite identity (Plan 06).
type ControlCaller =
    { SessionId : SessionId
      Users : Set<UserId>
      /// Was any login into this launch UNATTRIBUTED — the strategy naming a subject with
      /// no user behind it (`--auth localhost`)? What makes `LocalScope` readable, and
      /// false under every attributed strategy.
      Local : bool
      /// Everyone who has signed in to this SESSION at least once, in any launch: the
      /// Manager's durable `SessionRecord.Members`. What "all my sessions" means.
      Members : Set<UserId>
      /// Connections this launch may resolve on their owner's offline grant, though the owner
      /// is not signed in to it (`OfflineGrant.grantedHere` over the stored grants and
      /// `Members`). Computed per call, so a grant withdrawn is withdrawn at once.
      Offline : Set<ConnectionId> }

module ControlCaller =

    /// The policy's subject for this caller: the ONE place a verified caller becomes one.
    let subject (caller: ControlCaller) : Subject =
        { Session = Some caller.SessionId
          Users = caller.Users
          Local = caller.Local
          Offline = caller.Offline }

/// A secrets-route failure: a policy Deny (403, with the policy's reason) or a store
/// failure (500). Distinct so the route arms stay thin and policy-free — only the
/// Manager can build a verified Subject, so authorization happens in its handlers.
type SecretsError =
    | SecretsDenied of reason: string
    | SecretsFailed of reason: string

/// The Manager's secrets handlers (Plan 06), pre-composed with authorization. `Resolve`
/// is the one operation that returns a value: it feeds env injection at the SESSION'S
/// sandbox spawn, from the caller's own scope only (`SecretStore.SecretResolution`). Set
/// answers metadata, list metadata, delete a flag — the agent-facing surface still has no
/// read.
[<RequireQualifiedAccess>]
type SecretsApi =
    { Set : ControlCaller -> ControlWire.SetSecretRequest -> Async<Result<SecretMetadata, SecretsError>>
      List : ControlCaller -> ControlWire.ListSecretsRequest -> Async<Result<SecretMetadata list, SecretsError>>
      Delete : ControlCaller -> ControlWire.DeleteSecretRequest -> Async<Result<bool, SecretsError>>
      Resolve : ControlCaller -> ControlWire.ResolveSecretRequest -> Async<Result<string, SecretsError>> }

/// The Manager's connection-broker handlers (Plan 08), pre-composed with authorization
/// (`ConnectionAction` × the request's target scope). `Resolve` is the one operation in
/// the whole control surface that returns a secret value; `Status` serves the SSE leg's
/// snapshot and can never carry one.
type ConnectionsApi =
    { Begin : ControlCaller -> ControlWire.ConnectionBeginRequest -> Async<Result<ControlWire.ConnectionBeginResponse, SecretsError>>
      Complete : ControlCaller -> ControlWire.ConnectionCompleteRequest -> Async<Result<unit, SecretsError>>
      Put : ControlCaller -> ControlWire.ConnectionPutRequest -> Async<Result<unit, SecretsError>>
      PutGrant : ControlCaller -> ControlWire.ConnectionPutGrantRequest -> Async<Result<unit, SecretsError>>
      Disconnect : ControlCaller -> ControlWire.ConnectionDisconnectRequest -> Async<Result<ControlWire.ConnectionDisconnectResponse, SecretsError>>
      Reject : ControlCaller -> ControlWire.ConnectionRejectRequest -> Async<Result<ControlWire.ConnectionRejectResponse, SecretsError>>
      Resolve : ControlCaller -> ControlWire.ConnectionResolveRequest -> Async<Result<ControlWire.ConnectionResolveResponse, SecretsError>>
      /// Change where the owner's connection may be used while they are away, as chosen
      /// from the caller's session.
      SetOffline : ControlCaller -> ControlWire.ConnectionOfflineRequest -> Async<Result<unit, SecretsError>>
      /// Declare one of a person's MCP servers in a scope the caller may connect in, or change
      /// one. Configuration, not a value: it comes back on the status leg.
      PutMcpServer : ControlCaller -> ControlWire.McpServerPutRequest -> Async<Result<unit, SecretsError>>
      /// Change where a signed-in person's open MCP servers, all of them, may be used while they
      /// are away, as chosen from the caller's session (`OpenServersAway`).
      SetMcpOpenAway : ControlCaller -> ControlWire.McpOpenAwayRequest -> Async<Result<unit, SecretsError>>
      Status : ControlCaller -> Async<ConnectionStatusList> }

/// The Manager's records handlers, pre-composed with authorization (`RecordAction` × the
/// record's owner). The value crosses in both directions and the Manager never reads it.
[<RequireQualifiedAccess>]
type RecordsApi =
    { Read : ControlCaller -> ControlWire.ReadRecordRequest -> Async<Result<StoredRecord option, SecretsError>>
      Write : ControlCaller -> ControlWire.WriteRecordRequest -> Async<Result<RecordWrite, SecretsError>> }

let private respondJson (res: ServerResponse) (json: string) =
    res.writeHead (200, [ ResponseHeader.ContentType "application/json"; ResponseHeader.CacheControl "no-store" ])
    res.``end`` json

let private respond (res: ServerResponse) (status: int) (text: string) =
    res.writeHead (status, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
    res.``end`` text

/// Handle a control request. Returns false when the path is not a control route, so a
/// composing HTTP server (the management UI shares the port) falls through.
let tryHandle
    (resolve: string -> ControlCaller option)
    (reportName: string -> string -> Async<Result<unit, string>>)
    // Plan 11: the session's own report of whether it is in use, keyed by the per-launch
    // secret exactly like the name report — so the report dies with the launch it describes.
    (reportActivity: string -> bool -> Async<Result<unit, string>>)
    // What the session says about itself, for the roster. Keyed like the two above; the
    // Manager stores the standings and the task gauge, and never learns what they are about.
    (reportStatus: string -> StatusReport -> Async<Result<unit, string>>)
    // What the session tells the hosts of the deployment. Keyed like the three above. The
    // Manager stores the set and relays it, and does not read the data.
    (reportAnnouncements: string -> Announcement list -> Async<Result<unit, string>>)
    (subscribeNotifications: string -> Subscribe<SessionNotification>)
    (registerClient: string -> SessionId -> string -> RegisterClientResponse)
    // A token that names one of the caller's sandboxes' repositories (`ManagerOidc`). The
    // session is the verified caller's. A refusal answers 400 with its reason.
    (mintIdentity: SessionId -> IdentityTokenRequest -> Async<Result<IdentityTokenResponse, string>>)
    (secretsApi: SecretsApi option)
    (connectionsApi: ConnectionsApi option)
    (recordsApi: RecordsApi option)
    (subscribeConnections: string -> Subscribe<ConnectionStatusList>)
    // The hook relay: a session declares a filter over the deliveries it wants forwarded
    // from the Manager's hook endpoints, keyed by its launch secret so the declaration dies
    // with the launch. The Manager verifies a delivery's signature and matches these
    // filters; it never reads one — see `WebhookRelay`. A doorbell it refuses answers why.
    (subscribeHook: string -> ControlWire.SubscribeHookRequest -> Result<string, string>)
    (unsubscribeHook: string -> string -> bool)
    // Audit hook (Plan 06 telemetry): called with the request path whenever a control
    // secret fails to resolve — the one place the path and the failure meet.
    (onUnauthorized: string -> unit)
    (req: IncomingMessage)
    (res: ServerResponse)
    : bool =
    let path = pathnameOf req.url
    if not (path.StartsWith "/control/") then false
    else
        let secret = headerOf req "x-yession-control"
        // Resolve carries the secret STRING out beside the caller, so the branch below holds a
        // `string`, not a `string option`. The old shape kept the option and wrote
        // `Option.defaultValue "" secret` at each keyed handler — a default that could never
        // fire here (a `None` secret cannot resolve to a caller) but read as though a missing
        // secret were an empty one, and would have fed that empty launch key to the privileged
        // handlers the moment this gate's invariant drifted.
        let resolved =
            match secret with
            | Some launchSecret ->
                match resolve launchSecret with
                | Some caller -> Some (launchSecret, caller)
                | None -> None
            | None -> None
        match resolved with
        | None ->
            onUnauthorized path
            respond res 401 "invalid control secret"
        | Some (launchSecret, caller) ->
            let decodeAnd (decode: string -> Result<'a, string>) (handle: 'a -> unit) =
                readBody req (fun body ->
                    match decode body with
                    | Ok value -> handle value
                    | Error e -> respond res 400 (sprintf "malformed control request: %s" e))
            // The two policy-gated families share their outcome mapping and their
            // "no store" refusal; the arms below stay decode -> call -> map.
            let respondWith (encode: 'ok -> string) (outcome: Result<'ok, SecretsError>) =
                match outcome with
                | Ok value -> respondJson res (encode value)
                | Error (SecretsDenied reason) -> respond res 403 reason
                | Error (SecretsFailed reason) -> respond res 500 reason
            let withSecrets (handle: SecretsApi -> unit) =
                match secretsApi with
                | None -> respond res 403 "no secrets store configured"
                | Some api -> handle api
            let withConnections (handle: ConnectionsApi -> unit) =
                match connectionsApi with
                | None -> respond res 403 "no secrets store configured"
                | Some api -> handle api
            let withRecords (handle: RecordsApi -> unit) =
                match recordsApi with
                | None -> respond res 403 "no secrets store configured"
                | Some api -> handle api
            match ControlRoute.parse req.``method`` path with
            | Some ControlRoute.Name ->
                // Session metadata, not environment authority: the secret only names WHICH
                // session is reporting; the Manager updates that session's display name.
                decodeAnd (ControlWire.fromString ControlWire.sessionNameReport) (fun name ->
                    Async.StartImmediate (
                        async {
                            match! reportName launchSecret name with
                            | Ok () -> respond res 200 "ok"
                            | Error e -> respond res 400 e
                        }))
            | Some ControlRoute.Status ->
                // What the session says about itself, for the roster. Same shape as the name
                // report — the secret names the session, the body is facts about it.
                decodeAnd (ControlWire.fromString ControlWire.sessionStatusReport) (fun report ->
                    Async.StartImmediate (
                        async {
                            match! reportStatus launchSecret report with
                            | Ok () -> respond res 200 "ok"
                            | Error e -> respond res 400 e
                        }))
            | Some ControlRoute.Activity ->
                // Plan 11. Same shape as the name report — the secret names the session, the
                // body is one fact about it — and the same discipline: no session content
                // crosses the control channel, only supervision traffic.
                decodeAnd (ControlWire.fromString ControlWire.sessionActivityReport) (fun busy ->
                    Async.StartImmediate (
                        async {
                            match! reportActivity launchSecret busy with
                            | Ok () -> respond res 200 "ok"
                            | Error e -> respond res 400 e
                        }))
            | Some ControlRoute.Announce ->
                // The same shape as the status report. The secret names the session, and
                // the body is the whole set, which replaces the last one.
                decodeAnd (ControlWire.fromString ControlWire.sessionAnnounceReport) (fun announcements ->
                    Async.StartImmediate (
                        async {
                            match! reportAnnouncements launchSecret announcements with
                            | Ok () -> respond res 200 "ok"
                            | Error e -> respond res 400 e
                        }))
            | Some ControlRoute.SubscribeHook ->
                // A filter, not a predicate: the Manager stores what the session said and
                // compares, never interprets. Taking the session's word here is deliberate —
                // it is a child this Manager spawned, calling over the authenticated
                // channel, and it already holds whatever credential it would act on.
                decodeAnd (ControlWire.fromString ControlWire.subscribeHookRequest) (fun request ->
                    match subscribeHook launchSecret request with
                    | Ok id ->
                        respondJson
                            res
                            (ControlWire.toString ControlWire.subscribeHookResponse { ControlWire.SubscribeHookResponse.Id = id })
                    | Error reason -> respond res 400 reason)
            | Some ControlRoute.UnsubscribeHook ->
                decodeAnd (ControlWire.fromString ControlWire.unsubscribeHookRequest) (fun request ->
                    let dropped = unsubscribeHook launchSecret request.Id
                    respondJson
                        res
                        (ControlWire.toString ControlWire.unsubscribeHookResponse { Dropped = dropped }))
            | Some ControlRoute.RegisterClient ->
                // Dynamic client registration (the OIDC RP side of this launch). The
                // secret names the registering session; the redirect URI arrives here —
                // not at spawn — because the session's port is OS-assigned and only
                // known once it listens.
                decodeAnd (Wire.fromString Wire.registerClientRequest) (fun request ->
                    let response = registerClient launchSecret caller.SessionId request.RedirectUri
                    respondJson res (Wire.toString Wire.registerClientResponse response))
            | Some ControlRoute.MintIdentityToken ->
                decodeAnd (Wire.fromString Wire.identityTokenRequest) (fun request ->
                    Async.StartImmediate (
                        async {
                            match! mintIdentity caller.SessionId request with
                            | Ok response -> respondJson res (Wire.toString Wire.identityTokenResponse response)
                            | Error reason -> respond res 400 reason
                        }))
            // Secrets (Plan 06). The arms stay thin: decode, hand the verified
            // caller to the Manager's pre-authorized handlers, map the outcome.
            // No store configured -> a clean 403; a policy Deny -> 403 with its
            // reason; a store failure -> 500.
            | Some ControlRoute.SetSecret ->
                withSecrets (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.setSecretRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Set caller request
                                respondWith (ControlWire.toString ControlWire.secretMetadata) outcome
                            })))
            | Some ControlRoute.ListSecrets ->
                withSecrets (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.listSecretsRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.List caller request
                                respondWith
                                    (fun secretsList ->
                                        ControlWire.toString ControlWire.listSecretsResponse { Secrets = secretsList })
                                    outcome
                            })))
            | Some ControlRoute.ResolveSecret ->
                withSecrets (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.resolveSecretRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Resolve caller request
                                respondWith
                                    (fun value ->
                                        ControlWire.toString ControlWire.resolveSecretResponse { Value = value })
                                    outcome
                            })))
            | Some ControlRoute.DeleteSecret ->
                withSecrets (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.deleteSecretRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Delete caller request
                                respondWith
                                    (fun deleted -> ControlWire.toString ControlWire.deleteSecretResponse { Deleted = deleted })
                                    outcome
                            })))
            // Connections (Plan 08). Same thin-arm shape as secrets: decode, hand the
            // verified caller to the pre-authorized handlers, map the outcome.
            | Some ControlRoute.BeginConnection ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionBeginRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Begin caller request
                                respondWith (ControlWire.toString ControlWire.connectionBeginResponse) outcome
                            })))
            | Some ControlRoute.CompleteConnection ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionCompleteRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Complete caller request
                                respondWith (fun () -> "\"ok\"") outcome
                            })))
            | Some ControlRoute.PutConnection ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionPutRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Put caller request
                                respondWith (fun () -> "\"ok\"") outcome
                            })))
            | Some ControlRoute.PutConnectionGrant ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionPutGrantRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.PutGrant caller request
                                respondWith (fun () -> "\"ok\"") outcome
                            })))
            | Some ControlRoute.DisconnectConnection ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionDisconnectRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Disconnect caller request
                                respondWith (ControlWire.toString ControlWire.connectionDisconnectResponse) outcome
                            })))
            | Some ControlRoute.RejectConnection ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionRejectRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Reject caller request
                                respondWith (ControlWire.toString ControlWire.connectionRejectResponse) outcome
                            })))
            | Some ControlRoute.SetConnectionOffline ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionOfflineRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.SetOffline caller request
                                respondWith (fun () -> "\"ok\"") outcome
                            })))
            | Some ControlRoute.PutMcpServer ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.mcpServerPutRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.PutMcpServer caller request
                                respondWith (fun () -> "\"ok\"") outcome
                            })))
            | Some ControlRoute.SetMcpOpenAway ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.mcpOpenAwayRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.SetMcpOpenAway caller request
                                respondWith (fun () -> "\"ok\"") outcome
                            })))
            | Some ControlRoute.ResolveConnection ->
                withConnections (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.connectionResolveRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Resolve caller request
                                respondWith (ControlWire.toString ControlWire.connectionResolveResponse) outcome
                            })))
            // Records. The same thin arms: decode, hand the verified caller to the
            // pre-authorized handlers, map the outcome.
            | Some ControlRoute.ReadRecord ->
                withRecords (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.readRecordRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Read caller request
                                respondWith
                                    (fun record ->
                                        ControlWire.toString ControlWire.readRecordResponse { ControlWire.ReadRecordResponse.Record = record })
                                    outcome
                            })))
            | Some ControlRoute.WriteRecord ->
                withRecords (fun api ->
                    decodeAnd (ControlWire.fromString ControlWire.writeRecordRequest) (fun request ->
                        Async.StartImmediate (
                            async {
                                let! outcome = api.Write caller request
                                respondWith (ControlWire.toString ControlWire.recordWrite) outcome
                            })))
            | Some ControlRoute.ConnectionStatuses ->
                // The connections reverse leg: the caller's current readable statuses as
                // the first frame (so a subscriber needs no separate snapshot call), then
                // a fresh list whenever one changes. Metadata only, never values.
                match connectionsApi with
                | None -> respond res 403 "no secrets store configured"
                | Some api ->
                    // The snapshot is awaited, so it cannot ride the subscription: `stream` hands
                    // back its sink and this route writes the first frame itself.
                    let sink =
                        Sse.stream req res
                            (ControlWire.toString ControlWire.connectionStatusList)
                            (subscribeConnections launchSecret)
                    Async.StartImmediate (
                        async {
                            let! snapshot = api.Status caller
                            sink snapshot
                        })
            | Some ControlRoute.Notifications ->
                // The reverse leg: a long-lived SSE stream the Manager pushes notifications
                // down. The secret already resolved to capabilities above, so it is valid.
                Sse.stream req res
                    (ControlWire.toString ControlWire.sessionNotification)
                    (subscribeNotifications launchSecret)
                |> ignore
            | None -> respond res 404 "not found"
        true
