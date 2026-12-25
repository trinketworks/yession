module Yession.Tests.Summaries

// Writing a few words, at the provider end of the `Summarize` seam.
//
// The domain's half — what to ask about a chapter, and what may be made of an answer — is
// pinned where it costs nothing (`Domain.fs`). What only a real request settles is the shape
// of the conversation with the provider: what is sent, how the credential presents itself,
// and which of the several ways an answer can be useless are told apart. All three are
// invisible to any in-memory stand-in, because all three ARE the HTTP.
//
// Ports, for that reason.
//
// That is the request for a NAME. An account of a conversation is written by the agent
// runner, and what its query is told and what is read off it are pinned beside the turn's
// (`Agent.fs`, "The account of a conversation, by the runner").

open Fable.Core
open Fable.NodeExtras
open Fable.Pyxpecto
open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Chat
open Yession.Domain.Sandboxes
open Yession.App
open Yession.Host

/// Start a server on a free port and answer with `handler`, which sees the request.
let private serving (handler: IncomingMessage -> ServerResponse -> unit) =
    async {
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return sprintf "http://127.0.0.1:%d" (serverPort listening), server
    }

let private json (res: ServerResponse) (status: int) (body: string) =
    res.writeHead (status, [ ResponseHeader.ContentType "application/json" ])
    res.``end`` body

/// The request body, accumulated across `data` and handed over on `end` — a Node stream read
/// the way `OtlpStub` reads the same one, with the accumulator in F# rather than in a string
/// no compiler looks at.
let private onBody (req: IncomingMessage) (f: string -> unit) : unit = Interop.readBody req f

/// A provider that answers every ask with `said`, and records what it was asked.
let private answering (said: string) (seen: ResizeArray<string>) =
    fun (req: IncomingMessage) (res: ServerResponse) ->
        onBody req (fun body ->
            seen.Add body
            json res 200 (sprintf """{"content":[{"type":"text","text":"%s"}],"stop_reason":"end_turn"}""" said))

let private ask (lines: string list) : SummaryAsk =
    { Kind = SummaryKind.Name; Task = "Name this part of a working session."; Lines = lines; Budget = 48 }

/// An ask for the account of a conversation, which the request for a name does not answer.
let private account (lines: string list) : SummaryAsk =
    { Kind = SummaryKind.Account; Task = "Write the account of this session."; Lines = lines; Budget = 16000 }

/// A provider that answers every ask with `said` and stops for `reason`.
let private stoppingFor (reason: string) (said: string) =
    fun (_: IncomingMessage) (res: ServerResponse) ->
        json res 200 (sprintf """{"content":[{"type":"text","text":"%s"}],"stop_reason":"%s"}""" said reason)

let private expect =
    function
    | Ok value -> value
    | Error reason -> failwith reason

let private expectOk (result: Result<string, string>) =
    match result with
    | Ok said -> said
    | Error e -> failwithf "expected words, got: %s" e

let portsTests =
    testList "Writing a few words" [

        testCaseAsync "the words come back as the provider wrote them" <|
            async {
                // Shaped by the caller, never here: what this end owes is the answer intact,
                // and a provider adapter that also trimmed would be a second opinion about
                // what a name may look like.
                let! url, server = serving (answering "The rollback" (ResizeArray ()))
                let! said = ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test") (ask [ "we reverted it" ])
                server.close ignore
                Expect.equal (expectOk said) "The rollback" "the provider's words, whole"
            }

        testCaseAsync "what to read is sent, and what it is for is sent as the instruction" <|
            async {
                // The seam's promise from the provider's side: an implementation is handed
                // the task, so the register and the length are the caller's to decide and
                // not something each provider invents.
                let seen = ResizeArray<string> ()
                let! url, server = serving (answering "A name" seen)
                let! _ =
                    ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test")
                        { ask [ "first thing"; "second thing" ] with Task = "Name this part." }
                server.close ignore
                let sent = String.concat "" seen
                Expect.isTrue (sent.Contains "Name this part.") "the task reached the provider"
                Expect.isTrue (sent.Contains "first thing" && sent.Contains "second thing") "and so did the lines"
            }

        // A session's own words are usually imperative — they were addressed to an assistant
        // the first time. Sent as the whole user turn they sit in the position a model reads
        // as its instruction, and one opening "tell me the path you used" was titled with the
        // model's ANSWER to it. So the material is fenced and the turn closes on an
        // instruction: what the model reads last is what to do, not what to obey.
        testCaseAsync "the transcript is not the last thing the request says" <|
            async {
                let seen = ResizeArray<string> ()
                let! url, server = serving (answering "A name" seen)
                let! _ =
                    ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test")
                        (ask [ "Tell me the path you used." ])
                server.close ignore
                let sent = String.concat "" seen
                let content = sent.Substring (sent.IndexOf "Tell me the path you used.")
                Expect.isTrue
                    (content.Contains "Name the transcript above")
                    "the turn closes on the instruction, not on the material"
            }

        testCaseAsync "the transcript is marked off from the instruction around it" <|
            async {
                let seen = ResizeArray<string> ()
                let! url, server = serving (answering "A name" seen)
                let! _ =
                    ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test")
                        (ask [ "Tell me the path you used." ])
                server.close ignore
                let sent = String.concat "" seen
                Expect.isTrue (sent.Contains "--- transcript ---") "the material opens where it is said to"
                Expect.isTrue (sent.Contains "--- end of transcript ---") "and closes where it is said to"
            }

        testCaseAsync "an api key presents itself as one, and an oauth grant as a bearer" <|
            async {
                // The same credential rule the catalogue spends, now that two requests spend
                // it: a grant offered as an API key is refused with a 401, which reads
                // exactly like a credential that has gone stale.
                let seen = ResizeArray<string> ()
                let record =
                    fun (req: IncomingMessage) (res: ServerResponse) ->
                        match Interop.headerOf req "x-api-key", Interop.headerOf req "authorization" with
                        | Some key, _ -> seen.Add ("x-api-key:" + key)
                        | _, Some bearer -> seen.Add ("authorization:" + bearer)
                        | _ -> seen.Add "none"
                        json res 200 """{"content":[{"type":"text","text":"A name"}],"stop_reason":"end_turn"}"""
                let! url, server = serving record
                let! _ = ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-key") (ask [ "something" ])
                let! _ = ClaudeConnection.nameAt url ("CLAUDE_CODE_OAUTH_TOKEN", "sk-ant-oat01-grant") (ask [ "something" ])
                server.close ignore
                Expect.isTrue (Seq.contains "x-api-key:sk-ant-key" seen) "the key goes in the key header"
                Expect.isTrue
                    (Seq.contains "authorization:Bearer sk-ant-oat01-grant" seen)
                    "and the grant goes in the bearer"
            }

        testCaseAsync "a provider that refused says so, rather than answering with nothing" <|
            async {
                // A 4xx here is a credential, a quota or a model that does not exist. The
                // caller's fallback is the same for all three, but the reason is the only
                // thing anybody has to work from when names stop appearing.
                let! url, server =
                    serving (fun _ res -> json res 401 """{"error":{"message":"invalid x-api-key"}}""")
                let! said = ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-wrong") (ask [ "something" ])
                server.close ignore
                match said with
                | Ok words -> failwithf "expected a refusal, got %s" words
                | Error reason -> Expect.isTrue (reason.Contains "401") (sprintf "it says what happened, got %s" reason)
            }

        testCaseAsync "a model that declined is told apart from one that answered" <|
            async {
                // The one answer that arrives as a success with nothing in it. Without this
                // it would come back as empty words — which is what a model saying nothing
                // at all looks like, and neither the log nor the next reader could tell.
                let! url, server =
                    serving (fun _ res -> json res 200 """{"content":[],"stop_reason":"refusal"}""")
                let! said = ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test") (ask [ "something" ])
                server.close ignore
                Expect.isTrue (Result.isError said) "a decline is not an answer"
            }

        testCaseAsync "an ask for an account is not sent as the request for a name" <|
            async {
                // This request answers with a line of words, and an answer without the tags
                // of an account is taken whole: a name would stand in place of the
                // conversation. An account is the runner's to write.
                let seen = ResizeArray<string> ()
                let! url, server = serving (answering "A name" seen)
                let! said = ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test") (account [ "something" ])
                server.close ignore
                Expect.isTrue (Result.isError said) "no words came back as an account"
                Expect.isEmpty seen "and the provider was never asked"
            }

        testCaseAsync "a name that stopped at the ceiling still comes back" <|
            async {
                // A name that ran long is only a long name, and whoever asked cuts it to fit.
                let! url, server = serving (stoppingFor "max_tokens" "A rather long name for")
                let! said = ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test") (ask [ "something" ])
                server.close ignore
                Expect.equal (expectOk said) "A rather long name for" "the words that arrived"
            }

        testCaseAsync "an ask with nothing to read is never sent" <|
            async {
                // A model handed no lines writes a name for a conversation it never saw, and
                // that name reads exactly like one it did.
                let seen = ResizeArray<string> ()
                let! url, server = serving (answering "Invented" seen)
                let! said = ClaudeConnection.nameAt url ("ANTHROPIC_API_KEY", "sk-ant-test") (ask [])
                server.close ignore
                Expect.isTrue (Result.isError said) "nothing to read, nothing to say"
                Expect.isEmpty seen "and the provider was never asked"
            }
    ]

/// The same seam against the REAL provider, for the one ask that a stub cannot vouch for.
///
/// Whether the provider answers the ask for an account (the model that the query names, the
/// effort, a query with no tool) is the provider's to say, and an ask that it refuses fails
/// every compaction of every session. Nothing cheaper than one real query sees that, so this
/// makes one, of a conversation of three lines, the way a session makes it: the ask is the
/// product's own (`Compaction.ask`), and it goes through `ClaudeConnection.summarize`, which
/// gives an account to the agent runner.
///
/// It asserts that an account came back, and nothing about its words: what a model wrote is
/// not a contract.
///
/// What it cannot see is a credential that this tier does not hold. The tier runs on an API
/// key, and the provider answered a request of the session's own on that key while it
/// refused the same request on a subscription's sign-in, in every session that had one.
let liveTests =
    testList "Writing an account, live" [
        testCaseAsync "the provider accepts the request for an account, and writes one" <|
            async {
                let credential =
                    match Interop.envOr "CLAUDE_CODE_OAUTH_TOKEN" "" with
                    | "" -> "ANTHROPIC_API_KEY", Interop.envOr "ANTHROPIC_API_KEY" ""
                    | token -> "CLAUDE_CODE_OAUTH_TOKEN", token
                let said (n: int64) (author: ActorRef) (words: string) : ConversationItem =
                    { MessageId = MessageId.create (sprintf "m-%d" n) |> expect
                      Author = author
                      Content = ItemContent.Message words
                      Status = Complete
                      Offset = EventOffset.create n |> expect
                      Woke = None
                      CausedBy = None }
                let ada = PeerRef (PeerId.create "ada" |> expect)
                let covers =
                    [ said 1L ada "Run the migration on the staging database, db-7."
                      said 2L ActorRef.Agent "Done. The migration ran in 4 seconds and `check` passed."
                      said 3L ada "Good. Next, write the rollback." ]
                let ask =
                    Compaction.ask
                        Yession.Domain.Attribution.empty
                        { After = None
                          Through = EventOffset.create 3L |> expect
                          Kind = SealKind.Final
                          From = []
                          Covers = covers
                          TokensBefore = 0 }
                        []
                let! said =
                    ClaudeConnection.summarize
                        HostBackend
                        AgentProfile.defaults.Network
                        Yession.Manager.Launch.unlaunched.DataDir
                        credential
                        ask
                match said with
                | Ok account -> Expect.isTrue (account.Trim().Length > 0) "an account came back"
                | Error reason -> failwithf "the provider did not write an account: %s" reason
            }
    ]

