module Yession.Host.ManagerOidc

// The Manager's OIDC provider endpoint (Node adapter over Yession.Oidc): discovery,
// JWKS, /authorize (code + PKCE) and /token, sharing the Manager's HTTP endpoint with
// the control RPC and the management UI.
//
// The signing keypair is generated HERE, once per Manager start, through jose on Node's
// built-in WebCrypto with `extractable = false`: the private key is a non-extractable
// CryptoKey — no code path can serialize it — living only in process memory and dying
// with the process. Nothing signed outlives it: children die with the Manager (parent
// guard), and codes/cookies are equally ephemeral.
//
// Routes (all `cache-control: no-store`):
//   GET  /.well-known/openid-configuration   discovery document
//   GET  /jwks                               the PUBLIC signing key
//   GET  /authorize                          code + PKCE; user via the injected strategy
//   POST /token                              code exchange -> signed ID token

open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Yession.Domain
open Yession.Domain.Access
open Yession.Oidc
open Yession.Host.Interop

let private urlEncode (s: string) : string = JS.encodeURIComponent s

/// The JWKS document this Manager publishes: what jose exported, annotated with the id and
/// the algorithm it signs under. Only ever called with the PUBLIC key — exporting the
/// private key would throw (non-extractable).
///
/// The mapping is here and the document's shape is in `Wire`, beside the three other
/// documents this endpoint serves: jose is the adapter's to know, and the bytes are the
/// provider's wire contract.
let private jwksJson (publicJwk: Fable.Jose.Jwk) (kid: string) : string =
    Wire.toString
        Wire.jwks
        { Jwks.Keys =
            [ { JwksKey.Kty = publicJwk.kty
                JwksKey.Crv = publicJwk.crv
                JwksKey.X = publicJwk.x
                JwksKey.Y = publicJwk.y
                JwksKey.N = publicJwk.n
                JwksKey.E = publicJwk.e
                JwksKey.Kid = kid
                JwksKey.Alg = Wire.signingAlgorithm
                JwksKey.Use = "sig" } ] }

let private respond (res: ServerResponse) (status: int) (contentType: string) (body: string) =
    res.writeHead (status, [ ResponseHeader.ContentType contentType; ResponseHeader.CacheControl "no-store" ])
    res.``end`` body

let private redirect (res: ServerResponse) (location: string) =
    res.writeHead (302, [ ResponseHeader.Location location; ResponseHeader.CacheControl "no-store" ])
    res.``end`` ""

type Provider =
    { /// Handle an OIDC route; false when the path is not one, so the composing server
      /// (control RPC + management UI share the port) falls through.
      TryHandle : IncomingMessage -> ServerResponse -> bool
      /// Dynamic client registration, called from the control channel: bind a client to
      /// the calling launch's control secret. Re-registration replaces (relaunch).
      RegisterClient : string -> SessionId -> string -> RegisterClientResponse
      /// The launch died — its client registration dies with it.
      RevokeByControlSecret : string -> unit }

/// Create the provider. `issuerOf` is read lazily per request because the Manager's
/// endpoint port is only known once its server listens. `onTokenIssued` fires on every
/// successful /token redeem with the launch's control secret, the client session, the
/// authenticated subject, and the verified claims behind it (None = unattributed) — the
/// Manager's one chance to RECORD which user it verified into which launch (Plan 06: the
/// bindings behind ABAC).
let create
    (issuerOf: unit -> string)
    (strategy: AuthenticationStrategy)
    (onTokenIssued: string -> SessionId -> UserId -> UserClaims option -> unit)
    : Async<Provider> =
    async {
        // RSA via WebCrypto; the `false` here is the non-extractability invariant.
        let! keys =
            Fable.Jose.generateKeyPair
                Wire.signingAlgorithm
                (jsOptions<Fable.Jose.GenerateKeyPairOptions> (fun o -> o.extractable <- false))
            |> Interop.awaitPromise
        let! publicJwk = Fable.Jose.exportJWK keys.publicKey |> Interop.awaitPromise
        // The key's thumbprint names it. A relying party that caches keys by id (AWS STS)
        // fetches the set again for an id it has not seen, so a new key at each start is
        // picked up with no step.
        let! kid = Fable.Jose.calculateJwkThumbprint publicJwk |> Interop.awaitPromise

        let registry = ClientRegistry (randomSecret)
        let nowUnix () = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds ()
        let codes = CodeStore (randomSecret, nowUnix, sha256Base64Url)

        let discoveryJson () =
            let issuer = issuerOf ()
            Wire.toString
                Wire.discovery
                { Issuer = issuer
                  AuthorizationEndpoint = issuer + "/authorize"
                  TokenEndpoint = issuer + "/token"
                  JwksUri = issuer + "/jwks" }

        let handleAuthorize (req: IncomingMessage) (res: ServerResponse) =
            match Provider.authorize registry (queryParamOf req.url) with
            | Error (ClientError message) -> respond res 400 "text/plain" message
            | Error (RedirectableError (redirectUri, error, state)) ->
                let stateSuffix = state |> Option.map (fun s -> "&state=" + urlEncode s) |> Option.defaultValue ""
                redirect res (sprintf "%s?error=%s%s" redirectUri (urlEncode error) stateSuffix)
            | Ok request ->
                // A page that signs in in the background asks for the code in the body
                // (`BackgroundSignIn`). It asks from the session's origin, which is not this
                // one, so the answer names the one origin that may read it: the origin of the
                // redirect address that this Manager registered for the client. No other
                // origin reads a code, and the code is of no use without the PKCE verifier
                // that only the session holds.
                let inBackground =
                    queryParamOf req.url BackgroundSignIn.responseModeName = Some BackgroundSignIn.responseMode
                let toThePage (status: int) (body: string) =
                    res.writeHead (
                        status,
                        [ ResponseHeader.ContentType "text/plain"
                          ResponseHeader.CacheControl "no-store"
                          ResponseHeader.AccessControlAllowOrigin (requestUrl request.Client.RedirectUri).origin
                          ResponseHeader.AccessControlAllowCredentials
                          ResponseHeader.Vary "Origin" ])
                    res.``end`` body
                Async.StartImmediate (
                    async {
                        let context =
                            { RemoteAddress = remoteAddressOf req
                              Query = queryParamOf req.url
                              Header = fun name -> headerOf req name }
                        let! outcome = strategy.Authenticate context
                        match GrantedIdentity.ofOutcome outcome with
                        | None ->
                            let reason = match outcome with Denied r -> r | _ -> "denied"
                            if inBackground then toThePage 401 reason else respond res 401 "text/plain" reason
                        | Some identity when inBackground ->
                            let code = codes.Issue request.Client request.Challenge identity
                            toThePage 200 (BackgroundSignIn.grant urlEncode code request.State)
                        | Some identity ->
                            let code = codes.Issue request.Client request.Challenge identity
                            redirect
                                res
                                (sprintf
                                    "%s?code=%s&state=%s"
                                    request.Client.RedirectUri
                                    (urlEncode code)
                                    (urlEncode request.State))
                    })

        let handleToken (req: IncomingMessage) (res: ServerResponse) =
            readBody req (fun body ->
                match Provider.token registry codes timingSafeEqualStr (Form.parse body) with
                | Error InvalidClient -> respond res 401 "application/json" (Wire.toString Wire.tokenError "invalid_client")
                | Error (InvalidGrant _) -> respond res 400 "application/json" (Wire.toString Wire.tokenError "invalid_grant")
                | Error (InvalidRequest _) -> respond res 400 "application/json" (Wire.toString Wire.tokenError "invalid_request")
                | Ok grant ->
                    // Record the binding BEFORE the token response leaves: the moment
                    // the RP holds the token, the Manager already knows the user.
                    // ClientId is a session id by construction (only DCR from the
                    // control channel registers clients); a parse failure is a bug
                    // surfaced by the policy denying, never a crash here.
                    (match SessionId.create grant.Client.ClientId, UserId.create grant.Identity.Subject with
                     | Ok sessionId, Ok subject ->
                         onTokenIssued grant.Client.ControlSecret sessionId subject grant.Identity.Claims
                     | _ -> ())
                    let payload =
                        IdTokenAttribution.ofIdentity grant.Identity.Claims
                        |> Wire.toString Wire.idTokenAttribution
                        |> Fable.Jose.JwtPayload.ofJson
                    Async.StartImmediate (
                        async {
                            let! idToken =
                                (Fable.Jose.signJwt payload)
                                    .setProtectedHeader(
                                        jsOptions<Fable.Jose.JwsHeaderParameters> (fun h ->
                                            h.alg <- Wire.signingAlgorithm
                                            h.kid <- kid))
                                    .setIssuer(issuerOf ())
                                    .setSubject(grant.Identity.Subject)
                                    .setAudience(grant.Client.ClientId)
                                    .setIssuedAt()
                                    .setExpirationTime("10m")
                                    .sign keys.privateKey
                                |> Interop.awaitPromise
                            respond
                                res
                                200
                                "application/json"
                                (Wire.toString
                                    Wire.tokenResponse
                                    { AccessToken = randomSecret ()
                                      TokenType = "Bearer"
                                      IdToken = idToken
                                      ExpiresIn = 600 })
                        }))

        return
            { TryHandle =
                fun req res ->
                    match req.``method``, pathnameOf req.url with
                    | "GET", "/.well-known/openid-configuration" ->
                        respond res 200 "application/json" (discoveryJson ())
                        true
                    | "GET", "/jwks" ->
                        respond res 200 "application/json" (jwksJson publicJwk kid)
                        true
                    | "GET", "/authorize" ->
                        handleAuthorize req res
                        true
                    | "POST", "/token" ->
                        handleToken req res
                        true
                    | _ -> false
              RegisterClient =
                fun controlSecret sessionId redirectUri ->
                    let client = registry.Register controlSecret sessionId redirectUri
                    { ClientId = client.ClientId
                      ClientSecret = client.ClientSecret
                      Issuer = issuerOf () }
              RevokeByControlSecret = registry.RevokeByControlSecret }
    }
