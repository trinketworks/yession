namespace Yession.Manager

open Yession.Domain.Access

/// Signing in to a person's own MCP server, from its address alone, as the MCP authorization
/// spec lays it out: the server's protected-resource metadata names its authorization server
/// (RFC 9728), that server's metadata names its endpoints (RFC 8414), and the broker begins
/// an authorization-code flow with PKCE there, registering a client first where the server
/// registers them (RFC 7591), for the server as the resource (RFC 8707).
///
/// The SESSION asks this, as it supplies Claude's and GitHub's endpoints: the broker is handed
/// the endpoints as data and still never learns which service it brokered. Every address it
/// asks, and every endpoint it hands on, is one a person's server named, so each is held to
/// the same rule as the server itself (`McpPeoplePolicy.judge`) before it is fetched or
/// passed on: a metadata document cannot send this session, or the broker after it, to an
/// address on this host's own networks that the operator has not opened.
///
/// `get` is how a document is fetched, its status and body. The caller gives one that dials
/// as a person's server is dialled (`McpClient`), so what is judged here is what is reached.

/// Where, and as what, to sign in to a person's server: what a begin request is made of.
type McpSignInPlan =
    { /// The server's own identifier, as its metadata states it: the audience the token is
      /// asked for (RFC 8707).
      Resource : string
      Issuer : string
      AuthorizeUrl : string
      TokenUrl : string
      /// Where the authorization server registers clients. Every plan has one: a server that
      /// registers none has no client this deployment could be, and is refused.
      RegistrationUrl : string
      /// What to ask for: what the server's challenge named, else every scope its metadata
      /// lists, else nothing named (the server's default).
      Scopes : string }

/// Why a person's server cannot be signed in to from its address.
[<RequireQualifiedAccess>]
type McpSignInFailure =
    /// An address a document named is not one a person's server may send anybody to.
    | Refused of McpUrlRefusal
    /// None of the places the standard says to look answered with a document.
    | NotFound of what: string * tried: string list
    /// A document answered and is not the document it claims to be.
    | Malformed of url: string * reason: string
    /// The server's metadata names a resource that is not this server.
    | WrongResource of server: string * named: string
    | NoAuthorizationServer of server: string
    /// The authorization server's metadata names an issuer other than the one asked for
    /// (RFC 8414 §3.3).
    | WrongIssuer of asked: string * named: string
    /// The authorization server does not say it supports PKCE with S256, which the MCP
    /// authorization spec makes a client refuse.
    | NoPkce of issuer: string
    /// The authorization server registers no clients, and this deployment has none there.
    | NoRegistration of issuer: string

module McpSignInFailure =

    let describe (failure: McpSignInFailure) : string =
        match failure with
        | McpSignInFailure.Refused refusal -> McpUrlRefusal.describe refusal
        | McpSignInFailure.NotFound (what, tried) -> sprintf "no %s answered (tried %s)" what (String.concat ", " tried)
        | McpSignInFailure.Malformed (url, reason) -> sprintf "%s did not answer with what it should: %s" url reason
        | McpSignInFailure.WrongResource (server, named) ->
            sprintf "%s says it is %s, which is not the server you named" server named
        | McpSignInFailure.NoAuthorizationServer server -> sprintf "%s names nowhere to sign in" server
        | McpSignInFailure.WrongIssuer (asked, named) -> sprintf "%s answered as %s" asked named
        | McpSignInFailure.NoPkce issuer ->
            sprintf "%s does not say it supports PKCE (S256), so signing in there is not safe" issuer
        | McpSignInFailure.NoRegistration issuer ->
            sprintf "%s does not let new apps register, so there is no way to sign in to it from here" issuer

module McpSignIn =

    type private Get = string -> Async<Result<int * string, string>>

    let private judged (policy: McpPeoplePolicy) (url: string) : Result<unit, McpSignInFailure> =
        McpPeoplePolicy.judge policy url |> Result.mapError McpSignInFailure.Refused

    /// The first of `urls` that answers 200 with a document `decode` reads. Each is judged
    /// before it is asked. One that is not found is passed over for the next; one that
    /// answers with something unreadable ends the search, because the standard's places are
    /// tried in order of authority and a broken document at one is not a reason to believe
    /// another.
    let private firstDocument
        (policy: McpPeoplePolicy)
        (get: Get)
        (what: string)
        (decode: string -> Result<'a, string>)
        (urls: string list)
        : Async<Result<string * 'a, McpSignInFailure>> =
        let rec next remaining =
            async {
                match remaining with
                | [] -> return Error (McpSignInFailure.NotFound (what, urls))
                | url :: rest ->
                    match judged policy url with
                    | Error refusal -> return Error refusal
                    | Ok () ->
                        match! get url with
                        | Ok (200, body) ->
                            match decode body with
                            | Ok document -> return Ok (url, document)
                            | Error reason -> return Error (McpSignInFailure.Malformed (url, reason))
                        | Ok _
                        | Error _ -> return! next rest
            }
        next urls

    /// From a person's server's address, and the `WWW-Authenticate` header it refused an
    /// unauthenticated request with (if it gave one), to where and as what to sign in.
    let discover
        (policy: McpPeoplePolicy)
        (get: string -> Async<Result<int * string, string>>)
        (server: string)
        (challenge: string option)
        : Async<Result<McpSignInPlan, McpSignInFailure>> =
        async {
            let challenged = challenge |> Option.bind BearerChallenge.parse |> Option.defaultValue Map.empty
            match judged policy server with
            | Error refusal -> return Error refusal
            | Ok () ->
                // The challenge's own pointer first (RFC 9728 §5.1), else the well-known places.
                let resourceUrls =
                    match Map.tryFind "resource_metadata" challenged with
                    | Some pointer -> [ pointer ]
                    | None -> OAuthDiscovery.protectedResourceUrls server
                match! firstDocument policy get "resource metadata" OAuthDiscovery.decodeProtectedResource resourceUrls with
                | Error failure -> return Error failure
                | Ok (_, resource) when not (OAuthDiscovery.covers resource.Resource server) ->
                    return Error (McpSignInFailure.WrongResource (server, resource.Resource))
                | Ok (_, resource) ->
                    match resource.AuthorizationServers with
                    | [] -> return Error (McpSignInFailure.NoAuthorizationServer server)
                    | issuer :: _ ->
                        match!
                            firstDocument
                                policy
                                get
                                "authorization server metadata"
                                OAuthDiscovery.decodeAuthorizationServer
                                (OAuthDiscovery.authorizationServerUrls issuer)
                        with
                        | Error failure -> return Error failure
                        | Ok (_, metadata) when not (OAuthDiscovery.sameUrl metadata.Issuer issuer) ->
                            return Error (McpSignInFailure.WrongIssuer (issuer, metadata.Issuer))
                        | Ok (_, metadata) when not (List.contains "S256" metadata.CodeChallengeMethods) ->
                            return Error (McpSignInFailure.NoPkce issuer)
                        | Ok (_, metadata) ->
                            match metadata.RegistrationEndpoint with
                            | None -> return Error (McpSignInFailure.NoRegistration issuer)
                            | Some registration ->
                                // Every endpoint handed on is held to the rule its server was:
                                // the broker posts to two of them.
                                let endpoints = [ metadata.AuthorizationEndpoint; metadata.TokenEndpoint; registration ]
                                match endpoints |> List.map (judged policy) |> List.tryPick (function Error e -> Some e | Ok () -> None) with
                                | Some refusal -> return Error refusal
                                | None ->
                                    return
                                        Ok
                                            { Resource = resource.Resource
                                              Issuer = metadata.Issuer
                                              AuthorizeUrl = metadata.AuthorizationEndpoint
                                              TokenUrl = metadata.TokenEndpoint
                                              RegistrationUrl = registration
                                              Scopes =
                                                match Map.tryFind "scope" challenged with
                                                | Some scope -> scope
                                                | None -> String.concat " " resource.ScopesSupported }
        }

    /// The begin request for a plan: no client id, so the broker registers one for its own
    /// redirect; the server as the resource; the Manager's own callback; the standard form.
    /// `policy` goes with it, because every endpoint in a plan is one a person's server named:
    /// the broker judges and pins its posts to them by it (`ConnectionBeginRequest.People`).
    let beginRequest (policy: McpPeoplePolicy) (target: ConnectionId) (plan: McpSignInPlan) : ControlWire.ConnectionBeginRequest =
        { Target = target
          AuthorizeUrl = plan.AuthorizeUrl
          TokenUrl = plan.TokenUrl
          ClientId = ""
          Scopes = plan.Scopes
          RedirectUri = None
          TokenDialect = FormEncoded
          Resource = Some plan.Resource
          Registration = Some plan.RegistrationUrl
          // The session puts the server's address here (`McpConnect`), which a plan does not
          // carry: a plan is where to sign in, not what the sign-in is for.
          Note = None
          People = Some policy }
