namespace Yession.Oidc

open Yession.Domain

// The OIDC provider core: dynamic client registration, the authorization-code + PKCE
// state machine, and the /authorize + /token request validators. Pure — clock, secret
// minting, and hashing are injected — so the conformance suite runs in the cheap tier.
//
// Lifetimes mirror the control channel's "a secret dies with its launch" rule: a client
// registration is bound to the per-launch control secret that made it and is revoked
// with it. Codes are single-use and short-lived. Everything is in-memory: every child
// session dies with the Manager (parent guard), so nothing can outlive this state.

/// A dynamically-registered OAuth client — one per session launch.
type RegisteredClient =
    { /// `session:<id>` (`RegisteredClient.idOf`). It is also the `aud` of every ID token
      /// issued to this client.
      ClientId : string
      /// The session this client is. Carried, not parsed back out of `ClientId`.
      Session : SessionId
      ClientSecret : string
      RedirectUri : string
      /// The per-launch control secret this registration rode in on; revoking that
      /// secret revokes the client.
      ControlSecret : string }

[<RequireQualifiedAccess>]
module RegisteredClient =

    /// What every session's client id starts with. A session id may be any name a person
    /// chose, `sts.amazonaws.com` included, and a client id is the `aud` of the ID tokens
    /// this provider signs. The prefix keeps those audiences apart from every audience a
    /// workload token can name (a cloud's), so no person's token passes as a workload's.
    [<Literal>]
    let prefix = "session:"

    /// The client id of a session.
    let idOf (session: SessionId) : string = prefix + SessionId.value session

/// The audience of a token that names a workload (a sandbox's repository), as the Manager
/// checks it before it signs.
module WorkloadAudience =

    /// Refused: an empty audience, one with whitespace, one that a sign-in token names
    /// (`RegisteredClient.prefix`), and the issuer itself. The two kinds of token then never
    /// share an audience, so a relying party that takes one never takes the other.
    let check (issuer: string) (audience: string) : Result<string, string> =
        if audience = "" then Error "the audience is empty. Name the service that takes the token"
        elif audience |> Seq.exists System.Char.IsWhiteSpace then Error (sprintf "the audience '%s' contains whitespace" audience)
        elif audience.StartsWith RegisteredClient.prefix then
            Error (sprintf "the audience '%s' starts with %s, which only sign-in tokens name" audience RegisteredClient.prefix)
        elif audience.TrimEnd '/' = issuer.TrimEnd '/' then
            Error (sprintf "the audience '%s' is the issuer itself" audience)
        else Ok audience

/// Registered clients, keyed by client id (one per session — sessions are the only
/// clients, and re-registration on relaunch replaces the previous launch's client).
type ClientRegistry (mintSecret: unit -> string) =
    let mutable clients : Map<string, RegisteredClient> = Map.empty

    member _.Register (controlSecret: string) (sessionId: SessionId) (redirectUri: string) : RegisteredClient =
        let client =
            { ClientId = RegisteredClient.idOf sessionId
              Session = sessionId
              ClientSecret = mintSecret ()
              RedirectUri = redirectUri
              ControlSecret = controlSecret }
        clients <- Map.add client.ClientId client clients
        client

    member _.TryFind (clientId: string) : RegisteredClient option =
        Map.tryFind clientId clients

    member _.RevokeByControlSecret (controlSecret: string) : unit =
        clients <- clients |> Map.filter (fun _ c -> c.ControlSecret <> controlSecret)

/// An issued, not-yet-redeemed authorization code and everything it is bound to.
type AuthorizationCode =
    { ClientId : string
      RedirectUri : string
      /// The PKCE S256 challenge; the redeeming verifier must hash to it.
      Challenge : string
      /// The authenticated identity the code will redeem for: subject plus the verified
      /// claims when the strategy attributed a real user.
      Identity : GrantedIdentity
      IssuedAtUnix : int64 }

/// Issued authorization codes. Single-use: a code is burned on FIRST redeem attempt,
/// successful or not (RFC 6749 §4.1.2 — a code that fails validation must not be
/// retryable). 60-second expiry.
type CodeStore (mintCode: unit -> string, nowUnix: unit -> int64, sha256Base64Url: string -> string) =
    let lifetimeSeconds = 60L
    let mutable codes : Map<string, AuthorizationCode> = Map.empty

    member _.Issue (client: RegisteredClient) (challenge: string) (identity: GrantedIdentity) : string =
        let code = mintCode ()
        codes <-
            Map.add
                code
                { ClientId = client.ClientId
                  RedirectUri = client.RedirectUri
                  Challenge = challenge
                  Identity = identity
                  IssuedAtUnix = nowUnix () }
                codes
        code

    /// Redeem a code for its identity. Every check failure is a distinct `invalid_grant` description; the code is
    /// removed before any check runs.
    member _.Redeem (code: string) (clientId: string) (redirectUri: string) (verifier: string) : Result<GrantedIdentity, string> =
        match Map.tryFind code codes with
        | None -> Error "unknown or already used code"
        | Some issued ->
            codes <- Map.remove code codes
            if nowUnix () - issued.IssuedAtUnix > lifetimeSeconds then Error "code expired"
            elif issued.ClientId <> clientId then Error "code was issued to another client"
            elif issued.RedirectUri <> redirectUri then Error "redirect_uri mismatch"
            elif sha256Base64Url verifier <> issued.Challenge then Error "PKCE verification failed"
            else Ok issued.Identity

/// A validated /authorize request, ready for user authentication + code issuance.
type AuthorizeRequest =
    { Client : RegisteredClient
      State : string
      Challenge : string }

type AuthorizeError =
    /// The client or redirect_uri could not be validated — respond 400, NEVER redirect
    /// (RFC 6749 §4.1.2.1: redirecting to an unvalidated URI is an open redirector).
    | ClientError of message: string
    /// The request is otherwise malformed — redirect back to the VALIDATED redirect_uri
    /// with `error` (+ state when present).
    | RedirectableError of redirectUri: string * error: string * state: string option

type TokenGrant =
    { Client : RegisteredClient
      Identity : GrantedIdentity }

type TokenError =
    /// 401 + `{"error":"invalid_client"}` — unknown client or bad secret.
    | InvalidClient
    /// 400 + `{"error":"invalid_grant"}` — the code failed redemption.
    | InvalidGrant of detail: string
    /// 400 + `{"error":"invalid_request"}` — missing/malformed parameters.
    | InvalidRequest of detail: string

module Provider =

    /// Validate an /authorize request's query parameters (RFC 6749 §4.1.1 + RFC 7636).
    /// `state` and `code_challenge` are required here even though OAuth marks state
    /// RECOMMENDED: the only clients are Sessions using openid-client, which
    /// always sends both, and requiring them keeps every login CSRF- and
    /// injection-protected.
    let authorize (registry: ClientRegistry) (query: string -> string option) : Result<AuthorizeRequest, AuthorizeError> =
        match query "client_id" |> Option.bind registry.TryFind with
        | None -> Error (ClientError "unknown client_id")
        | Some client ->
            match query "redirect_uri" with
            | Some uri when uri = client.RedirectUri ->
                let state = query "state"
                if query "response_type" <> Some "code" then
                    Error (RedirectableError (uri, "unsupported_response_type", state))
                else
                    match state, query "code_challenge", query "code_challenge_method" with
                    | Some state, Some challenge, Some "S256" ->
                        Ok { Client = client; State = state; Challenge = challenge }
                    | _ -> Error (RedirectableError (uri, "invalid_request", state))
            | _ -> Error (ClientError "redirect_uri mismatch")

    /// Validate a /token request's form body (RFC 6749 §4.1.3 + §5.2) and redeem the
    /// code. `secretsEqual` is injected so the adapter can compare in constant time.
    let token
        (registry: ClientRegistry)
        (codes: CodeStore)
        (secretsEqual: string -> string -> bool)
        (form: Map<string, string>)
        : Result<TokenGrant, TokenError> =
        if Map.tryFind "grant_type" form <> Some "authorization_code" then
            Error (InvalidRequest "grant_type must be authorization_code")
        else
            match Map.tryFind "client_id" form |> Option.bind registry.TryFind with
            | None -> Error InvalidClient
            | Some client ->
                match Map.tryFind "client_secret" form with
                | Some secret when secretsEqual secret client.ClientSecret ->
                    match Map.tryFind "code" form, Map.tryFind "redirect_uri" form, Map.tryFind "code_verifier" form with
                    | Some code, Some redirectUri, Some verifier ->
                        codes.Redeem code client.ClientId redirectUri verifier
                        |> Result.map (fun identity -> { Client = client; Identity = identity })
                        |> Result.mapError InvalidGrant
                    | _ -> Error (InvalidRequest "code, redirect_uri and code_verifier are required")
                | _ -> Error InvalidClient
