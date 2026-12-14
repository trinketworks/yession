module Yession.Host.McpDial

// How a url a PERSON named is reached: a person's MCP server, and every endpoint its sign-in
// leads to. One rule for both ends of the product that dial one — the session's turns and
// adds (`McpClient`, `McpConnect`), and the Manager's broker, which posts to the token and
// registration endpoints a person's server named (`Broker`) — so neither can drift into
// judging an answer the other would refuse.
//
// The rule itself is the Domain's (`McpPeoplePolicy`, `McpPeopleDial`, `McpRoute`), pure and
// tested with no network. What lives here is the part that needs one: asking this host's
// resolver, reading whether a proxy carries the request, and sending by the route decided.

open Fable.Core
open Yession.Domain.Access

/// This host's resolver, as a dial asks it: every address the name answers with.
let lookup (name: string) : Async<Result<string list, string>> =
    async {
        try
            let! addresses = Interop.awaitPromise (Fable.NodeExtras.Dns.addressesOf name)
            return Ok (List.ofArray addresses)
        with error -> return Error error.Message
    }

/// Whether this process's proxy settings send a request to `url` through a proxy, which then
/// resolves the name itself (`ProxyEnvironment.carries`).
let proxied (url: string) : bool = ProxyEnvironment.carries (Http.proxyEnvironment ()) url

/// Whether a person-named url may be dialled now, and how (`McpRoute.decide`). Its name is
/// looked up (`lookup`) and every address it answers is judged (`McpPeopleDial.judge`), so a
/// public name that points at this host's own network is refused unless the operator opened
/// it. A dial no proxy carries (`proxied`) is then pinned to the addresses judged, and a name
/// that does not resolve here is refused rather than left to the dial to resolve: the dial
/// would be asking the resolver again, and its second answer is the one nobody judged.
///
/// Through a proxy the proxy resolves the name, so the request goes as written. An answer
/// here is still judged when there is one, but the proxy's own resolver decides what it
/// reaches; what its networks hold is the operator's to keep it from, as srt's does.
let routeFor
    (policy: McpPeoplePolicy)
    (proxied: string -> bool)
    (lookup: string -> Async<Result<string list, string>>)
    (url: string)
    : Async<Result<McpRoute, McpUrlRefusal>> =
    async {
        match McpPeopleDial.nameToResolve url with
        | None -> return Ok McpRoute.AsWritten
        | Some name ->
            let! looked = lookup name
            return McpRoute.decide policy url (proxied url) looked
    }

/// One request by the route decided for it: as the url is written, which is every url the
/// session or the operator named and a person's whose host is an address or whose request a
/// proxy carries, or pinned to the addresses a person's url's name was judged at
/// (`McpRoute.decide`).
let sendOver
    (route: McpRoute)
    (verb: Fetch.Types.HttpMethod)
    (url: string)
    (headers: (string * string) list)
    (body: string option)
    : Async<Http.Attempt<string>> =
    match route with
    | McpRoute.AsWritten ->
        Http.text
            url
            [ yield Fetch.Types.RequestProperties.Method verb
              yield Http.headers headers
              match body with
              | Some text -> yield Fetch.Types.RequestProperties.Body (U3.Case3 text)
              | None -> () ]
    | McpRoute.Pinned addresses ->
        Http.textOver
            (Http.Transport.Pinned addresses)
            url
            ({ Method = verb
               Headers = headers
               Body = body
               Signal = None }
             : Http.Request)
