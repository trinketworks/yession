module Yession.Tests.Requests

// What this host puts on the wire when it asks something, and what it makes of the answer.
//
// Every case here was, until recently, a line inside an `[<Emit>]` string: the header a
// credential rides on, the two content types an MCP POST offers, the status that means a
// provider restarted rather than failed, what a rejected `fetch` is reported as. None of it
// was type-checked and none of it was reachable — emit code exists only under Fable, and the
// decisions were nested inside a JS program no test could call.
//
// They are ordinary F# functions now (`app/Http.fs` and the five modules over it), so they
// are asked here, in the cheap tier, with no socket and no provider. The tier is the point:
// a header dialect that a `Ports` suite proves once against a stub server is proved on a run
// almost nobody does, while the rule it encodes changes in an afternoon.
//
// What stays on the wire, and stays under `Ports`, is everything these do not settle: that a
// paged reply arrives whole, that a route is shut to the wrong person, that a real provider
// accepts what is sent. Those are conversations; these are the decisions taken before one.

open Fable.Pyxpecto
open Yession.Domain
open Yession.Codecs
open Yession.Host
open Yession.App.Codecs
open Yession.Host.PrWatches

/// One header's value, or `None` when a request does not carry it. Every assertion below
/// reads a request this way rather than comparing whole lists: what matters is that a named
/// header is present with the right value, not what else is beside it or in what order.
let private valueOf (name: string) (request: (string * string) list) : string option =
    request |> List.tryPick (fun (header, value) -> if header = name then Some value else None)

// --- what a request never arriving is reported as -----------------------------------------

let private reasonTests =
    testList "a request that never arrived" [

        testCase "is reported as what the rejection said" <| fun () ->
            Expect.equal (Http.reasonOf (exn "fetch failed")) "fetch failed" "the message is the reason"
    ]

// --- the MCP POST -------------------------------------------------------------------------

let private mcpTests =
    testList "a JSON-RPC POST to a declared MCP server" [

        // Streamable HTTP lets the server pick, so a client that named one would work
        // against half of them.
        testCase "offers both content types the spec lets a server answer with" <| fun () ->
            Expect.equal
                (valueOf "accept" (McpClient.postHeaders "" ""))
                (Some "application/json, text/event-stream")
                "json and an SSE stream, both offered"

        testCase "quotes a session back only once a server has named one" <| fun () ->
            Expect.equal (valueOf "mcp-session-id" (McpClient.postHeaders "" "2025-06-18")) None "nothing to quote yet"
            Expect.equal
                (valueOf "mcp-session-id" (McpClient.postHeaders "sess-1" "2025-06-18"))
                (Some "sess-1")
                "and every request after it carries what the server said"

        testCase "names the protocol version only when there is one to name" <| fun () ->
            Expect.equal (valueOf "mcp-protocol-version" (McpClient.postHeaders "sess-1" "")) None "none declared"
            Expect.equal
                (valueOf "mcp-protocol-version" (McpClient.postHeaders "sess-1" "2025-06-18"))
                (Some "2025-06-18")
                "the version this client speaks"

        testCase "a 2xx is a frame to read" <| fun () ->
            Expect.equal (McpClient.postFailure true 200 "") None "nothing failed"

        // Not a failure to report: the caller a level up re-handshakes on this and retries,
        // which is the only thing that makes a restarted provider recoverable.
        testCase "a 404 is a restarted provider rather than a failure" <| fun () ->
            Expect.equal (McpClient.postFailure true 404 "") (Some "404") "said as the code the caller matches on"

        testCase "any other error status is reported as the status" <| fun () ->
            Expect.equal (McpClient.postFailure true 500 "") (Some "the server answered 500") "what the server said"

        testCase "a request that never arrived is reported as why" <| fun () ->
            Expect.equal (McpClient.postFailure false 0 "connect ECONNREFUSED") (Some "connect ECONNREFUSED") "the reason"
    ]

// --- the Claude model catalogue -------------------------------------------------------------

let private claudeTests =
    testList "a model catalogue lookup" [

        testCase "an api key authenticates with x-api-key" <| fun () ->
            let sent = List.ofArray (ClaudeConnection.headersFor ("ANTHROPIC_API_KEY", "sk-ant-api03-x"))
            Expect.equal (valueOf "x-api-key" sent) (Some "sk-ant-api03-x") "the console dialect"
            Expect.equal (valueOf "authorization" sent) None "and never a bearer beside it"

        testCase "an oauth access token authenticates with a bearer and the beta opt-in" <| fun () ->
            let sent = List.ofArray (ClaudeConnection.headersFor ("CLAUDE_CODE_OAUTH_TOKEN", "at-1"))
            Expect.equal (valueOf "authorization" sent) (Some "Bearer at-1") "the oauth dialect"
            Expect.equal (valueOf "anthropic-beta" sent) (Some "oauth-2025-04-20") "what Claude Code's own client sends"
            Expect.equal (valueOf "x-api-key" sent) None "and never a console key beside it"

        testCase "either dialect declares which api version it speaks" <| fun () ->
            for envVar in [ "ANTHROPIC_API_KEY"; "CLAUDE_CODE_OAUTH_TOKEN" ] do
                Expect.equal
                    (valueOf "anthropic-version" (List.ofArray (ClaudeConnection.headersFor (envVar, "x"))))
                    (Some "2023-06-01")
                    "the version this session was written against"
    ]

// --- GitHub ----------------------------------------------------------------------------------

let private githubRequestTests =
    testList "a request to GitHub" [

        // GitHub refuses a request with no user agent outright, and answers an unversioned
        // one with whatever its API means today.
        testCase "says who is asking and which api version it speaks" <| fun () ->
            let sent = GitHubPrs.sentHeaders ""
            Expect.equal (valueOf "user-agent" sent) (Some "yession") "GitHub refuses a request without one"
            Expect.equal (valueOf "accept" sent) (Some "application/vnd.github+json") "the versioned media type"
            Expect.equal (valueOf "x-github-api-version" sent) (Some "2022-11-28") "the API this side was written against"

        testCase "carries a bearer only when there is a credential" <| fun () ->
            Expect.equal (valueOf "authorization" (GitHubPrs.sentHeaders "")) None "anonymous, which GitHub still answers"
            Expect.equal (valueOf "authorization" (GitHubPrs.sentHeaders "ghp_x")) (Some "Bearer ghp_x") "on this credential"

        // A first look has no ETag, and `if-none-match: ` is a condition on the empty string
        // rather than an absent condition.
        testCase "quotes an etag back only when the caller has one" <| fun () ->
            Expect.equal (valueOf "if-none-match" (GitHubPrs.conditionalHeaders "ghp_x" "")) None "a first look"
            Expect.equal
                (valueOf "if-none-match" (GitHubPrs.conditionalHeaders "ghp_x" "W/\"abc\""))
                (Some "W/\"abc\"")
                "so an unchanged resource costs a 304 rather than a body"

        // `GitHubPrs` and `GitHubRepos` each own what they know about the provider, so these
        // three headers are written twice on purpose. This is what says the two copies are
        // one decision: change how this session presents itself, and change it in both.
        testCase "presents itself identically whichever endpoint family is asking" <| fun () ->
            Expect.equal (GitHubRepos.sentHeaders "ghp_x") (GitHubPrs.sentHeaders "ghp_x") "one session, one introduction"

        // GitHub's OAuth endpoints answer form-encoded unless asked for JSON, and the
        // device flow's whole reply — the code pair, the interval, the grant — is read as
        // JSON, so this header is what makes any of it decodable.
        testCase "the device flow asks github's oauth endpoints for json" <| fun () ->
            Expect.equal (valueOf "accept" GitHubConnection.deviceFlowHeaders) (Some "application/json") "asked for"
            Expect.equal (valueOf "content-type" GitHubConnection.deviceFlowHeaders) (Some "application/json") "and sent"

        // The credential IS the question these two endpoints ask, so there is nothing to
        // send them without one.
        testCase "the credential check always carries the bearer" <| fun () ->
            Expect.equal
                (valueOf "authorization" (GitHubConnection.userHeaders "ghp_x"))
                (Some "Bearer ghp_x")
                "asking GitHub whether it still accepts this"
    ]

let private githubStatusTests =
    testList "what a status GitHub answered with means" [

        testCase "a 401 is the credential" <| fun () ->
            Expect.equal (GitHubPrs.failureAt 401 "" "" "") PrUnauthorized "the credential is dead"

        testCase "a 404 is something this credential cannot see" <| fun () ->
            Expect.equal (GitHubPrs.failureAt 404 "" "" "") PrNotFound "GitHub says this for absent and for hidden alike"

        // A 403 used to be read as a rate limit whatever it said, so a credential missing a
        // scope was told to wait for a window that would change nothing, and a watch on it
        // held off fifteen minutes at a time.
        testCase "a 403 with allowance left is a refusal, not a wait" <| fun () ->
            Expect.equal
                (GitHubPrs.failureAt 403 "" "4999" """{"message":"Resource not accessible by integration"}""")
                PrForbidden
                "the credential works and may not do this"

        testCase "a 403 with the allowance spent is a rate limit" <| fun () ->
            Expect.equal (GitHubPrs.failureAt 403 "" "0" "") (PrRateLimited (None, "403, 0 left")) "the primary budget is gone, and it says so"

        // A secondary limit leaves the primary budget untouched, so the remaining count says
        // nothing; GitHub names it in the message instead. Which of the two it was is the
        // first question about a watch that went unreadable, so the refusal keeps it.
        testCase "a secondary rate limit's 403 is a rate limit, and says it was the secondary one" <| fun () ->
            Expect.equal
                (GitHubPrs.failureAt 403 "" "4000" """{"message":"You have exceeded a secondary rate limit."}""")
                (PrRateLimited (None, "403, a secondary limit, 4000 left"))
                "it says so in the message"

        testCase "a 429 is a rate limit" <| fun () ->
            Expect.equal (GitHubPrs.failureAt 429 "" "" "") (PrRateLimited (None, "429")) "too many, whatever else"

        testCase "a rate limit carries the window it ends at, when GitHub named one" <| fun () ->
            Expect.equal (GitHubPrs.failureAt 429 "1770000000" "" "") (PrRateLimited (Some 1770000000L, "429")) "the reset epoch"

        // Read as an `Int32` this parsed as nothing, so the hold fell back to a fixed window
        // and the number GitHub actually named was discarded — on every reply, from January
        // 2038 on, with nothing saying the reading had stopped working. 2147483648 is the
        // first second an `int` cannot hold.
        testCase "a reset window past 2038 is read, not dropped" <| fun () ->
            Expect.equal
                (GitHubPrs.failureAt 429 "2147483648" "" "")
                (PrRateLimited (Some 2147483648L, "429"))
                "the second after Int32.MaxValue"

        testCase "any other status is reported as what GitHub answered" <| fun () ->
            Expect.equal (GitHubPrs.failureAt 502 "" "" "") (PrUnreachable "github answered 502") "a gateway between us"

        // One reading of a status, spoken in a picker's words: the listing is a projection of
        // the look's, so the two cannot disagree about which 403 is which.
        testCase "a listing reads a status the way a look does" <| fun () ->
            Expect.equal (GitHubRepos.failureAt 403 "4999" "") GitHubRepos.Forbidden "the same refusal"

        // A reply that arrived and did not decode is not a host that could not be reached,
        // and the two sentences send a person to different places: one to their network,
        // one to the payload. They were one case, so a 200 full of unexpected JSON told
        // everybody GitHub was down.
        testCase "a reply that could not be read says so, not that GitHub was unreachable" <| fun () ->
            let said = GitHubRepos.LookupFailure.describe (GitHubRepos.Unreadable "Expecting an object at $")
            Expect.stringContains said "could not read" "what actually failed"
            Expect.isFalse (said.Contains "could not be reached") "not a network fault"

        testCase "a host that could not be reached still says that" <| fun () ->
            let said = GitHubRepos.LookupFailure.describe (GitHubRepos.Unreachable "ECONNREFUSED")
            Expect.stringContains said "could not be reached" "the other half of the pair"
    ]

// --- the signalling exchange ---------------------------------------------------------------

/// A session description with a newline in it, because a real one is a multi-line block and
/// an escape that changed would change the wire as surely as a renamed field.
let private sampleSdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n"

let private signallingTests =
    testList "a session description on the signalling wire" [

        // The bytes, not the shape. Both ends of this exchange are somebody else's — a
        // browser handing the answer to `setRemoteDescription`, or a Node peer's own
        // decoder — so what is pinned here is what they will read: the two field names,
        // in the order they have always been written, with nothing else beside them.
        testCase "is offered as its type and its sdp, and nothing else" <| fun () ->
            let answer : SdpMessage = { Kind = SdpKind.Answer; Sdp = sampleSdp }
            let json = Codec.toString Sdp.message answer
            Expect.equal
                json
                """{"type":"answer","sdp":"v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n"}"""
                "the answer a peer reads"

        // The other half of the same declaration: that what this host writes is what it
        // reads. The two used to be written apart — an anonymous record on the way out, a
        // decoder on the way in — and nothing compared them.
        testCase "reads back as the description that was offered" <| fun () ->
            let message : SdpMessage = { Kind = SdpKind.Offer; Sdp = sampleSdp }
            Expect.equal
                (Sdp.parse (Codec.toString Sdp.message message))
                (Some message)
                "the same description"

        // A kind neither end of this exchange can act on is not a description at all. The
        // browser's own type has two more (`pranswer`, `rollback`), and before the App owned
        // this shape the Session decoded any word here and handed it to libdatachannel.
        testCase "a description that is neither an offer nor an answer is refused" <| fun () ->
            Expect.equal
                (Sdp.parse """{"type":"pranswer","sdp":"v=0\r\n"}""")
                None
                "not an offer or an answer"
    ]

// --- the /me probe ---------------------------------------------------------------------------

let private meProbeTests =
    testList "the /me answer" [

        // The Session encodes this answer and the App decodes it, through the one codec the App
        // owns. What is pinned is that the answer survives the trip whole.
        testCase "reads back as the answer that was given" <| fun () ->
            let answer : MeProbe.Response =
                { PeerToken = "token"; Sub = "user-1"; Attributed = true; DisplayName = Some "Grace" }
            Expect.equal (MeProbe.ofJson (MeProbe.toJson answer)) (Ok answer) "the same answer"

        // The 401's answer is the address a page signs in at in the background, so what is
        // pinned is that the address arrives as it was sent, query and all.
        testCase "a refusal reads back as the authorize address it named" <| fun () ->
            let refusal : MeRefusal.Response =
                { Authorize = "http://127.0.0.1:8321/authorize?client_id=c&state=s%2B1&response_mode=body" }
            Expect.equal (MeRefusal.ofJson (MeRefusal.toJson refusal)) (Ok refusal) "the same address"

        // Unattributed access has no name to give, and saying so must not read back as a name
        // that is empty.
        testCase "an answer with no name reads back as no name" <| fun () ->
            let answer : MeProbe.Response =
                { PeerToken = "token"; Sub = "shared"; Attributed = false; DisplayName = None }
            Expect.equal
                (MeProbe.ofJson (MeProbe.toJson answer) |> Result.map (fun r -> r.DisplayName))
                (Ok None)
                "no name"
    ]

// --- the service worker's config ------------------------------------------------------------

let private workerConfigTests =
    testList "the service worker's config" [

        // The session encodes what only it knows about a build and the worker bundle decodes
        // it, through the one codec the App owns. What is pinned is that the build arrives
        // whole — its digest names the cache, so a config that lost or reordered anything would
        // keep the wrong set, or the right set under the wrong build.
        testCase "reads back as the config that was served" <| fun () ->
            let config : WorkerConfig.Config =
                { WorkerConfig.Config.Build = "AbCdEf012345"
                  Shell = "./"
                  Assets = "assets/"
                  Keep = [ "./assets/AbCdEf012345/client.js"; "./assets/AbCdEf012345/app.css" ] }
            Expect.equal (WorkerConfig.ofJson (WorkerConfig.toJson config)) (Ok config) "the same config"

        // A worker that cannot read which build it belongs to must refuse to start rather than
        // guess: a config missing its build is refused, never defaulted to a cache named for
        // nothing.
        testCase "a config without a build is refused" <| fun () ->
            Expect.isError
                (WorkerConfig.ofJson """{"shell":"./","assets":"assets/","keep":[]}""")
                "no build, no config"
    ]

let tests =
    testList
        "Requests"
        [ reasonTests; mcpTests; claudeTests; githubRequestTests; githubStatusTests; signallingTests; meProbeTests
          workerConfigTests ]

// --- through the proxy the environment names ----------------------------------------------

/// What every request below asks for: a `.invalid` host, which no resolver answers, so a
/// request that went direct fails at DNS and never reaches a proxy.
let private probe () : Async<Http.Attempt<string>> =
    Http.text "https://proxy-probe.invalid/" [ Http.deadline 5000.0 ]

/// An environment that names `proxy` for https and exempts nothing from it.
let private proxiedThrough (proxy: string) : (string * string option) list =
    [ "HTTPS_PROXY", Some proxy; "https_proxy", Some proxy; "NO_PROXY", None; "no_proxy", None ]

/// An environment that names no proxy at all, as a CI runner's does.
let private unproxied : (string * string option) list =
    [ for name in [ "HTTPS_PROXY"; "https_proxy"; "HTTP_PROXY"; "http_proxy"; "NO_PROXY"; "no_proxy" ] -> name, None ]

/// A stand-in proxy, listening: it counts the connections it is asked to carry and refuses
/// each one, so nothing leaves this machine. Answers its address, the count, and the server
/// for the case to close.
let private countingProxy () : Async<string * int ref * Fable.NodeExtras.NetServer> =
    async {
        let carried = ref 0
        let proxy =
            Fable.NodeExtras.NetServers.createNetServerAnswering (fun connection ->
                carried.Value <- carried.Value + 1
                connection.close "HTTP/1.1 502 Bad Gateway\r\n\r\n")
        do! Async.FromContinuations (fun (listening, _, _) -> proxy.listen (0, "127.0.0.1", listening))
        return sprintf "http://127.0.0.1:%d" (Fable.NodeExtras.NetServers.boundPort proxy), carried, proxy
    }

let private proxyTests =
    testList "a request through the environment's proxy" [

        testCaseAsync "goes through the proxy HTTPS_PROXY names" <|
            async {
                let! at, carried, proxy = countingProxy ()
                try
                    let! _ = Support.withEnv (proxiedThrough at) probe
                    ()
                finally
                    proxy.close ()
                Expect.equal carried.Value 1 "the request was carried by the proxy, not sent direct"
            }

        // Every case runs in one process, under one dispatcher. Where the environment names no
        // proxy, as on CI's runners, a proxy a case followed went on carrying every request
        // after the case had put the environment back and closed it. The next case to reach
        // the internet reached the closed port: release run 39099760483 lost both cases of
        // "The merge queue, for real" to "fetch failed" that way.
        testCaseAsync "goes direct again once the environment names no proxy" <|
            async {
                let! at, carried, proxy = countingProxy ()
                try
                    do!
                        Support.withEnv unproxied (fun () ->
                            async {
                                let! _ = Support.withEnv (proxiedThrough at) probe
                                let! _ = probe ()
                                ()
                            })
                finally
                    proxy.close ()
                Expect.equal carried.Value 1 "only the request made while HTTPS_PROXY named the proxy was carried by it"
            }

        // Nothing listens on port 1: a proxy the environment names after it has gone. That
        // request failed with "fetch failed" and nothing else, the same words a host that does
        // not exist fails with.
        testCaseAsync "names the address that refused it when the proxy is gone" <|
            async {
                match! Support.withEnv (proxiedThrough "http://127.0.0.1:1") probe with
                | Http.Unreachable reason ->
                    Expect.stringContains reason "127.0.0.1:1" "the reason says where the request was refused"
                | Http.Answered (response, _) -> failwithf "nothing listens on port 1, yet it answered %d" response.Status
            }
    ]

let portsTests = testList "Requests over a socket" [ proxyTests ]
