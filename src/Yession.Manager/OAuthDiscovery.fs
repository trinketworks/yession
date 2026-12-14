namespace Yession.Manager

open System
open System.Text.RegularExpressions

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

/// The standards a client follows to find, from nothing but a server's address, where to sign
/// in to it and how to become a client of it: a protected resource's metadata (RFC 9728), an
/// authorization server's metadata (RFC 8414, and OpenID Connect Discovery as its fallback),
/// and dynamic client registration (RFC 7591). The MCP authorization spec asks for exactly
/// these, and nothing here is MCP's or any provider's: what a document says is read as the
/// RFC says it, and a document that says something else is refused rather than guessed at.
///
/// Pure. Nothing here fetches; `McpSignIn` asks, and the broker registers.

/// A url as the two halves the well-known rules splice between: `scheme://authority`, and the
/// path without its query, fragment or trailing slash.
type UrlParts = { Origin : string; Path : string }

module UrlParts =

    /// `None` for a url with no `scheme://authority`. The scheme and host are lowercased, which
    /// is how both RFCs compare them; the path is kept as written.
    let ofUrl (url: string) : UrlParts option =
        match url.IndexOf "://" with
        | -1 -> None
        | at ->
            let scheme = url.Substring(0, at).ToLowerInvariant ()
            let rest = url.Substring (at + 3)
            let authorityEnds =
                match rest.IndexOfAny [| '/'; '?'; '#' |] with
                | -1 -> rest.Length
                | ends -> ends
            let authority = rest.Substring(0, authorityEnds).ToLowerInvariant ()
            if scheme = "" || authority = "" then None
            else
                let afterAuthority = rest.Substring authorityEnds
                let path =
                    match afterAuthority.IndexOfAny [| '?'; '#' |] with
                    | -1 -> afterAuthority
                    | ends -> afterAuthority.Substring (0, ends)
                let path = path.TrimEnd '/'
                // A port the scheme implies is not part of the identity (RFC 3986 §6.2.3).
                let authority =
                    if scheme = "https" && authority.EndsWith ":443" then authority.Substring (0, authority.Length - 4)
                    elif scheme = "http" && authority.EndsWith ":80" then authority.Substring (0, authority.Length - 3)
                    else authority
                Some { Origin = scheme + "://" + authority; Path = path }

    let toUrl (parts: UrlParts) : string = parts.Origin + (if parts.Path = "" then "/" else parts.Path)

/// One `WWW-Authenticate: Bearer …` challenge's parameters (RFC 6750 §3, RFC 9728 §5.1).
module BearerChallenge =

    let private scheme = Regex ("(?:^|,)\\s*bearer(?:\\s+|$)", RegexOptions.IgnoreCase)
    let private parameter = Regex ("([A-Za-z0-9_\\-]+)\\s*=\\s*(?:\"((?:[^\"\\\\]|\\\\.)*)\"|([^\\s,\"]+))")
    /// The start of the next challenge: a scheme token NOT followed by `=`.
    let private nextScheme = Regex (",\\s*[A-Za-z0-9_\\-]+(?:\\s+[A-Za-z0-9_\\-]+\\s*=|\\s*$)")

    /// The parameters of the header's Bearer challenge, names lowercased; `None` when it has
    /// none. A quoted value is unescaped; a token value is taken as written.
    let parse (header: string) : Map<string, string> option =
        let found = scheme.Match header
        if not found.Success then None
        else
            let after = header.Substring (found.Index + found.Length)
            let ends =
                let next = nextScheme.Match after
                if next.Success then next.Index else after.Length
            let body = after.Substring (0, ends)
            parameter.Matches body
            |> Seq.cast<Match>
            |> Seq.map (fun m ->
                let value =
                    if m.Groups.[2].Success then Regex.Replace (m.Groups.[2].Value, "\\\\(.)", "$1")
                    else m.Groups.[3].Value
                m.Groups.[1].Value.ToLowerInvariant (), value)
            |> Map.ofSeq
            |> Some

/// What a protected resource says about itself (RFC 9728 §2). Only what a client acts on.
type ProtectedResourceMetadata =
    { Resource : string
      AuthorizationServers : string list
      ScopesSupported : string list }

/// What an authorization server says about itself (RFC 8414 §2). Only what a client acts on.
type AuthorizationServerMetadata =
    { Issuer : string
      AuthorizationEndpoint : string
      TokenEndpoint : string
      RegistrationEndpoint : string option
      CodeChallengeMethods : string list
      ScopesSupported : string list }

module OAuthDiscovery =

    let private strings (get: Decode.IGetters) (key: string) : string list =
        get.Optional.Field key (Decode.list Decode.string) |> Option.defaultValue []

    let private protectedResource : Decoder<ProtectedResourceMetadata> =
        Decode.object (fun get ->
            { Resource = get.Required.Field "resource" Decode.string
              AuthorizationServers = strings get "authorization_servers"
              ScopesSupported = strings get "scopes_supported" })

    let private authorizationServer : Decoder<AuthorizationServerMetadata> =
        Decode.object (fun get ->
            { Issuer = get.Required.Field "issuer" Decode.string
              AuthorizationEndpoint = get.Required.Field "authorization_endpoint" Decode.string
              TokenEndpoint = get.Required.Field "token_endpoint" Decode.string
              RegistrationEndpoint = get.Optional.Field "registration_endpoint" Decode.string
              CodeChallengeMethods = strings get "code_challenge_methods_supported"
              ScopesSupported = strings get "scopes_supported" })

    let decodeProtectedResource (json: string) : Result<ProtectedResourceMetadata, string> =
        Decode.fromString protectedResource json

    let decodeAuthorizationServer (json: string) : Result<AuthorizationServerMetadata, string> =
        Decode.fromString authorizationServer json

    /// Where a resource's metadata may be, in the order to ask: the well-known suffix inserted
    /// before the resource's path (RFC 9728 §3.1), then at the origin's root, which is where a
    /// server that describes one resource per host keeps it.
    let protectedResourceUrls (resource: string) : string list =
        match UrlParts.ofUrl resource with
        | None -> []
        | Some parts ->
            let root = parts.Origin + "/.well-known/oauth-protected-resource"
            if parts.Path = "" then [ root ] else [ root + parts.Path; root ]

    /// Where an issuer's metadata may be, in the order to ask: RFC 8414's suffix inserted
    /// before the issuer's path, then OpenID Connect Discovery's inserted the same way, then
    /// appended after it, which is where OpenID Connect Discovery 1.0 itself puts it.
    let authorizationServerUrls (issuer: string) : string list =
        match UrlParts.ofUrl issuer with
        | None -> []
        | Some parts when parts.Path = "" ->
            [ parts.Origin + "/.well-known/oauth-authorization-server"
              parts.Origin + "/.well-known/openid-configuration" ]
        | Some parts ->
            [ parts.Origin + "/.well-known/oauth-authorization-server" + parts.Path
              parts.Origin + "/.well-known/openid-configuration" + parts.Path
              parts.Origin + parts.Path + "/.well-known/openid-configuration" ]

    /// Whether two urls name the same thing as these RFCs compare them: same origin, same path
    /// up to a trailing slash.
    let sameUrl (a: string) (b: string) : bool =
        match UrlParts.ofUrl a, UrlParts.ofUrl b with
        | Some a, Some b -> a = b
        | _ -> false

    /// Whether a protected resource's stated identifier is the server at `url`: the same
    /// origin, and a path that is the url's or one of its whole-segment ancestors
    /// (`https://h/mcp` is covered by `https://h`, never by `https://h/m`). A resource that
    /// names anything else is a server claiming tokens meant for somebody else's audience.
    let covers (resource: string) (url: string) : bool =
        match UrlParts.ofUrl resource, UrlParts.ofUrl url with
        | Some resource, Some url ->
            resource.Origin = url.Origin
            && (resource.Path = "" || resource.Path = url.Path || url.Path.StartsWith (resource.Path + "/"))
        | _ -> false

/// Dynamic client registration (RFC 7591), as a public client: no secret, PKCE instead, the
/// one redirect the broker owns.
module ClientRegistration =

    /// The registration request's body (RFC 7591 §2, §3.1).
    let request (redirectUri: string) : string =
        Encode.object
            [ "client_name", Encode.string "yession"
              "redirect_uris", Encode.list [ Encode.string redirectUri ]
              "grant_types", Encode.list [ Encode.string "authorization_code"; Encode.string "refresh_token" ]
              "response_types", Encode.list [ Encode.string "code" ]
              "token_endpoint_auth_method", Encode.string "none" ]
        |> Encode.toString 0

    /// The client id a registration answered with (RFC 7591 §3.2.1).
    let clientIdOf (json: string) : Result<string, string> =
        Decode.fromString (Decode.field "client_id" Decode.string) json
        |> Result.bind (fun id -> if String.IsNullOrWhiteSpace id then Error "the registration answered an empty client_id" else Ok id)
