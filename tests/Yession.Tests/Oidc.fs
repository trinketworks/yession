module Yession.Tests.Oidc

// Conformance checks for the OIDC provider (Manager = OP) and the session's access
// gating, in three layers:
//
//   * PURE (cheap tier): the provider core against the specs it implements — PKCE S256
//     against the RFC 7636 Appendix B vector, the RFC 6749 §4.1.2.1/§5.2 error
//     taxonomy, single-use/expiring codes, registration lifecycle, wire codecs, and
//     the pure auth stores (pending logins, cookies, peer tokens).
//   * OP over HTTP ([Ports]): the real ManagerOidc endpoint driven as a raw OAuth
//     client — happy path with a jose-verified ID token (the second independent
//     verifier; the certified openid-client inside the session is the first), code
//     replay, wrong verifier, wrong secret.
//   * The composed flow ([Ports]): a real Manager + child Session, the full
//     login bounce via OidcHttp, the gated data surfaces, the ungated shell and the
//     fingerprinted assets it names, and registration revocation on stop.
//
// The key non-extractability invariant is pinned at the mechanism level: a jose
// keypair generated `extractable = false` must refuse to export its private half.

open System
open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Fable.Pyxpecto
open Yession.Domain
open Yession.Domain.Access
open Yession.Oidc
open Yession.Host
open Yession.Tests.Support

// --- Pure: PKCE ---------------------------------------------------------------------

let private pkceTests =
    testList "PKCE (RFC 7636)" [
        testCase "S256 matches the Appendix B vector" <| fun () ->
            let verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"
            let challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"
            Expect.equal (Interop.sha256Base64Url verifier) challenge "BASE64URL(SHA256(verifier))"
    ]

// --- Pure: provider core ------------------------------------------------------------

let private sessionId = SessionId.create "op-session" |> expect

/// A registry+codestore pair over injected primitives; the clock is a mutable cell so
/// expiry is deterministic.
let private makeProvider () =
    let mutable now = 1000L
    let mutable counter = 0
    let mint () =
        counter <- counter + 1
        sprintf "minted-%d" counter
    let registry = ClientRegistry (mint)
    let codes = CodeStore (mint, (fun () -> now), Interop.sha256Base64Url)
    registry, codes, (fun t -> now <- t)

let private verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"
let private challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"

/// The unattributed identity the localhost strategy grants.
let private localIdentity : GrantedIdentity = { Subject = "local"; Claims = None }

let private queryOfList (pairs: (string * string) list) : string -> string option =
    fun name -> pairs |> List.tryPick (fun (k, v) -> if k = name then Some v else None)

let private goodAuthorize (client: RegisteredClient) =
    [ "client_id", client.ClientId
      "redirect_uri", client.RedirectUri
      "response_type", "code"
      "state", "xyz"
      "code_challenge", challenge
      "code_challenge_method", "S256" ]

let private providerTests =
    testList "Provider core (RFC 6749 error taxonomy)" [
        testCase "registration binds a client to its control secret; revocation removes it; re-registration replaces" <| fun () ->
            let registry, _, _ = makeProvider ()
            let client = registry.Register "ctl-secret" sessionId "http://127.0.0.1:9001/callback"
            Expect.equal client.ClientId ("session:" + SessionId.value sessionId) "client id = session: + session id"
            Expect.equal client.Session sessionId "the client carries its session"
            Expect.equal (registry.TryFind client.ClientId) (Some client) "registered"
            let relaunched = registry.Register "ctl-secret-2" sessionId "http://127.0.0.1:9002/callback"
            Expect.equal (registry.TryFind client.ClientId) (Some relaunched) "relaunch replaces the registration"
            registry.RevokeByControlSecret "ctl-secret-2"
            Expect.equal (registry.TryFind client.ClientId) None "revoked with its launch's secret"

        testCase "authorize: unknown client and redirect_uri mismatch are 400s, NEVER redirects" <| fun () ->
            let registry, _, _ = makeProvider ()
            let client = registry.Register "s" sessionId "http://127.0.0.1:9001/callback"
            match Provider.authorize registry (queryOfList [ "client_id", "ghost" ]) with
            | Error (ClientError _) -> ()
            | other -> failwithf "expected ClientError for an unknown client, got %A" other
            match Provider.authorize registry (queryOfList [ "client_id", client.ClientId; "redirect_uri", "http://evil/" ]) with
            | Error (ClientError _) -> ()
            | other -> failwithf "expected ClientError for a redirect_uri mismatch, got %A" other

        testCase "authorize: wrong response_type redirects with unsupported_response_type; missing PKCE/state with invalid_request; plain is rejected" <| fun () ->
            let registry, _, _ = makeProvider ()
            let client = registry.Register "s" sessionId "http://127.0.0.1:9001/callback"
            let replace key value = goodAuthorize client |> List.map (fun (k, v) -> if k = key then k, value else k, v)
            let without key = goodAuthorize client |> List.filter (fun (k, _) -> k <> key)
            match Provider.authorize registry (queryOfList (replace "response_type" "token")) with
            | Error (RedirectableError (uri, "unsupported_response_type", Some "xyz")) ->
                Expect.equal uri client.RedirectUri "redirects to the validated URI"
            | other -> failwithf "expected unsupported_response_type, got %A" other
            for broken in [ without "state"; without "code_challenge"; replace "code_challenge_method" "plain" ] do
                match Provider.authorize registry (queryOfList broken) with
                | Error (RedirectableError (_, "invalid_request", _)) -> ()
                | other -> failwithf "expected invalid_request, got %A" other
            match Provider.authorize registry (queryOfList (goodAuthorize client)) with
            | Ok request ->
                Expect.equal request.Challenge challenge "the challenge is bound"
                Expect.equal request.State "xyz" "the state rides through"
            | other -> failwithf "expected a validated request, got %A" other

        testCase "codes are single-use, burn on failed redeem, expire at 60s, and bind client + redirect_uri + verifier" <| fun () ->
            let registry, codes, setNow = makeProvider ()
            let client = registry.Register "s" sessionId "http://127.0.0.1:9001/callback"
            // Happy path, then replay.
            let code = codes.Issue client challenge localIdentity
            Expect.equal (codes.Redeem code client.ClientId client.RedirectUri verifier) (Ok localIdentity) "redeems to the identity"
            match codes.Redeem code client.ClientId client.RedirectUri verifier with
            | Error _ -> ()
            | Ok _ -> failwith "a code redeems at most once"
            // A failed check burns the code too.
            let burned = codes.Issue client challenge localIdentity
            match codes.Redeem burned client.ClientId client.RedirectUri "wrong-verifier" with
            | Error _ -> ()
            | Ok _ -> failwith "a bad verifier must not redeem"
            match codes.Redeem burned client.ClientId client.RedirectUri verifier with
            | Error _ -> ()
            | Ok _ -> failwith "a failed redeem must burn the code"
            // Binding checks.
            let bound = codes.Issue client challenge localIdentity
            match codes.Redeem bound "other-client" client.RedirectUri verifier with
            | Error _ -> ()
            | Ok _ -> failwith "a code is bound to its client"
            let bound2 = codes.Issue client challenge localIdentity
            match codes.Redeem bound2 client.ClientId "http://evil/" verifier with
            | Error _ -> ()
            | Ok _ -> failwith "a code is bound to its redirect_uri"
            // Expiry.
            let stale = codes.Issue client challenge localIdentity
            setNow 1061L
            match codes.Redeem stale client.ClientId client.RedirectUri verifier with
            | Error _ -> ()
            | Ok _ -> failwith "codes expire after 60s"

        testCase "token: the RFC 6749 §5.2 taxonomy — invalid_request, invalid_client, invalid_grant" <| fun () ->
            let registry, codes, _ = makeProvider ()
            let client = registry.Register "s" sessionId "http://127.0.0.1:9001/callback"
            let goodForm code =
                Map.ofList
                    [ "grant_type", "authorization_code"
                      "client_id", client.ClientId
                      "client_secret", client.ClientSecret
                      "code", code
                      "redirect_uri", client.RedirectUri
                      "code_verifier", verifier ]
            match Provider.token registry codes (=) (Map.ofList [ "grant_type", "password" ]) with
            | Error (InvalidRequest _) -> ()
            | other -> failwithf "expected invalid_request for a foreign grant type, got %A" other
            match Provider.token registry codes (=) (goodForm "c" |> Map.add "client_id" "ghost") with
            | Error InvalidClient -> ()
            | other -> failwithf "expected invalid_client for an unknown client, got %A" other
            match Provider.token registry codes (=) (goodForm "c" |> Map.add "client_secret" "stolen") with
            | Error InvalidClient -> ()
            | other -> failwithf "expected invalid_client for a wrong secret, got %A" other
            match Provider.token registry codes (=) (goodForm "never-issued") with
            | Error (InvalidGrant _) -> ()
            | other -> failwithf "expected invalid_grant for an unknown code, got %A" other
            let code = codes.Issue client challenge localIdentity
            match Provider.token registry codes (=) (goodForm code) with
            | Ok grant -> Expect.equal grant.Identity.Subject "local" "the grant carries the subject"
            | other -> failwithf "expected a grant, got %A" other
    ]

// --- Pure: strategy, stores, wire, cookies/forms ------------------------------------

let private contextOf (address: string option) (headers: (string * string) list) : AuthenticationContext =
    { RemoteAddress = address
      Query = fun _ -> None
      Header = fun name -> headers |> List.tryPick (fun (k, v) -> if k = name then Some v else None) }

let private strategyTests =
    testList "Authentication strategy" [
        testCaseAsync "localhost grants unattributed loopback access only" <|
            async {
                let authAt address = Strategy.localhost.Authenticate (contextOf address [])
                for loopback in [ "127.0.0.1"; "::1"; "::ffff:127.0.0.1" ] do
                    match! authAt (Some loopback) with
                    | Unattributed subject -> Expect.equal subject "local" "the single local user"
                    | outcome -> failwithf "loopback %s must grant unattributed access, got %A" loopback outcome
                match! authAt (Some "192.168.1.50") with
                | Denied _ -> ()
                | outcome -> failwithf "a non-loopback address must be denied, got %A" outcome
                match! authAt None with
                | Denied _ -> ()
                | outcome -> failwithf "an unknown address must be denied, got %A" outcome
            }

        testCaseAsync "none denies everything" <|
            async {
                match! Strategy.none.Authenticate (contextOf (Some "127.0.0.1") [ Strategy.SubjectHeader, "nick" ]) with
                | Denied _ -> ()
                | outcome -> failwithf "the none strategy must deny, got %A" outcome
            }

        testCaseAsync "trusted-headers attributes the asserted user with all claim headers mapped" <|
            async {
                let headers =
                    [ Strategy.SubjectHeader, "nick@example.com"
                      Strategy.NameHeader, "Nick"
                      Strategy.EmailHeader, "nick@example.com"
                      Strategy.PictureHeader, "https://example.com/nick.png"
                      Strategy.ClaimsHeader, """{"caps":["admin"]}""" ]
                match! Strategy.trustedHeaders.Authenticate (contextOf None headers) with
                | Attributed claims ->
                    Expect.equal claims.Subject "nick@example.com" "subject from x-yession-user"
                    Expect.equal claims.DisplayName (Some "Nick") "display name mapped"
                    Expect.equal claims.Email (Some "nick@example.com") "email mapped"
                    Expect.equal claims.Picture (Some "https://example.com/nick.png") "picture mapped"
                    Expect.equal claims.Extra [ Strategy.ClaimsHeader, """{"caps":["admin"]}""" ] "extra claims carried verbatim"
                | outcome -> failwithf "expected an attributed user, got %A" outcome
            }

        testCaseAsync "trusted-headers decodes an RFC 2047 encoded-word display name" <|
            async {
                // Tailscale's `Tailscale-User-Name` header MIME-encodes a non-ASCII name,
                // same as an email header would, because HTTP headers are meant to stay
                // US-ASCII. The Caddyfile copies it into x-yession-user-name verbatim.
                let headers =
                    [ Strategy.SubjectHeader, "tri@example.com"
                      Strategy.NameHeader, "=?utf-8?q?Tr=C3=AD?=" ]
                match! Strategy.trustedHeaders.Authenticate (contextOf None headers) with
                | Attributed claims -> Expect.equal claims.DisplayName (Some "Trí") "decoded to plain UTF-8"
                | outcome -> failwithf "expected an attributed user, got %A" outcome

                // Base64 (B encoding) is the other RFC 2047 form.
                let headersB =
                    [ Strategy.SubjectHeader, "tri@example.com"
                      Strategy.NameHeader, "=?utf-8?b?VHLDrQ==?=" ]
                match! Strategy.trustedHeaders.Authenticate (contextOf None headersB) with
                | Attributed claims -> Expect.equal claims.DisplayName (Some "Trí") "decoded B-encoding too"
                | outcome -> failwithf "expected an attributed user, got %A" outcome

                // A plain ASCII name carries no encoded word and passes through untouched.
                let headersPlain = [ Strategy.SubjectHeader, "nick@example.com"; Strategy.NameHeader, "Nick" ]
                match! Strategy.trustedHeaders.Authenticate (contextOf None headersPlain) with
                | Attributed claims -> Expect.equal claims.DisplayName (Some "Nick") "unencoded names are unaffected"
                | outcome -> failwithf "expected an attributed user, got %A" outcome
            }

        testCaseAsync "trusted-headers denies without the subject header, even from loopback" <|
            async {
                match! Strategy.trustedHeaders.Authenticate (contextOf (Some "127.0.0.1") []) with
                | Denied _ -> ()
                | outcome -> failwithf "no identity header must deny, got %A" outcome
                match! Strategy.trustedHeaders.Authenticate (contextOf None [ Strategy.SubjectHeader, "   " ]) with
                | Denied _ -> ()
                | outcome -> failwithf "a blank identity header must deny, got %A" outcome
            }

        testCase "strategy names resolve exactly; unknown names are errors; no name is deny-everything" <| fun () ->
            Expect.equal (Strategy.ofName None |> Result.map (fun s -> s.Name)) (Ok "none") "no --auth is the none strategy"
            Expect.equal (Strategy.ofName (Some "localhost") |> Result.map (fun s -> s.Name)) (Ok "localhost") "localhost"
            Expect.equal (Strategy.ofName (Some "trusted-headers") |> Result.map (fun s -> s.Name)) (Ok "trusted-headers") "trusted-headers"
            Expect.isError (Strategy.ofName (Some "loopback")) "unknown names fail loudly"
    ]

let private storeTests =
    testList "Session auth stores" [
        testCase "pending logins are single-use and expire at 5 minutes" <| fun () ->
            let mutable now = 0L
            let logins = Yession.Session.PendingLogins (fun () -> now)
            let login verifier : Yession.Session.PendingLogin = { Verifier = verifier; By = Yession.Session.SignInBy.Navigation }
            logins.Add "state-1" (login "verifier-1")
            Expect.equal (logins.Take "state-1") (Some (login "verifier-1")) "takes once"
            Expect.equal (logins.Take "state-1") None "single use"
            logins.Add "state-2" (login "verifier-2")
            now <- 301L
            Expect.equal (logins.Take "state-2") None "expired logins do not take"
            Expect.equal (logins.Take "never-added") None "unknown states do not take"

        // A login is begun for every browser that asks `/me` with no sign-in, and one nobody
        // calls back is never taken. What is pinned is that such logins do not pile up for the
        // life of the process: a login added forgets every one that has expired.
        testCase "a pending login added forgets the logins that have expired" <| fun () ->
            let mutable now = 0L
            let logins = Yession.Session.PendingLogins (fun () -> now)
            let login : Yession.Session.PendingLogin = { Verifier = "v"; By = Yession.Session.SignInBy.Background }
            for i in 1 .. 50 do logins.Add (sprintf "abandoned-%d" i) login
            now <- 301L
            logins.Add "fresh" login
            Expect.equal logins.Count 1 "only the login that has not expired is held"

        // The callback answers a navigation with a redirect and a page in the background with
        // none, and the query of the callback is the same for both. So it is the pending login
        // that says which.
        testCase "a pending login keeps how its sign-in was begun" <| fun () ->
            let logins = Yession.Session.PendingLogins (fun () -> 0L)
            logins.Add "state" { Verifier = "v"; By = Yession.Session.SignInBy.Background }
            Expect.equal
                (logins.Take "state" |> Option.map (fun login -> login.By))
                (Some Yession.Session.SignInBy.Background)
                "begun in the background"

        testCase "cookie sessions map minted values to identities; peer tokens carry their minted attribution" <| fun () ->
            let mutable counter = 0
            let mint () = counter <- counter + 1; sprintf "value-%d" counter
            let user = UserId.create "nick@example.com" |> expect
            let cookies = Yession.Session.CookieSessions (mint)
            let localIdentity : Yession.Session.CookieIdentity =
                { Subject = "local"; DisplayName = None; Attribution = Yession.Session.UnattributedAccess }
            let value = cookies.Mint localIdentity
            Expect.equal (cookies.IdentityOf value) (Some localIdentity) "a minted cookie has its identity"
            Expect.equal (cookies.SubjectOf value) (Some "local") "and its subject"
            Expect.equal (cookies.IdentityOf "forged") None "a forged cookie has none"
            let tokens = Yession.Session.PeerTokens (mint)
            let unattributed = tokens.Mint Yession.Session.UnattributedAccess
            Expect.equal
                (tokens.Validate unattributed)
                (Some Yession.Session.UnattributedAccess)
                "a minted token validates with its attribution"
            let attributed = tokens.Mint (Yession.Session.AttributedUser user)
            Expect.equal
                (tokens.Validate attributed)
                (Some (Yession.Session.AttributedUser user))
                "an attributed token carries its user"
            Expect.equal (tokens.Validate "forged") None "a forged token does not validate"
    ]

let private wireTests =
    testList "Wire codecs" [
        testCase "DCR request/response and token response round-trip" <| fun () ->
            let request = { RegisterClientRequest.RedirectUri = "http://127.0.0.1:9001/callback" }
            Expect.equal (Wire.toString Wire.registerClientRequest request |> Wire.fromString Wire.registerClientRequest) (Ok request) "request"
            let response = { ClientId = "c"; ClientSecret = "s"; Issuer = "http://127.0.0.1:8321" }
            Expect.equal (Wire.toString Wire.registerClientResponse response |> Wire.fromString Wire.registerClientResponse) (Ok response) "response"
            let tokens = { AccessToken = "a"; TokenType = "Bearer"; IdToken = "jwt"; ExpiresIn = 600 }
            Expect.equal (Wire.toString Wire.tokenResponse tokens |> Wire.fromString Wire.tokenResponse) (Ok tokens) "token response"
            Expect.equal (Wire.toString Wire.tokenError "invalid_grant" |> Wire.fromString Wire.tokenError) (Ok "invalid_grant") "error body"

        // The JWKS is the one document here whose reader is outside this repository: an RP
        // fetches it from `jwks_uri` and verifies ID tokens against it. So its bytes are
        // pinned rather than described — a parameter that moved, or one written `null`
        // instead of left out, is a change to a published contract and reads as one.
        testCase "the JWKS document is published byte for byte as RFC 7517 orders a key's parameters" <| fun () ->
            let document =
                { Jwks.Keys =
                    [ { JwksKey.Kty = "OKP"
                        JwksKey.Crv = Some "Ed25519"
                        JwksKey.X = Some "USfW29tO0mZG-gzkSke8Oaw3vyz8t1zvL3u6S6-WIek"
                        JwksKey.Y = None
                        JwksKey.N = None
                        JwksKey.E = None
                        JwksKey.Kid = "f59e8b8b-d09c-41a4-a929-c09c01be5a93"
                        JwksKey.Alg = "EdDSA"
                        JwksKey.Use = "sig" } ] }
            Expect.equal
                (Wire.toString Wire.jwks document)
                """{"keys":[{"kty":"OKP","crv":"Ed25519","x":"USfW29tO0mZG-gzkSke8Oaw3vyz8t1zvL3u6S6-WIek","kid":"f59e8b8b-d09c-41a4-a929-c09c01be5a93","alg":"EdDSA","use":"sig"}]}"""
                "the parameters this key does not have are absent, not null"

        testCase "a key set round-trips every parameter a key type can carry" <| fun () ->
            // RSA is what this Manager signs with, but the shape is RFC 7517's and an
            // EC or RSA key fills different parameters — the decoder reads whichever the
            // encoder wrote.
            let document =
                { Jwks.Keys =
                    [ { JwksKey.Kty = "RSA"
                        JwksKey.Crv = None
                        JwksKey.X = None
                        JwksKey.Y = None
                        JwksKey.N = Some "0vx7agoebGcQSu"
                        JwksKey.E = Some "AQAB"
                        JwksKey.Kid = "rsa-1"
                        JwksKey.Alg = "RS256"
                        JwksKey.Use = "sig" } ] }
            Expect.equal (Wire.toString Wire.jwks document |> Wire.fromString Wire.jwks) (Ok document) "key set"

        testCase "the discovery document carries the OIDC Discovery §3 REQUIRED fields and the supported profiles" <| fun () ->
            let doc =
                { Issuer = "http://127.0.0.1:8321"
                  AuthorizationEndpoint = "http://127.0.0.1:8321/authorize"
                  TokenEndpoint = "http://127.0.0.1:8321/token"
                  JwksUri = "http://127.0.0.1:8321/jwks" }
            let json = Wire.toString Wire.discovery doc
            Expect.equal (Wire.fromString Wire.discovery json) (Ok doc) "round-trips"
            for required in
                [ "\"issuer\""; "\"authorization_endpoint\""; "\"token_endpoint\""; "\"jwks_uri\""
                  "\"response_types_supported\""; "\"subject_types_supported\""; "\"id_token_signing_alg_values_supported\"" ] do
                Expect.isTrue (json.Contains required) (sprintf "%s is REQUIRED by OIDC Discovery §3" required)
            Expect.isTrue (json.Contains "\"S256\"") "PKCE S256 is advertised"
            Expect.isTrue (json.Contains "\"RS256\"") "the signing alg is advertised"
            Expect.isTrue (json.Contains "\"claims_supported\"") "the claims are listed (AWS requires the list)"
            Expect.isTrue (json.Contains "\"id_token\"") "the id_token response type is listed (AWS requires it)"
            Expect.isFalse (json.Contains "\"plain\"") "the plain PKCE method is NOT advertised"

        testCase "each ID-token attribution reads back as the one written" <| fun () ->
            let profile =
                { IdTokenProfile.Name = Some "Ada"
                  IdTokenProfile.Email = Some "ada@example.com"
                  IdTokenProfile.Picture = None }
            let each =
                function
                | IdTokenAttribution.User _ -> IdTokenAttribution.User profile
                | IdTokenAttribution.Unattributed -> IdTokenAttribution.Unattributed
            for said in [ each (IdTokenAttribution.User profile); each IdTokenAttribution.Unattributed ] do
                Expect.equal
                    (Wire.toString Wire.idTokenAttribution said |> Wire.fromString Wire.idTokenAttribution)
                    (Ok said)
                    (sprintf "%A" said)

        testCase "a profile claim the strategy did not know is absent from the ID token, not empty" <| fun () ->
            let said =
                IdTokenAttribution.User
                    { IdTokenProfile.Name = None
                      IdTokenProfile.Email = None
                      IdTokenProfile.Picture = None }
            Expect.equal (Wire.toString Wire.idTokenAttribution said) """{"yession_attribution":"user"}""" "only the attribution"

        testCase "an ID token that carries no attribution is refused, not read as unattributed" <| fun () ->
            Expect.isError (Wire.fromString Wire.idTokenAttribution """{"sub":"local","name":"Ada"}""") "no attribution"

        testCase "an ID token naming an attribution this build cannot name is refused" <| fun () ->
            Expect.isError (Wire.fromString Wire.idTokenAttribution """{"yession_attribution":"admin"}""") "unknown attribution"

        testCase "cookie and form parsing tolerate hostile input" <| fun () ->
            Expect.equal (Cookies.parse "a=1; b=2=3;; c ;=x; d=") [ "a", "1"; "b", "2=3"; "d", "" ] "malformed segments drop; values keep ="
            Expect.equal (Cookies.tryFind "b" (Some "a=1; b=2")) (Some "2") "finds by name"
            Expect.equal (Cookies.tryFind "b" None) None "no header, no cookie"
            let name = Cookies.sessionCookieName sessionId
            Expect.equal name "yession_auth_op-session" "namespaced by session id (127.0.0.1 cookies are not port-scoped)"
            Expect.isTrue ((Cookies.set CookieScheme.AnyScheme name "" "v").Contains "HttpOnly") "cookies are HttpOnly"
            Expect.equal (Form.parse "a=1&b=hello+world&c=%2Fpath&broken") (Map.ofList [ "a", "1"; "b", "hello world"; "c", "/path" ]) "urlencoded decode"

        // The writer's own invariant, and the reason it lives beside the reader rather than in
        // whichever caller needed a body: whatever `encode` writes, `parse` reads back as the
        // fields it was given. Every character this names is one the format would otherwise
        // eat — the separator, the pair's own `=`, a space, an empty value.
        testCase "a form-encoded body parses back to the fields it was written from" <| fun () ->
            let fields = [ "id", "01K9"; "name", "hello world"; "url", "/a=b&c"; "blank", "" ]
            Expect.equal (Form.parse (Form.encode fields)) (Map.ofList fields) "encode, then parse, is the identity"
    ]

// --- Key non-extractability (the mechanism the provider relies on) ------------------

// jose's `exportJWK` rejects a non-extractable key by THROWING SYNCHRONOUSLY, and a synchronous
// throw while a Fable async computation is being built escapes the surrounding `try/with` — the
// trampoline only re-enters the protected continuation at bind boundaries, so whether it is caught
// depends on how many binds ran before, i.e. on which other tests exist. What makes the assertion
// deterministic is WHERE the thunk is invoked: inside the promise, so a synchronous throw is a
// rejection and nothing but a settled promise ever reaches F#.
//
// `Promise.resolve().then(attempt)` rather than `Promise.try(attempt)`, which says the same
// thing in one word but is ES2025: it is present on the Node 24 `devenv.nix` pins and absent on
// 22, and a test rig is the last place to raise a runtime floor quietly. The thunk runs a
// microtask later here and nothing in this case can tell.
let private attempted (attempt: unit -> JS.Promise<'a>) : JS.Promise<'a> =
    Promise.lift () |> Promise.bind attempt

/// Whether the attempt refused — a rejection and a synchronous throw being one outcome by the
/// time this reads it. `Interop.awaitPromise` settles the promise in the tick that created it,
/// so the verdict is a value the workflow may take as long as it likes to read.
let private refuses (attempt: unit -> JS.Promise<'a>) : Async<bool> =
    async {
        match! attempted attempt |> Interop.awaitPromise |> Async.Catch with
        | Choice1Of2 _ -> return false
        | Choice2Of2 _ -> return true
    }

let private keyTests =
    testList "Signing key non-extractability" [
        testCaseAsync "a jose keypair generated extractable=false refuses to export its private half" <|
            async {
                let! keys =
                    Fable.Jose.generateKeyPair Wire.signingAlgorithm (jsOptions<Fable.Jose.GenerateKeyPairOptions> (fun o -> o.extractable <- false))
                    |> Interop.awaitPromise
                Expect.isFalse keys.privateKey.extractable "the private key is non-extractable"
                let! publicRefused = refuses (fun () -> Fable.Jose.exportJWK keys.publicKey)
                Expect.isFalse publicRefused "the public half exports (JWKS depends on it)"
                let! privateRefused = refuses (fun () -> Fable.Jose.exportJWK keys.privateKey)
                Expect.isTrue privateRefused "exporting the private key must throw"
            }
    ]

// --- OP over HTTP ([Ports]): the real endpoint driven as a raw OAuth client ---------

/// A published key as jose takes one back: the served document, read through the codec that
/// pins its bytes, handed over parameter by parameter — so what jose verifies against is what
/// the provider published, and nothing the document does not carry is set.
let private joseKeySet (document: Jwks) : Fable.Jose.JsonWebKeySet =
    let key (k: JwksKey) =
        jsOptions<Fable.Jose.PublishedJwk> (fun j ->
            j.kty <- k.Kty
            k.Crv |> Option.iter (fun v -> j.crv <- v)
            k.X |> Option.iter (fun v -> j.x <- v)
            k.Y |> Option.iter (fun v -> j.y <- v)
            k.N |> Option.iter (fun v -> j.n <- v)
            k.E |> Option.iter (fun v -> j.e <- v)
            j.kid <- k.Kid
            j.alg <- k.Alg
            j.``use`` <- k.Use)
    jsOptions<Fable.Jose.JsonWebKeySet> (fun set -> set.keys <- document.Keys |> List.map key |> Array.ofList)

let private opTests =
    testList "OP endpoint over HTTP" [
        testCaseAsync "authorize -> token issues a jose-verifiable ID token; replay, bad verifier, and bad secret are refused per spec" <|
            async {
                let mutable issuer = ""
                let! provider = ManagerOidc.create (fun () -> issuer) (fun () -> issuer) false Strategy.localhost (fun _ _ _ _ -> ())
                let handler (req: IncomingMessage) (res: ServerResponse) =
                    if not (provider.TryHandle req res) then
                        res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                        res.``end`` "not found"
                let server = createServer handler
                let! _ = Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont ()) |> ignore)
                issuer <- sprintf "http://127.0.0.1:%d" (serverPort server)

                let client = provider.RegisterClient "ctl-secret" sessionId "http://127.0.0.1:9/callback"
                let jar = OidcHttp.newJar ()

                // Discovery + JWKS: well-formed, and the JWKS carries ONLY the public key.
                let! discovery = OidcHttp.getWithJar jar (issuer + "/.well-known/openid-configuration")
                let decoded = Wire.fromString Wire.discovery discovery.Body |> expect
                Expect.equal decoded.Issuer issuer "issuer matches the serving origin"
                Expect.equal decoded.JwksUri (issuer + "/jwks") "jwks_uri points at the endpoint"
                let! jwks = OidcHttp.getWithJar jar decoded.JwksUri
                let published = Wire.fromString Wire.jwks jwks.Body |> expect
                let signing = List.exactlyOne published.Keys
                Expect.equal (signing.Kty, signing.Crv, signing.Alg) ("RSA", None, "RS256") "an RSA public JWK"
                Expect.isSome signing.N "carrying the modulus a verifier needs"
                Expect.equal signing.Kid.Length 43 "named by its RFC 7638 thumbprint (SHA-256, base64url)"
                Expect.isFalse (jwks.Body.Contains "\"d\"") "the private key parameter must NEVER appear"

                let authorizeUrl () =
                    sprintf
                        "%s?client_id=%s&redirect_uri=%s&response_type=code&state=st-1&code_challenge=%s&code_challenge_method=S256"
                        decoded.AuthorizationEndpoint
                        client.ClientId
                        (Uri.EscapeDataString "http://127.0.0.1:9/callback")
                        challenge
                let tokenForm (code: string) (secret: string) (codeVerifier: string) =
                    sprintf
                        "grant_type=authorization_code&client_id=%s&client_secret=%s&code=%s&redirect_uri=%s&code_verifier=%s"
                        client.ClientId
                        secret
                        code
                        (Uri.EscapeDataString "http://127.0.0.1:9/callback")
                        codeVerifier
                let issueCode () =
                    async {
                        let! reply = OidcHttp.getWithJar jar (authorizeUrl ())
                        Expect.equal reply.Status 302 "authorize redirects (trust-localhost strategy)"
                        return
                            match Interop.queryParamOf reply.Location "code" with
                            | Some code -> code
                            | None -> failwith "the authorize redirect carried no code"
                    }

                // Unknown client: 400, no redirect.
                let! unknown = OidcHttp.getWithJar jar (decoded.AuthorizationEndpoint + "?client_id=ghost&redirect_uri=http://evil/")
                Expect.equal unknown.Status 400 "an unknown client is a 400, never a redirect"

                // The happy path, verified with jose against the served JWKS.
                let! code = issueCode ()
                Expect.isTrue (code.Length > 0) "a code is issued"
                let! tokens = TestHttp.postForm (tokenForm code client.ClientSecret verifier) decoded.TokenEndpoint
                Expect.equal tokens.Status 200 "the exchange succeeds"
                let tokenResponse = Wire.fromString Wire.tokenResponse tokens.Body |> expect
                Expect.equal tokenResponse.TokenType "Bearer" "token_type per RFC 6749 §5.1"
                let! jwksReply = OidcHttp.getWithJar jar decoded.JwksUri
                let keySet = Wire.fromString Wire.jwks jwksReply.Body |> expect |> joseKeySet |> Fable.Jose.createLocalJWKSet
                let expected =
                    jsOptions<Fable.Jose.JwtVerifyOptions> (fun o ->
                        o.issuer <- issuer
                        o.audience <- client.ClientId)
                let! verified = Fable.Jose.jwtVerify tokenResponse.IdToken keySet expected |> Interop.awaitPromise
                Expect.equal verified.payload.sub (Some "local") "the ID token's subject is the local user"
                Expect.equal
                    (Wire.fromString Wire.idTokenAttribution (Fable.Jose.JwtClaims.json verified.payload))
                    (Ok IdTokenAttribution.Unattributed)
                    "localhost access is unattributed"

                // Replay: the same code again -> invalid_grant.
                let! replay = TestHttp.postForm (tokenForm code client.ClientSecret verifier) decoded.TokenEndpoint
                Expect.equal replay.Status 400 "a replayed code is refused"
                Expect.equal (Wire.fromString Wire.tokenError replay.Body) (Ok "invalid_grant") "as invalid_grant"

                // A wrong verifier burns its fresh code.
                let! code2 = issueCode ()
                let! badVerifier = TestHttp.postForm (tokenForm code2 client.ClientSecret "wrong-verifier-wrong-verifier-wrong-verifier") decoded.TokenEndpoint
                Expect.equal badVerifier.Status 400 "PKCE failure is refused"
                Expect.equal (Wire.fromString Wire.tokenError badVerifier.Body) (Ok "invalid_grant") "as invalid_grant"

                // A wrong client secret is invalid_client (401).
                let! code3 = issueCode ()
                let! badSecret = TestHttp.postForm (tokenForm code3 "stolen" verifier) decoded.TokenEndpoint
                Expect.equal badSecret.Status 401 "a bad client secret is a 401"
                Expect.equal (Wire.fromString Wire.tokenError badSecret.Body) (Ok "invalid_client") "as invalid_client"

                server.close ignore
            }

        // `--issuer`: the documents move to their own listener, which a public front maps.
        // People still sign in at the Manager's origin, and the Manager's door no longer
        // serves the documents, so one address answers for the issuer.
        testCaseAsync "a published issuer is served apart: two documents, cached, no header believed; sign-in stays at the Manager" <|
            async {
                let published = "https://issuer.example"
                let mutable endpoint = ""
                let! provider = ManagerOidc.create (fun () -> published) (fun () -> endpoint) true Strategy.trustedHeaders (fun _ _ _ _ -> ())
                let door (req: IncomingMessage) (res: ServerResponse) =
                    if not (provider.TryHandle req res) then
                        res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                        res.``end`` "not found"
                let listen handler =
                    async {
                        let server = createServer handler
                        let! _ = Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont ()) |> ignore)
                        return server, sprintf "http://127.0.0.1:%d" (serverPort server)
                    }
                let! manager, managerOrigin = listen door
                endpoint <- managerOrigin
                let! front, frontOrigin = listen provider.TryHandlePublic
                let jar = OidcHttp.newJar ()

                let! discovery = OidcHttp.getWithJar jar (frontOrigin + "/.well-known/openid-configuration")
                Expect.equal discovery.Status 200 "the public listener serves discovery"
                Expect.stringContains discovery.CacheControl "max-age=300" "which a relying party may cache"
                let decoded = Wire.fromString Wire.discovery discovery.Body |> expect
                Expect.equal decoded.Issuer published "the issuer is the published origin"
                Expect.equal decoded.JwksUri (published + "/jwks") "and so are its keys"
                Expect.equal decoded.AuthorizationEndpoint (managerOrigin + "/authorize") "people sign in at the Manager"
                Expect.equal decoded.TokenEndpoint (managerOrigin + "/token") "and redeem there"

                let! jwks = OidcHttp.getWithJar jar (frontOrigin + "/jwks")
                Expect.equal jwks.Status 200 "the public listener serves the key set"
                Expect.isOk (Wire.fromString Wire.jwks jwks.Body) "a key set"

                // Everything else is 404, and a header that names a user changes nothing.
                for path in [ "/authorize?client_id=x"; "/token"; "/"; "/control/register-client"; "/hooks/github" ] do
                    let! reply = OidcHttp.getWithJarAs [ "x-yession-user", "mallory" ] jar (frontOrigin + path)
                    Expect.equal reply.Status 404 (sprintf "%s is not on the public listener" path)

                // The Manager's door keeps sign-in and drops the documents.
                let! onDoor = OidcHttp.getWithJar jar (managerOrigin + "/.well-known/openid-configuration")
                Expect.equal onDoor.Status 404 "one address answers for the issuer"
                let client = provider.RegisterClient "ctl-secret" sessionId "http://127.0.0.1:9/callback"
                Expect.equal client.Issuer published "a session learns the published issuer from its registration"

                manager.close ignore
                front.close ignore
            }

        // A sandbox's identity token: what a cloud's token service checks, verified against
        // the key set that the public listener serves.
        testCaseAsync "a workload token names the repository, for one audience, and verifies against the published key set" <|
            async {
                let published = "https://issuer.example"
                let! provider = ManagerOidc.create (fun () -> published) (fun () -> "http://127.0.0.1:1") true Strategy.localhost (fun _ _ _ _ -> ())
                let server = createServer provider.TryHandlePublic
                let! _ = Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont ()) |> ignore)
                let front = sprintf "http://127.0.0.1:%d" (serverPort server)
                let session = SessionId.create "s-workload" |> expect
                let request audience repository =
                    { IdentityTokenRequest.Sandbox = "octo/hello:dev"
                      IdentityTokenRequest.Repository = repository
                      IdentityTokenRequest.Audience = audience }
                let! minted = provider.MintWorkload session (request "sts.amazonaws.com" "octo/hello")
                let minted = minted |> expect
                let! jwksReply = OidcHttp.getWithJar (OidcHttp.newJar ()) (front + "/jwks")
                let keySet = Wire.fromString Wire.jwks jwksReply.Body |> expect |> joseKeySet |> Fable.Jose.createLocalJWKSet
                let expected =
                    jsOptions<Fable.Jose.JwtVerifyOptions> (fun o ->
                        o.issuer <- published
                        o.audience <- "sts.amazonaws.com")
                let! verified = Fable.Jose.jwtVerify minted.Token keySet expected |> Interop.awaitPromise
                Expect.equal verified.payload.sub (Some "repo:octo/hello") "the subject is the repository"
                let claims = Fable.Jose.JwtClaims.json verified.payload
                for pair in
                    [ "\"repository\":\"octo/hello\""
                      "\"repository_owner\":\"octo\""
                      "\"session_id\":\"s-workload\""
                      "\"sandbox\":\"octo/hello:dev\""
                      sprintf "\"exp\":%d" minted.ExpiresAt ] do
                    Expect.stringContains claims pair "the token carries each claim a relying party can map"
                let now = DateTimeOffset.UtcNow.ToUnixTimeSeconds ()
                Expect.isTrue (minted.ExpiresAt - now <= 900L && minted.ExpiresAt - now > 890L) "the token lives fifteen minutes"

                // The audiences of sign-in tokens, and the issuer itself, are never a workload's.
                for audience in [ "session:s-workload"; published; published + "/"; ""; "two words" ] do
                    let! refused = provider.MintWorkload session (request audience "octo/hello")
                    Expect.isError refused (sprintf "the audience '%s' is refused" audience)
                let! badRepository = provider.MintWorkload session (request "sts.amazonaws.com" "not a repository")
                Expect.isError badRepository "a repository that is not owner/repo is refused"
                server.close ignore
            }
    ]

// --- The composed flow ([Ports]): real Manager + child Session --------------

let private nodePath : string = Node.Api.``process``.execPath

/// A Manager under the localhost strategy and one launched session of it, for the cases of
/// the sign-in in the background. Answers the session's address.
let private backgroundHost (name: string) =
    async {
        let dataDir =
            sprintf "tests/Yession.Tests/out/.data/%s-%d" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
        let! pm =
            ProcessManager.create
                { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                    Strategy = Some Strategy.localhost }
        let record = pm.CreateSession name name |> expect
        let! launched = pm.Launch record.SessionId
        return pm, sprintf "http://127.0.0.1:%d" (launched |> expect)
    }

/// The sign-in a page does in the background, as the page does it: the address from the 401
/// of `/me`, the Manager's answer from the session's origin, and the callback with that answer.
/// Fails loudly where `/me` names no address.
let private signInFromMe (sessionUrl: string) =
    async {
        let! refused = TestHttp.get (sessionUrl + "/me")
        if refused.Status <> 401 then failwithf "/me with no cookie answered %d: %s" refused.Status refused.Body
        let authorize =
            match Yession.App.Codecs.MeRefusal.ofJson refused.Body with
            | Ok refusal -> refusal.Authorize
            | Error e -> failwithf "the 401 of /me names no authorize address: %s (%s)" e refused.Body
        let! granted = TestHttp.getNoStore [ "origin", sessionUrl ] authorize
        if granted.Status <> 200 then failwithf "the Manager answered the background sign-in %d: %s" granted.Status granted.Body
        let jar = OidcHttp.newJar ()
        let! callback = OidcHttp.getWithJar jar (sessionUrl + "/callback?" + granted.Body)
        return {| Jar = jar; Callback = callback |}
    }

let private flowTests =
    testList "Composed authorization flow" [
        testCaseAsync "a real child session gates its data surfaces behind the manager's OIDC bounce; the shell stays ungated, revalidated, and names immutable assets" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/oidc-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let managerUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let record = pm.CreateSession "oidc-child" "OIDC child" |> expect
                let! launched = pm.Launch record.SessionId
                let port = launched |> expect
                let sessionUrl = sprintf "http://127.0.0.1:%d" port

                // The shell is ungated, and it is the ONE document that must never be served
                // from cache unasked: it NAMES the fingerprinted assets, so a cached shell
                // pins the whole UI to the build it was rendered against. That is the bug
                // this policy fixes — a day-long `max-age` on stable asset URLs made every
                // release invisible to an already-open browser.
                let shellJar = OidcHttp.newJar ()
                let! shell = OidcHttp.getWithJar shellJar (sessionUrl + "/")
                Expect.equal shell.Status 200 "the shell serves without auth"
                Expect.equal shell.CacheControl "no-cache" "the shell is revalidated before every use"

                // The other half of the pair: what the shell names sits under an address that
                // is a digest of the whole asset set, so those bytes can be kept forever.
                // Fresh document, immutable assets — neither works without the other.
                let bundleUrl =
                    System.Text.RegularExpressions.Regex.Match(shell.Body, "src=\"(assets/[^\"]+/client\\.js)\"").Groups.[1].Value
                Expect.notEqual bundleUrl "" "the shell names a fingerprinted bundle"
                let! bundle = OidcHttp.getWithJar shellJar (sessionUrl + "/" + bundleUrl)
                Expect.equal bundle.Status 200 "the fingerprinted bundle serves"
                Expect.equal bundle.CacheControl "public, max-age=31536000, immutable" "its address pins its bytes, so it never expires"

                // An address this build does not serve is refused, not answered with current
                // bytes: those would land in an `immutable` cache entry under the stale
                // address and be wrong there for a year, unfixable from the server.
                let! stale = OidcHttp.getWithJar shellJar (sessionUrl + "/assets/0000notreal/client.js")
                Expect.equal stale.Status 404 "a stale asset address is a 404, never a redirect to current bytes"

                // The data surfaces are gated bare.
                let! bareMe = TestHttp.get (sessionUrl + "/me")
                Expect.equal bareMe.Status 401 "bare /me is unauthorized"
                let! bareEvents = TestHttp.get (sessionUrl + "/events")
                Expect.equal bareEvents.Status 401 "the bare event cursor is unauthorized"

                // /login begins the bounce.
                let probeJar = OidcHttp.newJar ()
                let! login = OidcHttp.getWithJar probeJar (sessionUrl + "/login")
                Expect.equal login.Status 302 "/login redirects into the authorize chain"
                Expect.isTrue (login.Location.StartsWith (managerUrl + "/authorize")) "to the manager's authorize endpoint"

                // No login has completed yet, so the Manager has bound no user (Plan 06) and
                // granted no local access — access is per-login, not per-installation.
                Expect.equal (pm.UsersOf record.SessionId) Set.empty "no user binding before a login"
                Expect.isFalse (pm.LocalOf record.SessionId) "no local access before a login"

                // The full chain: login -> authorize -> callback -> cookie -> /me token.
                let! opened = OidcHttp.openSession sessionUrl
                Expect.isTrue (opened.PeerToken.Length > 0) "a peer token is minted for the authorized user"
                // Followed, because the cursor answers with a redirect to the range it
                // chose. What is under test here is authorization, not how much history a
                // just-opened session has — so the assertion is that it is not refused,
                // rather than which of the two success answers it is (`200` with events,
                // `204` for a caller already current).
                let! events = OidcHttp.followWithJar opened.Jar (sessionUrl + "/events")
                Expect.notEqual events.Status 401 "the cookie authorizes the event log"

                // The token issuance recorded the subject↔session binding (Plan 06):
                // the composite identity is Manager-verified, never self-asserted.
                Expect.equal
                    (pm.UsersOf record.SessionId)
                    (Set.singleton (UserId.create "local" |> expect))
                    "the login bound the localhost strategy's user to the launch"
                // And it was UNATTRIBUTED, so this launch may read the deployment's own
                // credential — the grant behind `LocalScope`.
                Expect.isTrue (pm.LocalOf record.SessionId) "an unattributed login grants local access"

                // DCR with a forged control secret is refused at the door.
                let! forged =
                    TestHttp.post
                        [ "x-yession-control", "forged-secret" ]
                        "application/json"
                        (Wire.toString Wire.registerClientRequest { RedirectUri = "http://127.0.0.1:1/callback" })
                        (managerUrl + "/control/register-client")
                Expect.equal forged.Status 401 "a forged control secret cannot register a client"

                // Stopping the launch revokes its client registration: the authorize
                // endpoint no longer knows the client at all.
                do! pm.Stop record.SessionId |> Async.Ignore
                let! revoked =
                    OidcHttp.getWithJar
                        (OidcHttp.newJar ())
                        (sprintf "%s/authorize?client_id=oidc-child&redirect_uri=%s/callback&response_type=code&state=s&code_challenge=%s&code_challenge_method=S256" managerUrl sessionUrl challenge)
                Expect.equal revoked.Status 400 "a stopped launch's client is revoked"

                // The user binding died with the launch, exactly like the registration.
                Expect.equal (pm.UsersOf record.SessionId) Set.empty "bindings die with the launch"
                Expect.isFalse (pm.LocalOf record.SessionId) "and so did the local access"

                do! pm.StopAll ()
            }

        // A navigation to `/login` can carry a cookie the browser already holds: an address
        // someone kept, or one tab's fallback from a background sign-in that did not finish
        // after another tab signed in. What is pinned is that a sign-in the browser already
        // holds is not restarted: one hop to the shell, and the same identity on the other
        // side of it.
        testCaseAsync "a /login already holding the session's cookie is one hop to the shell, not another bounce" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/oidc-again-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let managerUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let record = pm.CreateSession "oidc-again" "OIDC again" |> expect
                let! launched = pm.Launch record.SessionId
                let sessionUrl = sprintf "http://127.0.0.1:%d" (launched |> expect)

                let! opened = OidcHttp.openSession sessionUrl
                let! again = OidcHttp.getWithJar opened.Jar (sessionUrl + "/login")
                Expect.equal again.Status 302 "/login with the cookie still redirects"
                Expect.equal again.Location "./" "straight to the shell, not the manager's authorize endpoint"
                Expect.isFalse (again.Location.StartsWith managerUrl) "no second bounce"
                let! me = OidcHttp.getWithJar opened.Jar (sessionUrl + "/me")
                Expect.equal me.Status 200 "the identity it arrived with is the one it keeps"

                do! pm.StopAll ()
            }

        // The sign-in a page does with no navigation (`BackgroundSignIn`): the 401 of `/me`
        // names where to sign in, and two requests that a page can read follow it, with no
        // redirect between two origins and no `/login` in front of them.
        testCaseAsync "the address a 401 from /me names completes a sign-in" <|
            async {
                let! pm, sessionUrl = backgroundHost "oidc-behind"
                let! signedIn = signInFromMe sessionUrl
                let! me = OidcHttp.getWithJar signedIn.Jar (sessionUrl + "/me")
                Expect.equal me.Status 200 "the cookie from the callback is good"
                do! pm.StopAll ()
            }

        // A fetch follows a redirect, so the callback's `./` made a page that signed in in the
        // background fetch its whole shell again before it could ask `/me`.
        testCaseAsync "a callback of a sign-in in the background answers 204, and sends the page nowhere" <|
            async {
                let! pm, sessionUrl = backgroundHost "oidc-behind-callback"
                let! signedIn = signInFromMe sessionUrl
                Expect.equal (signedIn.Callback.Status, signedIn.Callback.Location) (204, "") "no content, and no redirect"
                do! pm.StopAll ()
            }

        testCaseAsync "the Manager lets the origin of the session read a background sign-in, and names no other origin" <|
            async {
                let! pm, sessionUrl = backgroundHost "oidc-behind-origin"
                let! refused = TestHttp.get (sessionUrl + "/me")
                let authorize = Yession.App.Codecs.MeRefusal.ofJson refused.Body |> expect
                let! granted = TestHttp.getNoStore [ "origin", "https://elsewhere.example" ] authorize.Authorize
                Expect.equal
                    (TestHttp.header "access-control-allow-origin" granted)
                    (Some sessionUrl)
                    "a page of a different origin cannot read the code"
                do! pm.StopAll ()
            }
    ]

// --- BYO trusted-header authorization ([Ports], Plan 07) ----------------------------

let private byoTests =
    testList "BYO trusted-header authorization" [
        testCaseAsync "trusted headers gate the UI, ride the bounce into ID-token claims, and bind user + peer to the launch" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/byo-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.createWithUi
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.trustedHeaders }
                        (Some ManagerUi.tryHandle)
                let managerUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let nick = [ Strategy.SubjectHeader, "nick@example.com"; Strategy.NameHeader, "Nick" ]

                // The management UI is gated by the strategy: header-less loopback
                // requests are 401 (localhost trust would have let them in), asserted
                // identity is let through.
                let! bare = OidcHttp.getWithJar (OidcHttp.newJar ()) (managerUrl + "/")
                Expect.equal bare.Status 401 "no identity header, no UI"
                let! asserted = OidcHttp.getWithJarAs nick (OidcHttp.newJar ()) (managerUrl + "/")
                Expect.equal asserted.Status 200 "the proxy-asserted user reaches the UI"

                // A real child session: the login bounce only completes when the
                // proxy-asserted headers ride the authorize hop.
                let record = pm.CreateSession "byo-child" "BYO child" |> expect
                let! launched = pm.Launch record.SessionId
                let sessionUrl = sprintf "http://127.0.0.1:%d" (launched |> expect)

                let probeJar = OidcHttp.newJar ()
                let! headerless = OidcHttp.followWithJar probeJar (sessionUrl + "/login")
                Expect.equal headerless.Status 401 "the bounce dies at /authorize without the identity header"

                // The full chain with headers: cookie, attributed /me, and the Manager's
                // launch bindings.
                let! opened = OidcHttp.openSessionVia nick "/login" sessionUrl
                Expect.isTrue (opened.PeerToken.Length > 0) "a peer token is minted for the attributed user"
                let! me = OidcHttp.getWithJar opened.Jar (sessionUrl + "/me")
                Expect.isTrue (me.Body.Contains "\"sub\":\"nick@example.com\"") "/me carries the verified subject"
                Expect.isTrue (me.Body.Contains "\"attributed\":true") "/me marks the identity attributable"
                Expect.equal
                    (pm.UsersOf record.SessionId)
                    (Set.singleton (UserId.create "nick@example.com" |> expect))
                    "the login bound the asserted user to the launch"
                // A real human was named, so this launch is granted NO local access — which
                // is what keeps one deployment-wide credential out of an attributed
                // deployment entirely.
                Expect.isFalse (pm.LocalOf record.SessionId) "an attributed login grants no local access"

                // Bindings die with the launch (Plan 06 rule).
                do! pm.Stop record.SessionId |> Async.Ignore
                Expect.equal (pm.UsersOf record.SessionId) Set.empty "user bindings die with the launch"
                do! pm.StopAll ()
            }

        testCaseAsync "the default none strategy denies the UI and the bounce outright" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/none-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.createWithUi
                        (ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ])
                        (Some ManagerUi.tryHandle)
                let managerUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let! ui = OidcHttp.getWithJarAs [ Strategy.SubjectHeader, "nick@example.com" ] (OidcHttp.newJar ()) (managerUrl + "/")
                Expect.equal ui.Status 401 "no strategy was chosen: even asserted identity denies"
                do! pm.StopAll ()
            }
    ]

let tests =
    testList "Oidc" [
        pkceTests
        providerTests
        strategyTests
        storeTests
        wireTests
        keyTests
        Tag.needs "OP endpoint over HTTP" [ Tag.Ports ] (fun () -> opTests)
        Tag.needs "Composed authorization flow" [ Tag.Ports ] (fun () -> flowTests)
        Tag.needs "BYO trusted-header authorization" [ Tag.Ports ] (fun () -> byoTests)
    ]
