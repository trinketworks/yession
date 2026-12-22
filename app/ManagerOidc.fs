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
//
// When the issuer is published apart from the Manager (`--issuer`), the first two routes
// move to `TryHandlePublic`, which the Manager serves on its own listener
// (`--issuer-socket`). That listener answers those two documents and nothing else, so a
// public front can map it without exposing a route that trusts a header.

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
      /// The public listener's whole handler: `GET` or `HEAD` of the discovery document and
      /// the key set, and 404 for everything else. It reads no header, so nothing a client
      /// sends can name a user. A relying party may cache both documents for five minutes.
      TryHandlePublic : IncomingMessage -> ServerResponse -> unit
      /// Dynamic client registration, called from the control channel: bind a client to
      /// the calling launch's control secret. Re-registration replaces (relaunch).
      RegisterClient : string -> SessionId -> string -> RegisterClientResponse
      /// Sign a token that names a sandbox's repository, for one audience, called from the
      /// control channel. The session is the caller's, never the body's. `sub` is
      /// `repo:<owner>/<repo>`, which a relying party's trust rule matches. The token lives
      /// fifteen minutes, and the session renews it before then.
      MintWorkload : SessionId -> IdentityTokenRequest -> Async<Result<IdentityTokenResponse, string>>
      /// The launch died — its client registration dies with it.
      RevokeByControlSecret : string -> unit }

/// Create the provider. `issuerOf` (the issuer's identifier) and `endpointOf` (the origin
/// that `/authorize` and `/token` answer at) are read lazily per request because the Manager's
/// endpoint port is only known once its server listens. They are one origin unless the issuer
/// is published apart (`publishedApart`): then people still sign in at the Manager's origin,
/// and only the two public documents are at the issuer's. `onTokenIssued` fires on every
/// successful /token redeem with the launch's control secret, the client session, the
/// authenticated subject, and the verified claims behind it (None = unattributed) — the
/// Manager's one chance to RECORD which user it verified into which launch (Plan 06: the
/// bindings behind ABAC).
/// How long a workload token lives. AWS takes one of at most a day, and the session renews
/// every five minutes, so three renewals can fail before the file is stale.
let workloadLifetime = System.TimeSpan.FromMinutes 15.

let create
    (issuerOf: unit -> string)
    (endpointOf: unit -> string)
    (publishedApart: bool)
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
            let endpoint = endpointOf ()
            Wire.toString
                Wire.discovery
                { Issuer = issuer
                  AuthorizationEndpoint = endpoint + "/authorize"
                  TokenEndpoint = endpoint + "/token"
                  JwksUri = issuer + "/jwks" }

        let publicDocument (pathname: string) : string option =
            match pathname with
            | "/.well-known/openid-configuration" -> Some (discoveryJson ())
            | "/jwks" -> Some (jwksJson publicJwk kid)
            | _ -> None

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
                    // A subject that is not a user id is a bug surfaced by the policy
                    // denying, never a crash here.
                    (match UserId.create grant.Identity.Subject with
                     | Ok subject ->
                         onTokenIssued grant.Client.ControlSecret grant.Client.Session subject grant.Identity.Claims
                     | Error _ -> ())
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
                    | "GET", path when not publishedApart && (publicDocument path).IsSome ->
                        respond res 200 "application/json" (publicDocument path).Value
                        true
                    | "GET", "/authorize" ->
                        handleAuthorize req res
                        true
                    | "POST", "/token" ->
                        handleToken req res
                        true
                    | _ -> false
              TryHandlePublic =
                fun req res ->
                    match req.``method``, publicDocument (pathnameOf req.url) with
                    | ("GET" | "HEAD") as verb, Some body ->
                        res.writeHead (
                            200,
                            [ ResponseHeader.ContentType "application/json"
                              ResponseHeader.CacheControl "public, max-age=300" ])
                        res.``end`` (if verb = "HEAD" then "" else body)
                    | _ ->
                        res.writeHead (404, [ ResponseHeader.ContentType "text/plain"; ResponseHeader.CacheControl "no-store" ])
                        res.``end`` "not found"
              RegisterClient =
                fun controlSecret sessionId redirectUri ->
                    let client = registry.Register controlSecret sessionId redirectUri
                    { ClientId = client.ClientId
                      ClientSecret = client.ClientSecret
                      Issuer = issuerOf () }
              MintWorkload =
                fun session request ->
                    async {
                        let issuer = issuerOf ()
                        match RepoRef.create request.Repository, WorkloadAudience.check issuer request.Audience with
                        | Error reason, _ -> return Error (sprintf "the repository '%s' is not owner/repo: %s" request.Repository reason)
                        | _, Error reason -> return Error reason
                        | Ok repository, Ok audience ->
                            let now = nowUnix ()
                            let expiresAt = now + int64 workloadLifetime.TotalSeconds
                            let payload =
                                Wire.workloadClaims
                                    { NotBefore = now - 30L
                                      ExpiresAt = expiresAt
                                      TokenId = randomSecret ()
                                      Repository = RepoRef.value repository
                                      RepositoryOwner = RepoRef.owner repository
                                      Session = SessionId.value session
                                      Sandbox = request.Sandbox }
                                |> Fable.Jose.JwtPayload.ofJson
                            let! token =
                                (Fable.Jose.signJwt payload)
                                    .setProtectedHeader(
                                        jsOptions<Fable.Jose.JwsHeaderParameters> (fun h ->
                                            h.alg <- Wire.signingAlgorithm
                                            h.kid <- kid))
                                    .setIssuer(issuer)
                                    .setSubject("repo:" + RepoRef.value repository)
                                    .setAudience(audience)
                                    .setIssuedAt()
                                    .sign keys.privateKey
                                |> Interop.awaitPromise
                            return Ok { IdentityTokenResponse.Token = token; IdentityTokenResponse.ExpiresAt = expiresAt }
                    }
              RevokeByControlSecret = registry.RevokeByControlSecret }
    }
