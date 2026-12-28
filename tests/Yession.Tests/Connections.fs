module Yession.Tests.Connections

// Plan 08: the Manager's standards-only connection broker and the session-side Claude
// module over it. Pure flow logic, envelope + wire codecs, and Claude classification run
// in the cheap tier; the broker service and control routes run under [Ports] against a
// fake token endpoint (the broker must never need the real claude.ai to be provable).

open System
open Fable.Core
open Fable.NodeExtras
open Fable.Pyxpecto
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Sandboxes
open Yession.Domain.Access
open Yession.Domain.Chat
open Yession.Domain.Hooks
open Yession.Domain.Prs
open Yession.Domain.Tools
open Yession.Domain.Agent
open Yession.Manager
open Yession.Peer
open Yession.App.Codecs

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

let private expect =
    function
    | Ok v -> v
    | Error e -> failwith e

let private sessionA = SessionId.create "conn-session-a" |> expect
let private sessionB = SessionId.create "conn-session-b" |> expect
let private alice = UserId.create "alice" |> expect
let private bob = UserId.create "bob" |> expect
let private peer1 = PeerId.create "browser-1" |> expect
let private claudeName = SecretName.create "claude-code" |> expect

let private target scope : ConnectionId = { Scope = scope; Name = claudeName }

let private grant : OAuthGrant =
    { AccessToken = "at-1"
      RefreshToken = Some "rt-1"
      ExpiresAt = Some (DateTimeOffset.Parse "2026-07-28T12:00:00Z")
      RefreshExpiresAt = None
      TokenUrl = "http://token.example/oauth"
      ClientId = "client-1"
      Dialect = FormEncoded
      Resource = None
      People = None }

// --- Pure: envelope codec ----------------------------------------------------------------

let private codecTests =
    testList "credential envelope codec" [
        testCase "oauth round-trips (with refresh + expiry)" <| fun () ->
            let credential = BrokeredOAuth grant
            Expect.equal (BrokeredCredentialCodec.toString credential |> BrokeredCredentialCodec.fromString |> expect) credential "identical"

        testCase "oauth round-trips without refresh or expiry" <| fun () ->
            let credential = BrokeredOAuth { grant with RefreshToken = None; ExpiresAt = None }
            Expect.equal (BrokeredCredentialCodec.toString credential |> BrokeredCredentialCodec.fromString |> expect) credential "identical"

        testCase "a grant's resource survives the envelope" <| fun () ->
            let credential = BrokeredOAuth { grant with Resource = Some "https://mcp.example/mcp" }
            Expect.equal (BrokeredCredentialCodec.toString credential |> BrokeredCredentialCodec.fromString |> expect) credential "identical"

        testCase "static round-trips" <| fun () ->
            let credential = BrokeredStatic "sk-ant-oat01-abc"
            Expect.equal (BrokeredCredentialCodec.toString credential |> BrokeredCredentialCodec.fromString |> expect) credential "identical"

        testCase "unknown kind fails the decode" <| fun () ->
            Expect.isError (BrokeredCredentialCodec.fromString """{"kind":"planet"}""") "unknown kind rejected"

        testCase "the dialect round-trips, and an envelope stored before dialects existed is form-encoded" <| fun () ->
            let json = BrokeredOAuth { grant with Dialect = JsonEncoded }
            Expect.equal (BrokeredCredentialCodec.toString json |> BrokeredCredentialCodec.fromString |> expect) json "json dialect survives"
            // A grant written by an older Manager has no `dialect` field: it must keep
            // decoding (and refreshing) as the standard rather than fail the whole store.
            let legacy =
                """{"kind":"oauth","grant":{"accessToken":"at","refreshToken":null,"expiresAt":null,"tokenUrl":"http://t","clientId":"c"}}"""
            match BrokeredCredentialCodec.fromString legacy |> expect with
            | BrokeredOAuth g -> Expect.equal g.Dialect FormEncoded "defaults to the standard"
            | BrokeredStatic _ -> failwith "expected an oauth envelope"

        testCase "a stored grant whose dialect this Manager cannot name fails the decode" <| fun () ->
            // Read as the standard, it would refresh with a form body against whatever the
            // provider actually speaks, and the provider's refusal would be the only clue.
            let unknown =
                """{"kind":"oauth","grant":{"accessToken":"at","refreshToken":null,"expiresAt":null,"tokenUrl":"http://t","clientId":"c","dialect":"jsn"}}"""
            Expect.isError (BrokeredCredentialCodec.fromString unknown) "unknown dialect refused"

        testCase "each dialect's wire spelling reads back as that dialect" <| fun () ->
            // The spellings are a contract with sessions and stored envelopes already out
            // there. The match is exhaustive, so a third dialect must be spelled here too.
            let spelling dialect =
                match dialect with
                | FormEncoded -> "form"
                | JsonEncoded -> "json"
            for dialect in [ FormEncoded; JsonEncoded ] do
                Expect.equal (ControlWire.toString TokenRequestDialect.codec dialect) (sprintf "\"%s\"" (spelling dialect)) "encodes as its spelling"
                Expect.equal (ControlWire.fromString TokenRequestDialect.codec (sprintf "\"%s\"" (spelling dialect))) (Ok dialect) "decodes from its spelling"
    ]

// --- Pure: flow logic ----------------------------------------------------------------------

let private now = DateTimeOffset.Parse "2026-07-28T10:00:00Z"

/// A url's query, read as the form it is written as.
let private queryOf (url: string) : Map<string, string> =
    match url.IndexOf '?' with
    | -1 -> Map.empty
    | at -> Form.parse (url.Substring (at + 1))

let private flowTests =
    testList "broker flow" [
        testCase "authorizeUrl carries the standard params and appends to an existing query" <| fun () ->
            let url = BrokerFlow.authorizeUrl "https://p.example/authorize?code=true" "cid" "http://m/cb" "a b" None "st" "ch"
            Expect.isTrue (url.StartsWith "https://p.example/authorize?code=true&") "appends with &"
            Expect.isTrue (url.Contains "response_type=code") "code flow"
            Expect.isTrue (url.Contains "client_id=cid") "client id"
            Expect.isTrue (url.Contains "redirect_uri=http%3A%2F%2Fm%2Fcb") "redirect encoded"
            Expect.isTrue (url.Contains "scope=a%20b") "scopes encoded"
            Expect.isTrue (url.Contains "state=st") "state"
            Expect.isTrue (url.Contains "code_challenge=ch") "challenge"
            Expect.isTrue (url.Contains "code_challenge_method=S256") "S256"
            let bare = BrokerFlow.authorizeUrl "https://p.example/authorize" "cid" "r" "s" None "st" "ch"
            Expect.isTrue (bare.StartsWith "https://p.example/authorize?") "starts a query when none exists"

        testCase "a flow's resource rides its authorize url" <| fun () ->
            let url = BrokerFlow.authorizeUrl "https://p.example/authorize" "cid" "r" "s" (Some "https://mcp.example/mcp") "st" "ch"
            Expect.equal (Map.tryFind "resource" (queryOf url)) (Some "https://mcp.example/mcp") "RFC 8707 §2.1"

        testCase "a flow that names no scope asks for none, rather than an empty one" <| fun () ->
            let url = BrokerFlow.authorizeUrl "https://p.example/authorize" "cid" "r" "" None "st" "ch"
            Expect.isFalse ((queryOf url).ContainsKey "scope") "the server's default, RFC 6749 §3.3"

        testCase "a flow's resource rides its code exchange" <| fun () ->
            let exchange = BrokerFlow.exchangeRequest FormEncoded "cid" "http://m/cb" "ver" (Some "https://mcp.example/mcp") "st" "the-code"
            Expect.equal (Map.tryFind "resource" (Form.parse exchange.Body)) (Some "https://mcp.example/mcp") "RFC 8707 §2.2"

        testCase "a grant's resource rides its refresh" <| fun () ->
            let refresh = BrokerFlow.refreshRequest { grant with Resource = Some "https://mcp.example/mcp" } "rt-1"
            Expect.equal (Map.tryFind "resource" (Form.parse refresh.Body)) (Some "https://mcp.example/mcp") "every token request names it"

        testCase "grant bodies are standard form-encoded shapes" <| fun () ->
            let exchange = BrokerFlow.exchangeRequest FormEncoded "cid" "http://m/cb" "ver" None "st" "the-code"
            Expect.equal exchange.ContentType "application/x-www-form-urlencoded" "RFC 6749 §4.1.3"
            Expect.isTrue (exchange.Body.Contains "grant_type=authorization_code") "exchange grant"
            Expect.isTrue (exchange.Body.Contains "code_verifier=ver") "verifier"
            Expect.isFalse (exchange.Body.Contains "state=") "state is not a standard token-request parameter"
            let refresh = BrokerFlow.refreshRequest grant "rt-1"
            Expect.equal refresh.ContentType "application/x-www-form-urlencoded" "RFC 6749 §6"
            Expect.isTrue (refresh.Body.Contains "grant_type=refresh_token") "refresh grant"
            Expect.isTrue (refresh.Body.Contains "refresh_token=rt-1") "token"
            Expect.isTrue (refresh.Body.Contains "client_id=client-1") "client id"

        testCase "the json dialect posts a JSON body, with state replayed in it" <| fun () ->
            // The shape Anthropic's `/v1/oauth/token` requires — a form body there comes
            // back `invalid_request_error: "Invalid request format"`, which is what broke
            // every Claude sign-in at the paste step.
            let exchange = BrokerFlow.exchangeRequest JsonEncoded "cid" "http://m/cb" "ver" None "st" "the-code"
            Expect.equal exchange.ContentType "application/json" "JSON content type"
            let decoded =
                Decode.fromString
                    (Decode.dict Decode.string)
                    exchange.Body
                |> expect
            Expect.equal (Map.tryFind "grant_type" decoded) (Some "authorization_code") "exchange grant"
            Expect.equal (Map.tryFind "code" decoded) (Some "the-code") "the code"
            Expect.equal (Map.tryFind "redirect_uri" decoded) (Some "http://m/cb") "redirect repeated"
            Expect.equal (Map.tryFind "client_id" decoded) (Some "cid") "client id"
            Expect.equal (Map.tryFind "code_verifier" decoded) (Some "ver") "verifier"
            Expect.equal (Map.tryFind "state" decoded) (Some "st") "state replayed in the body"
            // Refresh follows the grant's recorded dialect: a provider that cannot parse
            // the exchange cannot parse the renewal either.
            let refresh = BrokerFlow.refreshRequest { grant with Dialect = JsonEncoded } "rt-1"
            Expect.equal refresh.ContentType "application/json" "refresh matches the exchange"
            Expect.isTrue (refresh.Body.StartsWith "{") "a JSON object, not a query string"

        testCase "token responses decode: full, minimal, and malformed" <| fun () ->
            let full = BrokerFlow.decodeTokenResponse now "http://t" "cid" FormEncoded None """{"access_token":"at","refresh_token":"rt","expires_in":3600}""" |> expect
            Expect.equal full.AccessToken "at" "access"
            Expect.equal full.RefreshToken (Some "rt") "refresh"
            Expect.equal full.ExpiresAt (Some (now.AddSeconds 3600.0)) "expiry from expires_in"
            Expect.equal full.TokenUrl "http://t" "token url captured"
            let minimal = BrokerFlow.decodeTokenResponse now "http://t" "cid" JsonEncoded None """{"access_token":"at"}""" |> expect
            Expect.equal minimal.RefreshToken None "no refresh"
            Expect.equal minimal.ExpiresAt None "no expiry"
            Expect.equal minimal.Dialect JsonEncoded "the dialect is captured for later refreshes"
            Expect.isError (BrokerFlow.decodeTokenResponse now "http://t" "cid" FormEncoded None """{"token":"x"}""") "missing access_token"

        testCase "needsRefresh: due inside the 5-minute margin, never for static or refreshless" <| fun () ->
            let expiring margin = BrokeredOAuth { grant with ExpiresAt = Some (now.AddSeconds margin) }
            Expect.isFalse (BrokerFlow.needsRefresh now (expiring 600.0)) "fresh"
            Expect.isTrue (BrokerFlow.needsRefresh now (expiring 200.0)) "inside the margin"
            Expect.isTrue (BrokerFlow.needsRefresh now (expiring -10.0)) "expired"
            Expect.isFalse (BrokerFlow.needsRefresh now (BrokeredOAuth { grant with RefreshToken = None; ExpiresAt = Some now })) "no refresh token"
            Expect.isFalse (BrokerFlow.needsRefresh now (BrokeredOAuth { grant with ExpiresAt = None })) "no known expiry"
            Expect.isFalse (BrokerFlow.needsRefresh now (BrokeredStatic "sk")) "static never refreshes"

        // The two ways one grant reaches a dead end. They are one function because a resolve
        // and a status have to refuse by the same rule, and they are BOTH here because
        // `needsRefresh` sees neither: it answers about the access token's clock, and the
        // second case below is a grant it says `false` for precisely because there is
        // nothing to refresh with.
        testCase "beyondRefresh: a lapsed refresh token is past saving" <| fun () ->
            let lapsed =
                BrokeredOAuth { grant with RefreshExpiresAt = Some (now.AddSeconds -1.0) }
            Expect.equal
                (BrokerFlow.beyondRefresh now lapsed)
                (Some "the refresh token has expired")
                "no retry escapes this"

        testCase "beyondRefresh: an expired access token with nothing behind it is past saving" <| fun () ->
            let refreshless =
                BrokeredOAuth { grant with RefreshToken = None; ExpiresAt = Some (now.AddSeconds -1.0) }
            Expect.equal
                (BrokerFlow.beyondRefresh now refreshless)
                (Some "the access token has expired and there is nothing to refresh it with")
                "nothing to refresh WITH is still nothing to retry"

        testCase "beyondRefresh: a grant that can still rotate is not past saving" <| fun () ->
            let live = BrokeredOAuth { grant with ExpiresAt = Some (now.AddSeconds -1.0) }
            Expect.equal (BrokerFlow.beyondRefresh now live) None "an expired access token refreshes"
            Expect.equal (BrokerFlow.beyondRefresh now (BrokeredOAuth grant)) None "so does a fresh one"
            Expect.equal
                (BrokerFlow.beyondRefresh now (BrokeredOAuth { grant with RefreshToken = None; ExpiresAt = None }))
                None
                "a grant stating no lifetime never comes due"

        // Not an oversight, and the reason a rejection has to be reportable from outside:
        // a static token carries no expiry at all, so nothing on this side can ever know.
        testCase "beyondRefresh: a static token is never past saving on this side" <| fun () ->
            Expect.equal (BrokerFlow.beyondRefresh now (BrokeredStatic "sk")) None "only a provider can say"

        testCase "merged keeps the previous refresh token when the response omits one" <| fun () ->
            let fresh = { grant with AccessToken = "at-2"; RefreshToken = None }
            Expect.equal (BrokerFlow.merged grant fresh).RefreshToken (Some "rt-1") "old refresh survives"
            let rotated = { grant with AccessToken = "at-2"; RefreshToken = Some "rt-2" }
            Expect.equal (BrokerFlow.merged grant rotated).RefreshToken (Some "rt-2") "rotation wins"

        testCase "merged keeps the hosts a person's grant is judged by: a token response never carries them" <| fun () ->
            let people = Some ({ Hosts = [ "wiki.internal" ] } : McpPeoplePolicy)
            let fresh = { grant with AccessToken = "at-2"; People = None }
            Expect.equal (BrokerFlow.merged { grant with People = people } fresh).People people "the rule outlives the token"

        testCase "a grant keeps its hosts through the store, and one stored before them reads as the session's own" <| fun () ->
            let people = BrokeredOAuth { grant with People = Some { Hosts = [ "wiki.internal"; "10.0.0.5" ] } }
            Expect.equal (BrokeredCredentialCodec.toString people |> BrokeredCredentialCodec.fromString) (Ok people) "round-trips"
            let older = BrokeredCredentialCodec.toString (BrokeredOAuth grant)
            let older = older.Replace (",\"mcpPeople\":null", "")
            Expect.isFalse (older.Contains "mcpPeople") "an envelope from before the field"
            match BrokeredCredentialCodec.fromString older with
            | Ok (BrokeredOAuth read) -> Expect.equal read.People None "posted to as written, as it always was"
            | other -> failwithf "an older envelope should still read, got %A" other

        testCase "pending flows are single-use and expire" <| fun () ->
            let mutable clock = 0L
            let pending = PendingFlows (fun () -> clock)
            let flow = { Verifier = "v"; Target = target (UserScope alice); TokenUrl = "t"; ClientId = "c"; Scopes = "s"; RedirectUri = "r"; Dialect = FormEncoded; Resource = None; Bound = None; People = None }
            pending.Add "st" flow
            Expect.equal (pending.Take "st") (Some flow) "first take"
            Expect.equal (pending.Take "st") None "single-use"
            pending.Add "st2" flow
            clock <- 601L
            Expect.equal (pending.Take "st2") None "expired after the TTL"
            Expect.equal (pending.Take "unknown") None "unknown state"
    ]

// --- Pure: wire codecs ---------------------------------------------------------------------

let private linearName = McpServerName.create "linear" |> expect

/// A person's MCP server called linear, declared in `scope`.
let private linearServer scope url : McpConnection =
    { Scope = scope
      Server = linearName
      Endpoint = { Url = url; Header = McpAuthHeader.authorization }
      Auth = McpAuth.SignIn }

let private beginRequest : ControlWire.ConnectionBeginRequest =
    { Target = target (UserScope alice)
      AuthorizeUrl = "https://p.example/authorize?code=true"
      TokenUrl = "https://p.example/token"
      ClientId = "cid"
      Scopes = "a b"
      RedirectUri = None
      TokenDialect = FormEncoded
      Resource = None
      Registration = None
      People = None }

let private wireTests =
    testList "connection wire codecs" [
        testCase "begin request/response round-trip" <| fun () ->
            Expect.equal (ControlWire.toString ControlWire.connectionBeginRequest beginRequest |> ControlWire.fromString ControlWire.connectionBeginRequest |> expect) beginRequest "request"
            let withRedirect = { beginRequest with RedirectUri = Some "https://provider.example/code" }
            Expect.equal (ControlWire.toString ControlWire.connectionBeginRequest withRedirect |> ControlWire.fromString ControlWire.connectionBeginRequest |> expect) withRedirect "request with a provider redirect"
            let resp : ControlWire.ConnectionBeginResponse = { ControlWire.ConnectionBeginResponse.AuthorizeUrl = "https://u"; ControlWire.ConnectionBeginResponse.State = "st" }
            Expect.equal (ControlWire.toString ControlWire.connectionBeginResponse resp |> ControlWire.fromString ControlWire.connectionBeginResponse |> expect) resp "response"

        testCase "the token dialect crosses the wire, and an older session still means the standard" <| fun () ->
            let json = { beginRequest with TokenDialect = JsonEncoded }
            Expect.equal (ControlWire.toString ControlWire.connectionBeginRequest json |> ControlWire.fromString ControlWire.connectionBeginRequest |> expect) json "json dialect survives"
            // A session built before dialects existed sends no such field; it speaks the
            // standard, so a newer Manager must read it that way rather than reject it.
            let older =
                """{"target":{"scope":{"kind":"user","sub":"alice"},"name":"claude-code"},"authorizeUrl":"https://p.example/authorize?code=true","tokenUrl":"https://p.example/token","clientId":"cid","scopes":"a b"}"""
            let decoded = ControlWire.fromString ControlWire.connectionBeginRequest older |> expect
            Expect.equal decoded.TokenDialect FormEncoded "defaults to the standard"

        testCase "a begin request naming a dialect this Manager cannot speak is refused" <| fun () ->
            let unknown =
                """{"target":{"scope":{"kind":"user","sub":"alice"},"name":"claude-code"},"authorizeUrl":"https://p.example/authorize?code=true","tokenUrl":"https://p.example/token","clientId":"cid","scopes":"a b","tokenDialect":"JSON"}"""
            Expect.isError (ControlWire.fromString ControlWire.connectionBeginRequest unknown) "unknown dialect refused"

        testCase "a put-grant request naming a dialect this Manager cannot speak is refused" <| fun () ->
            let unknown =
                """{"target":{"scope":{"kind":"user","sub":"alice"},"name":"claude-code"},"accessToken":"at","tokenUrl":"https://p.example/token","clientId":"cid","tokenDialect":"jsn"}"""
            Expect.isError (ControlWire.fromString ControlWire.connectionPutGrantRequest unknown) "unknown dialect refused"

        testCase "complete/put/disconnect/resolve round-trip" <| fun () ->
            let complete : ControlWire.ConnectionCompleteRequest = { Target = target (SessionScope sessionA); Code = "c#st" }
            Expect.equal (ControlWire.toString ControlWire.connectionCompleteRequest complete |> ControlWire.fromString ControlWire.connectionCompleteRequest |> expect) complete "complete"
            let put : ControlWire.ConnectionPutRequest = { Target = target LocalScope; Value = "sk-ant-x" }
            Expect.equal (ControlWire.toString ControlWire.connectionPutRequest put |> ControlWire.fromString ControlWire.connectionPutRequest |> expect) put "put"
            let disc : ControlWire.ConnectionDisconnectRequest = { Target = target (UserScope alice) }
            Expect.equal (ControlWire.toString ControlWire.connectionDisconnectRequest disc |> ControlWire.fromString ControlWire.connectionDisconnectRequest |> expect) disc "disconnect"
            let resolve : ControlWire.ConnectionResolveResponse = { Kind = OAuthConnection; Value = "at" }
            Expect.equal (ControlWire.toString ControlWire.connectionResolveResponse resolve |> ControlWire.fromString ControlWire.connectionResolveResponse |> expect) resolve "resolve response"

        // Where a person's sign-in is for is its server's declaration now, not a note the
        // session sent beside it. One sent by a session from before declarations, or handed
        // back by a Manager from before them, is read past.
        testCase "a note on the wire, from either side, is read past" <| fun () ->
            let noted = """{"kind":"oauth","value":"at","note":"{}"}"""
            Expect.equal (ControlWire.fromString ControlWire.connectionResolveResponse noted |> expect) { Kind = OAuthConnection; Value = "at" } "a resolve"
            let begun = ControlWire.toString ControlWire.connectionBeginRequest beginRequest
            Expect.isFalse (begun.Contains "note") "a begin sends none"
            let older = begun.TrimEnd('}') + ",\"note\":\"n\"}"
            Expect.equal (ControlWire.fromString ControlWire.connectionBeginRequest older |> expect) beginRequest "a begin with one reads as one without"

        testCase "a grant stored with a note reads without it" <| fun () ->
            let stored = BrokeredCredentialCodec.toString (BrokeredOAuth grant)
            let older = stored.Replace ("\"mcpPeople\":", "\"note\":\"{}\",\"mcpPeople\":")
            Expect.stringContains older "\"note\"" "an envelope from while notes were written"
            Expect.equal (BrokeredCredentialCodec.fromString older) (Ok (BrokeredOAuth grant)) "the grant, as it is"

        // Additive: a session from before people's endpoints sends none, and its endpoints are
        // its own, posted to as written.
        testCase "the hosts a person's endpoints are judged by are optional on the begin request" <| fun () ->
            let people = { beginRequest with People = Some { Hosts = [ "wiki.internal" ] } }
            Expect.equal (ControlWire.toString ControlWire.connectionBeginRequest people |> ControlWire.fromString ControlWire.connectionBeginRequest |> expect) people "round-trips"
            let older =
                """{"target":{"scope":{"kind":"user","sub":"alice"},"name":"claude-code"},"authorizeUrl":"https://p.example/authorize?code=true","tokenUrl":"https://p.example/token","clientId":"cid","scopes":"a b"}"""
            Expect.equal (ControlWire.fromString ControlWire.connectionBeginRequest older |> expect).People None "absent from an older session"
            let unreadable = ControlWire.toString ControlWire.connectionBeginRequest people |> fun json -> json.Replace ("wiki.internal", "not a host")
            Expect.isError (ControlWire.fromString ControlWire.connectionBeginRequest unreadable) "a host this cannot read opens nothing, so it is refused"

        testCase "the status list frame is value-free by type and round-trips" <| fun () ->
            let list : ConnectionStatusList =
                { Connections =
                    // Both health states, because the reason a `SignInRequired` carries is
                    // the only part of this frame that is not a fixed vocabulary.
                    [ { Id = target (UserScope alice)
                        Kind = OAuthConnection
                        Health = ConnectionUsable
                        UpdatedAt = DateTimeOffset.Parse "2026-07-28T10:00:00Z"
                        Offline = OfflineChoice.Off }
                      { Id = target (SessionScope sessionA)
                        Kind = StaticConnection
                        Health = SignInRequired "the refresh token has expired"
                        UpdatedAt = DateTimeOffset.Parse "2026-07-28T11:00:00Z"
                        Offline = OfflineChoice.Off } ]
                  McpServers = [ linearServer (UserScope alice) "https://mcp.example.dev/mcp" ]
                  OpenAway = Map.ofList [ alice, OfflineChoice.AllMySessions ] }
            Expect.equal (ControlWire.toString ControlWire.connectionStatusList list |> ControlWire.fromString ControlWire.connectionStatusList |> expect) list "identical"

        // A Manager from before declarations sends no such field.
        testCase "a status frame without declared servers reads as none" <| fun () ->
            let json = """{"connections":[]}"""
            Expect.equal (ControlWire.fromString ControlWire.connectionStatusList json |> expect).McpServers [] "none"

        // Nor one from before the grant for open servers: everyone's reads as off.
        testCase "a status frame without open servers' choices reads as none" <| fun () ->
            let json = """{"connections":[]}"""
            Expect.equal (ControlWire.fromString ControlWire.connectionStatusList json |> expect).OpenAway Map.empty "none"

        testCase "a status says how its offline grant reads from the session, and round-trips" <| fun () ->
            let status : ConnectionStatus =
                { Id = target (UserScope alice)
                  Kind = OAuthConnection
                  Health = ConnectionUsable
                  UpdatedAt = DateTimeOffset.Parse "2026-07-28T10:00:00Z"
                  Offline = OfflineChoice.ThisSession }
            Expect.equal (ControlWire.toString ControlWire.connectionStatus status |> ControlWire.fromString ControlWire.connectionStatus |> expect) status "identical"

        // A Manager from before offline grants sends no such field.
        testCase "a status frame without an offline field reads as off" <| fun () ->
            let json = """{"id":{"scope":{"kind":"user","sub":"alice"},"name":"claude-code"},"kind":"oauth","updatedAt":"2026-07-28T10:00:00Z"}"""
            let status = ControlWire.fromString ControlWire.connectionStatus json |> expect
            Expect.equal status.Offline OfflineChoice.Off "off"

        testCase "the offline request round-trips" <| fun () ->
            let request : ControlWire.ConnectionOfflineRequest = { Target = target (UserScope alice); Choice = OfflineChoice.AllMySessions }
            Expect.equal (ControlWire.toString ControlWire.connectionOfflineRequest request |> ControlWire.fromString ControlWire.connectionOfflineRequest |> expect) request "identical"
    ]

open Yession.Host

// --- Pure: which broker observations move a status frame -------------------------------------

let private observationTests =
    testList "broker observations" [
        // Pinned in the cheap tier because it is the rule two subscribers used to each hold
        // a copy of — the Manager's wiring and this file's control server — and a copy is
        // what drifts. Both now ask this function, so a case added below is a case both
        // answer the same way.
        testCase "a status broadcast follows every observation that changes what is readable" <| fun () ->
            let id = target (UserScope alice)
            Expect.isTrue (Broker.changesReadableStatus (Broker.Connected (id, OAuthConnection))) "connecting"
            Expect.isTrue (Broker.changesReadableStatus (Broker.Disconnected id)) "disconnecting"
            Expect.isTrue
                (Broker.changesReadableStatus (Broker.RefreshFailed (id, "the refresh token has expired")))
                "a credential that stopped working is a change to what is readable"
            Expect.isFalse
                (Broker.changesReadableStatus (Broker.Resolved (id, OAuthConnection, true)))
                "spending one is not — a frame per turn would say nothing, loudly"
            Expect.isTrue
                (Broker.changesReadableStatus (Broker.Rejected (id, "github refused this credential")))
                "and a provider refusing one certainly is"
    ]

// --- Pure: a person's own connections, as the agent is told them -------------------------

let private ownConnectionTests =
    let status (scope: SecretScope) (name: string) (offline: OfflineChoice) : ConnectionStatus =
        { Id = { Scope = scope; Name = SecretName.create name |> expect }
          Kind = OAuthConnection
          Health = ConnectionUsable
          UpdatedAt = now
          Offline = offline }
    let serviceOf (name: SecretName) =
        match SecretName.value name with
        | "github" -> Some ConnectedService.GitHub
        | "claude-code" -> Some ConnectedService.Claude
        | _ -> None
    let ownOf person statuses = OwnConnection.ofStatuses serviceOf person statuses

    testList "a person's own connections in a status frame" [
        testCase "a person's own connection is listed with how its offline grant reads here" <| fun () ->
            Expect.equal
                (ownOf (Principal.User alice) [ status (UserScope alice) "github" OfflineChoice.ThisSession ])
                [ { Service = ConnectedService.GitHub; Offline = OfflineChoice.ThisSession } ]
                "alice's github, allowed in this session"

        // The turn runs on its person's credential, and nobody else's grant is theirs to ask
        // about: another member being signed in is not a fact about the turn's person.
        testCase "another member's connection is not listed" <| fun () ->
            Expect.isEmpty
                (ownOf (Principal.User alice) [ status (UserScope bob) "github" OfflineChoice.AllMySessions ])
                "bob's github is not alice's"

        // A session's own credential and the deployment's work with nobody signed in, so
        // being away says nothing about them.
        testCase "a credential that is not a person's is not listed" <| fun () ->
            Expect.isEmpty
                (ownOf (Principal.User alice) [ status (SessionScope sessionA) "github" OfflineChoice.Off; status LocalScope "claude-code" OfflineChoice.Off ])
                "neither the session's nor the deployment's"

        testCase "a generic secret in a person's scope is not a connection" <| fun () ->
            Expect.isEmpty
                (ownOf (Principal.User alice) [ status (UserScope alice) "npm-token" OfflineChoice.Off ])
                "no service for that name"

        testCase "a peer owns no connections" <| fun () ->
            Expect.isEmpty
                (ownOf (Principal.Peer peer1) [ status (UserScope alice) "github" OfflineChoice.Off ])
                "a peer is nobody's scope"
    ]

// --- Pure: the open servers a person's one grant brings to a launch ---------------------------

let private openAwayTests =
    let named (name: string) (auth: McpAuth) : McpConnection =
        { Scope = UserScope alice
          Server = McpServerName.create name |> expect
          Endpoint = { Url = sprintf "https://%s.example.dev/mcp" name; Header = McpAuthHeader.authorization }
          Auth = auth }
    let docs = named "docs" McpAuth.Open
    let declared = [ docs; named "tracker" McpAuth.Key; named "wiki" McpAuth.SignIn ]
    let declaredIn scope = if scope = UserScope alice then declared else []
    let nothingStored (_: ConnectionId) = false
    let granted (grant: OfflineGrant) = [ { Owner = alice; Grant = grant } ]
    // The relaunch of a session alice was a member of, with nobody signed in to it yet.
    let here signedIn grants credentialed =
        OpenServersAway.serversHere sessionA (Set.singleton alice) signedIn grants declaredIn credentialed

    testList "open servers while their owner is away" [
        testCase "a grant that covers the session brings its owner's open servers" <| fun () ->
            Expect.equal (here Set.empty (granted OfflineGrant.AllMySessions) nothingStored) [ docs ] "docs, and only docs"

        testCase "a grant for another session brings nothing here" <| fun () ->
            Expect.isEmpty (here Set.empty (granted (OfflineGrant.Sessions (Set.singleton sessionB))) nothingStored) "not this session"

        testCase "with no grant a person's open servers stay with them" <| fun () ->
            Expect.isEmpty (here Set.empty [] nothingStored) "off"

        // Already readable in their own scope; the grant adds nothing for a person who is here.
        testCase "a signed-in owner's open servers do not come on the grant" <| fun () ->
            Expect.isEmpty (here (Set.singleton alice) (granted OfflineGrant.AllMySessions) nothingStored) "their scope brings them"

        // Declared open but holding a credential: that credential's own grant decides.
        testCase "a server declared open that holds a credential does not come on the grant" <| fun () ->
            Expect.isEmpty
                (here Set.empty (granted OfflineGrant.AllMySessions) (fun id -> id = McpConnection.id docs))
                "the credential's grant decides"

        testCase "a signed-in person's choice reads as this session's grant" <| fun () ->
            Expect.equal
                (OpenServersAway.choices sessionA (Set.singleton alice) (Set.singleton alice) (granted (OfflineGrant.Sessions (Set.singleton sessionA))))
                (Map.ofList [ alice, OfflineChoice.ThisSession ])
                "this session"
    ]

// --- Pure: who a status frame says has arrived ----------------------------------------------

let private arrivalTests =
    let status (scope: SecretScope) (name: string) : ConnectionId * ConnectionStatus =
        let id : ConnectionId = { Scope = scope; Name = SecretName.create name |> expect }
        let status : ConnectionStatus = { Id = id; Kind = OAuthConnection; Health = ConnectionUsable; UpdatedAt = now; Offline = OfflineChoice.Off }
        id, status
    let frame (entries: (ConnectionId * ConnectionStatus) list) = Map.ofList entries
    let bob = UserId.create "bob" |> expect

    testList "arrivals between two status frames" [
        // The fault this exists for: a session relaunched after an idle stop folds its
        // `yession.yaml` on nobody's authority, and the person whose sign-in the first
        // launch resolved against arrives a moment later.
        testCase "a person whose credential became readable is a fold on their authority" <| fun () ->
            let before = frame []
            let after = frame [ status (UserScope alice) "github" ]
            Expect.equal (ConnectionStatusList.arrivals before after) [ CredentialFor.Person (Principal.User alice) ] "alice arrived"

        testCase "a person already here is not an arrival, and a person who left is nothing" <| fun () ->
            let before = frame [ status (UserScope alice) "github"; status (UserScope bob) "github" ]
            let after = frame [ status (UserScope alice) "github" ]
            Expect.equal (ConnectionStatusList.arrivals before after) [] "nothing to fold for"

        // One fold per person, however many things they connected at once — a sign-in
        // surfaces every credential they already had, in one frame.
        testCase "several credentials of one person are one arrival" <| fun () ->
            let before = frame []
            let after = frame [ status (UserScope alice) "github"; status (UserScope alice) "claude-code" ]
            Expect.equal (ConnectionStatusList.arrivals before after) [ CredentialFor.Person (Principal.User alice) ] "once"

        // The session's own credential and the deployment's are reached with nobody named,
        // which is the fold the boot already ran — so the arrival is that fold again.
        testCase "a credential the session reaches on its own is a fold on nobody's authority" <| fun () ->
            let before = frame []
            let after = frame [ status (SessionScope sessionA) "github"; status LocalScope "github" ]
            Expect.equal (ConnectionStatusList.arrivals before after) [ CredentialFor.Deployment ] "one fold, nobody named"

    ]

// --- Pure: the session-side Claude module ---------------------------------------------------

let private claudeTests =
    testList "claude connection module" [
        testCase "pasted credentials classify by prefix" <| fun () ->
            Expect.equal (ClaudeConnection.classifyPasted "  sk-ant-oat01-tok  ") (Ok "sk-ant-oat01-tok") "setup token, trimmed"
            Expect.equal (ClaudeConnection.classifyPasted "sk-ant-api03-key") (Ok "sk-ant-api03-key") "api key"
            Expect.isError (ClaudeConnection.classifyPasted "hunter2") "not a claude credential"
            Expect.isError (ClaudeConnection.classifyPasted "   ") "blank"

        testCase "resolved credentials map to the right env var" <| fun () ->
            Expect.equal (ClaudeConnection.envVarFor OAuthConnection "at") ("CLAUDE_CODE_OAUTH_TOKEN", "at") "brokered oauth"
            Expect.equal (ClaudeConnection.envVarFor StaticConnection "sk-ant-oat01-x") ("CLAUDE_CODE_OAUTH_TOKEN", "sk-ant-oat01-x") "setup token"
            Expect.equal (ClaudeConnection.envVarFor StaticConnection "sk-ant-api03-x") ("ANTHROPIC_API_KEY", "sk-ant-api03-x") "api key"

        testCase "scope choices map to targets" <| fun () ->
            Expect.equal (ClaudeConnection.targetFor sessionA (UserOwner alice) "session") (Ok (target (SessionScope sessionA))) "this session"
            Expect.equal (ClaudeConnection.targetFor sessionA (UserOwner alice) "mine") (Ok (target (UserScope alice))) "all my sessions (user)"
            Expect.equal (ClaudeConnection.targetFor sessionA LocalOwner "mine") (Ok (target LocalScope)) "all my sessions (unattributed deployment)"
            Expect.isError (ClaudeConnection.targetFor sessionA (UserOwner alice) "everyone") "unknown choice"

        testCase "a connection is owned by the cookie's attribution, never by the browser" <| fun () ->
            // The whole reason `ownerOf` stopped taking a peer id: a browser's self-asserted
            // identity churns (origin-partitioned localStorage) and used to strand the
            // credential behind every new value it took.
            let identity attribution : Yession.Session.CookieIdentity =
                { Subject = "local"; DisplayName = None; Attribution = attribution }
            Expect.equal
                (ClaudeConnection.ownerOf (identity (Yession.Session.AttributedUser alice)))
                (UserOwner alice)
                "an attributed user owns their own"
            Expect.equal
                (ClaudeConnection.ownerOf (identity Yession.Session.UnattributedAccess))
                LocalOwner
                "unattributed access owns the deployment's"
            Expect.equal
                (GitHubConnection.ownerOf (identity Yession.Session.UnattributedAccess))
                LocalOwner
                "and GitHub reads the same rule"

        testCase "turn targets: session first, then the actor's own scope, then the deployment's" <| fun () ->
            Expect.equal
                (ClaudeConnection.turnTargets sessionA (CredentialFor.Person (Principal.User alice)))
                [ target (SessionScope sessionA); target (UserScope alice); target LocalScope ]
                "session shadows the actor, who shadows the deployment"
            // A peer owns nothing of their own. Naming LocalScope here is unconditional and
            // safe: an attributed deployment never reports it readable, so this candidate is
            // filtered out before anything is resolved.
            Expect.equal
                (ClaudeConnection.turnTargets sessionA (CredentialFor.Person (Principal.Peer peer1)))
                [ target (SessionScope sessionA); target LocalScope ]
                "an unverified peer falls straight through to the deployment"
            // Nobody named — the deployment asking as itself, which is also the only thing
            // an agent-shaped caller can be now that a turn's actor is a `Principal`.
            Expect.equal
                (ClaudeConnection.turnTargets sessionA CredentialFor.Deployment)
                [ target (SessionScope sessionA); target LocalScope ]
                "nobody has no own scope"

        testCase "the begin request declares Anthropic's JSON token dialect" <| fun () ->
            // Anthropic's token endpoint rejects a standards-correct form body
            // (`invalid_request_error: "Invalid request format"`), so the session must say
            // so — the broker has no provider knowledge to fall back on.
            Expect.equal (ClaudeConnection.beginRequest (target (UserScope alice))).TokenDialect JsonEncoded "json, declared session-side"
    ]

// --- Pure: the session-side GitHub module (Plan 14) ------------------------------------------

let private githubName = SecretName.create "github" |> expect
let private githubTarget scope : ConnectionId = { Scope = scope; Name = githubName }

let private githubTests =
    testList "github connection module" [
        // A PAT is a bare string that does not expire on its own, so the paste leg is the
        // right home for one however the deployment is configured.
        testCase "pasted personal access tokens classify by prefix" <| fun () ->
            for deviceFlow in [ true; false ] do
                let classify = GitHubConnection.classifyPasted deviceFlow
                Expect.equal (classify "  github_pat_11ABC  ") (Ok "github_pat_11ABC") "fine-grained PAT, trimmed"
                Expect.equal (classify "ghp_classic") (Ok "ghp_classic") "classic PAT"
                Expect.isError (classify "hunter2") "not a github credential"
                Expect.isError (classify "sk-ant-api03-x") "a claude credential is a paste mistake"
                Expect.isError (classify "   ") "blank"

        // The paste leg stores `BrokeredStatic`, which never refreshes. A `ghu_`/`gho_` lives
        // about eight hours, so accepting one where the grant leg is available mints a
        // credential that is dead by morning — and reads as connected until something needs it.
        testCase "an expiring user token is refused where the device flow could store it properly" <| fun () ->
            let refused = GitHubConnection.classifyPasted true "ghu_apptoken"
            Expect.isError refused "an App is configured, so Connect GitHub can land this as a grant"
            match refused with
            | Error reason -> Expect.stringContains reason "Connect GitHub" "and the refusal names the way in"
            | Ok _ -> failwith "an expiring user token cannot go in as a static credential"

        // Without an App there is no grant leg to send anyone to, so refusing would leave
        // them with no path at all. An eight-hour credential beats none.
        testCase "an expiring user token is accepted where paste is the only path there is" <| fun () ->
            Expect.equal (GitHubConnection.classifyPasted false "ghu_apptoken") (Ok "ghu_apptoken") "app user token"
            Expect.equal (GitHubConnection.classifyPasted false "gho_devicetoken") (Ok "gho_devicetoken") "oauth device token"

        // The panel used to print `String(e)` for both of these, which fits "your phone lost
        // the network" and "github refused the client id" equally well and cures neither.
        testCase "a fault names which leg failed" <| fun () ->
            Expect.stringContains
                (GitHubConnection.GitHubFault.describe (GitHubConnection.GitHubUnreachable "ECONNREFUSED"))
                "could not reach github.com"
                "this session's leg out"
            Expect.stringContains
                (GitHubConnection.GitHubFault.describe (GitHubConnection.GitHubRefused (422, "bad verification code")))
                "github.com answered 422"
                "github's own answer, with its status"

        testCase "reaching github is worth another go; being refused by it is not" <| fun () ->
            let verdict = GitHubConnection.GitHubFault.verdict
            Expect.equal (verdict (GitHubConnection.GitHubUnreachable "socket hang up")) Resilience.Retry "nothing answered"
            Expect.equal (verdict GitHubConnection.GitHubTimedOut) Resilience.Retry "nothing answered yet"
            Expect.equal (verdict (GitHubConnection.GitHubRefused (503, ""))) Resilience.Retry "github in trouble"
            Expect.equal (verdict (GitHubConnection.GitHubRefused (401, ""))) Resilience.Fatal "a decision"

        // The panel's half of the same distinction: which failed poll ends a sign-in.
        testCase "only the session's own refusal ends a sign-in flow" <| fun () ->
            Expect.isTrue (Yession.App.GitHubFlow.ended 400) "no flow in progress, expired, denied — start again"
            Expect.isFalse (Yession.App.GitHubFlow.ended 502) "a bad gateway is a bad moment, and the code is still good"
            Expect.isFalse (Yession.App.GitHubFlow.ended 0) "and a fetch that never answered is not an answer"

        testCase "scope choices map to targets" <| fun () ->
            Expect.equal (GitHubConnection.targetFor sessionA (UserOwner alice) "session") (Ok (githubTarget (SessionScope sessionA))) "this session"
            Expect.equal (GitHubConnection.targetFor sessionA (UserOwner alice) "mine") (Ok (githubTarget (UserScope alice))) "all my sessions (user)"
            Expect.isError (GitHubConnection.targetFor sessionA (UserOwner alice) "everyone") "unknown choice"

        testCase "operation targets: session first, then the actor's own scope, then the deployment's" <| fun () ->
            Expect.equal
                (GitHubConnection.turnTargets sessionA (CredentialFor.Person (Principal.User alice)))
                [ githubTarget (SessionScope sessionA); githubTarget (UserScope alice); githubTarget LocalScope ]
                "session shadows the actor, who shadows the deployment"
            Expect.equal
                (GitHubConnection.turnTargets sessionA CredentialFor.Deployment)
                [ githubTarget (SessionScope sessionA); githubTarget LocalScope ]
                "nobody has no own scope"

        testCase "a device-code grant decodes, defaulting the interval" <| fun () ->
            let full = """{"device_code":"dc-1","user_code":"ABCD-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":7}"""
            let decoded = Decode.fromString GitHubConnection.deviceCodeDecoder full |> expect
            Expect.equal decoded.DeviceCode "dc-1" "device code"
            Expect.equal decoded.UserCode "ABCD-1234" "user code"
            Expect.equal decoded.Interval 7 "explicit interval"
            let bare = """{"device_code":"dc-2","user_code":"EFGH-5678","verification_uri":"https://github.com/login/device"}"""
            Expect.equal (Decode.fromString GitHubConnection.deviceCodeDecoder bare |> expect).Interval 5 "default interval"
            Expect.isError (Decode.fromString GitHubConnection.deviceCodeDecoder """{"user_code":"X"}""") "missing device code refused"

        testCase "poll outcomes fold from the body, never the status code" <| fun () ->
            // A grant with no stated lifetimes — an App with token expiration disabled —
            // is still a grant. It simply never comes due.
            Expect.equal
                (GitHubConnection.pollOutcome 5 """{"access_token":"gho_t","token_type":"bearer"}""")
                (GitHubConnection.PollGranted
                    { AccessToken = "gho_t"; RefreshToken = None; ExpiresIn = None; RefreshTokenExpiresIn = None })
                "granted"
            // And one WITH them keeps every part, because those are what decide whether it
            // can ever rotate: dropping them is what made this credential refresh-dead.
            Expect.equal
                (GitHubConnection.pollOutcome
                    5
                    """{"access_token":"gho_t","expires_in":28800,"refresh_token":"ghr_r","refresh_token_expires_in":15897600}""")
                (GitHubConnection.PollGranted
                    { AccessToken = "gho_t"
                      RefreshToken = Some "ghr_r"
                      ExpiresIn = Some 28800
                      RefreshTokenExpiresIn = Some 15897600 })
                "an expiring grant keeps its refresh token and both lifetimes"
            Expect.equal (GitHubConnection.pollOutcome 5 """{"error":"authorization_pending"}""") (GitHubConnection.PollPending 5) "pending keeps the pace"
            Expect.equal (GitHubConnection.pollOutcome 5 """{"error":"slow_down"}""") (GitHubConnection.PollPending 10) "slow_down widens by the spec's 5s"
            Expect.equal
                (GitHubConnection.pollOutcome 5 """{"error":"expired_token"}""")
                (GitHubConnection.PollFailed "the device code expired. Start the sign-in again.")
                "expiry is terminal"
            Expect.equal
                (GitHubConnection.pollOutcome 5 """{"error":"access_denied"}""")
                (GitHubConnection.PollFailed "the sign-in was denied on github.com")
                "denial is terminal"
            Expect.equal
                (GitHubConnection.pollOutcome 5 """{"error":"incorrect_device_code","error_description":"The device code is wrong"}""")
                (GitHubConnection.PollFailed "The device code is wrong")
                "unknown errors surface their description"
            match GitHubConnection.pollOutcome 5 "not json" with
            | GitHubConnection.PollFailed _ -> ()
            | other -> failwithf "garbage should fail the poll, got %A" other
    ]

/// The broker's token leg unguarded: these suites are about what the broker DOES with an
/// answer, and a policy in front of it would make a case that pins one refused request
/// assert three. The retrying itself is pinned by the case that asks for it.
let private noGrantRetries : Broker.GrantLeg = Broker.asking

/// The status view of a session for which no offline grant reads as anything: what the broker
/// cases ask when the offline grant is not what they are about.
let private offlineOff (_: ConnectionId) (_: OfflineGrant option) : OfflineChoice = OfflineChoice.Off

/// The shipped leg on a test clock: the real schedule spent in zero real time, under a
/// deadline that never comes due — the two clocks are separate for exactly this reason.
let private grantRetries : Broker.GrantLeg =
    Broker.resilient
        (fun _ -> Async.FromContinuations (fun _ -> ()))
        (Broker.grantPolicy (fun _ -> async { return () }) (fun () -> 0.0))

// --- [Ports]: the broker service against a fake token endpoint ------------------------------

/// A POST on a control route, under the shared secret that gates them.
let private postControl (url: string) (secret: string) (body: string) : Async<TestHttp.Reply> =
    TestHttp.post [ "x-yession-control", secret ] "application/json" body url

/// A scripted token endpoint: answers every POST with the current `response` (400 when
/// it is not JSON-shaped) and records the raw bodies it saw, each with the content type
/// it arrived under — a real provider accepts only one, so the pairing is the contract.
type private TokenEndpoint =
    { Url : string
      SetResponse : string -> unit
      /// Make the next `n` requests answer 503, then behave.
      FailNext : int -> unit
      Requests : ResizeArray<string>
      ContentTypes : ResizeArray<string option> }

let private startTokenEndpoint () : Async<TokenEndpoint> =
    async {
        let mutable response = """{"access_token":"at-1","refresh_token":"rt-1","expires_in":3600}"""
        // How many of the next requests answer 503 before the endpoint behaves. A provider
        // having a bad moment is a status, not a special kind of endpoint.
        let mutable failing = 0
        let requests = ResizeArray<string> ()
        let contentTypes = ResizeArray<string option> ()
        let handler (req: IncomingMessage) (res: ServerResponse) =
            Interop.readBody req (fun acc ->
                requests.Add acc
                contentTypes.Add (Interop.headerOf req "content-type")
                if failing > 0 then
                    failing <- failing - 1
                    res.writeHead (503, [ ResponseHeader.ContentType "text/plain" ])
                    res.``end`` "the provider is having a moment"
                else
                    let status = if response.StartsWith "{" then 200 else 400
                    res.writeHead (status, [ ResponseHeader.ContentType "application/json" ])
                    res.``end`` response) |> ignore
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return
            { Url = sprintf "http://127.0.0.1:%d/token" (serverPort listening)
              SetResponse = (fun r -> response <- r)
              FailNext = (fun n -> failing <- n)
              Requests = requests
              ContentTypes = contentTypes }
    }

/// A stand-in for GitHub's `/user`, which answers whatever status the case sets. The only
/// thing `refusedAt` reads is the status, so that is the whole endpoint.
type private StatusEndpoint =
    { Url : string
      SetStatus : int -> unit }

let private startStatusEndpoint () : Async<StatusEndpoint> =
    async {
        let mutable status = 200
        let handler (_: IncomingMessage) (res: ServerResponse) =
            res.writeHead (status, [ ResponseHeader.ContentType "application/json" ])
            res.``end`` "{}"
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return
            { Url = sprintf "http://127.0.0.1:%d/user" (serverPort listening)
              SetStatus = fun s -> status <- s }
    }

/// A stand-in for GitHub's `/user` with a body: one fixed account, its email hidden the way
/// most are, recording how it was asked. Separate from the status-only one above because
/// that one exists to say nothing but a status.
type private ProfileEndpoint =
    { Url : string
      SetStatus : int -> unit
      Authorizations : ResizeArray<string option> }

let private startProfileEndpoint () : Async<ProfileEndpoint> =
    async {
        let mutable status = 200
        let authorizations = ResizeArray<string option> ()
        let handler (req: IncomingMessage) (res: ServerResponse) =
            authorizations.Add (Interop.headerOf req "authorization")
            res.writeHead (status, [ ResponseHeader.ContentType "application/json" ])
            res.``end`` """{"login":"octocat","id":583231,"name":"The Octocat","email":null}"""
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return
            { Url = sprintf "http://127.0.0.1:%d/user" (serverPort listening)
              SetStatus = fun s -> status <- s
              Authorizations = authorizations }
    }

let private openEphemeral () =
    async {
        let! opened = SecretStore.openStore None (KeyStore.random ())
        return expect (opened |> Result.mapError SecretStore.OpenError.describe)
    }

/// RFC 7636's S256 of a verifier, computed here independently of the broker's own.
let private s256Of (verifier: string) : Async<string> =
    (webcrypto ()).subtle.digest ("SHA-256", Node.Api.buffer.Buffer.from (verifier, Node.Buffer.BufferEncoding.Ascii))
    |> Promise.map (fun digest -> (bufferOverArrayBuffer digest).toString base64url)
    |> Interop.awaitPromise

let private brokerTests =
    testList "broker service" [
        testCaseAsync "begin → callback exchanges the code, stores the grant, and resolve returns it" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://manager.local/connections/callback") store.Connections ignore noGrantRetries Broker.unbound
                let request = { beginRequest with TokenUrl = endpoint.Url }
                let! began = broker.Begin request
                let began = expect began
                Expect.isTrue (began.AuthorizeUrl.Contains "code_challenge=") "PKCE rode the authorize URL"
                Expect.isTrue (began.AuthorizeUrl.Contains began.State) "state rode the authorize URL"
                let! completed = broker.CompleteCallback began.State "the-code"
                Expect.equal (expect completed) request.Target "completion names the pended target"
                Expect.isTrue ((endpoint.Requests.[0]).Contains "grant_type=authorization_code") "standard grant"
                Expect.isTrue ((endpoint.Requests.[0]).Contains "code=the-code") "the code"
                Expect.equal (store.Connections.List (UserScope alice) |> List.length) 1 "one stored entry under the target"
                let! resolved = broker.Resolve request.Target
                Expect.equal (expect resolved) (OAuthConnection, "at-1") "resolves the access token"
                let! replayed = broker.CompleteCallback began.State "another-code"
                Expect.isError replayed "single-use state"
            }

        testCaseAsync "the code is exchanged with the verifier whose challenge the authorize url carried" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let! began = broker.Begin { beginRequest with TokenUrl = endpoint.Url }
                let began = expect began
                let! completed = broker.CompleteCallback began.State "the-code"
                expect (completed |> Result.map ignore)
                let challenge = Map.tryFind "code_challenge" (queryOf began.AuthorizeUrl)
                let! derived = s256Of (Form.parse endpoint.Requests.[0]).["code_verifier"]
                Expect.equal challenge (Some derived) "RFC 7636 §4.6: S256(verifier) is the challenge"
            }

        testCaseAsync "a begin with no client id registers one, and begins as it" <|
            async {
                let! registration = startTokenEndpoint ()
                registration.SetResponse """{"client_id":"dyn-1"}"""
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let! began = broker.Begin { beginRequest with ClientId = ""; Registration = Some registration.Url }
                Expect.equal (Map.tryFind "client_id" (queryOf (expect began).AuthorizeUrl)) (Some "dyn-1") "the registered client"
            }

        testCaseAsync "a registration asks for the broker's own redirect, as a client with no secret" <|
            async {
                let! registration = startTokenEndpoint ()
                registration.SetResponse """{"client_id":"dyn-1"}"""
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://manager.local/connections/callback") store.Connections ignore noGrantRetries Broker.unbound
                let! _ = broker.Begin { beginRequest with ClientId = ""; Registration = Some registration.Url }
                let asked =
                    Decode.fromString
                        (Decode.object (fun get ->
                            get.Required.Field "redirect_uris" (Decode.list Decode.string),
                            get.Required.Field "token_endpoint_auth_method" Decode.string))
                        registration.Requests.[0]
                Expect.equal asked (Ok ([ "http://manager.local/connections/callback" ], "none")) "RFC 7591, a public client"
            }

        testCaseAsync "a begin with no client id and nowhere to register one is refused" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let! began = broker.Begin { beginRequest with ClientId = ""; Registration = None }
                Expect.isError began "no client to begin as"
            }

        testCaseAsync "a flow's resource is stored with the grant it got, for every refresh after" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let request = { beginRequest with TokenUrl = endpoint.Url; Resource = Some "https://mcp.example/mcp" }
                let! began = broker.Begin request
                let! _ = broker.CompleteCallback (expect began).State "the-code"
                let! raw = store.Connections.Resolve request.Target
                let resource =
                    match raw with
                    | Ok (Some value) ->
                        match BrokeredCredentialCodec.fromString value with
                        | Ok (BrokeredOAuth grant) -> grant.Resource
                        | _ -> None
                    | _ -> None
                Expect.equal resource (Some "https://mcp.example/mcp") "the grant knows its audience"
            }

        // A person who moves or removes their server while its consent screen is open did not
        // ask for a token for the address it had. The code is not spent, and nothing is kept.
        testCaseAsync "a sign-in is kept only while its target is bound as it was when it began" <|
            async {
                let! store = openEphemeral ()
                let bound : Result<string option, string> ref = ref (Ok (Some "https://mcp.example/mcp"))
                let posted = ref 0
                let leg : Broker.GrantLeg =
                    fun _ ->
                        async {
                            posted.Value <- posted.Value + 1
                            return Error { Message = "not under test"; Final = true; Outcome = Resilience.Http.Unreached }
                        }
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore leg (fun _ -> bound.Value)
                let! moved = broker.Begin beginRequest
                bound.Value <- Ok (Some "https://elsewhere.example/mcp")
                let! afterMove = broker.CompleteCallback (expect moved).State "the-code"
                Expect.isError afterMove "the address moved"
                bound.Value <- Ok (Some "https://mcp.example/mcp")
                let! gone = broker.Begin beginRequest
                bound.Value <- Error "linear is not a declared server here"
                let! afterGone = broker.CompleteCallback (expect gone).State "the-code"
                Expect.isError afterGone "the server went"
                Expect.equal posted.Value 0 "no code was spent"
                let! refused = broker.Begin beginRequest
                Expect.isError refused "and nothing is begun for a target that may not be signed in to"
            }

        testCaseAsync "a json-dialect provider gets JSON on both the exchange and the refresh" <|
            async {
                // End to end through the broker: the dialect the session declared at begin
                // decides the content type on the wire, survives into the stored grant, and
                // still decides it when that grant renews.
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let request = { beginRequest with TokenUrl = endpoint.Url; TokenDialect = JsonEncoded }
                let! began = broker.Begin request
                let began = expect began
                let! completed = broker.Complete request.Target (sprintf "the-code#%s" began.State)
                expect completed
                Expect.equal endpoint.ContentTypes.[0] (Some "application/json") "the exchange went out as JSON"
                Expect.isTrue ((endpoint.Requests.[0]).Contains "\"grant_type\":\"authorization_code\"") "a JSON grant"
                Expect.isTrue ((endpoint.Requests.[0]).Contains (sprintf "\"state\":\"%s\"" began.State)) "state replayed in the body"

                // Age the stored grant into the refresh margin and resolve: the renewal must
                // speak the same dialect, or a working sign-in dies at its first expiry.
                let stored =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-stale"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = JsonEncoded
                          Resource = None
                          People = None }
                let! seeded = store.Connections.Set request.Target (BrokeredCredentialCodec.toString stored)
                expect (seeded |> Result.map ignore)
                let! resolved = broker.Resolve request.Target
                Expect.equal (expect resolved) (OAuthConnection, "at-1") "refreshed"
                Expect.equal endpoint.ContentTypes.[1] (Some "application/json") "the refresh went out as JSON too"
            }

        // A person's server named the token endpoint, so the broker judges it itself, by the
        // operator's hosts the session began with, and dials only what it judged. The name
        // here never resolves anywhere but the case's own resolver, so an exchange that
        // arrives at all arrived by the pinned address, and the count says each post asked
        // once and the dial did not ask again.
        testCaseAsync "a person-named token endpoint is dialled only at the addresses judged, on the exchange and every refresh" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let named = endpoint.Url.Replace ("127.0.0.1", "token.yession.invalid")
                let mutable lookups = []
                let route : Broker.GrantRoute =
                    fun policy url ->
                        McpDial.routeFor policy (fun _ -> false) (fun name -> async { lookups <- name :: lookups; return Ok [ "127.0.0.1" ] }) url
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore (Broker.askingBy route) Broker.unbound
                let people : McpPeoplePolicy = { Hosts = [ "token.yession.invalid" ] }
                let request = { beginRequest with TokenUrl = named; People = Some people }
                let! began = broker.Begin request
                let began = expect began
                let! completed = broker.Complete request.Target (sprintf "the-code#%s" began.State)
                expect completed
                Expect.equal endpoint.Requests.Count 1 "the exchange arrived, at the address judged"
                Expect.equal lookups [ "token.yession.invalid" ] "asked once, by the check, and not again by the dial"

                let! stored = store.Connections.Resolve request.Target
                match stored |> Result.map (Option.map BrokeredCredentialCodec.fromString) with
                | Ok (Some (Ok (BrokeredOAuth grant))) ->
                    Expect.equal grant.People (Some people) "the grant keeps what it is judged by"
                    let aged = BrokeredOAuth { grant with ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0) }
                    let! seeded = store.Connections.Set request.Target (BrokeredCredentialCodec.toString aged)
                    expect (seeded |> Result.map ignore)
                | other -> failwithf "the exchange should have stored a grant, got %A" other
                let! resolved = broker.Resolve request.Target
                Expect.equal (expect resolved) (OAuthConnection, "at-1") "refreshed"
                Expect.equal endpoint.Requests.Count 2 "the refresh arrived the same way"
                Expect.equal lookups.Length 2 "and was judged afresh, months later being the point"
            }

        testCaseAsync "a person-named token endpoint that now answers inward is not posted to, and the refresh says why" <|
            async {
                let route : Broker.GrantRoute =
                    fun policy url -> McpDial.routeFor policy (fun _ -> false) (fun _ -> async { return Ok [ "10.0.0.5" ] }) url
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore (Broker.askingBy route) Broker.unbound
                let t = target (UserScope alice)
                let stale =
                    BrokeredOAuth
                        { grant with
                            ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                            TokenUrl = "https://token.example/token"
                            People = Some McpPeoplePolicy.none }
                let! seeded = store.Connections.Set t (BrokeredCredentialCodec.toString stale)
                expect (seeded |> Result.map ignore)
                let! resolved = broker.Resolve t
                match resolved with
                | Error reason -> Expect.stringContains reason "not dialled" "refused before anything was sent, and says so"
                | Ok _ -> failwith "a token endpoint that resolves inward must not be posted to"
            }

        testCaseAsync "a person's authorization server is registered with at the addresses judged" <|
            async {
                let! endpoint = startTokenEndpoint ()
                endpoint.SetResponse """{"client_id":"registered-1"}"""
                let named = endpoint.Url.Replace ("127.0.0.1", "auth.yession.invalid")
                let mutable lookups = 0
                let route : Broker.GrantRoute =
                    fun policy url ->
                        McpDial.routeFor policy (fun _ -> false) (fun _ -> async { lookups <- lookups + 1; return Ok [ "127.0.0.1" ] }) url
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore (Broker.askingBy route) Broker.unbound
                let request =
                    { beginRequest with
                        ClientId = ""
                        Registration = Some named
                        People = Some { Hosts = [ "auth.yession.invalid" ] } }
                let! began = broker.Begin request
                Expect.stringContains (expect began).AuthorizeUrl "client_id=registered-1" "registered there, and begun as that client"
                Expect.equal lookups 1 "judged once, dialled at what was judged"
            }

        testCaseAsync "an endpoint the session named itself is posted to as written, and nothing is looked up" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let route : Broker.GrantRoute = fun _ url -> async { return failwithf "%s was judged as a person's" url }
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore (Broker.askingBy route) Broker.unbound
                let request = { beginRequest with TokenUrl = endpoint.Url }
                let! began = broker.Begin request
                let! completed = broker.Complete request.Target (sprintf "the-code#%s" (expect began).State)
                expect completed
                Expect.equal endpoint.Requests.Count 1 "Claude's and GitHub's endpoints keep their old way"
            }

        testCaseAsync "a session-supplied redirect URI rides the authorize URL and the exchange (the provider-hosted code page path)" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://manager.local/connections/callback") store.Connections ignore noGrantRetries Broker.unbound
                let request =
                    { beginRequest with
                        TokenUrl = endpoint.Url
                        RedirectUri = Some "https://provider.example/oauth/code/callback" }
                let! began = broker.Begin request
                let began = expect began
                Expect.isTrue
                    (began.AuthorizeUrl.Contains "redirect_uri=https%3A%2F%2Fprovider.example%2Foauth%2Fcode%2Fcallback")
                    "the provider's code page, not the Manager callback"
                let! completed = broker.Complete request.Target (sprintf "the-code#%s" began.State)
                expect completed
                Expect.isTrue
                    ((endpoint.Requests.[0]).Contains "redirect_uri=https%3A%2F%2Fprovider.example%2Foauth%2Fcode%2Fcallback")
                    "the exchange repeats the flow's redirect_uri exactly"
            }

        testCaseAsync "unknown state, provider refusal, and malformed responses are legible errors" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let! unknown = broker.CompleteCallback "never-began" "c"
                Expect.isError unknown "unknown state"
                let request = { beginRequest with TokenUrl = endpoint.Url }
                endpoint.SetResponse "refused"
                let! began = broker.Begin request
                let! refused = broker.CompleteCallback (expect began).State "c"
                Expect.isError refused "provider refusal surfaces"
                endpoint.SetResponse """{"nope":true}"""
                let! began2 = broker.Begin request
                let! malformed = broker.CompleteCallback (expect began2).State "c"
                Expect.isError malformed "malformed token response surfaces"
            }

        testCaseAsync "paste completion requires the matching pended target" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let request = { beginRequest with TokenUrl = endpoint.Url }
                let! began = broker.Begin request
                let! wrongTarget = broker.Complete (target (SessionScope sessionA)) (sprintf "code#%s" (expect began).State)
                Expect.isError wrongTarget "a different sign-in's code is refused (and the state burned)"
                let! began2 = broker.Begin request
                let! completed = broker.Complete request.Target (sprintf "the-code#%s" (expect began2).State)
                expect completed
                let! resolved = broker.Resolve request.Target
                Expect.equal (expect resolved) (OAuthConnection, "at-1") "stored"
                let! noState = broker.Complete request.Target "just-a-code"
                Expect.isError noState "code without a state is refused"
            }

        testCaseAsync "static put stores verbatim and never refreshes" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope bob)
                let! put = broker.Put t "sk-ant-oat01-tok"
                expect put
                let! resolved = broker.Resolve t
                Expect.equal (expect resolved) (StaticConnection, "sk-ant-oat01-tok") "verbatim"
                let! blank = broker.Put t "   "
                Expect.isError blank "blank refused"
            }

        testCaseAsync "a due grant refreshes through its own token url and the envelope updates" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                // Seed a grant already inside the refresh margin, pointing at the fake.
                let stale =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-stale"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString stale)
                endpoint.SetResponse """{"access_token":"at-fresh","expires_in":3600}"""
                let! resolved = broker.Resolve t
                Expect.equal (expect resolved) (OAuthConnection, "at-fresh") "the refreshed token"
                Expect.isTrue ((endpoint.Requests.[0]).Contains "grant_type=refresh_token") "standard refresh grant"
                Expect.isTrue ((endpoint.Requests.[0]).Contains "refresh_token=rt-stale") "the stored refresh token"
                // The stored envelope updated — and kept the old refresh token (none returned).
                let! raw = store.Connections.Resolve t
                let stored =
                    match expect raw with
                    | Some s -> s
                    | None -> failwith "the just-stored credential resolved to nothing"
                match BrokeredCredentialCodec.fromString stored with
                | Ok (BrokeredOAuth g) ->
                    Expect.equal g.AccessToken "at-fresh" "envelope updated"
                    Expect.equal g.RefreshToken (Some "rt-stale") "refresh token survives an omitting response"
                | other -> failwithf "unexpected envelope: %A" other
            }

        testCaseAsync "a refreshed grant keeps its offline grant" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let stale =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-stale"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString stale)
                let! _ = store.Offline.Set t (Some OfflineGrant.AllMySessions)
                endpoint.SetResponse """{"access_token":"at-fresh","expires_in":3600}"""
                let! resolved = broker.Resolve t
                expect resolved |> ignore
                Expect.equal
                    (store.Offline.All () |> List.tryPick (fun (id, grant) -> if id = t then Some grant else None))
                    (Some (Some OfflineGrant.AllMySessions))
                    "the grant outlives the refresh"
            }

        testCaseAsync "a failed refresh is an error and keeps the old entry" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let mutable observed : Broker.BrokerObservation list = []
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections (fun o -> observed <- o :: observed) noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let stale =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-stale"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString stale)
                endpoint.SetResponse "refused"
                let! resolved = broker.Resolve t
                Expect.isError resolved "refresh failure surfaces"
                let! raw = store.Connections.Resolve t
                Expect.isTrue (expect raw |> Option.isSome) "the old entry survives for a reconnect"
                Expect.isTrue (observed |> List.exists (function Broker.RefreshFailed _ -> true | _ -> false)) "observed"
                // Reported as a fault to retry, NOT as a credential to re-authorize: the
                // endpoint said nothing about the grant, only that it could not answer.
                Expect.isFalse
                    (observed |> List.exists (function Broker.Rejected _ -> true | _ -> false))
                    "a provider that could not answer has not refused anything"
                let! list = broker.StatusOf offlineOff [ t ]
                Expect.equal
                    (list |> List.tryPick (fun c -> Some c.Health))
                    (Some ConnectionUsable)
                    "so the panel does not send anyone to sign in over a bad minute"
            }

        // The other half of that distinction, and the one no clock can predict: a refresh
        // token revoked long before the expiry it stated — somebody removes the App at the
        // provider. RFC 6749 §5.2 gives it a standard name, which is the only reason the
        // broker can read it without learning whose service this is.
        testCaseAsync "a refresh outlives a provider having a bad moment" <|
            async {
                // A refresh runs where nobody is looking — inside a turn, inside a git verb —
                // and its failure reads as a broken credential. Before it was guarded, one
                // 503 between a session and its provider was a turn that could not run.
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore grantRetries Broker.unbound
                let t = target (UserScope alice)
                let due =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-1"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString due)
                endpoint.FailNext 2
                endpoint.SetResponse """{"access_token":"at-fresh","refresh_token":"rt-2","expires_in":3600}"""
                let! resolved = broker.Resolve t
                Expect.equal resolved (Ok (OAuthConnection, "at-fresh")) "the attempt that landed is the one that counted"
                Expect.equal endpoint.Requests.Count 3 "two refusals it waited out, then the ask that worked"
            }

        testCaseAsync "a provider that refuses the grant is not asked again" <|
            async {
                // The other side of the same policy: `invalid_grant` is a dead authorization,
                // so retrying it is three requests spent to be told the same thing, and three
                // delays before a person learns they have to sign in again.
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore grantRetries Broker.unbound
                let t = target (UserScope alice)
                let due =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-revoked"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString due)
                endpoint.SetResponse "error=invalid_grant"
                let! resolved = broker.Resolve t
                Expect.isError resolved "the refresh cannot succeed"
                Expect.equal endpoint.Requests.Count 1 "asked once, and believed"
            }

        testCaseAsync "a provider calling the grant invalid is a sign-in to redo, not a fault to retry" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let mutable observed : Broker.BrokerObservation list = []
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections (fun o -> observed <- o :: observed) noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let due =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-revoked"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString due)
                endpoint.SetResponse "error=invalid_grant"
                let! resolved = broker.Resolve t
                Expect.isError resolved "the refresh cannot succeed"
                Expect.isTrue
                    (observed |> List.exists (function Broker.Rejected _ -> true | _ -> false))
                    "the grant is finished, and that is a different report from a failed refresh"
                let! list = broker.StatusOf offlineOff [ t ]
                match list |> List.tryPick (fun c -> Some c.Health) with
                | Some (SignInRequired _) -> ()
                | other -> failwithf "a revoked grant must read as needing a sign-in, not %A" other
            }

        testCaseAsync "a grant handed over by a session is refreshable, unlike a pasted one" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let! stored =
                    broker.PutGrant
                        { Target = t
                          AccessToken = "ghu_1"
                          RefreshToken = Some "ghr_1"
                          ExpiresIn = Some 28800
                          RefreshTokenExpiresIn = Some 15897600
                          TokenUrl = "https://github.example/token"
                          ClientId = "Iv1.test"
                          TokenDialect = FormEncoded }
                Expect.isOk stored "stored"
                let! raw = store.Connections.Resolve t
                let envelope =
                    match expect raw with
                    | Some s -> s
                    | None -> failwith "the just-stored credential resolved to nothing"
                match BrokeredCredentialCodec.fromString envelope with
                | Ok (BrokeredOAuth g) ->
                    Expect.equal g.AccessToken "ghu_1" "the token"
                    Expect.equal g.RefreshToken (Some "ghr_1") "and what a refresh needs"
                    // Lifetimes arrive as seconds and are stored as instants, because the
                    // clock a later refresh decides on is the Manager's.
                    Expect.isTrue g.ExpiresAt.IsSome "the access token has an expiry"
                    Expect.isTrue g.RefreshExpiresAt.IsSome "and so does the refresh token"
                    Expect.equal g.TokenUrl "https://github.example/token" "the endpoint to refresh at"
                | other -> failwithf "a handed-over grant must be stored as one: %A" other
                let! blank = broker.PutGrant { Target = t; AccessToken = " "; RefreshToken = None; ExpiresIn = None; RefreshTokenExpiresIn = None; TokenUrl = "u"; ClientId = "c"; TokenDialect = FormEncoded }
                Expect.isError blank "blank refused, as for a paste"
            }

        testCaseAsync "an expired refresh token says to sign in again rather than retrying" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                // Due for refresh, and holding a refresh token that has itself lapsed.
                let finished =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-spent"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds -1.0)
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString finished)
                let! resolved = broker.Resolve t
                match resolved with
                | Error reason -> Expect.stringContains reason ". Sign in again." "the refusal says what to DO"
                | Ok _ -> failwith "a lapsed refresh token cannot resolve"
                Expect.equal endpoint.Requests.Count 0 "and nothing was asked of the provider"
            }

        // The case the old ordering could not see. `refreshExpired` used to be reached only
        // inside the `needsRefresh` branch, so whether a finished grant was caught depended
        // on the OTHER clock: an access token comfortably in date meant the resolve handed
        // one out and the refusal arrived later from the provider, as a 401 nobody could
        // read. Same dead grant, same refusal, whatever the access token says.
        testCaseAsync "a lapsed refresh token is caught even while the access token is in date" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let finished =
                    BrokeredOAuth
                        { AccessToken = "at-live"
                          RefreshToken = Some "rt-spent"
                          // An hour out — far outside the 5-minute margin, so nothing here
                          // is due and the old code took the "hand it over" path.
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 3600.0)
                          RefreshExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds -1.0)
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString finished)
                match! broker.Resolve t with
                | Error reason -> Expect.stringContains reason ". Sign in again." "the refusal says what to DO"
                | Ok _ -> failwith "a grant that cannot rotate cannot resolve, however fresh its access token"
                Expect.equal endpoint.Requests.Count 0 "and nothing was asked of the provider"
            }

        // The half no clock can reach. A static token states no lifetime at all, so
        // `beyondRefresh` says nothing about it for ever — the provider refusing it is the
        // only event that will ever prove it dead.
        testCaseAsync "a provider's refusal is what makes a static token read as finished" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let! _ = broker.Put t "ghu_expired"
                let healthOf () =
                    async {
                        let! list = broker.StatusOf offlineOff [ t ]
                        return list |> List.tryPick (fun c -> Some c.Health)
                    }
                let! before = healthOf ()
                Expect.equal before (Some ConnectionUsable) "nothing here can tell yet"
                let! recorded = broker.Reject t "github refused this credential"
                Expect.equal recorded (Ok true) "the report is news"
                let! after = healthOf ()
                Expect.equal after (Some (SignInRequired "github refused this credential")) "and now it is known"
            }

        testCaseAsync "the same refusal reported twice is news once" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let! _ = broker.Put t "ghu_expired"
                let! first = broker.Reject t "github refused this credential"
                let! again = broker.Reject t "github refused this credential"
                Expect.equal first (Ok true) "the first time"
                // A verb that retries reports the same refusal each attempt; three faults in
                // the audit and three frames on the wire would all be the one fact.
                Expect.equal again (Ok false) "the second time is the same fault, not a new one"
            }

        testCaseAsync "a refusal cannot outlive the credential it describes" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                // Nothing connected: there is nothing for a provider to have refused.
                let! orphan = broker.Reject t "github refused this credential"
                Expect.equal orphan (Ok false) "a refusal needs a credential to be about"

                let! _ = broker.Put t "ghu_expired"
                let! _ = broker.Reject t "github refused this credential"
                // Signing in again is the remedy the panel offers, so it had better work:
                // a mark surviving the write would send someone straight back to it.
                let! _ = broker.Put t "ghp_fresh"
                let! list = broker.StatusOf offlineOff [ t ]
                Expect.equal
                    (list |> List.tryPick (fun c -> Some c.Health))
                    (Some ConnectionUsable)
                    "a new credential is not the one that was refused"
            }

        testCaseAsync "a status reports the same dead end a resolve refuses by" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let dead = target (UserScope alice)
                let live = target (SessionScope sessionA)
                let! _ =
                    store.Connections.Set
                        dead
                        (BrokeredCredentialCodec.toString (
                            BrokeredOAuth
                                { AccessToken = "at"
                                  RefreshToken = Some "rt"
                                  ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 3600.0)
                                  RefreshExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds -1.0)
                                  TokenUrl = "http://t"
                                  ClientId = "cid"
                                  Dialect = FormEncoded
                                  Resource = None
                                  People = None }))
                let! _ = store.Connections.Set live (BrokeredCredentialCodec.toString (BrokeredStatic "ghp_ok"))
                let! list = broker.StatusOf offlineOff [ dead; live ]
                let healthOf id =
                    list |> List.tryFind (fun c -> c.Id = id) |> Option.map (fun c -> c.Health)
                Expect.equal
                    (healthOf dead)
                    (Some (SignInRequired "the refresh token has expired"))
                    "the panel learns what the turn would have"
                Expect.equal (healthOf live) (Some ConnectionUsable) "and a working credential still reads as one"
            }

        testCaseAsync "concurrent resolves of one due grant refresh it once" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let stale =
                    BrokeredOAuth
                        { AccessToken = "at-stale"
                          RefreshToken = Some "rt-stale"
                          ExpiresAt = Some (DateTimeOffset.UtcNow.AddSeconds 60.0)
                          RefreshExpiresAt = None
                          TokenUrl = endpoint.Url
                          ClientId = "cid"
                          Dialect = FormEncoded
                          Resource = None
                          People = None }
                let! _ = store.Connections.Set t (BrokeredCredentialCodec.toString stale)
                endpoint.SetResponse """{"access_token":"at-fresh","refresh_token":"rt-fresh","expires_in":3600}"""
                // A provider that rotates spends the refresh token it answers for. Two
                // resolves that each redeemed `rt-stale` would leave one of them holding a
                // grant minted from a token the other already spent — and a session resolves
                // per turn AND per network verb, so two at once is ordinary.
                let! both = [ broker.Resolve t; broker.Resolve t ] |> Async.Parallel
                for outcome in both do
                    Expect.equal (expect outcome) (OAuthConnection, "at-fresh") "both callers get the fresh token"
                Expect.equal endpoint.Requests.Count 1 "and the provider was asked exactly once"
            }

        testCaseAsync "disconnect deletes and reports existence" <|
            async {
                let! store = openEphemeral ()
                let broker = Broker.create (fun () -> "http://m/cb") store.Connections ignore noGrantRetries Broker.unbound
                let t = target (UserScope alice)
                let! _ = broker.Put t "sk-ant-x"
                let! first = broker.Disconnect t
                Expect.isTrue (expect first) "existed"
                let! second = broker.Disconnect t
                Expect.isFalse (expect second) "second reports absence"
                let! resolved = broker.Resolve t
                Expect.isError resolved "nothing to resolve"
            }
    ]

// --- [Ports]: the control routes + status stream --------------------------------------------

let private caller sessionId users local : Control.ControlCaller =
    { SessionId = sessionId; Users = users; Local = local; Members = users; Offline = Set.empty }

/// Watch a launch's status stream, and wait for the frame a case is about by predicate.
///
/// The wait is BOUNDED, for the reason `Harness.waitForTimeoutMs` writes down: a
/// frame that never arrives used to hang until the whole Node run's budget expired, which
/// kills every suite after it and reports `tests timed out` with no name on it. Here the
/// same fault is one named failing case that says which frame it wanted and how many it
/// saw instead — which is the difference between reading the answer and bisecting for it.
[<Yession.Tests.Support.Waits>]
let private watchingConnections (url: string) (secret: string) =
    let frames = ResizeArray<ConnectionStatusList> ()
    let waiter : (unit -> unit) option ref = ref None
    let cancel =
        ControlClient.subscribeConnections (ControlEndpoint.Address url) secret (fun list ->
            frames.Add list
            match waiter.Value with
            | Some check -> check ()
            | None -> ())
    let expectFrame (what: string) (predicate: ConnectionStatusList -> bool) =
        Async.FromContinuations (fun (cont, econt, _) ->
            let settled = ref false
            // Settled exactly once, by whichever comes first — a matching frame or the
            // deadline. Both paths clear the waiter, so a timed-out case cannot leave a
            // continuation behind for the next frame to fire.
            let finish (act: unit -> unit) =
                if not settled.Value then
                    settled.Value <- true
                    waiter.Value <- None
                    act ()
            let timer =
                JS.setTimeout
                    (fun () ->
                        finish (fun () ->
                            econt (
                                exn (
                                    sprintf
                                        "no status frame %s within %dms (%d frame(s) seen: %A)"
                                        what
                                        Harness.waitForTimeoutMs
                                        frames.Count
                                        (frames |> Seq.map (fun f -> f.Connections) |> List.ofSeq)))))
                    Harness.waitForTimeoutMs
            let check () =
                if frames |> Seq.exists predicate then
                    finish (fun () ->
                        JS.clearTimeout timer
                        cont ())
            waiter.Value <- Some check
            check ())
    frames, expectFrame, cancel

/// A bare control server with the SAME pre-authorized connection handlers the Manager
/// composes (ProcessManager.connectionsApiFor), plus the ProcessManager-style status
/// broadcast: any broker change recomputes every caller's snapshot and pushes it. Each
/// caller's offline set is computed per request from the store's grants, as `resolveCaller`
/// computes it, over the members the case gave it.
let private startConnectionsServer (callers: (string * Control.ControlCaller) list) =
    async {
        let! store = openEphemeral ()
        let table = Map.ofList callers
        let resolveCaller (secret: string) =
            Map.tryFind secret table
            |> Option.map (fun (c: Control.ControlCaller) ->
                { c with Offline = ProcessManager.offlineGrantedTo store.Offline c.SessionId c.Members })
        let hub : NotificationHub.NotificationHub<ConnectionStatusList> = NotificationHub.create ()
        let apiRef : Control.ConnectionsApi option ref = ref None
        let broadcast () =
            match apiRef.Value with
            | Some api ->
                table
                |> Map.iter (fun secret _ ->
                    resolveCaller secret
                    |> Option.iter (fun c ->
                        Async.StartImmediate (
                            async {
                                let! snapshot = api.Status c
                                hub.NotifySecret secret snapshot
                            })))
            | None -> ()
        let broker =
            Broker.create
                (fun () -> "http://manager.local/connections/callback")
                store.Connections
                (fun o -> if Broker.changesReadableStatus o then broadcast ())
                noGrantRetries
                (fun target -> McpConnection.boundUrl (store.McpServers.List target.Scope) target)
        let api = ProcessManager.connectionsApiFor (fun _ -> ()) store.Connections store.Offline store.McpServers broadcast broker
        apiRef.Value <- Some api
        let dummyRegister (_: string) (_: SessionId) (_: string) : Yession.Oidc.RegisterClientResponse =
            { ClientId = "unused"; ClientSecret = "unused"; Issuer = "unused" }
        let handler (req: IncomingMessage) (res: ServerResponse) =
            if not (Control.tryHandle
                        resolveCaller
                        (fun _ _ -> async { return Ok () })
                        (fun _ _ -> async { return Ok () })
                        (fun _ _ -> async { return Ok () })
                        (fun _ _ -> async { return Ok () })
                        (fun _ _ -> Subscription.none)
                        dummyRegister
                        (fun _ _ -> async { return Error "unused" })
                        None
                        (Some api)
                        None
                        hub.Register
                        (fun _ _ -> Ok "")
                        (fun _ _ -> false)
                        ignore
                        req res) then
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "not found"
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return sprintf "http://127.0.0.1:%d" (serverPort listening)
    }

/// Session A's first launch, where alice signed in, and its relaunch, where nobody has yet:
/// the Manager keeps alice as a member of the session across the two.
let private launchAndRelaunch =
    [ "secret-a", caller sessionA (Set.singleton alice) false
      "secret-a2",
      ({ SessionId = sessionA; Users = Set.empty; Local = false; Members = Set.singleton alice; Offline = Set.empty }
       : Control.ControlCaller) ]

/// Alice's credential, connected from the first launch and granted offline from it as `choice`.
let private grantedFromFirstLaunch (choice: OfflineChoice) =
    async {
        let! url = startConnectionsServer launchAndRelaunch
        let first = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
        let! put = first.Put (target (UserScope alice)) "sk-ant-oat01-x"
        expect put
        let! granted = first.SetOffline (target (UserScope alice)) choice
        expect granted
        return url
    }

/// Whether a frame declares this server, and whether its credential is a row of the frame.
let private declares (server: McpConnection) (frame: ConnectionStatusList) = List.contains server frame.McpServers
let private credentialRow (server: McpConnection) (frame: ConnectionStatusList) =
    frame.Connections |> List.exists (fun c -> c.Id = McpConnection.id server)

let private mcpServerRouteTests =
    testList "declared mcp servers on the control routes" [
        testCaseAsync "a declared server is on its owner's status leg with no credential and no turn" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let _, expectFrame, cancel = watchingConnections url "secret-a"
                let client = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let server = linearServer (UserScope alice) "https://mcp.example.dev/mcp"
                let! put = client.PutMcpServer server
                expect put
                do! expectFrame "declaring linear" (fun frame -> declares server frame && not (credentialRow server frame))
                cancel.Stop ()
            }

        testCaseAsync "nobody else's launch sees a person's server, or may declare one for them" <|
            async {
                let! url =
                    startConnectionsServer
                        [ "secret-a", caller sessionA (Set.singleton alice) false
                          "secret-b", caller sessionB (Set.singleton bob) false ]
                let alices = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let bobs = ControlClient.connections (ControlEndpoint.Address url) "secret-b"
                let server = linearServer (UserScope alice) "https://mcp.example.dev/mcp"
                let! refused = bobs.PutMcpServer { server with Endpoint = { server.Endpoint with Url = "https://bob.example/mcp" } }
                Expect.isError refused "bob cannot declare in alice's scope"
                let! put = alices.PutMcpServer server
                expect put
                let framesB, expectB, cancelB = watchingConnections url "secret-b"
                do! expectB "bob's first frame" (fun _ -> true)
                Expect.isFalse (framesB |> Seq.exists (declares server)) "alice's server is not in bob's frame"
                cancelB.Stop ()
            }

        testCaseAsync "a server for everyone in a session is on the frame of a launch nobody signed in to" <|
            async {
                let! url = startConnectionsServer launchAndRelaunch
                let first = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let server = linearServer (SessionScope sessionA) "https://mcp.example.dev/mcp"
                let! put = first.PutMcpServer server
                expect put
                let _, expectFrame, cancel = watchingConnections url "secret-a2"
                do! expectFrame "the session's server" (declares server)
                cancel.Stop ()
            }

        testCaseAsync "disconnecting a server removes its declaration and its credential together" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let _, expectFrame, cancel = watchingConnections url "secret-a"
                let client = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let server = linearServer (UserScope alice) "https://mcp.example.dev/mcp"
                let! put = client.PutMcpServer server
                expect put
                let! key = client.Put (McpConnection.id server) "lin_api_x"
                expect key
                do! expectFrame "linear with its key" (fun frame -> declares server frame && credentialRow server frame)
                let! disconnected = client.Disconnect (McpConnection.id server)
                Expect.isTrue (expect disconnected) "disconnected"
                do! expectFrame "linear gone" (fun frame -> not (declares server frame) && not (credentialRow server frame))
                let! resolved = client.Resolve (McpConnection.id server)
                Expect.isError resolved "no credential left behind"
                cancel.Stop ()
            }

        testCaseAsync "an open server, with no credential, still disconnects" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let client = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let server = linearServer (UserScope alice) "https://mcp.example.dev/mcp"
                let! put = client.PutMcpServer server
                expect put
                let! disconnected = client.Disconnect (McpConnection.id server)
                Expect.isTrue (expect disconnected) "something was there to disconnect"
            }

        // A declaration is stored unencrypted, and goes to every launch reading its scope.
        testCaseAsync "an address with a user name or password in it is not stored" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let frames, expectFrame, cancel = watchingConnections url "secret-a"
                let client = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let server = linearServer (UserScope alice) "https://alice:s3cret@mcp.example.dev/mcp"
                let! put = client.PutMcpServer server
                Expect.isError put "refused"
                do! expectFrame "a frame" (fun _ -> true)
                Expect.isFalse (frames |> Seq.exists (declares server)) "and nowhere on the status leg"
                cancel.Stop ()
            }

        testCaseAsync "a sign-in to a server nobody declared is not begun" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let client = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let server = linearServer (UserScope alice) "https://mcp.example.dev/mcp"
                let! begun = client.Begin { beginRequest with Target = McpConnection.id server; Resource = Some server.Endpoint.Url }
                Expect.isError begun "declare it first"
            }

        testCaseAsync "moving a session's server drops the key someone else stored for it" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let _, expectFrame, cancel = watchingConnections url "secret-a"
                let client = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let server = linearServer (SessionScope sessionA) "https://mcp.example.dev/mcp"
                let! put = client.PutMcpServer server
                expect put
                let! key = client.Put (McpConnection.id server) "lin_api_x"
                expect key
                do! expectFrame "linear with its key" (credentialRow server)
                let moved = { server with Endpoint = { server.Endpoint with Url = "https://elsewhere.example/mcp" } }
                let! putMoved = client.PutMcpServer moved
                expect putMoved
                do! expectFrame "linear moved, signed out" (fun frame -> declares moved frame && not (credentialRow moved frame))
                cancel.Stop ()
            }
    ]

let private offlineRouteTests =
    testList "offline grant control route" [
        testCaseAsync "a person not signed in to the launch cannot grant their connection offline" <|
            async {
                let! url = startConnectionsServer launchAndRelaunch
                let first = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let! _ = first.Put (target (UserScope alice)) "sk-ant-oat01-x"
                let relaunch = ControlClient.connections (ControlEndpoint.Address url) "secret-a2"
                let! refused = relaunch.SetOffline (target (UserScope alice)) OfflineChoice.AllMySessions
                Expect.isError refused "only the signed-in owner decides"
            }

        testCaseAsync "a connection granted offline for this session resolves in its relaunch with nobody signed in" <|
            async {
                let! url = grantedFromFirstLaunch OfflineChoice.ThisSession
                let relaunch = ControlClient.connections (ControlEndpoint.Address url) "secret-a2"
                let! resolved = relaunch.Resolve (target (UserScope alice))
                Expect.equal (expect resolved) (StaticConnection, "sk-ant-oat01-x") "bound on the grant"
            }

        testCaseAsync "a connection granted offline for all my sessions resolves in a relaunch of one of them" <|
            async {
                let! url = grantedFromFirstLaunch OfflineChoice.AllMySessions
                let relaunch = ControlClient.connections (ControlEndpoint.Address url) "secret-a2"
                let! resolved = relaunch.Resolve (target (UserScope alice))
                Expect.equal (expect resolved) (StaticConnection, "sk-ant-oat01-x") "bound on the grant"
            }

        testCaseAsync "a connection whose offline grant is switched off no longer resolves in the relaunch" <|
            async {
                let! url = grantedFromFirstLaunch OfflineChoice.ThisSession
                let first = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let! off = first.SetOffline (target (UserScope alice)) OfflineChoice.Off
                expect off
                let relaunch = ControlClient.connections (ControlEndpoint.Address url) "secret-a2"
                let! resolved = relaunch.Resolve (target (UserScope alice))
                Expect.isError resolved "withdrawn at once"
            }

        testCaseAsync "the relaunch's status frame lists a connection granted offline, read as this session" <|
            async {
                let! url = grantedFromFirstLaunch OfflineChoice.ThisSession
                let _, expectFrame, cancel = watchingConnections url "secret-a2"
                do!
                    expectFrame "naming alice's credential as granted here" (fun f ->
                        f.Connections
                        |> List.exists (fun s -> s.Id = target (UserScope alice) && s.Offline = OfflineChoice.ThisSession))
                cancel.Stop ()
            }

        testCaseAsync "a session's own connection cannot be granted offline" <|
            async {
                let! url = startConnectionsServer launchAndRelaunch
                let first = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let! _ = first.Put (target (SessionScope sessionA)) "sk-ant-api03-k"
                let! refused = first.SetOffline (target (SessionScope sessionA)) OfflineChoice.ThisSession
                Expect.isError refused "nobody to stand in for"
            }
    ]

let private openAwayRouteTests =
    let docs : McpConnection =
        { Scope = UserScope alice
          Server = McpServerName.create "docs" |> expect
          Endpoint = { Url = "https://docs.example.dev/mcp"; Header = McpAuthHeader.authorization }
          Auth = McpAuth.Open }
    // Alice declares her open server from the first launch and chooses `choice` for her open
    // servers there; the relaunch has nobody signed in.
    let declaredFromFirstLaunch (choice: OfflineChoice) =
        async {
            let! url = startConnectionsServer launchAndRelaunch
            let first = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
            let! put = first.PutMcpServer docs
            expect put
            let! chosen = first.SetMcpOpenAway alice choice
            expect chosen
            return url
        }

    testList "open servers' grant on the control routes" [
        testCaseAsync "a relaunch with nobody signed in is sent open servers granted for all their owner's sessions" <|
            async {
                let! url = declaredFromFirstLaunch OfflineChoice.AllMySessions
                let _, expectFrame, cancel = watchingConnections url "secret-a2"
                do! expectFrame "declaring alice's open server" (declares docs)
                cancel.Stop ()
            }

        testCaseAsync "a relaunch is not sent open servers whose owner switched the grant off" <|
            async {
                let! url = declaredFromFirstLaunch OfflineChoice.Off
                let _, expectFrame, cancel = watchingConnections url "secret-a2"
                do! expectFrame "a frame without alice's open server" (declares docs >> not)
                cancel.Stop ()
            }

        testCaseAsync "the owner's own launch is told how their open servers' grant reads there" <|
            async {
                let! url = declaredFromFirstLaunch OfflineChoice.ThisSession
                let _, expectFrame, cancel = watchingConnections url "secret-a"
                do! expectFrame "alice's choice" (fun frame -> Map.tryFind alice frame.OpenAway = Some OfflineChoice.ThisSession)
                cancel.Stop ()
            }

        testCaseAsync "a person not signed in to the launch cannot choose for their open servers" <|
            async {
                let! url = startConnectionsServer launchAndRelaunch
                let relaunch = ControlClient.connections (ControlEndpoint.Address url) "secret-a2"
                let! refused = relaunch.SetMcpOpenAway alice OfflineChoice.AllMySessions
                Expect.isError refused "only the signed-in owner decides"
            }
    ]

let private routeTests =
    testList "connection control routes" [
        testCaseAsync "the typed client drives begin/put/resolve/disconnect; policy gates by binding" <|
            async {
                let! endpoint = startTokenEndpoint ()
                let! url =
                    startConnectionsServer
                        [ "secret-a", caller sessionA (Set.singleton alice) false
                          "secret-b", caller sessionB (Set.singleton bob) false ]
                let clientA = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let clientB = ControlClient.connections (ControlEndpoint.Address url) "secret-b"

                // 401 at the door.
                let! unknown = postControl (url + "/control/connections/resolve") "nope" (ControlWire.toString ControlWire.connectionResolveRequest { Target = target (UserScope alice) })
                Expect.equal unknown.Status 401 "invalid control secret"

                // A begins for its bound user; B cannot touch alice's scope.
                let request = { beginRequest with TokenUrl = endpoint.Url }
                let! began = clientA.Begin request
                Expect.isTrue ((expect began).AuthorizeUrl.Contains "code_challenge=") "began"
                let! denied = clientB.Begin request
                Expect.isError denied "unbound user denied"

                // B manages its bound user's credential; A, where bob is not signed in,
                // cannot resolve it.
                let! put = clientB.Put (target (UserScope bob)) "sk-ant-oat01-x"
                expect put
                let! resolvedB = clientB.Resolve (target (UserScope bob))
                Expect.equal (expect resolvedB) (StaticConnection, "sk-ant-oat01-x") "bound user resolve"
                let! crossResolve = clientA.Resolve (target (UserScope bob))
                Expect.isError crossResolve "unbound user target denied"

                // Session scope stays per-session.
                let! putSession = clientA.Put (target (SessionScope sessionA)) "sk-ant-api03-k"
                expect putSession
                let! crossSession = clientB.Resolve (target (SessionScope sessionA))
                Expect.isError crossSession "sibling session denied"

                // Reporting a refusal is gated like resolving, because the only caller who
                // can have been refused is one entitled to spend it.
                let! putBack = clientB.Put (target (UserScope bob)) "sk-ant-oat01-x"
                expect putBack
                let! crossReject = clientA.Reject (target (UserScope bob)) "the provider said no"
                Expect.isError crossReject "unbound user target denied"
                let! ownReject = clientB.Reject (target (UserScope bob)) "the provider said no"
                Expect.isTrue (expect ownReject) "the owner may report on its own credential"

                let! disconnected = clientB.Disconnect (target (UserScope bob))
                Expect.isTrue (expect disconnected) "disconnected"
            }

        // Whether GitHub still accepts a token, asked of GitHub. Only a 401 is a verdict:
        // a 403 is what rate limiting and scope refusals look like, and both happen to a
        // perfectly good credential.
        testCaseAsync "only a flat refusal from github means the credential is finished" <|
            async {
                let! endpoint = startStatusEndpoint ()
                let check (status: int) =
                    async {
                        endpoint.SetStatus status
                        return! GitHubConnection.refusedAt endpoint.Url "ghu_token"
                    }
                let! refused = check 401
                Expect.isSome refused "401 is github saying no"
                let! rateLimited = check 403
                Expect.isNone rateLimited "403 is rate limiting or scopes, not a dead token"
                let! fine = check 200
                Expect.isNone fine "and a token it accepts is not refused"
                let! broken = check 500
                Expect.isNone broken "a provider having a bad minute is not a verdict either"
            }

        // Who a credential IS, for the commits a sandbox makes with it. The name is the
        // account's; the email is the one GitHub itself credits — public if shown, else the
        // noreply address its own web commits carry — so a push from a sandbox is attributed
        // the way a commit made on github.com would be.
        testCase "a commit is authored as github's account: its name, and the email github credits" <| fun () ->
            let shown : GitHubConnection.Profile = { Login = "octocat"; Id = 583231L; Name = Some "The Octocat"; Email = Some "octo@example.com" }
            Expect.equal (GitHubConnection.commitIdentity shown) ("The Octocat", "octo@example.com") "a public email is used as given"
            let hidden = { shown with Email = None }
            Expect.equal (GitHubConnection.commitIdentity hidden) ("The Octocat", "583231+octocat@users.noreply.github.com") "no public email: github's own noreply form"
            let nameless = { hidden with Name = None }
            Expect.equal (fst (GitHubConnection.commitIdentity nameless)) "octocat" "no display name: the login"
            let blank = { hidden with Name = Some "  "; Email = Some "" }
            Expect.equal (GitHubConnection.commitIdentity blank) ("octocat", "583231+octocat@users.noreply.github.com") "blank counts as absent"

        testCase "an identity reaches git as author and committer both" <| fun () ->
            let env = Repos.identityEnv "The Octocat" "583231+octocat@users.noreply.github.com"
            for key in [ "GIT_AUTHOR_NAME"; "GIT_COMMITTER_NAME" ] do
                Expect.equal (Map.tryFind key env) (Some "The Octocat") key
            for key in [ "GIT_AUTHOR_EMAIL"; "GIT_COMMITTER_EMAIL" ] do
                Expect.equal (Map.tryFind key env) (Some "583231+octocat@users.noreply.github.com") key

        // A block's line waits on this answer before it is typed, so what is asked of
        // github per block is what every block of that person costs.
        testCaseAsync "a credential's identity is asked for once and kept" <|
            async {
                let mutable asked = 0
                let identity =
                    Repos.identityMemo id (fun () -> DateTimeOffset (2026, 8, 7, 0, 0, 0, TimeSpan.Zero)) Repos.identityMissWindow (fun _ ->
                        async {
                            asked <- asked + 1
                            return Some (Repos.identityEnv "Ada" "ada@example.com")
                        })
                let! first = identity "user:ada"
                let! again = identity "user:ada"
                Expect.equal again first "the same answer"
                Expect.equal asked 1 "asked once"
                let! _ = identity "user:bob"
                Expect.equal asked 2 "another credential is another ask"
            }

        testCaseAsync "a credential with no identity behind it is not asked about again inside the window" <|
            async {
                let mutable now = DateTimeOffset (2026, 8, 7, 0, 0, 0, TimeSpan.Zero)
                let mutable behind : Map<string, string> option = None
                let mutable asked = 0
                let identity =
                    Repos.identityMemo id (fun () -> now) (TimeSpan.FromSeconds 30.0) (fun _ ->
                        async {
                            asked <- asked + 1
                            return behind
                        })
                let! nothing = identity "user:ada"
                Expect.isNone nothing "nobody yet"
                now <- now.AddSeconds 10.0
                behind <- Some (Repos.identityEnv "Ada" "ada@example.com")
                let! still = identity "user:ada"
                Expect.isNone still "the miss is kept for the window, whatever github would say now"
                Expect.equal asked 1 "and github was not asked"
                now <- now.AddSeconds 25.0
                let! named = identity "user:ada"
                Expect.isSome named "past the window, asked again — a person who connected github gets their name"
                Expect.equal asked 2 "one more ask"
            }

        testCaseAsync "the profile behind a token is read from github, and a non-answer says why" <|
            async {
                let! endpoint = startProfileEndpoint ()
                let! profile = GitHubConnection.profileAt endpoint.Url "ghu_token"
                Expect.equal
                    profile
                    (Ok { GitHubConnection.Profile.Login = "octocat"; Id = 583231L; Name = Some "The Octocat"; Email = None })
                    "the profile as github wrote it, null email included"
                Expect.equal (List.ofSeq endpoint.Authorizations) [ Some "Bearer ghu_token" ] "asked as the credential"
                endpoint.SetStatus 401
                match! GitHubConnection.profileAt endpoint.Url "ghu_token" with
                | Error reason -> Expect.isTrue (reason.Contains "401") "a refusal names the status"
                | Ok _ -> failwith "a 401 is not a profile"
                match! GitHubConnection.profileAt "http://127.0.0.1:1/user" "ghu_token" with
                | Error reason -> Expect.isTrue (reason.Contains "reached") "unreachable says so"
                | Ok _ -> failwith "nothing listening is not a profile"
            }

        testCaseAsync "a github check that cannot reach github is not a verdict" <|
            async {
                // Nothing listening: this is the shape of a box with no network, and telling
                // somebody to sign in again because their wifi dropped would be worse than
                // saying nothing at all.
                let! unreachable = GitHubConnection.refusedAt "http://127.0.0.1:1/user" "ghu_token"
                Expect.isNone unreachable "unreachable is this box's problem, not the token's"
            }

        testCaseAsync "the status stream sends a snapshot on subscribe and a fresh frame on change" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let clientA = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let! _ = clientA.Put (target (UserScope alice)) "sk-ant-oat01-x"

                let frames, expectFrame, cancel = watchingConnections url "secret-a"

                // The snapshot names the existing credential, metadata only.
                do!
                    expectFrame "naming the existing credential" (fun f ->
                        f.Connections
                        |> List.exists (fun s -> s.Id = target (UserScope alice) && s.Kind = StaticConnection))
                // A second credential pushes a fresh frame.
                let! _ = clientA.Put (target (SessionScope sessionA)) "sk-ant-api03-k"
                do! expectFrame "carrying both credentials" (fun f -> f.Connections |> List.length = 2)
                // Disconnect shrinks it again.
                let! _ = clientA.Disconnect (target (SessionScope sessionA))
                do!
                    expectFrame "back down to one after a disconnect" (fun f ->
                        frames.Count >= 3 && f.Connections |> List.length = 1)
                cancel.Stop ()
            }

        // The other half of "a status says whether this still works": a credential can die
        // without anybody writing to the store, and until now nothing moved the frame when
        // it did. A panel would sit on the healthy snapshot it was sent at subscribe time
        // while every turn that touched the credential failed.
        testCaseAsync "a credential that stops working pushes a fresh frame, with no write to the store" <|
            async {
                let! url = startConnectionsServer [ "secret-a", caller sessionA (Set.singleton alice) false ]
                let clientA = ControlClient.connections (ControlEndpoint.Address url) "secret-a"
                let t = target (UserScope alice)
                // Connected, and finished: a refresh token that has already lapsed.
                let! _ =
                    clientA.PutGrant
                        { Target = t
                          AccessToken = "at"
                          RefreshToken = Some "rt-spent"
                          ExpiresIn = Some 3600
                          RefreshTokenExpiresIn = Some -1
                          TokenUrl = "http://unreachable.invalid/token"
                          ClientId = "cid"
                          TokenDialect = FormEncoded }

                let frames, expectFrame, cancel = watchingConnections url "secret-a"
                do! expectFrame "naming the connected credential" (fun f -> f.Connections |> List.exists (fun s -> s.Id = t))
                let before = frames.Count

                // Resolving is the moment the fault is discovered. Nothing is written.
                let! resolved = clientA.Resolve t
                Expect.isError resolved "a lapsed grant cannot resolve"

                do!
                    expectFrame "reporting the credential as needing a sign-in" (fun f ->
                        frames.Count > before
                        && f.Connections
                           |> List.exists (fun s ->
                               s.Id = t && s.Health = SignInRequired "the refresh token has expired"))
                cancel.Stop ()
            }
    ]

// --- [Ports; Native]: per-actor credentials across real processes ---------------------------
// A real Manager + real child session (YESSION_SESSION_AGENT=credential-probe) + real WebRTC
// clients. Proves the whole loop: gate off before any sign-in; a paste through the
// session's /claude surface flips the gate WITHOUT a relaunch; each turn resolves the
// TURN ACTOR's credential; an unconnected actor fails legibly; a session-scoped
// credential overrides for every actor.

open Yession.Oidc
open Yession.Tests.Support

let private nodePath : string = Node.Api.``process``.execPath

/// A browser's POST: the same-origin cookie is the whole identity these routes read.
let private postJsonWithCookie (url: string) (cookie: string) (body: string) : Async<TestHttp.Reply> =
    TestHttp.post [ "cookie", cookie ] "application/json" body url

let private getWithCookie (url: string) (cookie: string) : Async<TestHttp.Reply> =
    TestHttp.getNoStore [ "cookie", cookie ] url

let private cookieOf (jar: OidcHttp.Jar) : string =
    jar.Cookies |> Map.toList |> List.map (fun (k, v) -> sprintf "%s=%s" k v) |> String.concat "; "

/// "This scope has a credential connected" — and "it has none" — as a panel states it.
///
/// The shape lives HERE rather than in each case, because it used to live in four of them
/// and adding one field to the wire broke all four at once. What these cases are about is
/// whether a sign-in reached the session, not how it is spelled.
let private connectedAt (scope: string) (panel: ClaudePanel) : bool =
    (if scope = "session" then panel.SessionCredential else panel.MineCredential).IsSome

let private notConnectedAt (scope: string) (panel: ClaudePanel) : bool = not (connectedAt scope panel)

/// Watch the session's read stream until a Claude panel satisfies `predicate`.
///
/// The session learns of credential changes over its control stream and tells every open
/// browser, so the flip is asynchronous by design — but nothing here ASKS any more. This
/// opens the stream the browser opens, and waits on the condition rather than on a
/// duration, exactly as the query-stream cases do.
let private awaitClaudePanel
    (sessionUrl: string)
    (cookie: string)
    (predicate: ClaudePanel -> bool)
    : Async<unit> =
    async {
        let seen = ResizeArray<ClaudePanel> ()
        let subscription =
            Sse.subscribe
                (sessionUrl + "/queries")
                [ "cookie", cookie ]
                (fun data ->
                    match Codec.fromString Reads.readFrame data with
                    | Ok (Panels (claude, _)) -> seen.Add claude
                    | Ok (Queried _)
                    | Ok (McpPanel _)
                    | Error _ -> ())
        try
            let! settled = settledWithin 10_000 (fun () -> seen |> Seq.exists predicate)
            if not settled then
                failwithf "the panel never settled; saw %d frame(s), last: %A" seen.Count (Seq.tryLast seen)
        finally
            subscription.Stop ()
    }

let private e2eTests =
    testList "per-actor credentials across processes" [
        testCaseAsync "late sign-in enables the agent; each turn runs on its actor's credential; session scope overrides" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/conn-e2e-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                // The child must see NO ambient credentials, whatever this test process
                // inherited (CI's LiveAgent tier exports one): blank both for the spawn.
                let! pm, launched =
                    Support.withEnv
                        [ "ANTHROPIC_API_KEY", Some ""
                          "CLAUDE_CODE_OAUTH_TOKEN", Some ""
                          "YESSION_SESSION_AGENT", Some "credential-probe" ]
                        (fun () -> async {
                            let! pm =
                                ProcessManager.create
                                    { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                                        Strategy = Some Strategy.localhost
                                        Secrets =
                                            Some (ProcessManager.EphemeralSecrets ProcessManager.OperatorChose) }
                            let record = pm.CreateSession "conn-child" "Connections child" |> expect
                            let! launched = pm.Launch record.SessionId
                            return pm, launched
                        })
                let port = launched |> expect
                let sessionUrl = sprintf "http://127.0.0.1:%d" port

                // Peer A signs into the session, then joins.
                let! openedA = OidcHttp.openSessionVia [] "/login" sessionUrl
                let cookieA = cookieOf openedA.Jar
                let! a = connectClient (sessionUrl + "/signal") openedA.PeerToken "browser-a" "Ada"

                // 1. Before any sign-in: the message drains to the timeline, no turn.
                do! compose a a.Hello.PeerId "hello before sign-in"
                a.Connection.SendDraft a.Hello.PeerId
                do! a.Runner.WaitFor (fun m ->
                        m.Conversation.Items
                        |> List.exists (fun i -> i.Status = Complete && (ConversationItem.said i).Contains "hello before sign-in"))
                // The status surface says so honestly: no agent in this session yet.
                do! awaitClaudePanel sessionUrl cookieA (fun panel -> not panel.AgentAvailable)

                // 2. A pastes a setup token for "all my sessions" through the session's
                //    /claude surface; the gate flips without a relaunch.
                let! putMine =
                    postJsonWithCookie
                        (sessionUrl + "/claude/token")
                        cookieA
                        """{"scope":"mine","token":"sk-ant-oat01-fake"}"""
                   
                Expect.equal putMine.Status 200 (sprintf "the paste stores: %s" putMine.Body)
                do! awaitClaudePanel sessionUrl cookieA (fun panel ->
                        connectedAt "mine" panel && panel.AgentAvailable)

                do! compose a a.Hello.PeerId "hello after sign-in"
                a.Connection.SendDraft a.Hello.PeerId
                do! a.Runner.WaitFor (fun m ->
                        m.Conversation.Items
                        |> List.exists (fun i ->
                            i.Author = ActorRef.Agent && i.Status = Complete && (ConversationItem.said i).Contains "credential: CLAUDE_CODE_OAUTH_TOKEN"))
                // Exactly one agent item: the pre-sign-in message triggered no turn.
                Expect.equal
                    ((a.Runner.Model ()).Conversation.Items |> List.filter (fun i -> i.Author = ActorRef.Agent) |> List.length)
                    1
                    "the gate was off for the first message"

                // 3. Peer B is a DIFFERENT browser identity that connected nothing — a new
                //    profile, a cleared store, a second device. Under this unattributed
                //    strategy every peer is the same principal, so B's turn runs on the
                //    credential A connected. This is the reconnect bug pinned: B used to be
                //    told to connect a Claude account of its own.
                let! openedB = OidcHttp.openSessionVia [] "/login" sessionUrl
                let! b = connectClient (sessionUrl + "/signal") openedB.PeerToken "browser-b" "Bob"
                do! compose b b.Hello.PeerId "bob on the deployment's credential"
                b.Connection.SendDraft b.Hello.PeerId
                do! b.Runner.WaitFor (fun m ->
                        m.Conversation.Items
                        |> List.exists (fun i ->
                            i.Author = ActorRef.Agent && i.Status = Complete && (ConversationItem.said i).Contains "credential: CLAUDE_CODE_OAUTH_TOKEN"))
                // B's own status surface agrees, without B having asserted any identity.
                let cookieB = cookieOf openedB.Jar
                do! awaitClaudePanel sessionUrl cookieB (fun panel ->
                        connectedAt "mine" panel && panel.Owner = OwnedByDeployment)

                // 4. A stores a SESSION-scoped api key: it overrides for every actor —
                //    Bob's next turn now runs on it.
                let! putSession =
                    postJsonWithCookie
                        (sessionUrl + "/claude/token")
                        cookieA
                        """{"scope":"session","token":"sk-ant-api03-fake"}"""
                   
                Expect.equal putSession.Status 200 (sprintf "the session-scoped paste stores: %s" putSession.Body)
                do! awaitClaudePanel sessionUrl cookieA (connectedAt "session")
                do! compose b b.Hello.PeerId "bob under the session credential"
                b.Connection.SendDraft b.Hello.PeerId
                do! b.Runner.WaitFor (fun m ->
                        m.Conversation.Items
                        |> List.exists (fun i ->
                            i.Author = ActorRef.Agent && i.Status = Complete && (ConversationItem.said i).Contains "credential: ANTHROPIC_API_KEY"))

                // 5. Disconnect both; the status empties again.
                let! _ =
                    postJsonWithCookie (sessionUrl + "/claude/disconnect") cookieA """{"scope":"session"}"""
                   
                let! _ =
                    postJsonWithCookie (sessionUrl + "/claude/disconnect") cookieA """{"scope":"mine"}"""
                   
                do! awaitClaudePanel sessionUrl cookieA (fun panel ->
                        notConnectedAt "session" panel && notConnectedAt "mine" panel)

                do! a.Channel.Close ()
                do! b.Channel.Close ()
                do! pm.StopAll ()
            }

        testCaseAsync "an attributed deployment shares nothing: one user's credential never runs another's turn" <|
            async {
                // The counterpart to step 3 above. Sharing is a property of deployments that
                // attribute NOBODY; where real users exist, `LocalScope` is never granted and
                // each turn runs on its own actor's credential or fails saying so. Without
                // this case the "no Claude account connected" branch has no behavioural test
                // anywhere.
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/conn-byo-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm, launched =
                    Support.withEnv
                        [ "ANTHROPIC_API_KEY", Some ""
                          "CLAUDE_CODE_OAUTH_TOKEN", Some ""
                          "YESSION_SESSION_AGENT", Some "credential-probe" ]
                        (fun () -> async {
                            let! pm =
                                ProcessManager.create
                                    { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                                        Strategy = Some Strategy.trustedHeaders
                                        Secrets =
                                            Some (ProcessManager.EphemeralSecrets ProcessManager.OperatorChose) }
                            let record = pm.CreateSession "byo-child" "BYO child" |> expect
                            let! launched = pm.Launch record.SessionId
                            return pm, launched
                        })
                let port = launched |> expect
                let sessionUrl = sprintf "http://127.0.0.1:%d" port

                let asUser name = [ Strategy.SubjectHeader, name ]
                let! openedAlice = OidcHttp.openSessionVia (asUser "alice@example.com") "/login" sessionUrl
                let cookieAlice = cookieOf openedAlice.Jar
                let! alice = connectClient (sessionUrl + "/signal") openedAlice.PeerToken "browser-alice" "Alice"

                // The launch was attributed, so it holds no deployment credential at all.
                do! awaitClaudePanel sessionUrl cookieAlice (fun panel -> panel.Owner = OwnedByUser)

                let! putMine =
                    postJsonWithCookie
                        (sessionUrl + "/claude/token")
                        cookieAlice
                        """{"scope":"mine","token":"sk-ant-oat01-alices"}"""
                   
                Expect.equal putMine.Status 200 (sprintf "alice connects her own: %s" putMine.Body)
                do! awaitClaudePanel sessionUrl cookieAlice (connectedAt "mine")

                do! compose alice alice.Hello.PeerId "alice on her own credential"
                alice.Connection.SendDraft alice.Hello.PeerId
                do! alice.Runner.WaitFor (fun m ->
                        m.Conversation.Items
                        |> List.exists (fun i ->
                            i.Author = ActorRef.Agent && i.Status = Complete && (ConversationItem.said i).Contains "credential: CLAUDE_CODE_OAUTH_TOKEN"))

                // Bob is a different verified human. Alice's credential is hers, not the
                // deployment's, so his turn fails naming him rather than borrowing it.
                let! openedBob = OidcHttp.openSessionVia (asUser "bob@example.com") "/login" sessionUrl
                let cookieBob = cookieOf openedBob.Jar
                let! bob = connectClient (sessionUrl + "/signal") openedBob.PeerToken "browser-bob" "Bob"
                do! awaitClaudePanel sessionUrl cookieBob (notConnectedAt "mine")

                do! compose bob bob.Hello.PeerId "bob without a credential"
                bob.Connection.SendDraft bob.Hello.PeerId
                // The failure reason streams as the item's body before the turn fails, so it
                // is visible in every timeline (and assertable here).
                do! bob.Runner.WaitFor (fun m ->
                        m.Conversation.Items
                        |> List.exists (fun i ->
                            i.Author = ActorRef.Agent
                            && i.Status = ConversationItemStatus.Failed
                            && (ConversationItem.said i).Contains "no Claude account connected for bob@example.com"))

                do! alice.Channel.Close ()
                do! bob.Channel.Close ()
                do! pm.StopAll ()
            }
    ]

// --- [Ports]: the /github sign-in routes against a stub github.com ---------------------------
// The pure tier above pins the device flow's DECISIONS (what a body decodes to, what an
// outcome folds to). This tier pins the SURFACE those decisions sit behind: who the routes
// let in, whose scope a granted token lands in, and whether one signed-in human can finish
// another's flow. The device flow is an authorization ceremony whose whole security rests on
// the device code never leaving the session — a property no pure test can observe, because it
// is about what crosses the wire.

/// A scripted github.com: `/device/code` always hands back the same code pair, `/token`
/// answers whatever the test currently wants and records what it was asked. Real GitHub
/// answers 200 for every device-flow outcome, so the stub does too — the status code is
/// never the signal (RFC 8628).
type private StubGitHub =
    { DeviceUrl : string
      TokenUrl : string
      SetTokenReply : string -> unit
      TokenRequests : ResizeArray<string> }

let private deviceCode = "dev-secret-do-not-leak"

let private startStubGitHub () : Async<StubGitHub> =
    async {
        let mutable tokenReply = """{"error":"authorization_pending"}"""
        let tokenRequests = ResizeArray<string> ()
        let handler (req: IncomingMessage) (res: ServerResponse) =
            Interop.readBody req (fun acc ->
                let reply =
                    if (req.url.Split('?').[0]) = "/device/code" then
                        sprintf """{"device_code":%s,"user_code":"WDJB-MJHT","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}"""
                            (Encode.toString 0 (Encode.string deviceCode))
                    else
                        tokenRequests.Add acc
                        tokenReply
                res.writeHead (200, [ ResponseHeader.ContentType "application/json" ])
                res.``end`` reply) |> ignore
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        let origin = sprintf "http://127.0.0.1:%d" (serverPort listening)
        return
            { DeviceUrl = origin + "/device/code"
              TokenUrl = origin + "/token"
              SetTokenReply = (fun r -> tokenReply <- r)
              TokenRequests = tokenRequests }
    }

/// The identity a request's cookie stands for, in this harness: `who=<name>` names a
/// user, `who=anon` is unattributed (trust-localhost) access, anything else is nobody.
/// Stands in for the OIDC round trip, which Oidc.fs already covers — what is under test
/// here is what the routes DO with an identity, not how one is established.
let private stubAuth () : SessionAuth.Auth =
    { Configure = fun _ _ _ _ -> async { return Ok () }
      IsAuthenticated = fun req -> (Interop.headerOf req "cookie").IsSome
      IdentityOf =
        fun req ->
            match Interop.headerOf req "cookie" with
            | Some cookie when cookie.StartsWith "who=" ->
                let who = cookie.Substring 4
                let attribution : Yession.Session.PeerAttribution =
                    if who = "anon" then Yession.Session.UnattributedAccess
                    else Yession.Session.AttributedUser (UserId.create who |> expect)
                Some ({ Subject = who; DisplayName = None; Attribution = attribution } : Yession.Session.CookieIdentity)
            | _ -> None
      BeginLogin = fun _ -> async { return None }
      HandleCallback = fun _ -> async { return Error (500, "not under test") }
      Provider = (fun () -> None)
      CookieName = "who" }

/// Every credential the routes stored, in order — the assertion surface for "whose scope
/// did that token land in". Stands in for the Manager's control connection; the broker
/// itself is proven above, so this records rather than stores.
type private RecordingConnections =
    { Client : ControlClient.SessionConnections
      Puts : ResizeArray<ConnectionId * string>
      /// Grants handed over for the Manager to refresh — the device flow's path, kept
      /// apart from `Puts` because which one a sign-in takes is the thing under test.
      Grants : ResizeArray<ControlWire.ConnectionPutGrantRequest>
      Disconnects : ResizeArray<ConnectionId>
      /// Credentials a verb reported the provider as having refused.
      Rejects : ResizeArray<ConnectionId * string>
      /// Offline choices handed to the Manager, and for which connection.
      Offlines : ResizeArray<ConnectionId * OfflineChoice> }

let private recordingConnections () : RecordingConnections =
    let puts = ResizeArray<ConnectionId * string> ()
    let grants = ResizeArray<ControlWire.ConnectionPutGrantRequest> ()
    let disconnects = ResizeArray<ConnectionId> ()
    let rejects = ResizeArray<ConnectionId * string> ()
    let offlines = ResizeArray<ConnectionId * OfflineChoice> ()
    { Client =
        { Begin = fun _ -> async { return Error "not under test" }
          Complete = fun _ _ -> async { return Error "not under test" }
          Put = fun target value -> async { puts.Add (target, value); return Ok () }
          PutGrant = fun request -> async { grants.Add request; return Ok () }
          Disconnect = fun target -> async { disconnects.Add target; return Ok true }
          Reject = fun target reason -> async { rejects.Add (target, reason); return Ok true }
          SetOffline = fun target choice -> async { offlines.Add (target, choice); return Ok () }
          PutMcpServer = fun _ -> async { return Error "not under test" }
          SetMcpOpenAway = fun _ _ -> async { return Error "not under test" }
          Resolve = fun _ -> async { return Error "not under test" } }
      Puts = puts
      Grants = grants
      Disconnects = disconnects
      Rejects = rejects
      Offlines = offlines }

/// A bare server carrying only the /github handler, mounted at the origin root.
/// A stored connection as the status cache would hold it. The timestamp is not what any
/// of these cases are about, so it is fixed rather than a parameter.
let private stored (kind: ConnectionKind) (health: ConnectionHealth) (id: ConnectionId) : ConnectionStatus =
    { Id = id; Kind = kind; Health = health; UpdatedAt = DateTimeOffset.Parse "2026-08-21T00:00:00Z"; Offline = OfflineChoice.Off }

/// The routes over a given leg to github.com. Unguarded by default — these cases are about
/// what the routes DO with an answer, and a policy in front of them would only add real
/// seconds; the policy's own decisions are pinned in the cheap tier.
let private startGitHubRoutesOver
    (post: GitHubConnection.GitHubPost)
    (connections: ControlClient.SessionConnections)
    =
    async {
        let route = GitHubConnection.routes sessionA (stubAuth ()) connections post ""
        let handler (req: IncomingMessage) (res: ServerResponse) =
            if not (route req res) then
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "not found"
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return sprintf "http://127.0.0.1:%d" (serverPort listening)
    }

let private startGitHubRoutes (connections: ControlClient.SessionConnections) =
    startGitHubRoutesOver GitHubConnection.posting connections

/// The /claude routes alone, mounted at the origin root, as the GitHub ones above.
let private startClaudeRoutes (connections: ControlClient.SessionConnections) =
    async {
        let route = ClaudeConnection.routes sessionA (stubAuth ()) connections ""
        let handler (req: IncomingMessage) (res: ServerResponse) =
            if not (route req res) then
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "not found"
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return sprintf "http://127.0.0.1:%d" (serverPort listening)
    }

/// One browser's identity, as the panel builders take it. The panels are per-IDENTITY —
/// "mine" is a different credential for different people — so a case about scoping asks
/// `panelFor` rather than a route: there is no status route any more, and the invariant was
/// never about HTTP.
let private identityOf (who: string) (attribution: Yession.Session.PeerAttribution) : Yession.Session.CookieIdentity =
    { Subject = who; DisplayName = None; Attribution = attribution }

let private githubPanelFor (statusOf: ConnectionId -> ConnectionStatus option) (identity: Yession.Session.CookieIdentity) =
    GitHubConnection.panelFor sessionA statusOf identity

/// Point the module at the stub for the duration of one test, and put the environment back
/// afterwards — these are process-wide and the suite runs beside others.
let private withStubGitHub (stub: StubGitHub) (clientId: string option) (body: unit -> Async<unit>) : Async<unit> =
    Support.withEnv
        [ "YESSION_GITHUB_DEVICE_URL", Some stub.DeviceUrl
          "YESSION_GITHUB_TOKEN_URL", Some stub.TokenUrl
          "YESSION_GITHUB_CLIENT_ID", clientId ]
        body

let private githubRouteTests =
    testList "github sign-in routes" [
        testCaseAsync "the door: no cookie reaches nothing, and only the two scope words name a target" <|
            async {
                let! stub = startStubGitHub ()
                let recorder = recordingConnections ()
                let! url = startGitHubRoutes recorder.Client
                do! withStubGitHub stub (Some "Iv1.test") (fun () ->
                    async {
                        // No cookie: every route is 401 before it looks at anything else. The
                        // begin route reaches github.com, so an unauthenticated caller getting
                        // past this door would make the session an open device-flow proxy.
                        // (What a panel SAYS is behind the read stream's door, pinned there:
                        // there is no status route here any more.)
                        let! began = postJsonWithCookie (url + "/github/begin") "" """{"scope":"mine"}"""
                        Expect.equal began.Status 401 "begin is gated"
                        Expect.equal stub.TokenRequests.Count 0 "nothing reached github.com"

                        // A cookie the process did not mint is no better than none.
                        let! forged = postJsonWithCookie (url + "/github/begin") "sid=forged" """{"scope":"mine"}"""
                        Expect.equal forged.Status 401 "an unrecognised cookie is not an identity"

                        // Signed in, but naming a scope that is not one of the two words: the
                        // body cannot address a scope, only choose between the caller's own and
                        // this session's.
                        let! bogus = postJsonWithCookie (url + "/github/begin") "who=alice" """{"scope":"user:bob"}"""
                        Expect.equal bogus.Status 400 "a scope string is not a scope"
                        Expect.isTrue (bogus.Body.Contains "unknown scope choice") "and says so"

                        Expect.equal recorder.Puts.Count 0 "nothing was stored by any of it"
                    })
            }

        testCaseAsync "unattributed access owns the deployment's credential, whatever the browser calls itself" <|
            async {
                // The reconnect bug, at the surface. Under an unattributed strategy the
                // credential used to be owned by the browser's own peer id — which lives in
                // origin-partitioned localStorage, so it changed under the person holding it
                // and every new value stranded the last one's credential.
                let recorder = recordingConnections ()
                let storedTargets = ResizeArray<ConnectionId> ()
                let! url = startGitHubRoutes recorder.Client

                let! connected =
                    postJsonWithCookie (url + "/github/token") "who=anon" """{"scope":"mine","token":"ghp_abc"}"""

                Expect.equal connected.Status 200 "unattributed access can connect"
                Expect.equal recorder.Puts.Count 1 "one credential stored"
                let target, _ = recorder.Puts.[0]
                Expect.equal target.Scope LocalScope "owned by the deployment, not by any browser"
                storedTargets.Add target

                let statusOf target =
                    if storedTargets.Contains target then Some (stored StaticConnection ConnectionUsable target) else None

                // A DIFFERENT browser — no shared storage, no shared id, nothing carried over
                // but the same deployment. Before this change it saw `"mine":null` and was
                // shown a Connect button.
                let elsewhere = githubPanelFor statusOf (identityOf "anon" Yession.Session.UnattributedAccess)
                Expect.isTrue
                    elsewhere.MineCredential.IsSome
                    "already connected, from a browser that never connected anything"
                Expect.equal elsewhere.Owner OwnedByDeployment "and says whose it is: the deployment's"

                // An attributed user is untouched by any of it — they own their own, and the
                // deployment's credential is not theirs to see.
                let alicesView = githubPanelFor statusOf (identityOf "alice" (Yession.Session.AttributedUser alice))
                Expect.isNone alicesView.MineCredential "an attributed user does not inherit it"
                Expect.equal alicesView.Owner OwnedByUser "and owns by user"
            }

        testCaseAsync "begin hands the browser the user code and keeps the device code; poll paces, then connects" <|
            async {
                let! stub = startStubGitHub ()
                let recorder = recordingConnections ()
                let! url = startGitHubRoutes recorder.Client
                do! withStubGitHub stub (Some "Iv1.test") (fun () ->
                    async {
                        let! began = postJsonWithCookie (url + "/github/begin") "who=alice" """{"scope":"mine"}"""
                        Expect.equal began.Status 200 "the flow began"
                        Expect.isTrue (began.Body.Contains "WDJB-MJHT") "the human is told what to type"
                        Expect.isTrue (began.Body.Contains "https://github.com/login/device") "and where to type it"
                        // The device code is the half of the grant that redeems the token. It
                        // stays in the session: a browser that held it could finish the flow
                        // outside the session and keep the token for itself.
                        Expect.isFalse (began.Body.Contains deviceCode) "the device code never reaches the browser"

                        // Pending: the panel is told to keep waiting, at the pace GitHub set.
                        let! pending = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.equal pending.Status 200 "still waiting"
                        Expect.isTrue (pending.Body.Contains "\"status\":\"pending\"") "pending"
                        Expect.isTrue (pending.Body.Contains "\"interval\":5") "at github's pace"
                        let request = stub.TokenRequests.[0]
                        Expect.isTrue (request.Contains "\"client_id\":\"Iv1.test\"") "the app identified itself"
                        Expect.isTrue (request.Contains deviceCode) "the session redeemed the device code it kept"
                        Expect.isTrue (request.Contains "urn:ietf:params:oauth:grant-type:device_code") "the RFC 8628 grant"

                        // slow_down widens the pace, and the wider pace STICKS: a flow that
                        // forgot it would be told to slow down forever.
                        stub.SetTokenReply """{"error":"slow_down"}"""
                        let! slowed = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.isTrue (slowed.Body.Contains "\"interval\":10") "widened by the spec's 5s"
                        stub.SetTokenReply """{"error":"authorization_pending"}"""
                        let! again = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.isTrue (again.Body.Contains "\"interval\":10") "the widened pace survives the next poll"

                        // The grant lands under the SIGNED-IN HUMAN's scope, never a scope the
                        // request named — and it lands as a GRANT, which is what lets the
                        // Manager refresh it later. Stored through `Put` it would be static
                        // by type, and the App would have to disable token expiration.
                        stub.SetTokenReply """{"access_token":"ghu_granted","token_type":"bearer","expires_in":28800,"refresh_token":"ghr_next","refresh_token_expires_in":15897600}"""
                        let! connected = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.equal connected.Status 200 "granted"
                        Expect.isTrue (connected.Body.Contains "\"status\":\"connected\"") "and says so"
                        Expect.equal recorder.Puts.Count 0 "a device-flow grant is not a pasted token"
                        Expect.equal recorder.Grants.Count 1 "one grant handed to the Manager"
                        let stored = recorder.Grants.[0]
                        Expect.equal stored.Target (githubTarget (UserScope alice)) "stored under alice"
                        Expect.equal stored.AccessToken "ghu_granted" "the token, verbatim"
                        Expect.equal stored.RefreshToken (Some "ghr_next") "with the refresh token the Manager will need"
                        Expect.equal stored.ExpiresIn (Some 28800) "and both lifetimes as github stated them"
                        Expect.equal stored.RefreshTokenExpiresIn (Some 15897600) "including the refresh token's own"
                        // The facts a refresh needs that only the SESSION knows.
                        Expect.equal stored.TokenUrl stub.TokenUrl "the endpoint it came from"
                        Expect.equal stored.ClientId "Iv1.test" "the client it was minted for"

                        // The flow is spent. A replayed poll finds nothing to finish.
                        let! replay = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.equal replay.Status 400 "single-use"
                        Expect.equal recorder.Grants.Count 1 "and stored nothing twice"
                    })
            }

        testCaseAsync "a poll that could not reach github keeps the flow, and the code, alive" <|
            async {
                // The bug this exists for: one dropped packet mid-approval used to end the
                // sign-in. The leg's failure was folded into the token endpoint's BODY, so a
                // `TypeError` decoded as an unrecognised protocol answer, the pending device
                // code was thrown away, and the panel showed an error over a code the human
                // may already have approved on github.com.
                let! stub = startStubGitHub ()
                let recorder = recordingConnections ()
                let mutable dropNext = true
                let flaky : GitHubConnection.GitHubPost =
                    fun (url, body) ->
                        async {
                            if dropNext && url = stub.TokenUrl then
                                dropNext <- false
                                return Error (GitHubConnection.GitHubUnreachable "socket hang up")
                            else return! GitHubConnection.posting (url, body)
                        }
                let! url = startGitHubRoutesOver flaky recorder.Client
                do! withStubGitHub stub (Some "Iv1.test") (fun () ->
                    async {
                        let! _ = postJsonWithCookie (url + "/github/begin") "who=alice" """{"scope":"mine"}"""
                        stub.SetTokenReply """{"access_token":"ghu_granted","token_type":"bearer"}"""

                        let! dropped = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.equal dropped.Status 200 "the panel is told to keep waiting"
                        Expect.isTrue (dropped.Body.Contains "\"status\":\"pending\"") "pending, not failed"
                        Expect.equal stub.TokenRequests.Count 0 "and github was never asked"

                        // The very next poll finds the flow exactly where it was — same device
                        // code, same scope — and finishes it.
                        let! recovered = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.isTrue (recovered.Body.Contains "\"status\":\"connected\"") "the sign-in survived the blip"
                        Expect.isTrue ((stub.TokenRequests.[0]).Contains deviceCode) "redeeming the code it kept"
                        Expect.equal recorder.Grants.Count 1 "one grant, from a flow nobody had to start again"
                    })
            }

        testCaseAsync "a github that refuses the begin says so in github's own words, and names the leg" <|
            async {
                let! stub = startStubGitHub ()
                let recorder = recordingConnections ()
                let unreachable : GitHubConnection.GitHubPost =
                    fun _ -> async { return Error (GitHubConnection.GitHubUnreachable "getaddrinfo ENOTFOUND github.com") }
                let! url = startGitHubRoutesOver unreachable recorder.Client
                do! withStubGitHub stub (Some "Iv1.test") (fun () ->
                    async {
                        let! began = postJsonWithCookie (url + "/github/begin") "who=alice" """{"scope":"mine"}"""
                        Expect.equal began.Status 502 "the session could not do it"
                        Expect.stringContains began.Body "could not reach github.com" "and says which leg failed"
                    })
            }

        testCaseAsync "a pending flow belongs to the target that began it — nobody else can finish it" <|
            async {
                let! stub = startStubGitHub ()
                let recorder = recordingConnections ()
                let! url = startGitHubRoutes recorder.Client
                do! withStubGitHub stub (Some "Iv1.test") (fun () ->
                    async {
                        // Alice begins for herself. Bob is signed in too, and github.com is
                        // holding a grant that is about to be approved.
                        let! _ = postJsonWithCookie (url + "/github/begin") "who=alice" """{"scope":"mine"}"""
                        stub.SetTokenReply """{"access_token":"ghu_alices","token_type":"bearer"}"""

                        // Bob polls his own scope: there is no flow of his, so nothing happens.
                        // If pending flows were not keyed by target, Bob's poll would redeem
                        // Alice's device code and store HER token under HIS scope.
                        let! bob = postJsonWithCookie (url + "/github/poll") "who=bob" """{"scope":"mine"}"""
                        Expect.equal bob.Status 400 "no flow of bob's to finish"
                        Expect.equal stub.TokenRequests.Count 0 "and bob's poll never redeemed a code"

                        // The same human's OTHER scope is a different target, so it is a
                        // different flow — the session-wide credential is not a side effect of
                        // signing in for yourself.
                        let! otherScope = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"session"}"""
                        Expect.equal otherScope.Status 400 "session scope has no flow of its own"

                        // Alice finishes hers, and it lands where it began.
                        let! alice' = postJsonWithCookie (url + "/github/poll") "who=alice" """{"scope":"mine"}"""
                        Expect.equal alice'.Status 200 "alice's flow completes"
                        Expect.equal
                            (recorder.Grants |> Seq.map (fun g -> g.Target, g.AccessToken) |> List.ofSeq)
                            [ githubTarget (UserScope alice), "ghu_alices" ]
                            "under alice, and only alice"
                    })
            }

        testCaseAsync "without a configured app there is no flow to begin, and a paste is checked before it is stored" <|
            async {
                let! stub = startStubGitHub ()
                let recorder = recordingConnections ()
                let! url = startGitHubRoutes recorder.Client
                do! withStubGitHub stub None (fun () ->
                    async {
                        // No client id: the operator has registered no App. The route says so
                        // instead of posting a half-formed grant at github.com.
                        let! began = postJsonWithCookie (url + "/github/begin") "who=alice" """{"scope":"mine"}"""
                        Expect.equal began.Status 400 "nothing to begin"
                        Expect.isTrue (began.Body.Contains "YESSION_GITHUB_CLIENT_ID") "names what is missing"

                        // The paste path is the day-one route, and it works with no App at all
                        // — but only for something that is actually a GitHub credential.
                        let! wrong = postJsonWithCookie (url + "/github/token") "who=alice" """{"scope":"mine","token":"sk-ant-api03-x"}"""
                        Expect.equal wrong.Status 400 "a claude key is not a github one"
                        Expect.equal recorder.Puts.Count 0 "and was not stored"
                        let! pasted = postJsonWithCookie (url + "/github/token") "who=alice" """{"scope":"session","token":"ghp_pasted"}"""
                        Expect.equal pasted.Status 200 "stored"
                        Expect.equal (List.ofSeq recorder.Puts) [ githubTarget (SessionScope sessionA), "ghp_pasted" ] "under the scope the human chose"

                        let! gone = postJsonWithCookie (url + "/github/disconnect") "who=alice" """{"scope":"session"}"""
                        Expect.equal gone.Status 200 "disconnected"
                        Expect.equal (List.ofSeq recorder.Disconnects) [ githubTarget (SessionScope sessionA) ] "the scope the human chose"
                    })
            }

        // The choice is only ever about the caller's OWN connection. A body cannot point it
        // at this session's credential, or at anybody else's.
        testCaseAsync "an offline choice is set on the caller's own connection, whatever scope the body names" <|
            async {
                let recorder = recordingConnections ()
                let! url = startGitHubRoutes recorder.Client
                let! _ = postJsonWithCookie (url + "/github/offline") "who=alice" """{"scope":"session","offline":"all"}"""
                Expect.equal
                    (List.ofSeq recorder.Offlines)
                    [ githubTarget (UserScope alice), OfflineChoice.AllMySessions ]
                    "alice's own GitHub, with the choice she made"
            }

        testCaseAsync "a claude offline choice is set on the caller's own connection, whatever scope the body names" <|
            async {
                let recorder = recordingConnections ()
                let! url = startClaudeRoutes recorder.Client
                let! _ = postJsonWithCookie (url + "/claude/offline") "who=alice" """{"scope":"session","offline":"session"}"""
                Expect.equal
                    (List.ofSeq recorder.Offlines)
                    [ ({ Scope = UserScope alice; Name = claudeName } : ConnectionId), OfflineChoice.ThisSession ]
                    "alice's own Claude, with the choice she made"
            }

        testCaseAsync "an offline write that names no choice changes nothing" <|
            async {
                let recorder = recordingConnections ()
                let! url = startGitHubRoutes recorder.Client
                let! _ = postJsonWithCookie (url + "/github/offline") "who=alice" """{"scope":"mine"}"""
                Expect.isEmpty (List.ofSeq recorder.Offlines) "nothing asked of the Manager"
            }

        testCase "a panel reports both scopes, and reports them per caller" <| fun () ->
            let aliceTarget = githubTarget (UserScope alice)
            let connected = Map.ofList [ aliceTarget, stored StaticConnection ConnectionUsable aliceTarget ]
            let statusOf target = Map.tryFind target connected

            let forAlice = githubPanelFor statusOf (identityOf "alice" (Yession.Session.AttributedUser alice))
            Expect.isTrue forAlice.MineCredential.IsSome "alice is connected"
            Expect.equal
                (forAlice.MineCredential |> Option.bind (fun row -> row.SignInRequired))
                None
                "and nothing says otherwise"
            Expect.isNone forAlice.SessionCredential "the session is not"
            Expect.equal forAlice.Owner OwnedByUser "as a user"

            // The same session, a different human: the panel is computed from the caller's
            // identity, so bob does not learn he is signed in because alice is.
            let forBob = githubPanelFor statusOf (identityOf "bob" (Yession.Session.AttributedUser bob))
            Expect.isNone forBob.MineCredential "bob is not connected"
    ]

// --- watched pull requests (the poller, and the two endpoints under it) -------------------

let private prRepo = RepoRef.create "octo/hello" |> expect
let private prOne = PrRef.create prRepo 12 |> expect

let private topicDraft = PrDraft.create prRepo "topic" "master" "Add feature" (Some "why") false |> expect

let private snapshotWith state checks route : PrSnapshot =
    { State = state; Title = "Add feature"; HeadSha = "abc123"; Checks = checks; Route = route; Mergeable = None; Review = None; Behind = false; Draft = false; Times = PrTimes.none }

let private snapshotOf state checks : PrSnapshot = snapshotWith state checks None

/// In the merge queue, next up.
let private inQueue = Some (PrRoute.GitHubMergeQueue (1, GitHubQueueState.AwaitingChecks))

/// A scripted `FetchPr`: hand it the outcomes a test wants, in order, and it records what
/// it was asked with. The seam is the whole reason the poll fold is testable without a
/// socket — the endpoints themselves are exercised in the Ports suite below.
type private ScriptedFetch =
    { Fetch : PrWatches.FetchPr
      Calls : ResizeArray<string option * PrWatches.PrEtags> }

let private scriptedFetch (outcomes: PrWatches.PrFetchOutcome list) : ScriptedFetch =
    let remaining = ResizeArray<PrWatches.PrFetchOutcome> outcomes
    let calls = ResizeArray<string option * PrWatches.PrEtags> ()
    { Calls = calls
      Fetch =
        fun token _ etags _ ->
            async {
                calls.Add (token, etags)
                if remaining.Count = 0 then return PrWatches.PrUnchanged
                else
                    let next = remaining.[0]
                    remaining.RemoveAt 0
                    return next
            } }

/// What a poll recorded, in the order it recorded it.
type private RecordedTransitions = ResizeArray<Principal * PrRef * PrTransition list>

/// What a poll recorded about whether a watch can be read, in order: `None` is readable again.
type private RecordedReadability = ResizeArray<PrRef * string option>

let private pollerRecording
    (now: unit -> DateTimeOffset)
    (fetch: PrWatches.FetchPr)
    (recorded: RecordedTransitions)
    (readability: RecordedReadability)
    : PrWatches.PrWatchers =
    PrWatches.create
        GitHubPrs.provider
        now
        fetch
        (fun _ -> async { return Some "token-abc" })
        (fun _ -> async { return () })
        (fun actor pr _ transitions -> async { recorded.Add (actor, pr, transitions) })
        (fun _ pr unreadable -> async { readability.Add (pr, unreadable) })

let private pollerOver
    (now: unit -> DateTimeOffset)
    (fetch: PrWatches.FetchPr)
    (recorded: RecordedTransitions)
    (rejected: ResizeArray<CredentialFor>)
    : PrWatches.PrWatchers =
    PrWatches.create
        GitHubPrs.provider
        now
        fetch
        (fun _ -> async { return Some "token-abc" })
        (fun actor -> async { rejected.Add actor })
        (fun actor pr _ transitions -> async { recorded.Add (actor, pr, transitions) })
        (fun _ _ _ -> async { return () })

let private prPollTests =
    let ada = Principal.Peer (PeerId.create "ada" |> expect)
    let watchedAt = DateTimeOffset (2026, 8, 27, 11, 30, 0, TimeSpan.Zero)
    let watching known : PrWatch = { Pr = prOne; Watcher = ada; Known = known; Since = watchedAt }
    let fixedNow () = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
    let said (poller: PrWatches.PrWatchers) =
        PrStatus.summary (PrWatches.standingsOf (poller.Rows ())) |> Option.map (fun s -> s.Word)

    testList "pull request polling" [
        testCase "a merged pull request decodes as merged, however its state field reads" <| fun () ->
            // GitHub reports a merged PR as closed+merged; reading `state` alone would
            // file every merge as a close, which is the distinction the feature exists for.
            let merged = """{"state":"closed","merged":true,"title":"Add feature","head":{"sha":"abc123"},"mergeable":null}"""
            let fields = Decode.fromString GitHubPrs.prDecoder merged |> expect
            Expect.equal fields.State PrMerged "merged wins over the state word"
            Expect.equal fields.Title "Add feature" "title"
            Expect.equal fields.HeadSha "abc123" "head sha"
            Expect.equal fields.Mergeable None "a null mergeable is not a false one"

        // Which branch a pull request comes FROM, as GitHub names it. The list endpoint
        // requires the owner, so a bare branch is qualified — and a head that already carries
        // one is left alone, because qualifying it twice would name an owner called
        // "someone:topic".
        testCase "a head is qualified with its owner, and a fork's head is left as it is" <| fun () ->
            Expect.equal (GitHubPrs.headRef topicDraft) "octo:topic" "a branch on this repo"
            let forked = PrDraft.create prRepo "someone:topic" "master" "Add feature" None false |> expect
            Expect.equal (GitHubPrs.headRef forked) "someone:topic" "and one on somebody's fork"

        // A refusal is only useful if it carries the sentence that says why. The envelope's
        // own message is "Validation Failed", which says nothing anybody can act on.
        testCase "the reason under a validation failure wins over the words above it" <| fun () ->
            let refused =
                """{"message":"Validation Failed","errors":[{"message":"No commits between master and topic"}]}"""
            Expect.equal
                (Decode.fromString GitHubPrs.refusalOf refused |> expect)
                (Some "No commits between master and topic")
                "the specific reason"
            Expect.equal
                (Decode.fromString GitHubPrs.refusalOf """{"message":"Not Found"}""" |> expect)
                (Some "Not Found")
                "and the envelope when there is nothing under it"
            Expect.equal
                (Decode.fromString GitHubPrs.refusalOf "{}" |> expect)
                None
                "and a reply that says nothing readable is not a reason"

        testCase "the draft goes to github as the fields it asks for" <| fun () ->
            let body = GitHubPrs.createBody topicDraft
            Expect.stringContains body "\"head\":\"octo:topic\"" "the head, qualified"
            Expect.stringContains body "\"base\":\"master\"" "the base"
            Expect.stringContains body "\"title\":\"Add feature\"" "the title"
            Expect.stringContains body "\"body\":\"why\"" "the description"
            Expect.stringContains body "\"draft\":false" "and the flag, stated rather than left to a default"

        testCase "an open and a closed-unmerged pull request each decode as themselves" <| fun () ->
            let openPr = """{"state":"open","merged":false,"title":"WIP","head":{"sha":"d00d"},"mergeable":true}"""
            let closed = """{"state":"closed","merged":false,"title":"Abandoned","head":{"sha":"beef"}}"""
            let opened = Decode.fromString GitHubPrs.prDecoder openPr |> expect
            let ended = Decode.fromString GitHubPrs.prDecoder closed |> expect
            Expect.equal opened.State PrOpen "open"
            Expect.equal opened.Mergeable (Some true) "a stated mergeable is carried"
            Expect.equal ended.State PrClosed "closed without a merge is closed"

        testCase "a draft decodes as a draft, and one saying nothing as not" <| fun () ->
            let draft = """{"state":"open","merged":false,"draft":true,"title":"WIP","head":{"sha":"d00d"}}"""
            let plain = """{"state":"open","merged":false,"title":"WIP","head":{"sha":"d00d"}}"""
            Expect.isTrue (Decode.fromString GitHubPrs.prDecoder draft |> expect).Draft "a stated draft is carried"
            Expect.isFalse (Decode.fromString GitHubPrs.prDecoder plain |> expect).Draft "no draft field is not a draft"

        testCase "a merged pull request is dated by when github says it merged" <| fun () ->
            let body = """{"state":"closed","merged":true,"merged_at":"2026-09-25T01:00:00Z","closed_at":"2026-09-25T01:00:00Z","title":"T","head":{"sha":"d00d"}}"""
            let fields = Decode.fromString GitHubPrs.prDecoder body |> expect
            Expect.equal fields.MergedAt (Some (DateTimeOffset (2026, 9, 25, 1, 0, 0, TimeSpan.Zero))) "github's own clock"

        testCase "checks are dated when the last of them finished, and not while any runs" <| fun () ->
            let settled =
                """{"check_runs":[{"status":"completed","conclusion":"success","completed_at":"2026-09-25T01:00:00Z"},{"status":"completed","conclusion":"success","completed_at":"2026-09-25T02:00:00Z"}]}"""
            let running =
                """{"check_runs":[{"status":"completed","conclusion":"success","completed_at":"2026-09-25T01:00:00Z"},{"status":"in_progress","conclusion":null,"completed_at":null}]}"""
            Expect.equal
                (Decode.fromString GitHubPrs.checksSettledDecoder settled |> expect)
                (Some (DateTimeOffset (2026, 9, 25, 2, 0, 0, TimeSpan.Zero)))
                "the verdict is as late as its last run"
            Expect.equal (Decode.fromString GitHubPrs.checksSettledDecoder running |> expect) None "no verdict yet, no time"

        testCase "the checks rollup is pending until every run has completed" <| fun () ->
            Expect.equal (GitHubPrs.rollupOf []) ChecksNone "a commit with no checks has none, not pending forever"
            Expect.equal
                (GitHubPrs.rollupOf [ "completed", Some "success"; "in_progress", None ])
                ChecksPending
                "one still running means pending"
            // Pending outranks red deliberately: a suite still running may turn the
            // answer around, and announcing red early trains people to distrust it.
            Expect.equal
                (GitHubPrs.rollupOf [ "completed", Some "failure"; "queued", None ])
                ChecksPending
                "even beside a failure"

        testCase "a completed rollup is red on a real failure and green on a skip" <| fun () ->
            Expect.equal (GitHubPrs.rollupOf [ "completed", Some "failure" ]) ChecksRed "failure"
            Expect.equal (GitHubPrs.rollupOf [ "completed", Some "timed_out" ]) ChecksRed "timed out"
            Expect.equal (GitHubPrs.rollupOf [ "completed", Some "cancelled" ]) ChecksRed "cancelled"
            Expect.equal
                (GitHubPrs.rollupOf [ "completed", Some "success"; "completed", Some "skipped"; "completed", Some "neutral" ])
                ChecksGreen
                "a conditional job that skipped is not a problem"

        testCaseAsync "a transition is recorded once and never again" <|
            async {
                let recorded = RecordedTransitions ()
                let script =
                    scriptedFetch
                        [ PrWatches.PrChanged (snapshotOf PrMerged ChecksGreen, PrWatches.PrEtags.none)
                          PrWatches.PrChanged (snapshotOf PrMerged ChecksGreen, PrWatches.PrEtags.none) ]
                // The clock moves past the settled interval between the two polls, so
                // the second one really is a second LOOK. Without that it would be skipped
                // as not-yet-due and the assertion below would pass for the wrong reason.
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let poller = pollerOver (fun () -> clock) script.Fetch recorded (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! first = poller.Poll ()
                clock <- clock.AddSeconds 61.0
                let! second = poller.Poll ()
                Expect.equal script.Calls.Count 2 "github was asked twice"
                Expect.isTrue first "the merge moved something"
                Expect.isFalse second "the same answer twice is not news"
                Expect.equal (List.ofSeq recorded |> List.map (fun (_, _, t) -> t)) [ [ PrTransition.Merged ] ] "one record"
            }

        testCaseAsync "an unchanged answer records nothing and moves nothing" <|
            async {
                let recorded = RecordedTransitions ()
                let script = scriptedFetch [ PrWatches.PrUnchanged ]
                let poller = pollerOver fixedNow script.Fetch recorded (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! moved = poller.Poll ()
                Expect.isFalse moved "a 304 is not a change"
                Expect.isEmpty recorded "and nothing to say about it"
            }

        testCaseAsync "a refused credential is reported to whoever's watch it is" <|
            async {
                let rejected = ResizeArray<CredentialFor> ()
                let script = scriptedFetch [ PrWatches.PrFetchFailed PrWatches.PrUnauthorized ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) rejected
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! moved = poller.Poll ()
                Expect.isTrue moved "the row's status changed"
                Expect.equal (List.ofSeq rejected) [ CredentialFor.Person ada ] "the watcher's credential is the one that was refused"
                match poller.Rows () with
                | [ row ] -> Expect.isSome row.Health "the row says what is wrong"
                | rows -> failwithf "expected one row, got %d" rows.Length
            }

        testCaseAsync "a watch whose checks are in flight is asked again inside the minute" <|
            async {
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let script =
                    scriptedFetch
                        [ PrWatches.PrChanged (snapshotOf PrOpen ChecksPending, PrWatches.PrEtags.none)
                          PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver (fun () -> clock) script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                clock <- clock.AddSeconds 16.0
                let! _ = poller.Poll ()
                Expect.equal script.Calls.Count 2 "a suite in flight is what somebody is waiting on, so it is re-asked"
            }

        testCaseAsync "a watch whose checks have settled waits the full minute" <|
            async {
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let script =
                    scriptedFetch
                        [ PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none)
                          PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver (fun () -> clock) script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                clock <- clock.AddSeconds 16.0
                let! _ = poller.Poll ()
                Expect.equal script.Calls.Count 1 "nothing is in flight, so the fast cadence is not spent on it"
                clock <- clock.AddSeconds 45.0
                let! _ = poller.Poll ()
                Expect.equal script.Calls.Count 2 "past the minute it is asked again"
            }

        testCaseAsync "a look that failed waits the full minute rather than the fast one" <|
            async {
                // Otherwise an unreachable provider is retried four times a minute, which
                // is the one cadence a failing watch must not have.
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let script =
                    scriptedFetch
                        [ PrWatches.PrFetchFailed (PrWatches.PrUnreachable "network down")
                          PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver (fun () -> clock) script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                clock <- clock.AddSeconds 16.0
                let! _ = poller.Poll ()
                Expect.equal script.Calls.Count 1 "a failure does not earn the fast cadence"
            }

        testCaseAsync "a rate-limited watch waits for the window github named" <|
            async {
                // No sleeping: the clock is a cell the test moves, which is the only way
                // a wait is testable at all.
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let resetAt = int (clock.AddMinutes(10.0).ToUnixTimeSeconds ())
                let script =
                    scriptedFetch
                        [ PrWatches.PrFetchFailed (PrWatches.PrRateLimited (Some resetAt, "403, 0 left"))
                          PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver (fun () -> clock) script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                let callsAfterLimit = script.Calls.Count
                let! duringWindow = poller.Poll ()
                Expect.equal script.Calls.Count callsAfterLimit "inside the window, github is not asked again"
                Expect.isFalse duringWindow "and nothing moved"
                clock <- clock.AddMinutes 11.0
                let! afterWindow = poller.Poll ()
                Expect.equal script.Calls.Count (callsAfterLimit + 1) "past the reset it asks again"
                Expect.isTrue afterWindow "and the answer moved the row"
            }

        // A watch went `unreachable` and nothing anywhere said why, or since when: the reason
        // lived in the process and the query cell. It is recorded now — once when it stops
        // being readable, however many looks fail the same way, and once when it can again.
        testCaseAsync "a watch that cannot be read is recorded once, with why, and once when it can again" <|
            async {
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let secondary = PrWatches.PrFetchFailed (PrWatches.PrRateLimited (None, "403, a secondary limit, 4950 left"))
                let script =
                    scriptedFetch [ secondary; secondary; PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let readability = RecordedReadability ()
                let poller = pollerRecording (fun () -> clock) script.Fetch (RecordedTransitions ()) readability
                poller.Apply [ watching { State = PrOpen; Checks = ChecksGreen; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                for _ in 1..3 do
                    let! _ = poller.Poll ()
                    clock <- clock.AddMinutes 16.0
                Expect.equal
                    (List.ofSeq readability)
                    [ prOne, Some "rate limited by github (403, a secondary limit, 4950 left). The session waits for the window to reset"
                      prOne, None ]
                    "the refusal as github gave it, once, then the recovery"
            }

        // The ledger holding a look back and GitHub refusing one were one sentence, so a
        // session's own reserve read as GitHub's limit — the question it left unanswerable.
        testCaseAsync "a look this session held back is not recorded as github's refusal" <|
            async {
                let clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let script = scriptedFetch [ PrWatches.PrFetchFailed (PrWatches.PrHeld (clock.AddMinutes(30.0).ToUnixTimeSeconds ())) ]
                let readability = RecordedReadability ()
                let poller = pollerRecording (fun () -> clock) script.Fetch (RecordedTransitions ()) readability
                poller.Apply [ watching { State = PrOpen; Checks = ChecksGreen; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match List.ofSeq readability with
                | [ _, Some said ] ->
                    Expect.stringContains said "held back by this session" "says whose hold it is"
                    Expect.stringContains said "until 12:30Z" "and until when"
                    Expect.isFalse (said.Contains "rate limited by") "not github's"
                | other -> failwithf "expected one record, got %A" other
            }

        testCaseAsync "a pushed delivery looks now, whatever the cadence said" <|
            async {
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let script =
                    scriptedFetch
                        [ PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none)
                          PrWatches.PrChanged (snapshotOf PrMerged ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver (fun () -> clock) script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                // Settled, so a tick a second later would not look. A delivery does.
                clock <- clock.AddSeconds 1.0
                let! _ = poller.Poll ()
                Expect.equal script.Calls.Count 1 "the tick respected the interval"
                let! moved = poller.Poke prOne.Repo
                Expect.equal script.Calls.Count 2 "the delivery did not"
                Expect.isTrue moved "and the merge it found moved the row"
            }

        testCaseAsync "a pushed delivery never overrides the window github named" <|
            async {
                // Asking inside a window the provider already refused would spend a request
                // to be refused again — a push does not know better than the rate limiter.
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let resetAt = int (clock.AddMinutes(10.0).ToUnixTimeSeconds ())
                let script = scriptedFetch [ PrWatches.PrFetchFailed (PrWatches.PrRateLimited (Some resetAt, "403, 0 left")) ]
                let poller = pollerOver (fun () -> clock) script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                let spent = script.Calls.Count
                let! _ = poller.Poke prOne.Repo
                Expect.equal script.Calls.Count spent "the hold stands"
            }

        testCaseAsync "a delivery for another repo leaves this watch alone" <|
            async {
                let script = scriptedFetch []
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let other = RepoRef.create "someone/else" |> expect
                let! moved = poller.Poke other
                Expect.equal script.Calls.Count 0 "nothing on that repo is watched here"
                Expect.isFalse moved "so nothing moved"
            }

        testCaseAsync "a red suite is said in plain ink, because the agent fixes it" <|
            async {
                // Red is kept for a broken session. A failing suite is the agent's next
                // piece of work, and the word itself still says it failed.
                let script = scriptedFetch [ PrWatches.PrChanged (snapshotOf PrOpen ChecksRed, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match! (PrWatches.query (fun () -> poller)).Read () with
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fun (key, _) -> key = "checks") |> Option.map snd)
                        (Some (CellStatus ("checks red", ToneMuted)))
                        "the failing suite is not said in red"
                    // The word is unchanged, because the tone is how loudly it is said and
                    // never what it says — which is also what the agent reads.
                    Expect.equal
                        (row |> List.tryFind (fun (key, _) -> key = "state") |> Option.map (snd >> QueryCell.describe))
                        (Some "open")
                        "and an ordinary state still reads as its own word"
                | other -> failwithf "expected one row, got %A" other
            }

        // The roster's sentence end to end: an agent that will merge by hand once the checks
        // pass arms nothing, and its session read as a person's turn the whole time.
        testCaseAsync "an idle agent is nobody's turn while a watched pull request's checks run" <|
            async {
                let script = scriptedFetch [ PrWatches.PrChanged (snapshotOf PrOpen ChecksPending, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksNone; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                let waiting : Standings.Standing =
                    { Facet = Standings.AgentStatus.facet; Word = "waiting"; Attention = Standings.Wanted }
                let prs = PrWatches.standingsOf (poller.Rows ())
                let report =
                    Standings.AgentStatus.withWatched (PrStatus.anyUnderWay prs) (Option.toList (PrStatus.summary prs)) (Some waiting) None
                Expect.equal (report.Activity |> Option.map (fun s -> s.Attention)) (Some Standings.Rest) "the checks are what it waits on"
                Expect.equal
                    (Standings.Standing.worst (Standings.StatusReport.lines report) |> Option.map (fun s -> s.Attention))
                    (Some Standings.Rest)
                    "and the pull request does not take the mark either"
            }

        testCaseAsync "the state cell says armed while auto merge holds it" <|
            async {
                let script =
                    scriptedFetch [ PrWatches.PrChanged (snapshotWith PrOpen ChecksPending (Some PrRoute.GitHubAutoMerge), PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match! (PrWatches.query (fun () -> poller)).Read () with
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fun (key, _) -> key = "state") |> Option.map snd)
                        (Some (CellStatus ("armed", ToneMuted)))
                        "on its way in once its checks pass"
                | other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "the state cell says queued while the merge queue holds it" <|
            async {
                let script = scriptedFetch [ PrWatches.PrChanged (snapshotWith PrOpen ChecksGreen inQueue, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match! (PrWatches.query (fun () -> poller)).Read () with
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fun (key, _) -> key = "state") |> Option.map snd)
                        (Some (CellStatus ("queued", ToneMuted)))
                        "on its way in, and nobody is needed"
                | other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "the state cell says stalled once the merge queue stops holding it" <|
            async {
                // The ejection this feature exists to make visible: the pull request is
                // still open, its checks are still green, and it is no longer going in.
                let script = scriptedFetch [ PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksGreen; WayIn = PrWayIn.Queued; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match! (PrWatches.query (fun () -> poller)).Read () with
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fun (key, _) -> key = "state") |> Option.map snd)
                        (Some (CellStatus ("stalled", ToneMuted)))
                        "the agent's to pick up, so not red"
                | other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "the state cell says conflicted once the branch stops merging" <|
            async {
                // What flows to the Manager's roster: a queued pull request whose base moved
                // out from under it reads "conflicted", not "queued", so the row a person or
                // the agent scans for is the one that needs a rebase.
                let script = scriptedFetch [ PrWatches.PrChanged ({ snapshotWith PrOpen ChecksGreen inQueue with Mergeable = Some false }, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksGreen; WayIn = PrWayIn.Queued; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match! (PrWatches.query (fun () -> poller)).Read () with
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fun (key, _) -> key = "state") |> Option.map snd)
                        (Some (CellStatus ("conflicted", ToneMuted)))
                        "blocked until a rebase, and the conflict wins over the queue"
                | other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "the line a session says about itself is made of the rows it can see" <|
            async {
                let script = scriptedFetch [ PrWatches.PrChanged (snapshotWith PrOpen ChecksGreen inQueue, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                Expect.equal (said poller) None "a session watching nothing says nothing"
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                Expect.equal
                    (said poller)
                    None
                    "nor does one whose watch has not been looked at yet"
                let! _ = poller.Poll ()
                Expect.equal (said poller) (Some "#12 queued") "and then it says where it stands"
            }

        testCaseAsync "a watch the session cannot read says so, over whatever it last said" <|
            async {
                // A dead credential means nobody is driving this one, which is worse news
                // than any state it is stuck in — so it outranks the word, rather than
                // leaving the summary quoting a state nothing is refreshing.
                let script =
                    scriptedFetch
                        [ PrWatches.PrChanged (snapshotWith PrOpen ChecksGreen inQueue, PrWatches.PrEtags.none)
                          PrWatches.PrFetchFailed PrWatches.PrUnauthorized ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                Expect.equal (said poller) (Some "#12 queued") "read once"
                let! _ = poller.Poke prOne.Repo
                Expect.equal (said poller) (Some "#12 unreachable") "and then not readable at all"
            }

        testCaseAsync "since reports when the watch last moved, not when it was last looked at" <|
            async {
                // The distinction the column exists for: a poll that found nothing new has
                // learned nothing about when this pull request became what it is, so a
                // settled watch's stamp must not creep forward every fifteen seconds.
                let script = scriptedFetch [ PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksGreen; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match! (PrWatches.query (fun () -> poller)).Read () with
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fun (key, _) -> key = "since") |> Option.map snd)
                        (Some (CellText "2026-08-27 11:30Z"))
                        "the stamp is the recorded one, though the clock has moved half an hour past it"
                | other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "a watch that stopped moving marks its status, not its checks" <|
            async {
                // A credential that died is a problem with the WATCH; whatever its checks
                // last said is not suddenly wrong. Two facts, two cells.
                let script = scriptedFetch [ PrWatches.PrFetchFailed PrWatches.PrUnauthorized ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                match! (PrWatches.query (fun () -> poller)).Read () with
                | Ok (RowsOf [ row ]) ->
                    match row |> List.tryFind (fun (key, _) -> key = "status") |> Option.map snd with
                    | Some (CellStatus (said, tone)) ->
                        Expect.isFalse (PrStatus.Health.readable said) "the row says it is broken"
                        Expect.equal tone ToneMuted "in plain ink, like every pull request cell"
                    | other -> failwithf "expected a toned status, got %A" other
                | other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "a watch a delivery has reached says so, so a wired-up hook is visible" <|
            async {
                let script = scriptedFetch [ PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, PrWatches.PrEtags.none) ]
                let poller = pollerOver fixedNow script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                match poller.Rows () with
                | [ row ] -> Expect.isFalse row.Pushed "nothing has delivered yet"
                | rows -> failwithf "expected one row, got %d" rows.Length
                let! _ = poller.Poke prOne.Repo
                match poller.Rows () with
                | [ row ] -> Expect.isTrue row.Pushed "and now something has"
                | rows -> failwithf "expected one row, got %d" rows.Length
            }

        testCase "the watches a boot rebuilds from the log are the ones it polls" <| fun () ->
            // What the session does at boot: fold its own log, hand the watches to the
            // poller, and show them. A watch survives a restart because the log has it —
            // there is nowhere else it could come from.
            let msg n = MessageId.create n |> expect
            let at (minute: int) (event: SessionEvent) : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "pr-session" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.System
                  Timestamp = DateTimeOffset (2026, 8, 27, 11, minute, 0, TimeSpan.Zero)
                  Event = event }
            let folded =
                [ at
                    0
                    (PrWatched.create (msg "w1") (Authority.ofAuthor ada) prOne (snapshotOf PrOpen ChecksPending)
                     |> expect
                     |> SessionEvent.PrWatched)
                  at
                    6
                    (SessionEvent.PrTransitioned
                        { MessageId = msg "t1"
                          Pr = prOne
                          Transition = PrTransition.ChecksPassed
                          State = PrOpen
                          Checks = ChecksGreen
                          Watcher = ada; OccurredAt = None; Title = None }) ]
                |> List.fold PrWatchesProjection.applyEvent PrWatchesProjection.empty
            let poller =
                pollerOver fixedNow (scriptedFetch []).Fetch (RecordedTransitions ()) (ResizeArray ())
            poller.Apply folded.Watches
            match poller.Rows () with
            | [ row ] ->
                Expect.equal row.Pr prOne "the watch the log recorded"
                Expect.equal row.Watcher ada "attributed to whoever started it"
                Expect.equal row.Snapshot None "nothing has been looked at yet — which is not a state"
                Expect.equal row.Health None "and nothing is wrong"
            | rows -> failwithf "expected one row, got %d" rows.Length

        testCaseAsync "reconciling keeps an unchanged watch's etags and drops what was unwatched" <|
            async {
                let etags : PrWatches.PrEtags = { Pr = "\"pr-v1\""; Checks = "\"checks-v1\"" }
                let script =
                    scriptedFetch
                        [ PrWatches.PrChanged (snapshotOf PrOpen ChecksGreen, etags)
                          PrWatches.PrUnchanged ]
                let mutable clock = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
                let poller = pollerOver (fun () -> clock) script.Fetch (RecordedTransitions ()) (ResizeArray ())
                poller.Apply [ watching { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                let! _ = poller.Poll ()
                // The same watch, re-applied: a boot rebuild or any watch/unwatch does this.
                poller.Apply [ watching { State = PrOpen; Checks = ChecksGreen; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false } ]
                clock <- clock.AddSeconds 61.0
                let! _ = poller.Poll ()
                Expect.equal (snd script.Calls.[1]) etags "the second look quotes the etags the first was given"
                poller.Apply []
                Expect.isEmpty (poller.Rows ()) "an unwatched pull request is not polled and not shown"
            }
    ]

let private prHookTests =
    let repoOne = RepoRef.create "trinketworks/yession" |> expect
    let repoTwo = RepoRef.create "someone/else" |> expect
    /// The reconciler over a recorded control leg. `Async.StartImmediate` runs a
    /// synchronous body to completion, so a reply is in hand by the time Apply returns.
    let hooksOver (reply: DeliveryFilter -> Result<string, string>) =
        let subscribed = ResizeArray<DeliveryFilter> ()
        let dropped = ResizeArray<string> ()
        let hooks =
            GitHubPrs.hooks
                (fun filter ->
                    subscribed.Add filter
                    async { return reply filter })
                (fun id ->
                    dropped.Add id
                    async { return Ok true })
        hooks, subscribed, dropped
    let mutable minted = 0
    let mintingReply _ =
        minted <- minted + 1
        Ok (sprintf "sub-%d" minted)

    testList "pull request hook subscriptions" [
        testCase "a watched repo is subscribed once, however many of its pull requests are watched" <| fun () ->
            // A delivery names a REPO, so that is the unit; which of its watches moved is
            // the poller's question, not the Manager's.
            minted <- 0
            let hooks, subscribed, _ = hooksOver mintingReply
            hooks.Apply [ repoOne; repoOne; repoTwo ]
            Expect.equal subscribed.Count 2 "one per repo, not one per watch"

        testCase "re-applying an unchanged set subscribes nothing further" <| fun () ->
            minted <- 0
            let hooks, subscribed, dropped = hooksOver mintingReply
            hooks.Apply [ repoOne ]
            hooks.Apply [ repoOne ]
            Expect.equal subscribed.Count 1 "a boot rebuild or any watch verb re-applies; it must be free"
            Expect.isEmpty dropped "and drops nothing"

        testCase "a repo that is no longer watched has its subscription dropped" <| fun () ->
            minted <- 0
            let hooks, _, dropped = hooksOver mintingReply
            hooks.Apply [ repoOne; repoTwo ]
            hooks.Apply [ repoOne ]
            Expect.equal (List.ofSeq dropped) [ "sub-2" ] "the one that went, and only it"

        testCase "the filter asks for deliveries naming that repo" <| fun () ->
            minted <- 0
            let hooks, subscribed, _ = hooksOver mintingReply
            hooks.Apply [ repoOne ]
            let expected = { Where = [ GitHubPrs.repoPath, "trinketworks/yession" ] }
            Expect.equal (List.ofSeq subscribed) [ expected ] "one equality, over the path a delivery carries it at"

        testCase "a delivery's repo is read from this session's own record, never from the body" <| fun () ->
            // Which is what makes a delivery a poke: the payload is never parsed, so there
            // is nothing in it to be wrong about or to lie with.
            minted <- 0
            let hooks, _, _ = hooksOver mintingReply
            hooks.Apply [ repoOne ]
            Expect.equal (hooks.RepoOf "sub-1") (Some repoOne) "the subscription it named"
            Expect.equal (hooks.RepoOf "sub-99") None "and nothing for one this session does not hold"

        testCase "a subscription that could not be made leaves polling to it" <| fun () ->
            // Push is an accelerator. Failing the watch over it would make an optional
            // thing a required one.
            let hooks, _, _ = hooksOver (fun _ -> Error "no hook endpoints declared")
            hooks.Apply [ repoOne ]
            Expect.equal (hooks.RepoOf "sub-1") None "nothing is held"
            // And the slot is released, so a later reconcile tries again rather than
            // believing it already subscribed.
            let hooks2, subscribed2, _ = hooksOver mintingReply
            hooks2.Apply [ repoOne ]
            hooks2.Apply [ repoOne ]
            Expect.equal subscribed2.Count 1 "a successful one is not retried"

        testCase "a session with no control channel subscribes to nothing" <| fun () ->
            GitHubPrs.PrHooks.none.Apply [ repoOne ]
            Expect.equal (GitHubPrs.PrHooks.none.RepoOf "sub-1") None "polling is the whole mechanism there"
    ]

let private prWakeTests =
    let alice = UserId.create "alice" |> expect
    let known : PrKnown = { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false }
    let row (watcher: Principal) (snapshot: PrSnapshot option) : PrWatches.PrWatchRow =
        { Pr = prOne
          Watcher = watcher
          Snapshot = snapshot
          Known = known
          Since = DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero)
          Pushed = false
          Health = None }
    let byAlice = row (Principal.User alice)
    let repo = GitHubPrs.repoPath, "octo/hello"
    let numberBell : DeliveryFilter = { Where = [ repo; GitHubPrs.prNumberPath, "12" ] }
    let headBell (sha: string) : DeliveryFilter = { Where = [ repo; GitHubPrs.checkSuiteHeadPath, sha ] }
    /// The doorbells over a recorded control leg, minting ids in order.
    let wakesOver () =
        let subscribed = ResizeArray<DeliveryFilter * UserId> ()
        let dropped = ResizeArray<string> ()
        let wakes =
            GitHubPrs.wakes
                (fun filter person ->
                    subscribed.Add (filter, person)
                    async { return Ok (sprintf "wake-%d" subscribed.Count) })
                (fun id ->
                    dropped.Add id
                    async { return Ok true })
        wakes, subscribed, dropped

    testList "pull request doorbells" [
        testCase "an open pull request that was looked at rings on its number and on its head commit" <| fun () ->
            Expect.equal
                (GitHubPrs.wakeFiltersFor (byAlice (Some (snapshotOf PrOpen ChecksPending))))
                [ numberBell; headBell "abc123" ]
                "every change but the checks names the number, and a check suite names the commit"

        testCase "a pull request not looked at yet rings on its number alone" <| fun () ->
            Expect.equal (GitHubPrs.wakeFiltersFor (byAlice None)) [ numberBell ] "no head commit is known yet"

        testCase "a merged pull request rings on its number alone" <| fun () ->
            Expect.equal
                (GitHubPrs.wakeFiltersFor (byAlice (Some (snapshotOf PrMerged ChecksGreen))))
                [ numberBell ]
                "its checks have nothing more to say"

        testCase "each doorbell runs for the person whose watch it is" <| fun () ->
            let wakes, subscribed, _ = wakesOver ()
            wakes.Apply [ byAlice (Some (snapshotOf PrOpen ChecksPending)) ]
            Expect.equal
                (List.ofSeq subscribed)
                [ numberBell, alice; headBell "abc123", alice ]
                "both, as alice"

        testCase "a watch by a peer who is nobody's account leaves no doorbell" <| fun () ->
            let wakes, subscribed, _ = wakesOver ()
            wakes.Apply [ row (Principal.Peer (PeerId.create "ada" |> expect)) (Some (snapshotOf PrOpen ChecksPending)) ]
            Expect.isEmpty subscribed "no grant of theirs could cover the session"

        testCase "a look that finds the same head subscribes nothing further" <| fun () ->
            let wakes, subscribed, _ = wakesOver ()
            let open' = byAlice (Some (snapshotOf PrOpen ChecksPending))
            wakes.Apply [ open' ]
            wakes.Apply [ open' ]
            Expect.equal subscribed.Count 2 "a look runs every tick; it must be free"

        testCase "a new head commit drops the old head's doorbell" <| fun () ->
            let wakes, _, dropped = wakesOver ()
            wakes.Apply [ byAlice (Some (snapshotOf PrOpen ChecksPending)) ]
            wakes.Apply [ byAlice (Some { snapshotOf PrOpen ChecksPending with HeadSha = "def456" }) ]
            Expect.equal (List.ofSeq dropped) [ "wake-2" ] "the old head's, and the number's stays"

        testCase "an unwatched pull request drops its doorbells" <| fun () ->
            let wakes, _, dropped = wakesOver ()
            wakes.Apply [ byAlice (Some (snapshotOf PrOpen ChecksPending)) ]
            wakes.Apply []
            Expect.equal (Set.ofSeq dropped) (Set.ofList [ "wake-1"; "wake-2" ]) "both"
    ]

/// A stub of GitHub's REST API: one pull request and one set of check runs, each with a
/// version that moves when a test changes it, served with an ETag and honouring
/// `if-none-match` — because the 304 path is the one the real endpoints are held to.
type private StubGitHubApi =
    { Url : string
      SetPr : string -> unit
      SetCheckRuns : string -> unit
      SetStatus : int -> unit
      /// What the LIST endpoint answers: which pull requests are already open from a head
      /// onto a base. `[]` — nothing is — is the ordinary case and the default.
      SetOpenList : string -> unit
      /// What the CREATE endpoint answers: a status and a body, so a case can be the 201 that
      /// numbers a pull request or the 422 that says why there is not one.
      SetCreateReply : int -> string -> unit
      /// What `POST /graphql` answers a QUERY — where a pull request stands. The default is
      /// one GitHub would ARM: open, not merged, checks still running (`BLOCKED`), no queue on
      /// its base, nothing armed.
      SetStanding : string -> unit
      /// What `POST /graphql` answers a MUTATION: a status and a body, so a case can be the
      /// 200 that did it or the 200 carrying GitHub's reason it would not.
      SetMutationReply : int -> string -> unit
      /// The rate-limit headers every reply carries: remaining, reset (epoch seconds) and
      /// the bucket they describe. `None` serves a reply with none at all.
      SetAllowance : (int * int64 * string) option -> unit
      /// The same headers as a function of the request's `authorization` — GitHub meters
      /// each credential, and no credential, separately, so a case about more than one
      /// budget answers each its own.
      SetAllowanceBy : (string option -> (int * int64 * string) option) -> unit
      Requests : ResizeArray<string * string option>
      /// Every POST it was sent, as (path, body) — what a case reads to see what GitHub was
      /// actually asked to open.
      Posted : ResizeArray<string * string> }

let private startStubGitHubApi () : Async<StubGitHubApi> =
    async {
        let mutable prBody = """{"state":"open","merged":false,"title":"Add feature","head":{"sha":"abc123"},"mergeable":true}"""
        let mutable checksBody = """{"check_runs":[{"status":"completed","conclusion":"success"}]}"""
        let mutable prVersion = 1
        let mutable checksVersion = 1
        let mutable status = 200
        let mutable openList = "[]"
        let mutable createStatus = 201
        let mutable createBody = """{"number":7}"""
        let mutable standing =
            """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":false,"state":"OPEN","merged":false,"mergeStateStatus":"BLOCKED","isMergeQueueEnabled":false,"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
        let mutable mutationStatus = 200
        let mutable mutationBody = """{"data":{"clientMutationId":null}}"""
        let mutable allowanceFor : string option -> (int * int64 * string) option = fun _ -> None
        let requests = ResizeArray<string * string option> ()
        let posted = ResizeArray<string * string> ()
        let withAllowance (authorization: string option) (pairs: (string * string) list) =
            match allowanceFor authorization with
            | None -> pairs
            | Some (remaining, resets, resource) ->
                pairs
                @ [ "x-ratelimit-remaining", string remaining
                    "x-ratelimit-reset", string resets
                    "x-ratelimit-resource", resource ]
        let handler (req: IncomingMessage) (res: ServerResponse) =
            let path = req.url.Split('?').[0]
            let authorization = Interop.headerOf req "authorization"
            requests.Add (path, authorization)
            let withAllowance = withAllowance authorization
            let refuse () =
                res.writeNamedHead (status, withAllowance [ "content-type", "application/json" ])
                res.``end`` """{"message":"nope"}"""
            let answer (code: int) (json: string) =
                res.writeNamedHead (code, withAllowance [ "content-type", "application/json" ])
                res.``end`` json
            let body, version = if path.Contains "/check-runs" then checksBody, checksVersion else prBody, prVersion
            let etag = sprintf "\"v%d\"" version
            // The create endpoint: a POST, whose body is what a case reads back.
            if req.``method`` = "POST" then
                Interop.readBody req (
                    fun acc ->
                        posted.Add (path, acc)
                        if status <> 200 then refuse ()
                        // GraphQL: a document that mutates is answered as a mutation, and
                        // anything else is the standing query.
                        elif path = "/graphql" then
                            if acc.Contains "\"query\":\"mutation" then answer mutationStatus mutationBody
                            else answer 200 standing
                        else answer createStatus createBody)
                |> ignore
            // The list endpoint, which a create asks before it posts: `/pulls`, where a look
            // asks `/pulls/{n}`. No ETag — nobody keeps one for a question asked once.
            elif path.EndsWith "/pulls" then
                if status <> 200 then refuse () else answer 200 openList
            elif status <> 200 then
                refuse ()
            elif Interop.headerOf req "if-none-match" = Some etag then
                res.writeNamedHead (304, withAllowance [ "etag", etag ])
                res.``end`` ""
            else
                res.writeNamedHead (200, withAllowance [ "content-type", "application/json"; "etag", etag ])
                res.``end`` body
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return
            { Url = sprintf "http://127.0.0.1:%d" (serverPort listening)
              SetPr = (fun body -> prBody <- body; prVersion <- prVersion + 1)
              SetCheckRuns = (fun body -> checksBody <- body; checksVersion <- checksVersion + 1)
              SetStatus = (fun s -> status <- s)
              SetOpenList = (fun body -> openList <- body)
              SetCreateReply = (fun code body -> createStatus <- code; createBody <- body)
              SetStanding = (fun body -> standing <- body)
              SetMutationReply = (fun code body -> mutationStatus <- code; mutationBody <- body)
              SetAllowance = (fun a -> allowanceFor <- fun _ -> a)
              SetAllowanceBy = (fun f -> allowanceFor <- f)
              Requests = requests
              Posted = posted }
    }

/// A `Spending` over a real ledger, so a case can watch what a reply taught it.
let private spendingOver (ledgers: Resilience.Ledgers) (now: DateTimeOffset) (spend: Resilience.Spend) =
    GitHubPrs.Spending.over ledgers (fun () -> now) spend

let private prBudgetTests =
    testList "what a look spends" [
        testCaseAsync "every reply teaches the ledger what github said is left" <|
            async {
                // Read, never counted: the header is the provider's own counter, and it is
                // shared — this reply reports what every other session holding the same
                // credential has spent too.
                let! stub = startStubGitHubApi ()
                let resets = DateTimeOffset (2026, 1, 1, 1, 0, 0, TimeSpan.Zero)
                stub.SetAllowance (Some (4321, resets.ToUnixTimeSeconds (), "core"))
                let ledgers = Resilience.Ledgers.create ()
                let ledger = Resilience.Ledgers.forCredential ledgers "token-abc"
                let fetch = GitHubPrs.fetchOver stub.Url (spendingOver ledgers resets Resilience.Background)
                let! _ = fetch (Some "token-abc") prOne PrWatches.PrEtags.none None
                Expect.equal
                    (Resilience.Ledger.reading ledger)
                    (Resilience.Seen (4321, resets))
                    "what the reply said, folded in"
            }

        testCaseAsync "a reply about another of github's buckets teaches nothing" <|
            async {
                // GitHub prices `core`, `search` and `graphql` separately. A reading from a
                // bucket these endpoints do not draw on would describe a budget nobody here
                // spends.
                let! stub = startStubGitHubApi ()
                let resets = DateTimeOffset (2026, 1, 1, 1, 0, 0, TimeSpan.Zero)
                stub.SetAllowance (Some (7, resets.ToUnixTimeSeconds (), "search"))
                let ledgers = Resilience.Ledgers.create ()
                let ledger = Resilience.Ledgers.forCredential ledgers "token-abc"
                let fetch = GitHubPrs.fetchOver stub.Url (spendingOver ledgers resets Resilience.Background)
                let! _ = fetch (Some "token-abc") prOne PrWatches.PrEtags.none None
                Expect.equal (Resilience.Ledger.reading ledger) Resilience.Unknown "not this budget"
            }

        testCaseAsync "a look it cannot afford is never made, and says when to come back" <|
            async {
                // The whole point of reading the counter: the hold costs no request to
                // discover, and it is the same value the poller already schedules around.
                let! stub = startStubGitHubApi ()
                let now = DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                let resets = now.AddMinutes 30.0
                let ledgers = Resilience.Ledgers.create ()
                let ledger = Resilience.Ledgers.forCredential ledgers "token-abc"
                Resilience.Ledger.observed ledger (Resilience.Seen (10, resets))
                let fetch = GitHubPrs.fetchOver stub.Url (spendingOver ledgers now Resilience.Background)
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrFetchFailed (PrWatches.PrHeld until) ->
                    Expect.equal until (resets.ToUnixTimeSeconds ()) "the moment github named, held here rather than refused there"
                | other -> failwithf "expected the look to be held, got %A" other
                Expect.equal stub.Requests.Count 0 "and nothing was asked of github to find out"
            }

        testCaseAsync "the same budget still lets through what somebody is waiting on" <|
            async {
                let! stub = startStubGitHubApi ()
                let now = DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                let ledgers = Resilience.Ledgers.create ()
                let ledger = Resilience.Ledgers.forCredential ledgers "token-abc"
                Resilience.Ledger.observed ledger (Resilience.Seen (10, now.AddMinutes 30.0))
                let fetch = GitHubPrs.fetchOver stub.Url (spendingOver ledgers now Resilience.Foreground)
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged _ -> Expect.isTrue (stub.Requests.Count > 0) "the reserve is what this is for"
                | other -> failwithf "expected the look to go through, got %A" other
            }

        testCaseAsync "what no credential was told holds back no credential but none" <|
            async {
                // GitHub meters no credential per address, at sixty an hour — always under
                // the reserve. One shared reading let an anonymous look at boot hold every
                // connected watch until that window turned over, sending nothing that could
                // have said otherwise.
                let! stub = startStubGitHubApi ()
                let now = DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                let resets = now.AddMinutes 30.0
                stub.SetAllowance (Some (41, resets.ToUnixTimeSeconds (), "core"))
                let ledgers = Resilience.Ledgers.create ()
                let fetch = GitHubPrs.fetchOver stub.Url (spendingOver ledgers now Resilience.Background)
                let! _ = fetch None prOne PrWatches.PrEtags.none None
                Expect.equal
                    (Resilience.Ledger.reading (Resilience.Ledgers.forCredential ledgers ""))
                    (Resilience.Seen (41, resets))
                    "the anonymous reading, kept as the anonymous one"
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrFetchFailed (PrWatches.PrHeld _) -> failwith "a connected look was held by what no credential was told"
                | _ -> ()
                match! fetch None prOne PrWatches.PrEtags.none None with
                | PrWatches.PrFetchFailed (PrWatches.PrHeld until) ->
                    Expect.equal until (resets.ToUnixTimeSeconds ()) "while no credential is still held by its own"
                | other -> failwithf "expected the anonymous look to be held, got %A" other
            }
    ]

/// A session's pull request watching, put together from the pieces the session composes —
/// `GitHubConnection.tokenOver` for whose credential a look spends, `GitHubPrs.fetchOver`
/// over a ledger per credential, `PrWatches.create` — against a stub GitHub. Nothing is
/// patched: what the session has heard of its connections is `heard`, which a case moves
/// the way the Manager's frames would, and the clock is `now`, which it moves by hand.
///
/// `alice` has a GitHub connection the Manager will resolve to `token-alice`; nothing else
/// resolves, and there is no ambient `GITHUB_TOKEN`.
let private watchingAs
    (stub: StubGitHubApi)
    (heard: unit -> Map<ConnectionId, ConnectionStatus>)
    (now: unit -> DateTimeOffset)
    (readability: RecordedReadability)
    : PrWatches.PrWatchers =
    let alicesGitHub = { ConnectionId.Scope = UserScope alice; ConnectionId.Name = GitHubConnection.secretName }
    let resolve (target: ConnectionId) =
        async { return if target = alicesGitHub then Ok (OAuthConnection, "token-alice") else Error "not connected" }
    let token = GitHubConnection.tokenOver sessionA heard (Some resolve) (fun () -> None) ignore
    let fetch =
        GitHubPrs.fetchOver stub.Url (GitHubPrs.Spending.over (Resilience.Ledgers.create ()) now Resilience.Background)
    PrWatches.create
        GitHubPrs.provider
        now
        fetch
        token
        (fun _ -> async { return () })
        (fun _ _ _ _ -> async { return () })
        (fun _ pr unreadable -> async { readability.Add (pr, unreadable) })

/// What the session hears once alice's GitHub connection is in its frame.
let private aliceConnected (at: DateTimeOffset) : Map<ConnectionId, ConnectionStatus> =
    let id = { ConnectionId.Scope = UserScope alice; ConnectionId.Name = GitHubConnection.secretName }
    Map.ofList [ id, { Id = id; Kind = OAuthConnection; Health = ConnectionUsable; UpdatedAt = at; Offline = OfflineChoice.Off } ]

/// A watch of alice's on a pull request in `prRepo`, last known open with checks running.
let private alicesWatch (number: int) (since: DateTimeOffset) : PrWatch =
    { Pr = PrRef.create prRepo number |> expect
      Watcher = Principal.User alice
      Known = { State = PrOpen; Checks = ChecksPending; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false }
      Since = since }

let private prCredentialTests =
    testList "whose credential a look spends" [
        testCaseAsync "a watch is looked at on its watcher's connected credential" <|
            async {
                let! stub = startStubGitHubApi ()
                let now = DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                let poller = watchingAs stub (fun () -> aliceConnected now) (fun () -> now) (RecordedReadability ())
                poller.Apply [ alicesWatch 12 now ]
                let! _ = poller.Poll ()
                Expect.isNonEmpty stub.Requests "it looked"
                for path, authorization in stub.Requests do
                    Expect.equal authorization (Some "Bearer token-alice") (sprintf "%s asked as alice" path)
            }
    ]

let private prFetchTests =
    testList "pull request endpoints" [
        testCaseAsync "a first look reads the pull request and its checks" <|
            async {
                let! stub = startStubGitHubApi ()
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged (snapshot, etags) ->
                    Expect.equal snapshot.State PrOpen "open"
                    Expect.equal snapshot.HeadSha "abc123" "head sha"
                    Expect.equal snapshot.Checks ChecksGreen "one successful run"
                    Expect.notEqual etags.Pr "" "the pull request's etag came back"
                | other -> failwithf "expected a snapshot, got %A" other
                Expect.equal
                    (stub.Requests |> Seq.map snd |> Seq.distinct |> List.ofSeq)
                    [ Some "Bearer token-abc" ]
                    "every request carries the resolved credential"
            }

        testCaseAsync "a second look with the same etag costs a 304 and says nothing changed" <|
            async {
                let! stub = startStubGitHubApi ()
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged (snapshot, etags) ->
                    match! fetch (Some "token-abc") prOne etags (Some snapshot) with
                    | PrWatches.PrUnchanged -> ()
                    | other -> failwithf "expected unchanged, got %A" other
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "check runs that move on an unchanged pull request still reach the caller" <|
            async {
                let! stub = startStubGitHubApi ()
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                let! first = fetch (Some "token-abc") prOne PrWatches.PrEtags.none None
                let etags, seen =
                    match first with
                    | PrWatches.PrChanged (s, e) -> e, Some s
                    | other -> failwithf "expected a snapshot, got %A" other
                // A suite going from green to running touches the check runs on the head
                // commit and nothing else — the pull request resource does not move, so it
                // answers 304. This is what CI finishing looks like from here.
                stub.SetCheckRuns """{"check_runs":[{"status":"in_progress","conclusion":null}]}"""
                match! fetch (Some "token-abc") prOne etags seen with
                | PrWatches.PrChanged (snapshot, _) ->
                    Expect.equal snapshot.Checks ChecksPending "the moved rollup arrived even though the pull request did not"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a pull request that moves on its own keeps the rollup its checks last reported" <|
            async {
                let! stub = startStubGitHubApi ()
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                let! first = fetch (Some "token-abc") prOne PrWatches.PrEtags.none None
                let etags, seen =
                    match first with
                    | PrWatches.PrChanged (s, e) -> e, Some s
                    | other -> failwithf "expected a snapshot, got %A" other
                // The other half of the same rule: an edit moves the pull request while its
                // checks answer 304 on the same head sha. Reporting pending there would
                // invent a transition out of a title change.
                stub.SetPr """{"state":"open","merged":false,"title":"Add feature, renamed","head":{"sha":"abc123"},"mergeable":true}"""
                match! fetch (Some "token-abc") prOne etags seen with
                | PrWatches.PrChanged (snapshot, _) ->
                    Expect.equal snapshot.Checks ChecksGreen "the unmoved rollup was carried, not reset to pending"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a pull request nothing is carrying has no route" <|
            async {
                let! stub = startStubGitHubApi ()
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged (snapshot, _) -> Expect.equal snapshot.Route None "no arming, no queue entry"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "auto merge armed reaches the look as auto merge" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"autoMergeRequest":{"enabledAt":"2026-09-25T00:00:00Z"},"mergeQueueEntry":null}}}}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged (snapshot, _) -> Expect.equal snapshot.Route (Some PrRoute.GitHubAutoMerge) "armed"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a merge queue entry reaches the look with its position and state" <|
            async {
                // What GitHub answers for a pull request in the queue: `autoMergeRequest` is
                // null by then, because enqueueing cleared it — which is why the arming alone
                // read every queued pull request as having stopped.
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"autoMergeRequest":null,"mergeQueueEntry":{"position":2,"state":"AWAITING_CHECKS"}}}}}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged (snapshot, _) ->
                    Expect.equal
                        snapshot.Route
                        (Some (PrRoute.GitHubMergeQueue (2, GitHubQueueState.AwaitingChecks)))
                        "in the queue, second"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a route that moves on an unchanged pull request still reaches the caller" <|
            async {
                // An ejection from the queue moves neither REST resource: both answer 304,
                // and the only thing that changed is the entry being gone.
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"autoMergeRequest":null,"mergeQueueEntry":{"position":1,"state":"QUEUED"}}}}}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                let! first = fetch (Some "token-abc") prOne PrWatches.PrEtags.none None
                let etags, seen =
                    match first with
                    | PrWatches.PrChanged (s, e) -> e, Some s
                    | other -> failwithf "expected a snapshot, got %A" other
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
                match! fetch (Some "token-abc") prOne etags seen with
                | PrWatches.PrChanged (snapshot, _) -> Expect.equal snapshot.Route None "off the queue"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a route reply it cannot read keeps the last route" <|
            async {
                // One unreadable reading must not announce a stall nobody saw.
                let! stub = startStubGitHubApi ()
                stub.SetStanding """{"data":{"repository":{"pullRequest":{"mergeQueueEntry":{"position":1,"state":"SIDEWAYS"}}}}}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                let last =
                    { State = PrOpen; Title = "Add feature"; HeadSha = "abc123"; Checks = ChecksGreen
                      Route = Some PrRoute.GitHubAutoMerge; Mergeable = Some true; Review = None; Behind = false
                      Draft = false; Times = PrTimes.none }
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none (Some last) with
                | PrWatches.PrChanged (snapshot, _) -> Expect.equal snapshot.Route (Some PrRoute.GitHubAutoMerge) "carried"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a review decision reaches the look" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"autoMergeRequest":null,"mergeQueueEntry":null,"reviewDecision":"CHANGES_REQUESTED","mergeStateStatus":"BLOCKED"}}}}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged (snapshot, _) -> Expect.equal snapshot.Review (Some PrReview.ChangesRequested) "changes requested"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a head behind a base that requires it up to date reaches the look as behind" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"autoMergeRequest":null,"mergeQueueEntry":null,"reviewDecision":null,"mergeStateStatus":"BEHIND"}}}}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrChanged (snapshot, _) -> Expect.isTrue snapshot.Behind "behind"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a merge state github is still computing keeps the last behind" <|
            async {
                // UNKNOWN is GitHub working it out, routinely right after a push — the
                // `Mergeable` rule: it does not un-know what it last computed.
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"autoMergeRequest":null,"mergeQueueEntry":null,"reviewDecision":null,"mergeStateStatus":"UNKNOWN"}}}}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                let last = { snapshotOf PrOpen ChecksGreen with Behind = true }
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none (Some last) with
                | PrWatches.PrChanged (snapshot, _) -> Expect.isTrue snapshot.Behind "still behind"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a merged pull request is not asked for a route" <|
            async {
                // It went through its route; the GraphQL point would buy nothing.
                let! stub = startStubGitHubApi ()
                stub.SetPr """{"state":"closed","merged":true,"title":"Add feature","head":{"sha":"abc123"},"mergeable":null}"""
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                let! _ = fetch (Some "token-abc") prOne PrWatches.PrEtags.none None
                Expect.isFalse (stub.Posted |> Seq.exists (fun (path, _) -> path = "/graphql")) "no graphql asked"
            }

        testCaseAsync "a merge at the provider reaches the next look" <|
            async {
                let! stub = startStubGitHubApi ()
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                let! first = fetch (Some "token-abc") prOne PrWatches.PrEtags.none None
                let etags, seen =
                    match first with
                    | PrWatches.PrChanged (s, e) -> e, Some s
                    | _ -> PrWatches.PrEtags.none, None
                stub.SetPr """{"state":"closed","merged":true,"title":"Add feature","head":{"sha":"abc123"},"mergeable":null}"""
                match! fetch (Some "token-abc") prOne etags seen with
                | PrWatches.PrChanged (snapshot, _) -> Expect.equal snapshot.State PrMerged "the merge arrived"
                | other -> failwithf "expected a snapshot, got %A" other
            }

        testCaseAsync "a 401 is the credential's failure, and a 404 is not" <|
            async {
                let! stub = startStubGitHubApi ()
                let fetch = GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered
                stub.SetStatus 401
                match! fetch (Some "stale") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrFetchFailed PrWatches.PrUnauthorized -> ()
                | other -> failwithf "expected unauthorized, got %A" other
                stub.SetStatus 404
                match! fetch (Some "token-abc") prOne PrWatches.PrEtags.none None with
                | PrWatches.PrFetchFailed PrWatches.PrNotFound -> ()
                | other -> failwithf "expected not found, got %A" other
            }
    ]

let private prCreateTests =
    let opening (stub: StubGitHubApi) = GitHubPrs.openOver stub.Url GitHubPrs.Spending.unmetered

    testList "opening a pull request" [
        testCaseAsync "the number github gave it comes back as the pull request's reference" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetCreateReply 201 """{"number":7}"""
                match! opening stub (Some "token-abc") topicDraft with
                | PrWatches.PrOpened pr -> Expect.equal (PrRef.render pr) "octo/hello#7" "named the way everything else names one"
                | other -> failwithf "expected a pull request, got %A" other
            }

        testCaseAsync "the draft is what github was asked to open" <|
            async {
                let! stub = startStubGitHubApi ()
                let! _ = opening stub (Some "token-abc") topicDraft
                match List.ofSeq stub.Posted with
                | [ path, body ] ->
                    Expect.equal path "/repos/octo/hello/pulls" "the create endpoint"
                    Expect.stringContains body "\"head\":\"octo:topic\"" "the branch the work is on"
                    Expect.stringContains body "\"base\":\"master\"" "and the one it is for"
                | posted -> failwithf "expected one post, got %A" posted
            }

        // The reason this verb asks before it posts: GitHub answers a second pull request from
        // the same head with a 422 whose text is the only thing separating it from "no commits
        // between them", and a verb whose meaning turns on somebody else's prose breaks when
        // they reword it. Asked first, a repeated ask is a question with the number for an
        // answer.
        testCaseAsync "one already open is reported, and nothing is posted" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetOpenList """[{"number":4}]"""
                match! opening stub (Some "token-abc") topicDraft with
                | PrWatches.PrAlreadyOpen pr ->
                    Expect.equal (PrRef.render pr) "octo/hello#4" "the one that exists"
                    Expect.equal stub.Posted.Count 0 "and github was never asked to make another"
                | other -> failwithf "expected the one already open, got %A" other
            }

        testCaseAsync "a draft github will not open comes back as what github said" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetCreateReply
                    422
                    """{"message":"Validation Failed","errors":[{"message":"No commits between master and topic"}]}"""
                match! opening stub (Some "token-abc") topicDraft with
                | PrWatches.PrOpenRefused said ->
                    Expect.equal said "No commits between master and topic" "the diagnosis, passed through"
                | other -> failwithf "expected a refusal, got %A" other
            }

        testCaseAsync "a 401 and a 404 on the way to opening one are classified like a look" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStatus 401
                match! opening stub (Some "stale") topicDraft with
                | PrWatches.PrOpenFailed PrWatches.PrUnauthorized -> ()
                | other -> failwithf "expected unauthorized, got %A" other
                stub.SetStatus 404
                match! opening stub (Some "token-abc") topicDraft with
                | PrWatches.PrOpenFailed PrWatches.PrNotFound -> ()
                | other -> failwithf "expected not found, got %A" other
            }
    ]

let private prMergeTests =
    let merging (stub: StubGitHubApi) = GitHubPrs.mergeOver stub.Url GitHubPrs.Spending.unmetered
    let mutations (stub: StubGitHubApi) =
        stub.Posted |> Seq.map snd |> Seq.filter (fun body -> body.Contains "\"query\":\"mutation") |> List.ofSeq
    let standingWhere (fields: string) =
        sprintf
            """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":false,%s,"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
            fields

    testList "merging a pull request" [
        testCaseAsync "one whose checks are still running is armed to merge when they pass" <|
            async {
                let! stub = startStubGitHubApi ()
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergeArmed pr -> Expect.equal (PrRef.render pr) "octo/hello#12" "the one asked about"
                | other -> failwithf "expected it armed, got %A" other
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "enablePullRequestAutoMerge" "auto merge is what was asked for"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        testCaseAsync "one mergeable now on a branch with a merge queue goes into the queue" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"state":"OPEN","merged":false,"mergeStateStatus":"CLEAN","isMergeQueueEnabled":true""")
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergeQueued _ -> ()
                | other -> failwithf "expected it queued, got %A" other
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "enqueuePullRequest" "the queue is what was asked for"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        testCaseAsync "one mergeable now on a branch with no queue is merged at once" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"state":"OPEN","merged":false,"mergeStateStatus":"CLEAN","isMergeQueueEnabled":false""")
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergedNow _ -> ()
                | other -> failwithf "expected it merged, got %A" other
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "mergePullRequest" "a merge is what was asked for"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        testCaseAsync "the method asked for is the method github is asked for" <|
            async {
                let! stub = startStubGitHubApi ()
                let! _ = merging stub (Some "token-abc") prOne Rebase
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "\"method\":\"REBASE\"" "as GitHub's enum spells it"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        // The reason this verb asks before it mutates: a mutation on a pull request that
        // is already armed answers 200 with an error whose text is the only thing
        // separating it from a real refusal. Asked first, a repeated ask is a question with
        // the standing for an answer.
        testCaseAsync "one already armed is reported, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":false,"state":"OPEN","merged":false,"mergeStateStatus":"BLOCKED","isMergeQueueEnabled":false,"autoMergeRequest":{"mergeMethod":"SQUASH"},"mergeQueueEntry":null}}}}"""
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergeUnneeded (_, already) -> Expect.stringContains already "armed" "what already stands"
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked to do it again"
            }

        // Its own answer, not GitHub's prose passed through: "Pull request is in draft" names
        // the state and not the way out, and an agent reading it asked a person for a click
        // seven times rather than reach for the tool that undrafts it.
        testCaseAsync "a draft is not merged, and says it is a draft" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":true,"state":"OPEN","merged":false,"mergeStateStatus":"DRAFT","isMergeQueueEnabled":true,"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergeIsDraft pr -> Expect.equal (PrRef.render pr) "octo/hello#12" "the one asked about"
                | other -> failwithf "expected a draft, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "one already merged is reported, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"state":"MERGED","merged":true,"mergeStateStatus":"UNKNOWN","isMergeQueueEnabled":false""")
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergeUnneeded (_, "merged") -> ()
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "what github would not do comes back as what github said" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetMutationReply
                    200
                    """{"data":null,"errors":[{"type":"UNPROCESSABLE","message":"Auto merge is not allowed for this repository"}]}"""
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergeRefused said ->
                    Expect.equal said "Auto merge is not allowed for this repository" "the diagnosis, passed through"
                | other -> failwithf "expected a refusal, got %A" other
            }

        testCaseAsync "one the credential cannot see is not found, the way a look says it" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":null}},"errors":[{"type":"NOT_FOUND","path":["repository","pullRequest"],"message":"Could not resolve to a PullRequest with the number of 12."}]}"""
                match! merging stub (Some "token-abc") prOne Squash with
                | PrWatches.PrMergeFailed PrWatches.PrNotFound -> ()
                | other -> failwithf "expected not found, got %A" other
            }

        testCaseAsync "a 401 on the way to merging one is classified like a look" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStatus 401
                match! merging stub (Some "stale") prOne Squash with
                | PrWatches.PrMergeFailed PrWatches.PrUnauthorized -> ()
                | other -> failwithf "expected unauthorized, got %A" other
            }
    ]

let private prUnmergeTests =
    let unmerging (stub: StubGitHubApi) = GitHubPrs.unmergeOver stub.Url GitHubPrs.Spending.unmetered
    let mutations (stub: StubGitHubApi) =
        stub.Posted |> Seq.map snd |> Seq.filter (fun body -> body.Contains "\"query\":\"mutation") |> List.ofSeq
    let standingWhere (fields: string) =
        sprintf
            """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":false,"state":"OPEN","merged":false,"mergeStateStatus":"BLOCKED","isMergeQueueEnabled":false,%s}}}}"""
            fields

    testList "taking a pull request back" [
        testCaseAsync "one armed to merge is disarmed" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"autoMergeRequest":{"mergeMethod":"SQUASH"},"mergeQueueEntry":null""")
                match! unmerging stub (Some "token-abc") prOne with
                | PrWatches.PrMergeDisarmed _ -> ()
                | other -> failwithf "expected it disarmed, got %A" other
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "disablePullRequestAutoMerge" "disarming is what was asked for"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        testCaseAsync "one in the merge queue is pulled out" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"autoMergeRequest":null,"mergeQueueEntry":{"id":"MQE_1"}""")
                match! unmerging stub (Some "token-abc") prOne with
                | PrWatches.PrMergeDequeued _ -> ()
                | other -> failwithf "expected it dequeued, got %A" other
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "dequeuePullRequest" "leaving the queue is what was asked for"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        testCaseAsync "one not on its way in is reported, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                match! unmerging stub (Some "token-abc") prOne with
                | PrWatches.PrUnmergeUnneeded (_, already) -> Expect.stringContains already "not on its way in" "what stands"
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "one already merged is past taking back, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":false,"state":"MERGED","merged":true,"mergeStateStatus":"UNKNOWN","isMergeQueueEnabled":false,"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
                match! unmerging stub (Some "token-abc") prOne with
                | PrWatches.PrUnmergeUnneeded (_, "merged") -> ()
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "what github would not take back comes back as what github said" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"autoMergeRequest":{"mergeMethod":"SQUASH"},"mergeQueueEntry":null""")
                stub.SetMutationReply
                    200
                    """{"data":null,"errors":[{"type":"FORBIDDEN","message":"Resource not accessible by integration"}]}"""
                match! unmerging stub (Some "token-abc") prOne with
                | PrWatches.PrUnmergeRefused said -> Expect.equal said "Resource not accessible by integration" "the diagnosis, passed through"
                | other -> failwithf "expected a refusal, got %A" other
            }
    ]

let private prReadyTests =
    let readying (stub: StubGitHubApi) = GitHubPrs.readyOver stub.Url GitHubPrs.Spending.unmetered
    let mutations (stub: StubGitHubApi) =
        stub.Posted |> Seq.map snd |> Seq.filter (fun body -> body.Contains "\"query\":\"mutation") |> List.ofSeq
    let standingWhere (fields: string) =
        sprintf
            """{"data":{"repository":{"pullRequest":{"id":"PR_1",%s,"mergeStateStatus":"DRAFT","isMergeQueueEnabled":false,"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
            fields

    testList "marking a pull request ready" [
        testCaseAsync "a draft is marked ready for review" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"isDraft":true,"state":"OPEN","merged":false""")
                match! readying stub (Some "token-abc") prOne with
                | PrWatches.PrMarkedReady pr -> Expect.equal (PrRef.render pr) "octo/hello#12" "the one asked about"
                | other -> failwithf "expected it marked ready, got %A" other
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "markPullRequestReadyForReview" "undrafting is what was asked for"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        testCaseAsync "one that is not a draft is reported, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                match! readying stub (Some "token-abc") prOne with
                | PrWatches.PrReadyUnneeded (_, already) -> Expect.stringContains already "ready for review" "what stands"
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "one already merged is reported, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"isDraft":false,"state":"MERGED","merged":true""")
                match! readying stub (Some "token-abc") prOne with
                | PrWatches.PrReadyUnneeded (_, "merged") -> ()
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "what github would not undraft comes back as what github said" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"isDraft":true,"state":"OPEN","merged":false""")
                stub.SetMutationReply
                    200
                    """{"data":null,"errors":[{"type":"FORBIDDEN","message":"Resource not accessible by integration"}]}"""
                match! readying stub (Some "token-abc") prOne with
                | PrWatches.PrReadyRefused said -> Expect.equal said "Resource not accessible by integration" "the diagnosis, passed through"
                | other -> failwithf "expected a refusal, got %A" other
            }
    ]

let private prDraftTests =
    let drafting (stub: StubGitHubApi) = GitHubPrs.draftOver stub.Url GitHubPrs.Spending.unmetered
    let mutations (stub: StubGitHubApi) =
        stub.Posted |> Seq.map snd |> Seq.filter (fun body -> body.Contains "\"query\":\"mutation") |> List.ofSeq
    let standingWhere (fields: string) =
        sprintf
            """{"data":{"repository":{"pullRequest":{"id":"PR_1",%s,"mergeStateStatus":"BLOCKED","isMergeQueueEnabled":true}}}}"""
            fields

    testList "making a pull request a draft" [
        testCaseAsync "an open one is made a draft" <|
            async {
                let! stub = startStubGitHubApi ()
                match! drafting stub (Some "token-abc") prOne with
                | PrWatches.PrMarkedDraft pr -> Expect.equal (PrRef.render pr) "octo/hello#12" "the one asked about"
                | other -> failwithf "expected it drafted, got %A" other
                match mutations stub with
                | [ sent ] -> Expect.stringContains sent "convertPullRequestToDraft" "drafting is what was asked for"
                | sent -> failwithf "expected one mutation, got %A" sent
            }

        testCaseAsync "one already a draft is reported, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"isDraft":true,"state":"OPEN","merged":false,"autoMergeRequest":null,"mergeQueueEntry":null""")
                match! drafting stub (Some "token-abc") prOne with
                | PrWatches.PrDraftUnneeded (_, already) -> Expect.stringContains already "draft" "what stands"
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        // Drafting one on its way in would take it off its way in, and that is unmerge_pr's
        // act to do by name — so it is left, and nothing is asked of github.
        testCaseAsync "one armed to merge is left armed, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"isDraft":false,"state":"OPEN","merged":false,"autoMergeRequest":{"mergeMethod":"SQUASH"},"mergeQueueEntry":null""")
                match! drafting stub (Some "token-abc") prOne with
                | PrWatches.PrDraftOnItsWayIn _ -> ()
                | other -> failwithf "expected it left on its way in, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "one in the merge queue is left queued, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"isDraft":false,"state":"OPEN","merged":false,"autoMergeRequest":null,"mergeQueueEntry":{"id":"MQE_1"}""")
                match! drafting stub (Some "token-abc") prOne with
                | PrWatches.PrDraftOnItsWayIn _ -> ()
                | other -> failwithf "expected it left on its way in, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "one already merged is reported, and nothing is mutated" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (standingWhere """"isDraft":false,"state":"MERGED","merged":true,"autoMergeRequest":null,"mergeQueueEntry":null""")
                match! drafting stub (Some "token-abc") prOne with
                | PrWatches.PrDraftUnneeded (_, "merged") -> ()
                | other -> failwithf "expected nothing to do, got %A" other
                Expect.isEmpty (mutations stub) "and github was never asked"
            }

        testCaseAsync "what github would not draft comes back as what github said" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetMutationReply
                    200
                    """{"data":null,"errors":[{"type":"FORBIDDEN","message":"Resource not accessible by integration"}]}"""
                match! drafting stub (Some "token-abc") prOne with
                | PrWatches.PrDraftRefused said -> Expect.equal said "Resource not accessible by integration" "the diagnosis, passed through"
                | other -> failwithf "expected a refusal, got %A" other
            }
    ]

let private prListTests =
    let listing (stub: StubGitHubApi) = GitHubPrs.listOver stub.Url GitHubPrs.Spending.unmetered
    let octo = RepoRef.create "octo/hello" |> expect
    let answering (nodes: string list) =
        sprintf """{"data":{"repository":{"pullRequests":{"nodes":[%s]}}}}""" (String.concat "," nodes)
    let variables (stub: StubGitHubApi) =
        stub.Posted |> Seq.map snd |> Seq.last

    testList "listing a repo's pull requests" [
        testCaseAsync "each pull request comes back with what it is doing" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (
                    answering
                        [ """{"number":7,"title":"Add feature","isDraft":true,"state":"OPEN","merged":false,"headRefName":"topic","baseRefName":"master","author":{"login":"ada"},"mergeStateStatus":"DRAFT","autoMergeRequest":null,"mergeQueueEntry":null,"commits":{"nodes":[{"commit":{"statusCheckRollup":{"state":"SUCCESS"}}}]}}"""
                          """{"number":8,"title":"Other","isDraft":false,"state":"OPEN","merged":false,"headRefName":"other","baseRefName":"master","author":null,"mergeStateStatus":"DIRTY","autoMergeRequest":null,"mergeQueueEntry":{"id":"MQE_1"},"commits":{"nodes":[{"commit":{"statusCheckRollup":null}}]}}""" ])
                match! listing stub (Some "token-abc") octo (PrQuery.create None None None |> expect) with
                | Ok [ first; second ] ->
                    Expect.equal (PrRef.render first.Pr) "octo/hello#7" "the number, on the repo asked about"
                    Expect.isTrue first.Draft "a draft is a draft"
                    Expect.equal first.Checks ChecksGreen "its checks"
                    Expect.equal first.Author (Some "ada") "whose"
                    Expect.equal second.Mergeable (Some false) "a computed conflict"
                    Expect.equal second.OnItsWayIn (Some "in the merge queue") "and on its way in"
                | other -> failwithf "expected two, got %A" other
            }

        testCaseAsync "open is what github is asked for unless told otherwise" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (answering [])
                let! _ = listing stub (Some "token-abc") octo (PrQuery.create None None None |> expect)
                Expect.stringContains (variables stub) "\"states\":[\"OPEN\"]" "open ones"
            }

        testCaseAsync "all of them asks github for no state at all" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding (answering [])
                let! _ = listing stub (Some "token-abc") octo (PrQuery.create (Some "all") (Some "topic") None |> expect)
                Expect.stringContains (variables stub) "\"states\":null" "no filter is github's all"
                Expect.stringContains (variables stub) "\"head\":\"topic\"" "and the branch, as asked"
            }

        testCaseAsync "a repo the credential cannot see is not found, the way a look says it" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":null},"errors":[{"type":"NOT_FOUND","path":["repository"],"message":"Could not resolve to a Repository with the name 'octo/hello'."}]}"""
                match! listing stub (Some "token-abc") octo (PrQuery.create None None None |> expect) with
                | Error PrWatches.PrNotFound -> ()
                | other -> failwithf "expected not found, got %A" other
            }
    ]

let private prWatchVerbTests =
    let ada = PeerRef (PeerId.create "ada" |> expect)
    /// Ada watching for herself, and the agent watching on her turn: two authorities, one
    /// watcher — the second is the one that used to record the agent as the watcher.
    let adaHerself = Authority.ofAuthor (Principal.Peer (PeerId.create "ada" |> expect))
    let agentForAda = Authority.agentFor (Principal.Peer (PeerId.create "ada" |> expect))
    let adasCredential = CredentialFor.Person (Principal.Peer (PeerId.create "ada" |> expect))
    let watchSessionId = SessionId.create "pr-watch-suite" |> expect

    /// The verbs over a real log and the stub provider, wired the way SessionMain wires
    /// them: the log is the one answer to what is watched, re-read on every call.
    let serviceOver (stub: StubGitHubApi) =
        let log = Yession.Session.InMemoryEventLog.create watchSessionId (fun () -> DateTimeOffset (2026, 8, 27, 12, 0, 0, TimeSpan.Zero))
        let watchesNow () =
            async {
                let! page = log.Read None System.Int32.MaxValue
                return
                    page.Events
                    |> List.fold PrWatchesProjection.applyEvent PrWatchesProjection.empty
                    |> fun projection -> projection.Watches
            }
        let applied = ResizeArray<PrWatch list> ()
        let service =
            PrWatches.service
                GitHubPrs.provider
                (fun actor event -> async { let! _ = log.Append actor event in () })
                watchesNow
                (GitHubPrs.fetchOver stub.Url GitHubPrs.Spending.unmetered)
                (GitHubPrs.openOver stub.Url GitHubPrs.Spending.unmetered)
                (GitHubPrs.mergeOver stub.Url GitHubPrs.Spending.unmetered)
                (GitHubPrs.unmergeOver stub.Url GitHubPrs.Spending.unmetered)
                (GitHubPrs.readyOver stub.Url GitHubPrs.Spending.unmetered)
                (GitHubPrs.draftOver stub.Url GitHubPrs.Spending.unmetered)
                (GitHubPrs.listOver stub.Url GitHubPrs.Spending.unmetered)
                (fun _ -> async { return Some "token-abc" })
                applied.Add
        service, log, applied

    let eventsOf (log: Yession.Session.EventLog<SessionEvent>) =
        async {
            let! page = log.Read None System.Int32.MaxValue
            return page.Events |> List.map (fun e -> e.Event)
        }

    testList "watching a pull request" [
        testCaseAsync "a watch records what it saw, attributed to whoever asked" <|
            async {
                let! stub = startStubGitHubApi ()
                let service, log, applied = serviceOver stub
                let! outcome = service.Watch adaHerself prOne
                Expect.equal outcome (Ok "octo/hello#12 watched (open, checks green)") "it says what it found"
                match! eventsOf log with
                | [ SessionEvent.PrWatched started ] ->
                    Expect.equal (PrWatched.pr started) prOne "the pull request asked for"
                    Expect.equal (PrWatched.actor started) ada "attributed to the asker"
                    Expect.equal (PrWatched.watcher started) (Principal.Peer (PeerId.create "ada" |> expect)) "and hers to keep looking as"
                    // The validating look IS the baseline — there is no second fetch, and
                    // no window where a watch exists with nothing to compare against.
                    Expect.equal (PrWatched.initial started).State PrOpen "the state it was in"
                    Expect.equal (PrWatched.initial started).Checks ChecksGreen "and its checks"
                | events -> failwithf "expected one watch event, got %A" events
                Expect.equal (applied.Count) 1 "the poller was handed the new watch"
            }

        testCaseAsync "the agent's watch is the agent's act on the turn human's credential" <|
            async {
                // The bug this narrows out: `watch_pr` from a turn recorded the AGENT as the
                // watcher, so every poll ran on nobody's credential and the merge it noticed
                // woke a turn as the agent — which dispatched on no Claude account and failed
                // telling the person to sign in. The two halves of the act are different
                // parties, and the event carries both.
                let! stub = startStubGitHubApi ()
                let service, log, _ = serviceOver stub
                let! _ = service.Watch agentForAda prOne
                match! eventsOf log with
                | [ SessionEvent.PrWatched started ] ->
                    Expect.equal (PrWatched.actor started) ActorRef.Agent "the agent asked"
                    Expect.equal (PrWatched.watcher started) (Principal.Peer (PeerId.create "ada" |> expect)) "on Ada's credential, and it is Ada who is woken"
                | events -> failwithf "expected one watch event, got %A" events
            }

        testCaseAsync "a watch on nobody's credential is refused rather than recorded" <|
            async {
                // A repo file's boot fold acts on nobody's authority. Many acts can run that
                // way — on the session's own credential and the deployment's — but a watch
                // cannot: there would be nobody to keep looking as, and nobody to wake.
                let! stub = startStubGitHubApi ()
                let service, log, _ = serviceOver stub
                let! outcome =
                    service.Watch (Authority.configuredBy (RepoRef.create "octo/hello" |> expect) CredentialFor.Deployment) prOne
                match outcome with
                | Error message -> Expect.stringContains message "deployment's own credential" "it says why"
                | Ok said -> failwithf "expected a refusal, got %s" said
                let! events = eventsOf log
                Expect.isEmpty events "and records nothing"
            }

        testCaseAsync "watching one already watched reports it and records nothing" <|
            async {
                let! stub = startStubGitHubApi ()
                let service, log, _ = serviceOver stub
                let! _ = service.Watch adaHerself prOne
                let! again = service.Watch adaHerself prOne
                Expect.equal again (Ok "octo/hello#12 already watched (open, checks green)") "a repeated ask is a question"
                let! events = eventsOf log
                Expect.equal (List.length events) 1 "and changes nothing"
            }

        testCaseAsync "a watch that opens on a conflicted pull request says so in its report" <|
            async {
                // The #688 fault: a watch begun on an already-conflicted pull request read
                // back "(open, checks green)" and nothing said it could never merge, so the
                // watcher armed auto-merge and waited. The report is what surfaces a conflict
                // present at watch time — the transition only fires on one that develops after.
                let! stub = startStubGitHubApi ()
                stub.SetPr """{"state":"open","merged":false,"title":"Add feature","head":{"sha":"abc123"},"mergeable":false}"""
                let service, _, _ = serviceOver stub
                let! outcome = service.Watch adaHerself prOne
                Expect.equal outcome (Ok "octo/hello#12 watched (open, checks green, conflicted)") "the report names the conflict"
                let! again = service.Watch adaHerself prOne
                Expect.equal again (Ok "octo/hello#12 already watched (open, checks green, conflicted)") "and so does a repeated ask"
            }

        testCaseAsync "a pull request github cannot see is refused, and nothing is recorded" <|
            async {
                let! stub = startStubGitHubApi ()
                let service, log, _ = serviceOver stub
                stub.SetStatus 404
                let! outcome = service.Watch adaHerself prOne
                match outcome with
                | Error message ->
                    // The 404 that means "gone" and the one that means "your credential
                    // cannot reach it" are the same answer from github, so the sentence
                    // names both rather than guessing.
                    Expect.isTrue (message.Contains "cannot see") "it says github cannot see it"
                    Expect.isTrue (message.Contains "credential") "and that the credential may be why"
                | Ok said -> failwithf "expected a refusal, got %s" said
                let! events = eventsOf log
                Expect.isEmpty events "a refused watch records nothing"
            }

        testCaseAsync "opening one answers with its number and what it was called" <|
            async {
                let! stub = startStubGitHubApi ()
                let service, _, _ = serviceOver stub
                let! outcome = service.Create adaHerself topicDraft
                Expect.equal outcome (Ok "opened octo/hello#7: \"Add feature\", topic into master") "the number, and the work it names"
            }

        // Opening one is a place in the session worth coming back to, so it is a fact of its
        // own — what was opened, and who asked. It is not a watch: nothing else is recorded.
        testCaseAsync "opening one records that it was opened, by whoever asked" <|
            async {
                let! stub = startStubGitHubApi ()
                let service, log, _ = serviceOver stub
                let! _ = service.Create adaHerself topicDraft
                let! events = eventsOf log
                Expect.equal
                    (events |> List.map (function
                        | SessionEvent.PrCreated p -> Some (PrRef.render p.Pr, p.Title, p.Actor)
                        | _ -> None))
                    [ Some ("octo/hello#7", "Add feature", Authority.author adaHerself) ]
                    "one opening, and nothing else"
            }

        testCaseAsync "asking for one already open records nothing" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetOpenList """[{"number":4}]"""
                let service, log, _ = serviceOver stub
                let! _ = service.Create adaHerself topicDraft
                let! events = eventsOf log
                Expect.isEmpty events "nothing was opened"
            }

        testCaseAsync "opening one that is already open reports it rather than refusing" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetOpenList """[{"number":4}]"""
                let service, _, _ = serviceOver stub
                let! outcome = service.Create adaHerself topicDraft
                Expect.equal
                    outcome
                    (Ok "octo/hello#4 is already open from topic into master. Nothing was created")
                    "a repeated ask is a question"
            }

        testCaseAsync "what github would not open, and why, is what the caller is told" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetCreateReply
                    422
                    """{"message":"Validation Failed","errors":[{"message":"No commits between master and topic"}]}"""
                let service, _, _ = serviceOver stub
                match! service.Create adaHerself topicDraft with
                | Error said -> Expect.stringContains said "No commits between master and topic" "github's own words"
                | Ok said -> failwithf "expected a refusal, got %s" said
            }

        // A merge nobody is watching lands, or is ejected from the queue, with nothing on
        // the timeline to say so — so the verb that arms one is the verb that watches it.
        testCaseAsync "merging one begins a watch on it, as whoever asked" <|
            async {
                let! stub = startStubGitHubApi ()
                let service, log, _ = serviceOver stub
                let! outcome = service.Merge agentForAda prOne Squash
                match outcome with
                | Ok said ->
                    Expect.stringContains said "will merge when its checks pass" "what the merge did"
                    Expect.stringContains said "watched" "and that it is being watched"
                | Error e -> failwithf "expected the merge to be armed, got %s" e
                match! eventsOf log with
                | [ SessionEvent.PrWatched started ] ->
                    Expect.equal (PrWatched.watcher started) (Principal.Peer (PeerId.create "ada" |> expect)) "hers to keep looking as"
                | events -> failwithf "expected one watch, got %A" events
            }

        // The refusal carries the way out, because the tool that takes it is in the same
        // hands as the one that was refused — nobody has to be asked for a click.
        testCaseAsync "merging a draft names the tool that undrafts it, and watches nothing" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":true,"state":"OPEN","merged":false,"mergeStateStatus":"DRAFT","isMergeQueueEnabled":false,"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
                let service, log, _ = serviceOver stub
                match! service.Merge agentForAda prOne Squash with
                | Error said -> Expect.stringContains said "ready_pr" "the way out, named"
                | Ok said -> failwithf "expected a refusal, got %s" said
                let! events = eventsOf log
                Expect.isEmpty events "nothing was armed, so nothing is watched"
            }

        testCaseAsync "drafting one on its way in names the tool that takes it back" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":false,"state":"OPEN","merged":false,"mergeStateStatus":"BLOCKED","isMergeQueueEnabled":false,"autoMergeRequest":{"mergeMethod":"SQUASH"},"mergeQueueEntry":null}}}}"""
                let service, _, _ = serviceOver stub
                match! service.Draft adasCredential prOne with
                | Error said -> Expect.stringContains said "unmerge_pr" "the way out, named"
                | Ok said -> failwithf "expected a refusal, got %s" said
            }

        // A merge done at once leaves nothing after it for a watch to see, so the watch is
        // begun from a look taken BEFORE it. Its baseline is the open pull request, and the
        // poller's next look reports the merge as the transition it is.
        testCaseAsync "a merge done at once is watched from before it, so the merge is seen" <|
            async {
                let! stub = startStubGitHubApi ()
                stub.SetStanding
                    """{"data":{"repository":{"pullRequest":{"id":"PR_1","isDraft":false,"state":"OPEN","merged":false,"mergeStateStatus":"CLEAN","isMergeQueueEnabled":false,"autoMergeRequest":null,"mergeQueueEntry":null}}}}"""
                let service, log, _ = serviceOver stub
                let! outcome = service.Merge agentForAda prOne Squash
                Expect.equal outcome (Ok "octo/hello#12 merged") "done"
                match! eventsOf log with
                | [ SessionEvent.PrWatched started ] ->
                    let merged = { PrWatched.initial started with State = PrMerged }
                    Expect.equal
                        (PrTransitions.detect (PrTransitions.knownOf (PrWatched.initial started)) merged)
                        [ PrTransition.Merged ]
                        "the next look sees the merge"
                | events -> failwithf "expected one watch, got %A" events
            }

        testCaseAsync "unwatching records the stop; unwatching what is not watched refuses" <|
            async {
                let! stub = startStubGitHubApi ()
                let service, log, _ = serviceOver stub
                let! missing = service.Unwatch ada prOne
                Expect.equal missing (Error "octo/hello#12 not watched") "nothing to stop"
                let! _ = service.Watch adaHerself prOne
                let! stopped = service.Unwatch ada prOne
                Expect.equal stopped (Ok "octo/hello#12 unwatched") "stopped"
                match! eventsOf log with
                | [ SessionEvent.PrWatched _; SessionEvent.PrUnwatched stop ] ->
                    Expect.equal stop.Actor ada "attributed to whoever stopped it"
                | events -> failwithf "expected a start then a stop, got %A" events
            }
    ]

/// Reach one of `GitHubPrs.providerTools`' entries by name, the way the registry that
/// merges `Repos.ProviderTools` in does — but directly, since the merge itself is pinned
/// generically in `Tools.fs`, without GitHub.
let private invokeProviderTool (capabilities: AgentCapabilities) (name: string) (args: string) =
    match GitHubPrs.providerTools capabilities |> List.tryFind (fun (d, _) -> d.Name = name) with
    | Some (_, body) -> body args
    | None -> async { return Error (sprintf "no provider tool named %s" name) }

let private prAgentToolTests =
    testList "the create_pr/ready_pr/draft_pr/merge_pr/unmerge_pr/watch_pr/unwatch_pr agent tools" [
        // merge_pr. The method defaults on this side of the gate, so a call that names none
        // reaches the capability as a squash rather than as an absence it has to fill.
        let merging () =
            let seen = ref None
            let capabilities =
                { AgentCapabilities.none with
                    Repos =
                      { AgentCapabilities.none.Repos with
                          MergePr =
                            fun repo number method ->
                              async {
                                  seen.Value <- Some (RepoRef.value repo, number, method)
                                  return Ok { Status = CommandRan "armed"; Tool = "merge_pr"; Summary = "s"; Handle = None }
                              } } }
            capabilities, seen
        testCaseAsync "merge_pr squashes unless told otherwise" <|
            async {
                let capabilities, seen = merging ()
                let! _ = invokeProviderTool capabilities "merge_pr" """{"repo":"octo/hello","number":12}"""
                Expect.equal seen.Value (Some ("octo/hello", 12, Squash)) "the pull request, squashed"
            }
        testCaseAsync "unmerge_pr reaches the capability with the repo and the number" <|
            async {
                let mutable seen : (string * int) option = None
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              UnmergePr =
                                fun repo number ->
                                  async {
                                      seen <- Some (RepoRef.value repo, number)
                                      return Ok { Status = CommandRan "disarmed"; Tool = "unmerge_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! _ = invokeProviderTool capabilities "unmerge_pr" """{"repo":"octo/hello","number":12}"""
                Expect.equal seen (Some ("octo/hello", 12)) "the repo and the number it named"
            }
        testCaseAsync "ready_pr reaches the capability with the repo and the number" <|
            async {
                let mutable seen : (string * int) option = None
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              ReadyPr =
                                fun repo number ->
                                  async {
                                      seen <- Some (RepoRef.value repo, number)
                                      return Ok { Status = CommandRan "ready"; Tool = "ready_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! _ = invokeProviderTool capabilities "ready_pr" """{"repo":"octo/hello","number":12}"""
                Expect.equal seen (Some ("octo/hello", 12)) "the repo and the number it named"
            }
        testCaseAsync "draft_pr reaches the capability with the repo and the number" <|
            async {
                let mutable seen : (string * int) option = None
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              DraftPr =
                                fun repo number ->
                                  async {
                                      seen <- Some (RepoRef.value repo, number)
                                      return Ok { Status = CommandRan "drafted"; Tool = "draft_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! _ = invokeProviderTool capabilities "draft_pr" """{"repo":"octo/hello","number":12}"""
                Expect.equal seen (Some ("octo/hello", 12)) "the repo and the number it named"
            }
        testCaseAsync "merge_pr hands the capability the method it was given" <|
            async {
                let capabilities, seen = merging ()
                let! _ = invokeProviderTool capabilities "merge_pr" """{"repo":"octo/hello","number":12,"method":"rebase"}"""
                Expect.equal seen.Value (Some ("octo/hello", 12, Rebase)) "as written"
            }

        // create_pr. What matters at this seam is that six adjacent strings arrive as the
        // capability's own vocabulary — a draft, with the head in the head and the base in
        // the base — because a pair swapped here would open a real pull request the wrong
        // way round and no type below could tell.
        testCaseAsync "create_pr hands the capability the draft it was given" <|
            async {
                let mutable seen : PrDraft option = None
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              CreatePr =
                                fun draft ->
                                  async {
                                      seen <- Some draft
                                      return Ok { Status = CommandRan "opened"; Tool = "create_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! _ =
                    invokeProviderTool
                        capabilities
                        "create_pr"
                        """{"repo":"octo/hello","head":"topic","base":"master","title":"Add feature","body":"why","draft":true}"""
                Expect.equal (seen |> Option.map (fun d -> RepoRef.value d.Repo)) (Some "octo/hello") "the repo"
                Expect.equal (seen |> Option.map (fun d -> d.Head)) (Some "topic") "the branch the work is on"
                Expect.equal (seen |> Option.map (fun d -> d.Base)) (Some "master") "the branch it is for"
                Expect.equal (seen |> Option.map (fun d -> d.Title)) (Some "Add feature") "the title"
                Expect.equal (seen |> Option.map (fun d -> d.Body)) (Some (Some "why")) "the description"
                Expect.equal (seen |> Option.map (fun d -> d.Draft)) (Some true) "and that it is a draft"
            }

        // The two optional ones. An unmentioned `draft` must not reach the capability as a
        // draft: a pull request nobody is asked to review is a different act from one they are.
        testCaseAsync "create_pr without a body or a draft flag asks for neither" <|
            async {
                let mutable seen : PrDraft option = None
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              CreatePr =
                                fun draft ->
                                  async {
                                      seen <- Some draft
                                      return Ok { Status = CommandRan "opened"; Tool = "create_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! _ =
                    invokeProviderTool
                        capabilities
                        "create_pr"
                        """{"repo":"octo/hello","head":"topic","base":"master","title":"Add feature"}"""
                Expect.equal (seen |> Option.map (fun d -> d.Body)) (Some None) "no body is a pull request with none"
                Expect.equal (seen |> Option.map (fun d -> d.Draft)) (Some false) "and an unmentioned flag is a no"
            }

        // A draft the domain refuses is not an act: nothing is proposed, nobody is asked, and
        // the answer says which argument to fix.
        testCaseAsync "a create_pr the domain refuses never reaches the capability" <|
            async {
                let mutable asked = false
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              CreatePr =
                                fun _ ->
                                  async {
                                      asked <- true
                                      return Ok { Status = CommandRan "opened"; Tool = "create_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! answer =
                    invokeProviderTool
                        capabilities
                        "create_pr"
                        """{"repo":"octo/hello","head":"master","base":"master","title":"Add feature"}"""
                Expect.isFalse asked "the capability was never called"
                match answer with
                | Ok said -> Expect.isTrue (said.Text.Contains "nothing to merge") "and the answer says why"
                | Error e -> failwithf "expected an answer, got %s" e
            }

        testCaseAsync "watch_pr reaches the capability with the repo and the number" <|
            async {
                let mutable seen : (string * int) option = None
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              WatchPr =
                                fun repo number ->
                                  async {
                                      seen <- Some (RepoRef.value repo, number)
                                      return Ok { Status = CommandRan "watched"; Tool = "watch_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! _ = invokeProviderTool capabilities "watch_pr" """{"repo":"octo/hello","number":12}"""
                Expect.equal seen (Some ("octo/hello", 12)) "the repo and the number it named"
            }

        testCaseAsync "unwatch_pr reaches the capability with the repo and the number" <|
            async {
                let mutable seen : (string * int) option = None
                let capabilities =
                    { AgentCapabilities.none with
                        Repos =
                          { AgentCapabilities.none.Repos with
                              UnwatchPr =
                                fun repo number ->
                                  async {
                                      seen <- Some (RepoRef.value repo, number)
                                      return Ok { Status = CommandRan "unwatched"; Tool = "unwatch_pr"; Summary = "s"; Handle = None }
                                  } } }
                let! _ = invokeProviderTool capabilities "unwatch_pr" """{"repo":"octo/hello","number":12}"""
                Expect.equal seen (Some ("octo/hello", 12)) "the repo and the number it named"
            }
    ]

open Yession.App

// --- The gap between a command being accepted and the query showing it -------------------
//
// `Pending` is where the connection panels used to guess. Everything below is pure, which is
// the point of the expectation being DATA and the rule being a parameter: the wait a browser
// case can only observe by racing it is settled here, in the cheap tier, by stating it.

let private connected : CredentialRow = { Kind = StaticConnection; SignInRequired = None; Offline = OfflineChoice.Off }

let private claudeStatus session mine : ClaudePanel =
    { SessionCredential = session
      MineCredential = mine
      Owner = OwnedByUser
      AgentAvailable = true
      Models = ModelsUnknown }

let private offered =
    [ AgentModel.create (ModelId.create "example-large" |> expect) "Example Large" ]

let private githubStatus session mine : GitHubPanel =
    { SessionCredential = session; MineCredential = mine; Owner = OwnedByUser }

/// Connecting the shared credential — the command the browser case drives.
let private connectMine : ConnectionExpectation = { Scope = "mine"; Connected = true }
let private disconnectMine : ConnectionExpectation = { Scope = "mine"; Connected = false }

let private awaitingMine = Pending.Awaiting (connectMine, 1_000L)

let private panelTests =
    testList "a command waiting on the query that will show it" [
        testCase "a status that has not caught up leaves the wait standing" <| fun () ->
            Expect.equal
                (awaitingMine |> Pending.observed ClaudePanel.landed (claudeStatus None None))
                awaitingMine
                "the probe answered before the credential reached the status — not a refusal"

        testCase "the status showing what was asked for ends the wait" <| fun () ->
            Expect.equal
                (awaitingMine |> Pending.observed ClaudePanel.landed (claudeStatus None (Some connected)))
                Pending.Ready
                "the shared credential is there, which is what the command asked for"

        testCase "a credential under another scope leaves the wait standing" <| fun () ->
            Expect.equal
                (awaitingMine |> Pending.observed ClaudePanel.landed (claudeStatus (Some connected) None))
                awaitingMine
                "this session's own credential is not the one the command connected"

        testCase "a disconnect waits for the credential to GO" <| fun () ->
            Expect.equal
                (Pending.Awaiting (disconnectMine, 1_000L)
                 |> Pending.observed ClaudePanel.landed (claudeStatus None (Some connected)))
                (Pending.Awaiting (disconnectMine, 1_000L))
                "the credential is still on the status, so the disconnect has not landed"

        testCase "a disconnect lands when the status stops showing it" <| fun () ->
            Expect.equal
                (Pending.Awaiting (disconnectMine, 1_000L)
                 |> Pending.observed ClaudePanel.landed (claudeStatus None None))
                Pending.Ready
                "the credential is gone, which is what the disconnect asked for"

        testCase "the same rule reads the GitHub panel's own status" <| fun () ->
            Expect.equal
                (awaitingMine |> Pending.observed GitHubPanel.landed (githubStatus None (Some connected)))
                Pending.Ready
                "one wait, two panels — the expectation is about a scope, not about a provider"

        testCase "a wait inside its deadline stands" <| fun () ->
            Expect.equal
                (awaitingMine |> Pending.waited (1_000L + Pending.deadlineMillis - 1L))
                awaitingMine
                "still within the window the status has to arrive in"

        testCase "a wait that outlives its deadline is reported, not held" <| fun () ->
            Expect.equal
                (awaitingMine |> Pending.waited (1_000L + Pending.deadlineMillis))
                (Pending.Overdue connectMine)
                "the write was accepted and never seen — which is not the same as failing"

        testCase "a late wait is not a refusal" <| fun () ->
            Expect.equal
                (Pending.refusal (Pending.Overdue connectMine), Pending.waitingFor (Pending.Overdue connectMine))
                (None, Some (connectMine, Waiting.Late))
                "nothing was refused; what is late is named, so the panel can say it"

        testCase "a write on its way names its row from the press" <| fun () ->
            Expect.equal
                (Pending.waitingFor (Pending.Sending (Some connectMine)), Pending.waitingFor awaitingMine)
                (Some (connectMine, Waiting.Working), Some (connectMine, Waiting.Working))
                "sent or accepted, the row it is about is known"

        testCase "a write that waits for nothing names no row" <| fun () ->
            Expect.equal
                (Pending.waitingFor (Pending.Sending (None: ConnectionExpectation option)))
                None
                "a sign-in begun has no row to say it on"

        testCase "a status that arrives late still ends the wait" <| fun () ->
            Expect.equal
                (Pending.Overdue connectMine
                 |> Pending.observed ClaudePanel.landed (claudeStatus None (Some connected)))
                Pending.Ready
                "late was all it was"

        testCase "a write the status already shows has nothing to wait for" <| fun () ->
            Expect.equal
                (Pending.accepted ClaudePanel.landed connectMine 1_000L (Some (claudeStatus None (Some connected))))
                Pending.Ready
                "the frame beat the answer, and a frame that has been is not one to wait for"

        testCase "a write the status does not show yet is waited for" <| fun () ->
            Expect.equal
                (Pending.accepted ClaudePanel.landed connectMine 1_000L (Some (claudeStatus None None)),
                 Pending.accepted ClaudePanel.landed connectMine 1_000L None)
                (awaitingMine, awaitingMine)
                "a status that has not caught up, or has never spoken, starts the wait"

        testCase "the clock moves nothing when no command is in flight" <| fun () ->
            Expect.equal
                (Pending.Ready |> Pending.waited 9_999_999L)
                Pending.Ready
                "a panel with nothing of its own on the way has no deadline to miss"

        testCase "a panel with a command on the way is working" <| fun () ->
            Expect.isTrue
                (Pending.inFlight awaitingMine)
                "accepted but not yet shown is still in flight — the controls stay off the screen"

        testCase "a panel whose wait has ended is not" <| fun () ->
            Expect.isFalse
                (Pending.inFlight Pending.Ready)
                "the status has shown it; the panel is done"
    ]

/// The picker's supply is a fact about the credential, so it arrives INSIDE the status. The
/// one thing that cannot simply be replaced is a status that does not mention it — which is
/// why the rule is here, on the status, rather than at whoever dispatches one.
/// The panel wire, which is now ONE shape rather than an encoder here and a decoder there.
/// The literal is what a browser of a different build actually receives, so it is pinned as
/// a literal: a round trip alone would agree with itself however both halves moved.
let private panelWireTests =
    testList "the panel wire" [
        testCase "a claude panel is written as the browser reads it" <| fun () ->
            let panel : ClaudePanel =
                { SessionCredential = None
                  MineCredential = Some { Kind = OAuthConnection; SignInRequired = Some "expired"; Offline = OfflineChoice.Off }
                  Owner = OwnedByUser
                  AgentAvailable = true
                  Models = ModelsLoaded offered }
            Expect.equal
                (Codec.toString Reads.claudePanel panel)
                ("""{"session":null,"mine":{"kind":"oauth","signInRequired":"expired","offline":"off"},"owner":"user","""
                 + """"agent":true,"models":{"models":[{"id":"example-large","name":"Example Large"}]},"""
                 + """"modelsUnavailable":null}""")
                "the shape both sides read"

        testCase "a claude panel round-trips" <| fun () ->
            let panel : ClaudePanel =
                { SessionCredential = Some { Kind = StaticConnection; SignInRequired = None; Offline = OfflineChoice.Off }
                  MineCredential = None
                  Owner = OwnedByDeployment
                  AgentAvailable = false
                  Models = ModelsUnavailable "no account connected" }
            Expect.equal
                (Codec.toString Reads.claudePanel panel |> Codec.fromString Reads.claudePanel |> expect)
                panel
                "identical"

        testCase "a github panel round-trips" <| fun () ->
            let panel : GitHubPanel =
                { SessionCredential = None
                  MineCredential = Some { Kind = StaticConnection; SignInRequired = None; Offline = OfflineChoice.Off }
                  Owner = OwnedByDeployment }
            Expect.equal
                (Codec.toString Reads.githubPanel panel |> Codec.fromString Reads.githubPanel |> expect)
                panel
                "identical"

        // A server with no credential is a row with none, not a row with an empty one.
        testCase "an mcp panel round-trips, a server with no credential included" <| fun () ->
            let server name = McpServerName.create name |> expect
            let panel : McpPanel =
                { Rows =
                    [ { Server = server "tracker"
                        Host = "mcp.tracker.example"
                        Scope = "mine"
                        Auth = McpAuth.SignIn
                        Credential = Some { Kind = OAuthConnection; SignInRequired = Some "expired"; Offline = OfflineChoice.ThisSession } }
                      { Server = server "docs"; Host = "docs.example.org"; Scope = "session"; Auth = McpAuth.Open; Credential = None } ]
                  Owner = OwnedByUser
                  OpenAway = Some OfflineChoice.AllMySessions }
            Expect.equal
                (Codec.toString Reads.mcpPanel panel |> Codec.fromString Reads.mcpPanel |> expect)
                panel
                "identical"
            Expect.isError
                (Codec.fromString Reads.mcpPanel """{"rows":[{"server":"Not A Name","host":"x","scope":"mine"}],"owner":"user"}""")
                "a name no server may have is refused"

        // The grant as this session reads it, on the row that shows and changes it.
        testCase "a row's offline choice round-trips" <| fun () ->
            let panel : GitHubPanel =
                { SessionCredential = None
                  MineCredential = Some { Kind = OAuthConnection; SignInRequired = None; Offline = OfflineChoice.AllMySessions }
                  Owner = OwnedByUser }
            Expect.equal
                (Codec.toString Reads.githubPanel panel |> Codec.fromString Reads.githubPanel |> expect)
                panel
                "identical, grant included"

        // A session older than the grant says nothing about it, and a row must not claim
        // access the Manager does not give.
        testCase "a row that names no offline choice reads as off" <| fun () ->
            let panel =
                Codec.fromString Reads.githubPanel """{"session":null,"mine":{"kind":"oauth","signInRequired":null},"owner":"user"}"""
                |> expect
            Expect.equal
                (panel.MineCredential |> Option.map (fun row -> row.Offline))
                (Some OfflineChoice.Off)
                "off"

        testCase "a reply that mentions no models is a picker that has not been told" <| fun () ->
            let panel =
                Codec.fromString Reads.claudePanel """{"session":null,"mine":null,"owner":"user","agent":true}"""
                |> expect
            Expect.equal panel.Models ModelsUnknown "not an empty menu — `keeping` is what does not blank it"

        testCase "a catalogue of the wrong shape does not take the rows with it" <| fun () ->
            let panel =
                Codec.fromString
                    Reads.claudePanel
                    """{"session":null,"mine":{"kind":"static","signInRequired":null},"owner":"user","agent":true,"models":{"models":"not a list"}}"""
                |> expect
            Expect.equal
                panel.MineCredential
                (Some { Kind = StaticConnection; SignInRequired = None; Offline = OfflineChoice.Off })
                "the row survives a catalogue it could not read"
            Expect.isTrue
                (match panel.Models with ModelsUnavailable _ -> true | _ -> false)
                "and the picker is told why it has no list"

        testCase "a model entry with no id refuses, rather than raising" <| fun () ->
            // Reproduced before the fix: Thoth's `Decode.object` hands a missing required
            // field's builder a null and runs it anyway, so `AgentModel.create` read the id
            // back out and threw `Cannot read properties of null (reading 'fields')`.
            Expect.isTrue
                (Result.isError (Codec.fromString Reads.modelCatalogue """{"models":[{"nope":1}]}"""))
                "an entry this build cannot read is a refusal, and a refusal is a value"

        testCase "a catalogue with an unreadable entry does not take the rows with it" <| fun () ->
            let panel =
                Codec.fromString
                    Reads.claudePanel
                    """{"session":null,"mine":{"kind":"static","signInRequired":null},"owner":"user","agent":true,"models":{"models":[{"nope":1}]}}"""
                |> expect
            Expect.equal
                panel.MineCredential
                (Some { Kind = StaticConnection; SignInRequired = None; Offline = OfflineChoice.Off })
                "the row survives a catalogue it could not read"
            Expect.isTrue
                (match panel.Models with ModelsUnavailable _ -> true | _ -> false)
                "and the picker is told why it has no list"

        testCase "a decoder that raises is answered, not propagated" <| fun () ->
            // The guard the one above no longer needs, kept for the decoder nobody has yet
            // handed a hostile value. A reader dies on an exception and drops an `Error`.
            let raising : Codec<int> =
                { Encode = Encode.int
                  Decode = fun _ _ -> failwith "this decoder is broken" }
            Expect.isTrue
                (Result.isError (Codec.fromString raising "1"))
                "a broken decoder refuses the value instead of killing its reader"

        testCase "a kind this build does not know reads as static" <| fun () ->
            let panel =
                Codec.fromString Reads.claudePanel """{"mine":{"kind":"passkey","signInRequired":null},"owner":"user","agent":true}""" |> expect
            Expect.equal
                (panel.MineCredential |> Option.map (fun row -> row.Kind))
                (Some StaticConnection)
                "a credential this build cannot classify behaves as one it hands over and cannot refresh"
    ]

let private catalogueTests =
    let known = { claudeStatus None (Some connected) with Models = ModelsLoaded offered }
    testList "the picker's supply, inside the status" [
        testCase "the first panel to arrive is kept whole" <| fun () ->
            // `keeping` folds over what this client HAD, which the first time is nothing.
            let arrived = ClaudePanel.keeping None (claudeStatus None (Some connected))
            Expect.equal arrived.Models ModelsUnknown "there is no list to keep, and none is invented"

        testCase "a status that says nothing about models keeps the list the picker had" <| fun () ->
            let arrived = ClaudePanel.keeping (Some known) (claudeStatus None (Some connected))
            Expect.equal arrived.Models (ModelsLoaded offered) "silence is not an empty menu"

        testCase "a status naming a catalogue replaces the one before it" <| fun () ->
            let arrived =
                ClaudePanel.keeping (Some known) { claudeStatus None None with Models = ModelsLoaded [] }
            Expect.equal arrived.Models (ModelsLoaded []) "the provider answered, and it offers nothing"

        testCase "a status saying why there is no catalogue replaces it too" <| fun () ->
            let arrived =
                ClaudePanel.keeping (Some known) { claudeStatus None None with Models = ModelsUnavailable "no account" }
            Expect.equal
                arrived.Models
                (ModelsUnavailable "no account")
                "a reason IS an answer — the picker has to say it, not go on offering a stale list"

        testCase "everything else on an arriving status replaces what was known" <| fun () ->
            let arrived = ClaudePanel.keeping (Some known) (claudeStatus None None)
            Expect.equal arrived.MineCredential None "the credential it stopped naming is gone"

        testCase "the fold keeps the picker's list across a status that omits it" <| fun () ->
            let peer : PeerState = { PeerId = PeerId.create "catalogue-peer" |> expect; DisplayName = "Ada" }
            let model =
                ClientModel.init peer
                |> fun model -> { model with Claude = { model.Claude with Status = Some known } }
                |> Support.step (ClaudeStatusMsg (claudeStatus None (Some connected)))
            Expect.equal
                (model.Claude.Status |> Option.map (fun panel -> panel.Models))
                (Some (ModelsLoaded offered))
                "the picker is not blanked by a panel that omits it"
    ]

/// The same two rules where they actually run: folded into the client model. This is the
/// regression the browser tier could only catch by winning a race — the probe that arrives
/// before the status has caught up used to end the wait anyway, and the panel then sat on
/// what that probe happened to say.
let private panelFoldTests =
    let peer : PeerState = { PeerId = PeerId.create "panel-peer" |> expect; DisplayName = "Ada" }
    let awaiting (model: ClientModel) =
        { model with Claude = { model.Claude with Pending = awaitingMine } }
    testList "a panel's wait, folded" [
        testCase "a probe that has not caught up leaves the panel working" <| fun () ->
            let model =
                ClientModel.init peer
                |> awaiting
                |> Support.step (ClaudeStatusMsg (claudeStatus None None))
            Expect.equal model.Claude.Pending awaitingMine "the wait survives a probe that says nothing yet"

        testCase "the probe that shows the connected account ends the wait" <| fun () ->
            let model =
                ClientModel.init peer
                |> awaiting
                |> Support.step (ClaudeStatusMsg (claudeStatus None (Some connected)))
            Expect.equal model.Claude.Pending Pending.Ready "the status shows it, so the panel is done"

        testCase "one tick answers for every panel waiting at once" <| fun () ->
            let model =
                ClientModel.init peer
                |> awaiting
                |> fun model -> { model with GitHub = { model.GitHub with Pending = awaitingMine } }
                |> Support.step (PendingWaitedMsg (1_000L + Pending.deadlineMillis))
            Expect.equal model.Claude.Pending (Pending.Overdue connectMine) "claude is late"
            Expect.equal model.GitHub.Pending (Pending.Overdue connectMine) "and so is github"

        // The race itself: the status frame and the command's answer travel separately, and
        // the frame can win. The wait used to start at the answer and look at nothing, so it
        // waited for a frame that had already been, and reported it missing ten seconds on.
        testCase "a status that beats the command's answer leaves nothing to wait for" <| fun () ->
            let call : ClaudeCall =
                { Action = ClaudeAction.Token
                  Request = { Scope = "mine"; Code = None; Token = Some "sk-ant-oat01-x"; Offline = None }
                  Expect = Some connectMine }
            let model =
                ClientModel.init peer
                |> fun model -> { model with Claude = { model.Claude with Pending = Pending.Sending (Some connectMine) } }
                |> Support.step (ClaudeStatusMsg (claudeStatus None (Some connected)))
                |> Support.step (ClaudeAnsweredMsg (call, Ok None, 5_000L))
            Expect.equal model.Claude.Pending Pending.Ready "the status already shows it"

        testCase "the same for github" <| fun () ->
            let call : GitHubCall =
                { Action = GitHubAction.Token
                  Request = { Scope = "mine"; Token = Some "ghp_x"; Offline = None }
                  Expect = Some connectMine }
            let model =
                ClientModel.init peer
                |> fun model -> { model with GitHub = { model.GitHub with Pending = Pending.Sending (Some connectMine) } }
                |> Support.step (GitHubStatusMsg (githubStatus None (Some connected)))
                |> Support.step (GitHubAnsweredMsg (call, Ok None, 5_000L))
            Expect.equal model.GitHub.Pending Pending.Ready "the status already shows it"

        testCase "a status that arrives after the deadline still ends the wait" <| fun () ->
            let model =
                ClientModel.init peer
                |> awaiting
                |> Support.step (PendingWaitedMsg (1_000L + Pending.deadlineMillis))
                |> Support.step (ClaudeStatusMsg (claudeStatus None (Some connected)))
            Expect.equal model.Claude.Pending Pending.Ready "late, then shown: the panel is done"
    ]

/// What the Claude panel's presses ask the session for, decided by the reducer from the
/// fields it holds — the fields used to be read off the document at the press, where no
/// test could reach the rule refusing an empty one.
let private claudePressTests =
    let peer : PeerState = { PeerId = PeerId.create "press-peer" |> expect; DisplayName = "Ada" }
    let press (p: ClaudePress) (model: ClientModel) = ClientModel.update (ClaudePressedMsg p) model
    testList "the claude panel's presses" [
        testCase "completing with no code pasted is refused on the panel, and asks nothing" <| fun () ->
            let model, effects = ClientModel.init peer |> press ClaudePress.Complete
            Expect.equal (model.Claude.Pending, effects) (Pending.Refused "paste the code first", []) "refused here"

        testCase "a token saved goes to the scope chosen, expecting that scope to connect" <| fun () ->
            let typed =
                ClientModel.init peer
                |> Support.step (ClaudeScopeChosen "session")
                |> Support.step (ClaudeTokenTyped "sk-ant-oat01-x")
            let _, effects = press ClaudePress.SaveToken typed
            Expect.equal
                effects
                [ ClientEffect.Claude
                    { Action = ClaudeAction.Token
                      Request = { Scope = "session"; Code = None; Token = Some "sk-ant-oat01-x"; Offline = None }
                      Expect = Some { Scope = "session"; Connected = true } } ]
                "one write, for the credential slot that was chosen"

        testCase "a token sent does not stay in the field" <| fun () ->
            let model, _ = ClientModel.init peer |> Support.step (ClaudeTokenTyped "sk-ant-oat01-x") |> press ClaudePress.SaveToken
            Expect.equal model.Claude.Token "" "a secret already sent is not one to offer sending again"

        testCase "a sign-in answered with an authorize url waits on the human in that tab" <| fun () ->
            let model, effects = ClientModel.init peer |> press ClaudePress.Connect
            let call =
                match effects with
                | [ ClientEffect.Claude call ] -> call
                | other -> failwithf "expected one claude write, got %A" other
            let answered = model |> Support.step (ClaudeAnsweredMsg (call, Ok (Some "https://claude.ai/authorize"), 5_000L))
            Expect.equal answered.Claude.Flow (ClaudeAwaitingCode ("https://claude.ai/authorize", "mine")) "the flow carries the scope it began with"

        // Nothing to wait for: the Manager re-sends the statuses and the row reads the
        // grant off the next panel.
        testCase "choosing offline access asks the session to set it on the caller's own connection" <| fun () ->
            let _, effects = ClientModel.init peer |> press (ClaudePress.Offline OfflineChoice.ThisSession)
            Expect.equal
                effects
                [ ClientEffect.Claude
                    { Action = ClaudeAction.Offline
                      Request = { ClaudeRequest.scoped "mine" with Offline = Some OfflineChoice.ThisSession }
                      Expect = None } ]
                "one write, carrying the choice"

        testCase "an accepted write waits for the status from the moment it answered" <| fun () ->
            let call : ClaudeCall =
                { Action = ClaudeAction.Disconnect; Request = ClaudeRequest.scoped "mine"; Expect = Some disconnectMine }
            let model = ClientModel.init peer |> Support.step (ClaudeAnsweredMsg (call, Ok None, 5_000L))
            Expect.equal model.Claude.Pending (Pending.Awaiting (disconnectMine, 5_000L)) "the deadline runs from the answer"
    ]

/// The GitHub device flow's poll, as the model's own timer. It used to be a loop of sleeps in
/// the browser reading back whatever model it last saw; the rules it carried — ask at GitHub's
/// interval, keep the code through a bad moment, give it up only when the session says so,
/// stop once the grant lands — are the reducer's now, and reachable without a browser.
let private githubPollTests =
    let peer : PeerState = { PeerId = PeerId.create "poll-peer" |> expect; DisplayName = "Ada" }
    let begun : GitHubCall = { Action = GitHubAction.Begin; Request = GitHubRequest.scoped "mine"; Expect = None }
    let flow interval = GitHubAwaitingApproval ("ABCD-1234", "https://github.com/login/device", "mine", interval)
    let showing =
        ClientModel.init peer |> Support.step (GitHubAnsweredMsg (begun, Ok (Some (flow 5)), 1_000L))
    let polls (model: ClientModel) =
        ClientModel.timers model |> List.filter (fun timer -> List.head timer.Key = "github-poll")
    let asked = showing |> Support.step (GitHubPollDueMsg 0)
    testList "the github device flow's poll" [
        testCase "a code on screen waits GitHub's interval before asking" <| fun () ->
            Expect.equal
                (polls showing |> List.map (fun timer -> timer.After, timer.Fire))
                [ 5_000, GitHubPollDueMsg 0 ]
                "one wait, as long as GitHub asked"

        testCase "the poll that falls due asks the session, for the scope the flow began with" <| fun () ->
            Expect.equal (ClientModel.update (GitHubPollDueMsg 0) showing |> snd) [ ClientEffect.GitHubPoll (0, "mine") ] "one poll"

        testCase "a round already asked is not asked again" <| fun () ->
            Expect.equal (ClientModel.update (GitHubPollDueMsg 0) asked |> snd) [] "the first answer is still out"

        testCase "a bad moment keeps the code on screen and waits again" <| fun () ->
            let after = asked |> Support.step (GitHubPolledMsg (0, PollFailed))
            Expect.equal (after.GitHub.Flow, polls after |> List.map (fun timer -> timer.Fire)) (flow 5, [ GitHubPollDueMsg 1 ]) "the code the human may have approved stays"

        testCase "a flow the session ended takes the code away, with its reason" <| fun () ->
            let after = asked |> Support.step (GitHubPolledMsg (0, PollEnded "the code expired"))
            Expect.equal (after.GitHub.Flow, after.GitHub.Pending) (GitHubIdle, Pending.Refused "the code expired") "over, and said why"

        testCase "slow_down widens the wait" <| fun () ->
            let after = asked |> Support.step (GitHubPolledMsg (0, PollPending 10))
            Expect.equal (polls after |> List.map (fun timer -> timer.After)) [ 10_000 ] "asked less often"

        testCase "the grant landing stops the asking" <| fun () ->
            let after = asked |> Support.step (GitHubPolledMsg (0, PollConnected))
            Expect.isEmpty (polls after) "the status closes the flow; nothing more to ask"

        testCase "cancelling stops the asking" <| fun () ->
            Expect.isEmpty (polls (showing |> Support.step (GitHubFlowMsg GitHubIdle))) "no code, no poll"
    ]

/// What a listing asks for, and what it says — pure, so no capability.
let private prListingTests =
    let octo = RepoRef.create "octo/hello" |> expect
    let query state head limit = PrQuery.create state head limit |> expect
    let row number : PrWatches.PrListed =
        { Pr = PrRef.create octo number |> expect
          Title = "Add feature"
          Author = Some "ada"
          Head = "topic"
          Base = "master"
          State = PrOpen
          Draft = false
          Checks = ChecksGreen
          Mergeable = Some true
          OnItsWayIn = None }

    testList "listing pull requests" [
        testCase "a listing asks for twenty open ones unless told otherwise" <| fun () ->
            let q = query None None None
            Expect.equal (PrQuery.state q, PrQuery.head q, PrQuery.limit q) (PrListState.Open, None, 20) "open, any branch, twenty"

        testCase "a state nobody speaks is refused in words that name the ones they do" <| fun () ->
            match PrQuery.create (Some "pending") None None with
            | Error e -> Expect.stringContains e "open, closed, merged or all" "the words that work"
            | Ok _ -> failwith "expected a refusal"

        testCase "a limit past what one listing returns is refused, not clamped" <| fun () ->
            Expect.isError (PrQuery.create None None (Some 51)) "over the most"
            Expect.isError (PrQuery.create None None (Some 0)) "and under the least"

        // A draft is the fact that stopped one agent for three hours: a listing that did
        // not say so would read as "open, green, mergeable" and send it to merge_pr again.
        testCase "a draft in a listing says it is a draft" <| fun () ->
            let said = PrWatches.renderListing octo (query None None None) [ { row 875 with Draft = true } ]
            Expect.stringContains said "octo/hello#875" "which one"
            Expect.stringContains said "draft" "and that it is a draft"

        testCase "a full page says there may be more" <| fun () ->
            let said = PrWatches.renderListing octo (query None None (Some 2)) [ row 1; row 2 ]
            Expect.stringContains said "possibly more" "a page that could be all of them is not claimed to be"

        testCase "an empty listing says what it looked for" <| fun () ->
            let said = PrWatches.renderListing octo (query None (Some "topic") None) []
            Expect.stringContains said "no open pull requests on octo/hello from topic" "nothing, and where it looked"

        testCaseAsync "list_prs reaches the capability with the query it was given" <| async {
            let mutable seen : (string * PrQuery) option = None
            let capabilities =
                { AgentCapabilities.none with
                    Repos =
                      { AgentCapabilities.none.Repos with
                          ListPrs =
                            fun repo q ->
                              async {
                                  seen <- Some (RepoRef.value repo, q)
                                  return Ok "listed"
                              } } }
            let! _ = invokeProviderTool capabilities "list_prs" """{"repo":"octo/hello","state":"all","head":"topic","limit":5}"""
            match seen with
            | Some (repo, q) ->
                Expect.equal (repo, PrQuery.state q, PrQuery.head q, PrQuery.limit q) ("octo/hello", PrListState.All, Some "topic", 5) "as written"
            | None -> failwith "the capability was never reached" }

        testCaseAsync "a list_prs the domain refuses never reaches the capability" <| async {
            let mutable reached = false
            let capabilities =
                { AgentCapabilities.none with
                    Repos =
                      { AgentCapabilities.none.Repos with
                          ListPrs = fun _ _ -> async { reached <- true; return Ok "listed" } } }
            let! answer = invokeProviderTool capabilities "list_prs" """{"repo":"octo/hello","limit":500}"""
            Expect.isError answer "refused"
            Expect.isFalse reached "and nothing was asked" }
    ]


/// The beat a catch-up hangs off: its first look is the one that matters most.
let private clockTests =
    testList "Beats on the session's clock" [
        testCase "a beat from now beats at once, and then at every interval" <| fun () ->
            let clock = virtualClock (DateTimeOffset (2026, 9, 25, 0, 0, 0, TimeSpan.Zero))
            let mutable beats = 0
            let stop = Clock.everyFromNow clock.Clock (TimeSpan.FromSeconds 15.0) (fun () -> beats <- beats + 1)
            Expect.equal beats 1 "before the clock has moved at all"
            clock.Advance (TimeSpan.FromSeconds 15.0)
            Expect.equal beats 2 "and again an interval later"
            stop ()

        testCase "a plain beat waits its first interval" <| fun () ->
            let clock = virtualClock (DateTimeOffset (2026, 9, 25, 0, 0, 0, TimeSpan.Zero))
            let mutable beats = 0
            let stop = Clock.every clock.Clock (TimeSpan.FromSeconds 15.0) (fun () -> beats <- beats + 1)
            Expect.equal beats 0 "nothing until the interval has passed"
            stop ()
    ]

/// The engine every kind of watch shares, driven by a kind that is not a pull request — a
/// counter at a source — so what is pinned is the engine, and a second kind is shown to need
/// nothing but its own five parts.
let private watchEngineTests =
    let ada = Principal.Peer (PeerId.create "ada" |> expect)
    let started = DateTimeOffset (2026, 9, 25, 0, 0, 0, TimeSpan.Zero)
    /// A source whose value the case sets, and a record of what the engine recorded.
    let counterKind (source: int ref) (refusal: Watches.Refusal option ref) (recorded: ResizeArray<int * int list>) =
        { Watches.Kind.Look =
            fun _ _ _ _ _ ->
                async {
                    match refusal.Value with
                    | Some r -> return Watches.Refused r
                    | None -> return Watches.Read (source.Value, ())
                }
          Watches.Kind.Detect = fun (known: int) (fresh: int) -> if fresh <> known then [ fresh ] else []
          Watches.Kind.Advance = fun _ change -> change
          Watches.Kind.DueIn = fun _ -> 60L
          Watches.Kind.NoCursor = ()
          Watches.Kind.Readability = fun _ _ _ -> async { return () }
          Watches.Kind.Record = fun _ key _ changes -> async { recorded.Add (key, changes) } }
    /// A source that answers "nothing has changed" — the conditional reply every settled
    /// watch gets — unless the case has set a refusal.
    let quietKind (refusal: Watches.Refusal option ref) =
        { counterKind (ref 0) refusal (ResizeArray ()) with
            Watches.Kind.Look =
                fun _ _ _ _ _ ->
                    async {
                        match refusal.Value with
                        | Some r -> return Watches.Refused r
                        | None -> return Watches.Unmoved
                    } }
    let engine (kind: Watches.Kind<int, int, int, unit, int>) =
        Watches.create (fun () -> started) (fun _ -> async { return None }) (fun _ -> async { return () }) kind
    let watching (known: int) : Watches.Watch<int, int> list =
        [ { Key = 7; Watcher = ada; Known = known; Since = started } ]

    testList "The watch engine" [
        // Catch-up is not a path of its own: a process that starts over a log looks at once,
        // and compares against what the log last knew — so what moved while nothing was
        // running is found the way a routine look finds anything.
        testCaseAsync "the first look after a restart finds what moved since the log's last word" <|
            async {
                let recorded = ResizeArray ()
                let watchers = engine (counterKind (ref 5) (ref None) recorded)
                watchers.Apply (watching 3)
                let! moved = watchers.Poll ()
                Expect.isTrue moved "a query has something new to show"
                Expect.equal (List.ofSeq recorded) [ 7, [ 5 ] ] "the change from the log's 3 to the source's 5, recorded"
            }

        testCaseAsync "a watch this process has not looked at shows no reading at all" <|
            async {
                let watchers = engine (counterKind (ref 5) (ref None) (ResizeArray ()))
                watchers.Apply (watching 3)
                Expect.isNone (List.exactlyOne (watchers.Rows ())).Snapshot "the log's last word is not a reading of the world"
            }

        testCaseAsync "nothing is looked at twice within its cadence" <|
            async {
                let recorded = ResizeArray ()
                let source = ref 5
                let watchers = engine (counterKind source (ref None) recorded)
                watchers.Apply (watching 3)
                let! _ = watchers.Poll ()
                source.Value <- 9
                let! _ = watchers.Poll ()
                Expect.equal (List.ofSeq recorded) [ 7, [ 5 ] ] "not due again until its cadence says"
            }

        testCaseAsync "a hold the source named is kept, pokes included" <|
            async {
                let recorded = ResizeArray ()
                let refusal = ref (Some { Watches.Refusal.Health = "rate limited"; Watches.Refusal.HoldUntilEpoch = Some (started.ToUnixTimeSeconds () + 600L); Watches.Refusal.CredentialRejected = false })
                let watchers = engine (counterKind (ref 5) refusal recorded)
                watchers.Apply (watching 3)
                let! _ = watchers.Poll ()
                refusal.Value <- None
                let! _ = watchers.Poke (fun _ -> true)
                Expect.isEmpty (List.ofSeq recorded) "nothing asked inside the window the source named"
                Expect.equal (List.exactlyOne (watchers.Rows ())).Health (Some "rate limited") "and the reason is what the row says"
            }

        // The health set by a failure is cleared by the next look that WORKED, and a look
        // answering "nothing has changed" is one of those. It used not to count, and one
        // transient refusal was therefore permanent: every later look at a settled watch is
        // conditional and answers not-modified, so nothing after the failure reached the
        // branch that clears it, and the row said `unreachable` until the process restarted.
        testCaseAsync "a watch that failed once is readable again when the source says nothing has changed" <|
            async {
                let refusal =
                    ref (Some { Watches.Refusal.Health = "github answered 502"
                                Watches.Refusal.HoldUntilEpoch = None
                                Watches.Refusal.CredentialRejected = false })
                let watchers = engine (quietKind refusal)
                watchers.Apply (watching 3)
                let! _ = watchers.Poll ()
                Expect.equal (List.exactlyOne (watchers.Rows ())).Health (Some "github answered 502") "the failure is what the row says"
                refusal.Value <- None
                let! moved = watchers.Poke (fun _ -> true)
                Expect.isTrue moved "the row has something new to show"
                Expect.isNone (List.exactlyOne (watchers.Rows ())).Health "a source that answered is a source that was reached"
            }
    ]

// The page a provider's redirect lands on. What it says includes words the PROVIDER chose
// (`error_description` is whatever the redirect carried), so two things hold however the page
// is drawn: those words arrive as text, and the browser is told to run nothing here even if
// some words ever did not. The route sends this value and no other (`connectionsCallbackPage`
// is private), so what it is asserted of is what goes out.
let private callbackPageTests =
    testList "The connections callback page" [
        let provider = "<script>alert(1)</script>\"onerror=\"alert(2)"

        testCase "words the provider sent arrive as text, not as markup" <| fun () ->
            let _, page = ProcessManager.connectionsCallbackResponse "Sign-in failed" provider
            Expect.isFalse (page.Contains "<script") "no script element is made from them"
            Expect.stringContains page "&lt;script&gt;" "and they are still there to read"

        testCase "a title arrives as text, not as markup" <| fun () ->
            let _, page = ProcessManager.connectionsCallbackResponse provider "Close this tab."
            Expect.isFalse (page.Contains "<script") "no script element is made from it"
            Expect.stringContains page "&lt;script&gt;" "and it is still there to read"

        testCase "the page is sent with a policy that lets no script run" <| fun () ->
            let headers, _ = ProcessManager.connectionsCallbackResponse "Sign-in failed" provider
            let policy =
                headers
                |> List.tryPick (fun header ->
                    if ResponseHeader.name header = "content-security-policy" then Some (ResponseHeader.value header) else None)
            Expect.isSome policy "the page travels with a content-security-policy"
            let sources (directive: string) =
                policy.Value.Split ';'
                |> Array.map (fun d -> d.Trim().Split ' ')
                |> Array.tryPick (fun parts -> if parts.[0] = directive then Some (Array.skip 1 parts) else None)
            // Script falls back to `default-src` where no `script-src` says otherwise.
            Expect.equal
                (sources "script-src" |> Option.orElse (sources "default-src"))
                (Some [| "'none'" |])
                "script may come from nowhere"
    ]

let tests =
    testList "Connections" [
        clockTests
        watchEngineTests
        panelTests
        panelFoldTests
        claudePressTests
        githubPollTests
        panelWireTests
        catalogueTests
        callbackPageTests
        codecTests
        flowTests
        wireTests
        observationTests
        arrivalTests
        ownConnectionTests
        openAwayTests
        claudeTests
        githubTests
        prPollTests
        prHookTests
        prWakeTests
        prAgentToolTests
        prListingTests
        Tag.needs "Broker service" [ Tag.Ports ] (fun () -> brokerTests)
        Tag.needs "Connection control routes" [ Tag.Ports ] (fun () -> routeTests)
        Tag.needs "Offline grant control route" [ Tag.Ports ] (fun () -> offlineRouteTests)
        Tag.needs "Declared mcp servers on the control routes" [ Tag.Ports ] (fun () -> mcpServerRouteTests)
        Tag.needs "Open servers' grant on the control routes" [ Tag.Ports ] (fun () -> openAwayRouteTests)
        Tag.needs "GitHub sign-in routes" [ Tag.Ports ] (fun () -> githubRouteTests)
        Tag.needs "Pull request endpoints" [ Tag.Ports ] (fun () -> prFetchTests)
        Tag.needs "What a look spends" [ Tag.Ports ] (fun () -> prBudgetTests)
        Tag.needs "Whose credential a look spends" [ Tag.Ports ] (fun () -> prCredentialTests)
        Tag.needs "Opening a pull request" [ Tag.Ports ] (fun () -> prCreateTests)
        Tag.needs "Merging a pull request" [ Tag.Ports ] (fun () -> prMergeTests)
        Tag.needs "Taking a pull request back" [ Tag.Ports ] (fun () -> prUnmergeTests)
        Tag.needs "Marking a pull request ready" [ Tag.Ports ] (fun () -> prReadyTests)
        Tag.needs "Making a pull request a draft" [ Tag.Ports ] (fun () -> prDraftTests)
        Tag.needs "Listing a repo's pull requests" [ Tag.Ports ] (fun () -> prListTests)
        Tag.needs "Watching a pull request" [ Tag.Ports ] (fun () -> prWatchVerbTests)
        Tag.needs "Per-actor credentials E2E" [ Tag.Ports; Tag.Native ] (fun () -> e2eTests)
    ]
