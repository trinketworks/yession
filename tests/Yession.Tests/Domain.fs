module Yession.Tests.Domain

open System
open Fable.Pyxpecto
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Tools
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Link
open Yession.Domain.Repos
open Yession.Domain.Prs
open Yession.Domain.Chat
open Yession.Domain.Files
open Yession.Domain.Artifacts
open Yession.Domain.Content
open Yession.Domain.Hooks
open Yession.App.Codecs
open Yession.Manager
open Yession.Session

let private expect =
    function
    | Ok v -> v
    | Error e -> failwith e

let private identityTests =
    testList "Identity smart constructors" [
        testCase "SessionId trims surrounding whitespace" <| fun () ->
            let id = SessionId.create "  session-1  " |> expect
            Expect.equal (SessionId.value id) "session-1" "should be trimmed"

        testCase "SessionId rejects blank input" <| fun () ->
            Expect.isError (SessionId.create "   ") "blank should be rejected"

        testCase "SessionId rejects non-Docker-safe characters" <| fun () ->
            // The id names a container and volume verbatim, so it must be a legal Docker
            // object name: no spaces, slashes, or a leading punctuation char.
            Expect.isError (SessionId.create "bad id") "spaces should be rejected"
            Expect.isError (SessionId.create "bad/id") "slashes should be rejected"
            Expect.isError (SessionId.create "-lead") "leading '-' should be rejected"
            Expect.isError (SessionId.create "x") "a single char is too short for a Docker name"

        testCase "SessionId.mint produces a Docker-safe id that create accepts" <| fun () ->
            let minted = SessionId.mint ()
            let raw = SessionId.value minted
            let isSafe c =
                (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                || c = '_' || c = '.' || c = '-'
            Expect.isTrue (String.forall isSafe raw) "every char is a legal Docker name char"
            // Round-trips through the parser (mint and create agree on the invariant).
            Expect.equal (SessionId.create raw |> expect) minted "minted id parses back"

        testCase "a minted SessionId leaves a unix socket room in the session's temp directory" <| fun () ->
            // `sun_path` is 104 bytes on macOS with its terminator, and the longest socket
            // name met so far is the AWS session-manager-plugin's. The layout is spelled out
            // at its longest: a shared macOS data directory, and the older, longer parent.
            let socket =
                sprintf
                    "/Users/Shared/yession/sessions/%s/tmp/2569724129_session_manager_plugin_mux.sock"
                    (SessionId.value (SessionId.mint ()))
            Expect.isTrue (socket.Length < 104) (sprintf "%d bytes: %s" socket.Length socket)

        testCase "a 26-character SessionId, as sessions were once minted, still parses" <| fun () ->
            let raw = "37A2ZS518N0SZ8F4X6BKH3710W"
            Expect.equal (SessionId.create raw |> expect |> SessionId.value) raw "kept as it was"

        testCase "SessionId.mint is unique per call" <| fun () ->
            Expect.isFalse (SessionId.mint () = SessionId.mint ()) "two mints differ"

        testCase "PeerId rejects empty input" <| fun () ->
            Expect.isError (PeerId.create "") "empty should be rejected"

        testCase "EventOffset rejects negative values" <| fun () ->
            Expect.isError (EventOffset.create -1L) "negative should be rejected"

        testCase "EventOffset accepts zero" <| fun () ->
            let offset = EventOffset.create 0L |> expect
            Expect.equal (EventOffset.value offset) 0L "zero is valid"

        testCase "EventId rejects the empty guid" <| fun () ->
            Expect.isError (EventId.create Guid.Empty) "empty guid should be rejected"
    ]

let private envelopeSerializationTests =
    let sampleEnvelope () : EventEnvelope<SessionEvent> =
        let sessionId = SessionId.create "session-42" |> expect
        let peerId = PeerId.create "peer-7" |> expect
        { EventId = EventId.fresh ()
          SessionId = sessionId
          Offset = EventOffset.zero
          Actor = PeerRef peerId
          Timestamp = DateTimeOffset(2026, 6, 14, 10, 30, 0, TimeSpan.FromHours 10.0)
          Event = SessionStarted { MessageId = MessageId.create "msg-started" |> expect } }

    testList "Envelope serialization" [
        testCase "EventEnvelope<SessionEvent> round-trips through serialization unchanged" <| fun () ->
            let original = sampleEnvelope ()
            let json = Codec.toString Events.sessionEventEnvelope original
            let roundTripped = Codec.fromString Events.sessionEventEnvelope json |> expect
            Expect.equal roundTripped original "round-trip should be identical"

        testCase "Decoding malformed JSON yields an Error" <| fun () ->
            Expect.isError (Codec.fromString Events.sessionEventEnvelope "{ not valid json ") "malformed JSON should fail"

        testCase "a gated command's failure round-trips through the envelope codec" <| fun () ->
            let original =
                { sampleEnvelope () with
                    Event =
                        GatedCommandFailed
                            { MessageId = MessageId.create "f1" |> expect
                              Tool = "add_repo"
                              Summary = "add_repo octo/hello"
                              Author = UserRef (UserId.create "ada" |> expect)
                              Reason = "github says not found" } }
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "round-trip should be identical"

        testCase "a title the session settled round-trips through the envelope codec" <| fun () ->
            let original =
                { sampleEnvelope () with
                    Actor = Session
                    Event =
                        SessionNamed
                            { Subject = NamingSubject.Title
                              Name = "The refresh-token bug"
                              Read = 9
                              OnBehalfOf = None } }
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "round-trip should be identical"

        testCase "a name the session settled round-trips through the envelope codec" <| fun () ->
            let original =
                { sampleEnvelope () with
                    Actor = Session
                    Event =
                        SessionNamed
                            { Subject = NamingSubject.Chapter (MessageId.create "m1" |> expect)
                              Name = "The refresh-token bug"
                              Read = 4
                              OnBehalfOf = Some (Principal.User (UserId.create "ada" |> expect)) } }
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "round-trip should be identical"

        testCase "UserRef actor round-trips through the envelope codec" <| fun () ->
            let user = UserId.create "nick@example.com" |> expect
            let original = { sampleEnvelope () with Actor = UserRef user }
            let json = Codec.toString Events.sessionEventEnvelope original
            let roundTripped = Codec.fromString Events.sessionEventEnvelope json |> expect
            Expect.equal roundTripped original "round-trip should be identical"
    ]

/// What an act note said beyond its headline, as the prose reader joins it. A reader rather
/// than a match at every call site: the split is the thing under test in several cases here,
/// and a case that has to destructure a union to ask its question reads as being about the
/// union.
let private noteDetail (item: ConversationItem) : string option =
    match item.Content with
    | ItemContent.Act act ->
        match Act.particulars act with
        | [] -> None
        | particulars -> Some (particulars |> List.map Phrase.said |> String.concat "; ")
    | ItemContent.Message _
    | ItemContent.Stopped _ -> None

let private isAct (item: ConversationItem) : bool =
    match item.Content with
    | ItemContent.Act _ -> true
    | ItemContent.Message _
    | ItemContent.Stopped _ -> false

/// Two acts for the cases that need one of each and do not care which: an ordinary one,
/// and one the chapter tests' own policy opens by nature.
let private ordinaryAct : Act =
    Act.RepoRemoved
        { MessageId = MessageId.create "act-ordinary" |> expect
          Repo = RepoRef.create "octo/hello" |> expect
          Actor = ActorRef.Agent }

let private notableAct : Act =
    Act.SandboxSetupQueued
        { MessageId = MessageId.create "act-notable" |> expect
          Sandbox = SandboxRef.defaultRef
          Command = "make ready"
          Handle = None
          Problem = Some "the terminal could not be opened"
          Actor = ActorRef.Session }

let private conversationProjectionTests =
    let sessionId = SessionId.create "session-proj" |> expect
    let peerId = PeerId.create "ada" |> expect

    /// Ordered envelopes with the given offsets. The EVENT is presence, deliberately: these
    /// cases are about offsets — that folding twice changes nothing, that an overlapping page
    /// adds no items — so the fixture must contribute no conversation items of its own, or the
    /// assertions are about whatever it does contribute. (It used to be `SessionCreated`, for
    /// this reason; that event now says a session STARTED and is folded, so presence took over
    /// the job.)
    let envelopes (offsets: int64 list) : EventEnvelope<SessionEvent> list =
        offsets
        |> List.map (fun n ->
            { EventId = EventId.fresh ()
              SessionId = sessionId
              Offset = EventOffset.create n |> expect
              Actor = Session
              Timestamp = DateTimeOffset(2026, 6, 14, 0, 0, 0, TimeSpan.Zero)
              Event = PeerJoined { PeerId = peerId; DisplayName = "swift-heron"; User = None } })

    /// One envelope carrying whatever event a case wants at whatever offset it wants.
    let envelopeOf (offset: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = sessionId
          Offset = EventOffset.create offset |> expect
          Actor = Session
          Timestamp = DateTimeOffset(2026, 6, 14, 0, 0, 0, TimeSpan.Zero)
          Event = event }

    testList "Conversation projection" [
        // The transcript is STORED newest-first and READ oldest-first, and the two names say
        // which is which. Written down because the storage order is the whole reason a word
        // arriving costs what it costs — an immutable list is only cheap to edit at its head
        // — and because a reader who assumed `Recent` was reading order would get a
        // transcript upside down with nothing to tell them.
        testCase "the transcript is kept newest first and read oldest first" <| fun () ->
            let item (n: int) : ConversationItem =
                { MessageId = MessageId.create (sprintf "m-%d" n) |> expect
                  Author = ActorRef.System
                  Content = ItemContent.Message (string n)
                  Status = Complete
                  Offset = EventOffset.create (int64 n) |> expect
                  Woke = None; CausedBy = None }
            let reading = [ item 1; item 2; item 3 ]
            let proj = ConversationProjection.ofItems reading
            Expect.equal proj.Items reading "what went in in reading order comes back in it"
            Expect.equal
                (proj.Recent |> List.map (fun i -> i.Offset))
                (reading |> List.rev |> List.map (fun i -> i.Offset))
                "and the field behind it holds them the other way up"

        // What one streamed word costs does not grow with the transcript behind it.
        //
        // An agent message is appended when it starts and edited once per word that arrives,
        // and an immutable list can only be edited cheaply at its HEAD — everything before
        // the match is copied. Stored oldest-first, the item being written sat at the far
        // end, so every word rebuilt the whole transcript: 13,020 deltas over 780 items on
        // one real session, about ten million item copies, which measured as 373ms of the
        // 402ms that folding its conversation cost at all.
        //
        // Pinned as SHARING rather than as time: a word that copies nothing behind it hands
        // back the very list it was folded onto, so the transcript after a word and before it
        // are one object past the message being written. That is the whole cost claim, and it
        // has no clock in it. This case used to time 2000 words into 50 items against 2000
        // into 800 and require the ratio under 3x; a fold of either is a few milliseconds, so
        // one collector pause or a contended core was the whole ratio, and it went red on
        // code with no copy in it — once as 20ms against 3ms, and again after it was made the
        // best of five interleaved samples.
        testCase "one streamed word leaves the transcript behind it untouched" <| fun () ->
            let turn = AgentTurnId.create "t-1" |> expect
            let streamed = MessageId.create "streamed" |> expect
            let filler =
                [ for i in 1 .. 800 ->
                    envelopeOf
                        (int64 i)
                        (MessageSent
                            { MessageId = MessageId.create (sprintf "f-%d" i) |> expect
                              QueueId = None
                              Author = Principal.Peer peerId
                              Body = "filler" }) ]
            let started =
                [ envelopeOf 801L (AgentTurnStarted { AgentTurnId = turn; Cause = TurnCause.Woke WakeReason.CommandFinished })
                  envelopeOf 802L (AgentMessageStarted { MessageId = streamed; AgentTurnId = turn; Antecedent = None }) ]
            let before, hw = ConversationProjection.applyEvents None (filler @ started) ConversationProjection.empty
            let after, _ =
                ConversationProjection.applyEvents
                    hw
                    [ envelopeOf 803L (AgentMessageDelta { MessageId = streamed; AgentTurnId = turn; Delta = "x" }) ]
                    before
            Expect.isTrue
                (LanguagePrimitives.PhysicalEquality (List.tail before.Recent) (List.tail after.Recent))
                "a word copied the transcript behind the message it was written into — see `Recent` \
                 and `updateItem` in `src/Yession.Domain/Conversation.fs`"

        testCase "folding a fixed ordered sequence is deterministic" <| fun () ->
            let events = envelopes [ 0L; 1L; 2L; 3L ]
            let first = ConversationProjection.applyEvents None events ConversationProjection.empty
            let second = ConversationProjection.applyEvents None events ConversationProjection.empty
            Expect.equal first second "same input yields same projection"

        testCase "high-water offset advances to the last applied offset" <| fun () ->
            let events = envelopes [ 0L; 1L; 2L ]
            let _, highWater = ConversationProjection.applyEvents None events ConversationProjection.empty
            Expect.equal (highWater |> Option.map EventOffset.value) (Some 2L) "high-water is the last offset"

        testCase "re-applying an overlapping page does not advance past the tail or duplicate items" <| fun () ->
            let firstPage = envelopes [ 0L; 1L; 2L ]
            let proj1, hw1 = ConversationProjection.applyEvents None firstPage ConversationProjection.empty
            let overlapping = envelopes [ 1L; 2L; 3L ]
            let proj2, hw2 = ConversationProjection.applyEvents hw1 overlapping proj1
            Expect.equal (hw2 |> Option.map EventOffset.value) (Some 3L) "advances only to 3"
            Expect.equal proj2 proj1 "projection unchanged (no conversation items)"
            Expect.isEmpty proj2.Items "no items contributed"

        testCase "re-applying the identical page is a no-op" <| fun () ->
            let page = envelopes [ 0L; 1L; 2L ]
            let proj1, hw1 = ConversationProjection.applyEvents None page ConversationProjection.empty
            let proj2, hw2 = ConversationProjection.applyEvents hw1 page proj1
            Expect.equal proj2 proj1 "projection unchanged"
            Expect.equal hw2 hw1 "high-water unchanged"
    ]

let private frameSerializationTests =
    let sessionId = SessionId.create "session-frames" |> expect
    let peerId = PeerId.create "peer-1" |> expect
    let requestId = RequestId.fresh ()
    let offset = EventOffset.create 7L |> expect

    let sampleEnvelope : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = sessionId
          Offset = offset
          Actor = PeerRef peerId
          Timestamp = DateTimeOffset(2026, 6, 14, 0, 0, 0, TimeSpan.Zero)
          Event = SessionStarted { MessageId = MessageId.create "msg-started" |> expect } }

    let samplePage : EventPage<SessionEvent> =
        { Events = [ sampleEnvelope ]; LastOffset = Some offset; IsEnd = true }

    let everyVariant : SessionFrame<string> list =
        [ State (StateSync "opaque-sync-payload")
          Command (Request(requestId, InterruptAgentTurn (AgentTurnId.create "turn-1" |> expect)))
          Command (Response(requestId, CommandAccepted))
          Command (Response(requestId, CommandRejected "nope"))
          EventLog (EventsAvailable offset)
          EventLog (ReadEventsAfter(requestId, Some offset, 50))
          EventLog (ReadEventsAfter(requestId, None, 10))
          EventLog (EventsPage(requestId, samplePage))
          Control (PeerHello { PeerId = peerId; DisplayName = "Ada"; Token = "tok" })
          Control (PeerAccepted { SessionId = sessionId; AssignedDisplayName = "Ada"; LatestOffset = Some offset })
          Control (PeerRejected "bad token")
          Control Ping
          Control Pong
          Presence { Who = PeerRef peerId; DisplayName = "Ada"; Focus = Some { Field = Title; Pos = { Anchor = "AQI="; Head = "AwQ=" } }; Viewing = None }
          Presence { Who = PeerRef peerId; DisplayName = "Ada"; Focus = Some { Field = DraftBody peerId; Pos = { Anchor = "AQI="; Head = "AQI=" } }; Viewing = None }
          Presence { Who = PeerRef peerId; DisplayName = "Ada"; Focus = Some { Field = QueueBody (QueueId.create "q-1" |> expect); Pos = { Anchor = "AQI="; Head = "AwQ=" } }; Viewing = None }
          Presence
            { Who = PeerRef peerId
              DisplayName = "Ada"
              Focus =
                Some
                    { Field = ChapterName (MessageId.create "msg-1" |> expect)
                      Pos = { Anchor = "AQI="; Head = "AwQ=" } }
              Viewing = None }
          Presence { Who = PeerRef peerId; DisplayName = "Ada"; Focus = None; Viewing = None } ]

    testList "Session frame serialization" [
        testCase "every session frame variant round-trips unchanged" <| fun () ->
            let codec = Yession.App.Codecs.Frames.session Codec.string
            for frame in everyVariant do
                let roundTripped = Codec.toString codec frame |> Codec.fromString codec |> expect
                Expect.equal roundTripped frame "frame round-trip"

        // A surrogate pair straddles the first cut, which a cut by length alone splits.
        testCase "a frame cut into pieces is the frame once they are put back together" <| fun () ->
            let text = String.replicate (FramePieces.length - 1) "a" + String.replicate 40_000 "🦀"
            let take = FramePieces.assembler ()
            let wholes = FramePieces.split text |> List.choose take
            Expect.equal wholes [ text ] "one whole frame, as sent"

        testCase "no piece of a long frame is longer than a piece may be" <| fun () ->
            let longest = FramePieces.split (String.replicate 100_000 "y") |> List.map String.length |> List.max
            Expect.isTrue (longest <= FramePieces.length + 1) "the piece and its mark fit"

        // The receiving end of a carrier. A long frame used to say nothing until its last
        // piece, and a link that was carrying it read as quiet.
        testCase "each piece of a long frame before the last is read as proof of life" <| fun () ->
            let codec = Yession.App.Codecs.Frames.session Codec.string
            let frame : SessionFrame<string> = State (StateSync (String.replicate (FramePieces.length * 2) "y"))
            let read = FramePieces.reader (Codec.fromString codec)
            let heard = FramePieces.split (Codec.toString codec frame) |> List.map read
            Expect.equal heard [ Ok (Control Pong); Ok (Control Pong); Ok frame ] "two pieces, then the frame"

        testCase "a frame that fits one message goes as it is" <| fun () ->
            let text = """{"State":["StateSync","short"]}"""
            Expect.equal (FramePieces.split text) [ text ] "unchanged"

        testCase "PeerJoined and PeerLeft events round-trip through the envelope codec" <| fun () ->
            let joined = { sampleEnvelope with Event = PeerJoined { PeerId = peerId; DisplayName = "Ada"; User = None } }
            let left = { sampleEnvelope with Event = PeerLeft { PeerId = peerId } }
            for env in [ joined; left ] do
                let roundTripped =
                    Codec.toString Events.sessionEventEnvelope env
                    |> Codec.fromString Events.sessionEventEnvelope
                    |> expect
                Expect.equal roundTripped env "event round-trip"

        testCase "every SessionEvent case round-trips through the envelope codec" <| fun () ->
            let messageId = MessageId.create "msg-1" |> expect
            let turnId = AgentTurnId.create "turn-1" |> expect
            let toolUseId = ToolUseId.create "tool-1" |> expect
            let blockId = BlockId.create "blk-1" |> expect
            // One value per union case; extending SessionEvent without extending this
            // list is caught by the exhaustive-match warning in the projection instead,
            // so keep the two in step when adding events.
            let everyCase : SessionEvent list =
                [ SessionStarted { MessageId = MessageId.create "msg-started" |> expect }
                  PeerJoined { PeerId = peerId; DisplayName = "Ada"; User = None }
                  PeerLeft { PeerId = peerId }
                  MessageSent { MessageId = messageId; QueueId = None; Author = Principal.Peer peerId; Body = "hi" }
                  MessageSent { MessageId = messageId; QueueId = Some (QueueId.create "q-1" |> expect); Author = Principal.User (UserId.create "alice" |> expect); Body = "" }
                  AgentTurnStarted { AgentTurnId = turnId; Cause = TurnCause.TriggeredBy messageId }
                  // Every wake reason (Plan 20, stages 2 and 5). A turn nobody asked for is
                  // the one whose attribution a reader most needs, and a reason that failed
                  // to decode would take the whole page with it — so each rides this list.
                  AgentTurnStarted { AgentTurnId = turnId; Cause = TurnCause.Woke CommandFinished }
                  AgentTurnStarted { AgentTurnId = turnId; Cause = TurnCause.Woke (StreamEnded (TerminalId.create "term-1" |> expect)) }
                  AgentTurnStarted { AgentTurnId = turnId; Cause = TurnCause.Woke (IntegrationLost (TerminalId.create "term-1" |> expect)) }
                  AgentTurnStarted { AgentTurnId = turnId; Cause = TurnCause.Woke (CutOff turnId) }
                  AgentContextBuilt { AgentTurnId = turnId; MessageCount = 3; ConversationTokens = Some 12 }
                  AgentContextBuilt { AgentTurnId = turnId; MessageCount = 3; ConversationTokens = None }
                  AgentMessageStarted { AgentTurnId = turnId; MessageId = messageId; Antecedent = None }
                  AgentMessageStarted { AgentTurnId = turnId; MessageId = messageId; Antecedent = Some (MessageId.create "msg-0" |> expect) }
                  AgentMessageDelta { AgentTurnId = turnId; MessageId = messageId; Delta = "d" }
                  AgentContextCompacted { AgentTurnId = turnId; MessageId = messageId; TokensBefore = 180000; TokensAfter = Some 40000 }
                  AgentContextCompacted { AgentTurnId = turnId; MessageId = messageId; TokensBefore = 180000; TokensAfter = None }
                  AgentWindowReported { AgentTurnId = turnId; Chosen = None; Model = "claude-opus-5-5"; Tokens = 1000000 }
                  AgentWindowReported
                      { AgentTurnId = turnId; Chosen = Some (ModelId.create "opus" |> expect); Model = "claude-opus-5-5"; Tokens = 1000000 }
                  AgentMessageCompleted { AgentTurnId = turnId; MessageId = messageId; Body = "done" }
                  AgentTurnFailed { AgentTurnId = turnId; Reason = "overloaded"; ProcessEnded = None }
                  // A turn found cut off at boot: when its process was last heard from rides it.
                  AgentTurnFailed
                    { AgentTurnId = turnId
                      Reason = "the session was restarted while this turn was running"
                      ProcessEnded = Some { LastHeardAt = DateTimeOffset (2026, 9, 24, 12, 0, 0, TimeSpan.Zero) } }
                  AgentTurnInterrupted { AgentTurnId = turnId; RequestedBy = peerId }
                  EnvironmentNeedIdentified { Reason = "task"; AgentTurnId = Some turnId }
                  EnvironmentNeedIdentified { Reason = "task"; AgentTurnId = None }
                  EnvironmentStartRequested { EnvironmentId = "env-1"; SpecSummary = "local-process" }
                  EnvironmentStarted { EnvironmentId = "env-1"; ContainerRef = "ctr-1" }
                  EnvironmentStartFailed { EnvironmentId = "env-1"; Reason = "no image" }
                  EnvironmentStopRequested { EnvironmentId = "env-1" }
                  EnvironmentStopped { EnvironmentId = "env-1" }
                  CommandRequested { CommandId = CommandId.create "cmd-1" |> expect; Executable = "node"; Arguments = [ "-e"; "1" ] }
                  CommandStarted { CommandId = CommandId.create "cmd-1" |> expect }
                  CommandOutputReceived { CommandId = CommandId.create "cmd-1" |> expect; Stream = Stdout; Text = "hi" }
                  CommandOutputReceived { CommandId = CommandId.create "cmd-1" |> expect; Stream = Stderr; Text = "err" }
                  CommandCompleted { CommandId = CommandId.create "cmd-1" |> expect; Result = CommandSucceeded 0 }
                  CommandCompleted { CommandId = CommandId.create "cmd-1" |> expect; Result = CommandFailed 3 }
                  CommandCompleted { CommandId = CommandId.create "cmd-1" |> expect; Result = CommandTimedOut }
                  CommandCompleted { CommandId = CommandId.create "cmd-1" |> expect; Result = CommandExecutionFailed "denied" }
                  RepoAdded { MessageId = messageId; Repo = RepoRef.create "octo/hello" |> expect; Actor = PeerRef peerId }
                  RepoCloned { MessageId = messageId; Repo = RepoRef.create "octo/hello" |> expect; Branch = "main"; Actor = PeerRef peerId; AgentsMd = None }
                  RepoCloneFailed { MessageId = messageId; Repo = RepoRef.create "octo/hello" |> expect; Reason = "not found"; Actor = PeerRef peerId }
                  RepoRemoved { MessageId = messageId; Repo = RepoRef.create "octo/hello" |> expect; Actor = ActorRef.Agent }
                  RepoBranchSwitched { MessageId = messageId; Repo = RepoRef.create "octo/hello" |> expect; Branch = "feature/x"; Created = true; Actor = UserRef (UserId.create "alice" |> expect) }
                  WorkSandboxStarted
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "test" |> expect
                      Backend = "srt"
                      Description = None
                      Checkout = None
                      Forwarded = [ ConnectionName.create "github" |> expect ]
                      Realisation = [ "the socket at /run/docker.sock — this host cannot scope that" ]
                      Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None }
                  // A repo-declared start, carrying both the things only a sandbox settles:
                  // what it is for, and where it sees the checkout.
                  WorkSandboxStarted
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "octo/hello:dev" |> expect
                      Backend = "docker"
                      Description = Some "day-to-day work"
                      Checkout = Some "/repos/octo/hello"
                      Forwarded = [ ConnectionName.create "github" |> expect ]
                      Realisation = []
                      Actor = ActorRef.Configured (RepoRef.create "octo/hello" |> expect)
                      OnBehalfOf = Some (Principal.User (UserId.create "alice" |> expect)); CausedBy = None }
                  // A push spending somebody's credential: the person's own, and the
                  // deployment's, which a repo's setup block at boot spends.
                  GitCredentialSpent
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "octo/hello:dev" |> expect
                      Terminal = TerminalId.create "term-1" |> expect
                      Block = Some (BlockId.create "b-1" |> expect)
                      Owner = CredentialFor.Person (Principal.User (UserId.create "alice" |> expect))
                      Repo = RepoRef.create "octo/hello" |> expect
                      Actor = ActorRef.Agent }
                  GitCredentialSpent
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "octo/hello:dev" |> expect
                      Terminal = TerminalId.create "term-1" |> expect
                      Block = Some (BlockId.create "b-2" |> expect)
                      Owner = CredentialFor.Deployment
                      Repo = RepoRef.create "octo/hello" |> expect
                      Actor = ActorRef.Configured (RepoRef.create "octo/hello" |> expect) }
                  // Written while a lease was lent a loan of its own: no block. Old logs
                  // still hold these.
                  GitCredentialSpent
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "octo/hello:dev" |> expect
                      Terminal = TerminalId.create "term-1" |> expect
                      Block = None
                      Owner = CredentialFor.Person (Principal.User (UserId.create "alice" |> expect))
                      Repo = RepoRef.create "octo/hello" |> expect
                      Actor = UserRef (UserId.create "alice" |> expect) }
                  WorkSandboxStarted
                    { MessageId = messageId
                      Sandbox = SandboxRef.defaultRef
                      Backend = "host"
                      Description = None
                      Checkout = None
                      Forwarded = []
                      Realisation = []
                      Actor = PeerRef peerId; OnBehalfOf = None
                      CausedBy = Some (Cause.Connected (Principal.Peer peerId)) }
                  // The two halves of a sandbox coming up, beside the start they resolve: a
                  // running act opens on `Starting` and the start or failure below closes it.
                  WorkSandboxStarting
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "octo/hello:dev" |> expect
                      Backend = "docker"
                      Description = Some "day-to-day work"
                      Commit = None
                      Actor = ActorRef.Configured (RepoRef.create "octo/hello" |> expect); OnBehalfOf = None
                      CausedBy = Some (Cause.Item messageId) }
                  WorkSandboxStartFailed
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "octo/hello:dev" |> expect
                      Reason = "the docker daemon is not reachable"
                      Actor = ActorRef.Configured (RepoRef.create "octo/hello" |> expect); OnBehalfOf = None
                      CausedBy = Some Cause.Booted }
                  WorkSandboxStopped { MessageId = messageId; Sandbox = SandboxRef.parse "test" |> expect; Actor = ActorRef.Agent }
                  // The shell profile (Plan 25): both cases, because a set and a clear are
                  // one event and the difference between them is the whole payload.
                  ShellProfileSet
                    { MessageId = messageId
                      Sandbox = SandboxRef.defaultRef
                      WorkingDirectory = Some (RootPath.stored "/repos/octo/hello")
                      Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = Some (Cause.Item messageId) }
                  ShellProfileSet
                    { MessageId = messageId
                      Sandbox = SandboxRef.parse "test" |> expect
                      WorkingDirectory = None
                      Actor = PeerRef peerId; OnBehalfOf = None; CausedBy = None }
                  // Tool use (Plan 16): both argument cases, because they are different
                  // facts — recorded-with-secrets-gone, and a foreign tool whose arguments
                  // are not recorded at all.
                  ToolUseStarted { ToolUseId = toolUseId; AgentTurnId = turnId; Namespace = "yession"; Name = "set_secret"; Arguments = Some """{"name":"DEPLOY_TOKEN","value":null}""" }
                  ToolUseStarted { ToolUseId = toolUseId; AgentTurnId = turnId; Namespace = "serial"; Name = "acquire_device"; Arguments = None }
                  ToolUseFinished { ToolUseId = toolUseId; Outcome = ToolCallOk; Block = None; Result = Some "repo: octo/hello, branch: master"; Queueing = None }
                  ToolUseFinished { ToolUseId = toolUseId; Outcome = ToolCallOk; Block = Some blockId; Result = None; Queueing = None }
                  ToolUseFinished { ToolUseId = toolUseId; Outcome = ToolCallFailed "no such tool"; Block = None; Result = None; Queueing = None }
                  // A command call says what it did with its command: queued it, or not.
                  ToolUseFinished { ToolUseId = toolUseId; Outcome = ToolCallOk; Block = None; Result = Some "queued"; Queueing = Some (CommandQueued (QueueId.create "q-1" |> expect)) }
                  ToolUseFinished { ToolUseId = toolUseId; Outcome = ToolCallOk; Block = None; Result = Some "could not run the command"; Queueing = Some NothingQueued }
                  // Plan 17: the two the operator's declarations produce.
                  McpServerAvailable { MessageId = messageId; Name = McpServerName.create "serial" |> expect }
                  SessionResumed { MessageId = messageId; LastHeardAt = DateTimeOffset (2026, 9, 25, 4, 0, 0, TimeSpan.Zero) }
                  ConversationCompactionStarted { MessageId = messageId; Through = EventOffset.create 12L |> expect; CausedBy = None }
                  ConversationCompactionStarted
                      { MessageId = messageId; Through = EventOffset.create 12L |> expect; CausedBy = Some (Cause.Item messageId) }
                  ConversationCompacted
                      { MessageId = messageId
                        After = Some (EventOffset.create 4L |> expect)
                        Through = EventOffset.create 12L |> expect
                        Kind = SealKind.Provisional
                        Summary = "1. Requests: ada asked for the migration."
                        TokensBefore = 41000
                        TokensAfter = 12000 }
                  ConversationCompactionFailed { MessageId = messageId; Reason = "the model declined to answer" }
                  McpServerUnavailable { MessageId = messageId; Name = McpServerName.create "printer" |> expect }
                  // Watched pull requests: a start (with its baseline snapshot), a stop,
                  // and a transition — including the optional-mergeable both ways.
                  PrWatched.create
                      messageId
                      (Authority.ofAuthor (Principal.Peer peerId))
                      { Repo = RepoRef.create "octo/hello" |> expect; Number = 12 }
                      { State = PrOpen
                        Title = "Add feature"
                        HeadSha = "abc123"
                        Checks = ChecksPending
                        Route = Some (PrRoute.GitHubMergeQueue (2, GitHubQueueState.AwaitingChecks))
                        Mergeable = Some true
                        Review = Some PrReview.ChangesRequested
                        Behind = true
                        Draft = true
                        Times =
                          { MergedAt = None
                            ClosedAt = None
                            ChecksSettledAt = Some (DateTimeOffset (2026, 9, 25, 8, 0, 0, TimeSpan.Zero)) } }
                  |> expect
                  |> PrWatched
                  // The agent's watch, on the turn human's credential: the two halves
                  // differ, and the wire carries the authority they are both read off.
                  PrWatched.create
                      messageId
                      (Authority.agentFor (Principal.Peer peerId))
                      { Repo = RepoRef.create "octo/hello" |> expect; Number = 13 }
                      { State = PrClosed
                        Title = "Old"
                        HeadSha = "def456"
                        Checks = ChecksNone
                        Route = None
                        Mergeable = None
                        Review = None
                        Behind = false
                        Draft = false; Times = PrTimes.none }
                  |> expect
                  |> PrWatched
                  PrUnwatched
                    { MessageId = messageId
                      Pr = { Repo = RepoRef.create "octo/hello" |> expect; Number = 12 }
                      Actor = PeerRef peerId }
                  PrTransitioned
                    { MessageId = messageId
                      Pr = { Repo = RepoRef.create "octo/hello" |> expect; Number = 12 }
                      Transition = PrTransition.ChecksFailed
                      State = PrOpen
                      Checks = ChecksRed
                      Watcher = Principal.Peer peerId; OccurredAt = Some (DateTimeOffset (2026, 9, 25, 8, 0, 0, TimeSpan.Zero)); Title = None }
                  // Both halves of an outage: why it could not be read, and that it can again.
                  SessionEvent.PrWatchReadability
                    { MessageId = messageId
                      Pr = { Repo = RepoRef.create "octo/hello" |> expect; Number = 12 }
                      Watcher = Principal.Peer peerId
                      Unreadable = Some "rate limited by github (403, a secondary limit, 4950 left) — waiting for the window to reset" }
                  SessionEvent.PrWatchReadability
                    { MessageId = messageId
                      Pr = { Repo = RepoRef.create "octo/hello" |> expect; Number = 12 }
                      Watcher = Principal.Peer peerId
                      Unreadable = None }
                  // Both kinds of thing a tab can hold, and both answers to whether an
                  // opening takes the screen — the one field that decides whether a reader
                  // is moved, which is the field a wire is most expensive to be wrong about.
                  SessionEvent.TabOpened
                    { TabOpened.Ref = ViewingFile (Content.ContentRef.create "artifacts/chart.png/0000-ab12cd" |> expect)
                      TabOpened.Focus = false }
                  SessionEvent.TabOpened
                    { TabOpened.Ref = ViewingTerminal (TerminalId.create "term-a" |> expect); TabOpened.Focus = true }
                  SessionEvent.TabClosed
                    { TabClosed.Ref = ViewingFile (Content.ContentRef.create "artifacts/chart.png" |> expect) }
                  SessionEvent.GalleryEdited
                    { GalleryEdited.Name = GalleryName.create "before and after" |> expect
                      GalleryEdited.Added =
                        [ Content.ContentRef.create "artifacts/a.png" |> expect
                          Content.ContentRef.create "artifacts/b.png/0001-ab12cd" |> expect ]
                      GalleryEdited.Removed = [ Content.ContentRef.create "artifacts/c.png" |> expect ] }
                  SessionEvent.PlanningChanged { Planning = true }
                  SessionEvent.PlanningChanged { Planning = false }
                  // Every operation, every stage, and both kinds of place.
                  SessionEvent.TasksChanged
                    { Tasks.TasksChanged.Operations =
                        [ Tasks.TaskOperation.Add
                            { Tasks.TaskAdded.Subject = "Run the tests"
                              Tasks.TaskAdded.ActiveForm = Some "Running the tests"
                              Tasks.TaskAdded.Description = Some "The whole suite passes."
                              Tasks.TaskAdded.Stage = Tasks.TaskStage.Active
                              Tasks.TaskAdded.Place = Some Tasks.TaskPlace.First }
                          Tasks.TaskOperation.Add
                            { Tasks.TaskAdded.Subject = "Open the pull request"
                              Tasks.TaskAdded.ActiveForm = None
                              Tasks.TaskAdded.Description = None
                              Tasks.TaskAdded.Stage = Tasks.TaskStage.Pending
                              Tasks.TaskAdded.Place = None }
                          Tasks.TaskOperation.Update
                            { Tasks.TaskRevised.Id = Tasks.TaskId 1
                              Tasks.TaskRevised.Subject = None
                              Tasks.TaskRevised.ActiveForm = Some ""
                              Tasks.TaskRevised.Description = None
                              Tasks.TaskRevised.Stage = Some Tasks.TaskStage.Done
                              Tasks.TaskRevised.Place = Some (Tasks.TaskPlace.After (Tasks.TaskId 2)) }
                          Tasks.TaskOperation.Remove (Tasks.TaskId 2) ] } ]
            for event in everyCase do
                let env = { sampleEnvelope with Event = event }
                let roundTripped =
                    Codec.toString Events.sessionEventEnvelope env
                    |> Codec.fromString Events.sessionEventEnvelope
                    |> expect
                Expect.equal roundTripped env "event round-trip"

        testList "the task list" [
            let add (subject: string) (place: Tasks.TaskPlace option) =
                Tasks.TaskOperation.Add
                    { Tasks.TaskAdded.Subject = subject
                      Tasks.TaskAdded.ActiveForm = None
                      Tasks.TaskAdded.Description = None
                      Tasks.TaskAdded.Stage = Tasks.TaskStage.Pending
                      Tasks.TaskAdded.Place = place }
            let revise (id: int) =
                { Tasks.TaskRevised.Id = Tasks.TaskId id
                  Tasks.TaskRevised.Subject = None
                  Tasks.TaskRevised.ActiveForm = None
                  Tasks.TaskRevised.Description = None
                  Tasks.TaskRevised.Stage = None
                  Tasks.TaskRevised.Place = None }
            let stage (id: int) (stage: Tasks.TaskStage) = Tasks.TaskOperation.Update { revise id with Stage = Some stage }
            let move (id: int) (place: Tasks.TaskPlace) = Tasks.TaskOperation.Update { revise id with Place = Some place }
            let applied operations list = Tasks.TaskList.apply operations list |> expect
            let subjects list = Tasks.TaskList.items list |> List.map (fun (task: Tasks.TaskItem) -> task.Subject)
            let three = Tasks.TaskList.empty |> applied [ add "a" None; add "b" None; add "c" None ]

            testCase "tasks are numbered from 1 in the order they are added, and never again" <| fun () ->
                let next = three |> applied [ Tasks.TaskOperation.Remove (Tasks.TaskId 3) ] |> applied [ add "d" None ]
                let ids = Tasks.TaskList.items next |> List.map (fun task -> task.Id)
                Expect.equal ids [ Tasks.TaskId 1; Tasks.TaskId 2; Tasks.TaskId 4 ] "a removed number is not given again"

            testCase "a place puts a task at the front or after another, and a move keeps its number" <| fun () ->
                let placed = three |> applied [ add "first" (Some Tasks.TaskPlace.First); move 3 (Tasks.TaskPlace.After (Tasks.TaskId 1)) ]
                Expect.equal (subjects placed) [ "first"; "a"; "c"; "b" ] "the front, then after task 1"
                let moved = Tasks.TaskList.items placed |> List.find (fun task -> task.Subject = "c")
                Expect.equal moved.Id (Tasks.TaskId 3) "moving did not renumber it"

            testCase "a batch applies whole or not at all" <| fun () ->
                let refused = Tasks.TaskList.apply [ stage 1 Tasks.TaskStage.Done; Tasks.TaskOperation.Remove (Tasks.TaskId 9) ] three
                Expect.isError refused "an unknown task refuses the batch"
                Expect.equal (Tasks.TaskList.progress three).Done 0 "and the list it was given is unchanged"

            testCase "one task is active, read after the whole batch" <| fun () ->
                let started = three |> applied [ stage 1 Tasks.TaskStage.Active ]
                Expect.isError (Tasks.TaskList.apply [ stage 2 Tasks.TaskStage.Active ] started) "two active tasks are refused"
                let handedOn = started |> applied [ stage 2 Tasks.TaskStage.Active; stage 1 Tasks.TaskStage.Done ]
                let progress = Tasks.TaskList.progress handedOn
                Expect.equal (progress.Done, progress.Total) (1, 3) "one of three done"
                Expect.equal (progress.Current |> Option.map (fun task -> task.Subject)) (Some "b") "and task 2 in hand"

            testCase "a task that is done or active does not move" <| fun () ->
                let started = three |> applied [ stage 1 Tasks.TaskStage.Active; stage 2 Tasks.TaskStage.Done ]
                Expect.isError (Tasks.TaskList.apply [ move 1 Tasks.TaskPlace.First ] started) "the active task stays"
                Expect.isError (Tasks.TaskList.apply [ move 2 Tasks.TaskPlace.First ] started) "a done task stays"
                Expect.isError (Tasks.TaskList.apply [ move 3 (Tasks.TaskPlace.After (Tasks.TaskId 3)) ] started) "not after itself"

            testCase "a subject is short, and the list holds twenty tasks" <| fun () ->
                Expect.isError (Tasks.TaskList.apply [ add "   " None ] Tasks.TaskList.empty) "a blank subject"
                Expect.isError (Tasks.TaskList.apply [ add (String.replicate 61 "x") None ] Tasks.TaskList.empty) "a long subject"
                let twenty = Tasks.TaskList.empty |> applied [ for n in 1..20 -> add (string n) None ]
                Expect.isError (Tasks.TaskList.apply [ add "21" None ] twenty) "a twenty-first task"

            testCase "an update keeps what it does not name, and an empty text takes one away" <| fun () ->
                let described =
                    three
                    |> applied [ Tasks.TaskOperation.Update { revise 1 with Description = Some "  What it covers.  "; ActiveForm = Some "Doing a" } ]
                let task = Tasks.TaskList.items described |> List.head
                Expect.equal (task.Subject, task.Description) ("a", Some "What it covers.") "the subject kept, the description trimmed"
                let cleared = described |> applied [ Tasks.TaskOperation.Update { revise 1 with Description = Some "" } ]
                let task = Tasks.TaskList.items cleared |> List.head
                Expect.equal (task.Description, task.ActiveForm) (None, Some "Doing a") "only the description went"

            testCase "a summary is owed while a task is unfinished or a turn runs, and not for a finished list at rest" <| fun () ->
                Expect.isFalse (Tasks.TaskList.owed true Tasks.TaskList.empty) "an empty list says nothing"
                Expect.isTrue (Tasks.TaskList.owed false three) "an unfinished list is owed"
                let finished = three |> applied [ stage 1 Tasks.TaskStage.Done; stage 2 Tasks.TaskStage.Done; stage 3 Tasks.TaskStage.Done ]
                Expect.isTrue (Tasks.TaskList.owed true finished) "a finished list under a running turn is owed"
                Expect.isFalse (Tasks.TaskList.owed false finished) "a finished list at rest is a record"

            testCase "the log folds only the batches it holds, and a batch it would refuse changes nothing" <| fun () ->
                let changed operations = SessionEvent.TasksChanged { Tasks.TasksChanged.Operations = operations }
                let folded =
                    TaskLog.ofEvents
                        [ changed [ add "a" None; add "b" None ]
                          SessionEvent.PlanningChanged { Planning = true }
                          changed [ Tasks.TaskOperation.Remove (Tasks.TaskId 7) ]
                          changed [ stage 2 Tasks.TaskStage.Done ] ]
                Expect.equal (subjects folded) [ "a"; "b" ] "both tasks"
                Expect.equal (Tasks.TaskList.progress folded).Done 1 "and task 2 done"
        ]

        testCase "a gallery keeps its items in the order they went in, once each" <| fun () ->
            let item (name: string) = Content.ContentRef.create ("artifacts/" + name) |> expect
            let name = GalleryName.create "  trip " |> expect
            let edit added removed = { GalleryEdited.Name = name; GalleryEdited.Added = added; GalleryEdited.Removed = removed }
            let built =
                Galleries.empty
                |> Galleries.apply (edit [ item "a.png"; item "b.png"; item "a.png" ] [])
                |> Galleries.apply (edit [ item "c.png" ] [ item "a.png"; item "missing.png" ])
            Expect.equal (GalleryName.value name) "trip" "trimmed"
            Expect.equal (Galleries.items name built) [ item "b.png"; item "c.png" ] "removed, and nothing doubled"

        testCase "a gallery with nothing in it is gone" <| fun () ->
            let item = Content.ContentRef.create "artifacts/a.png" |> expect
            let name = GalleryName.create "trip" |> expect
            let emptied =
                Galleries.empty
                |> Galleries.apply { GalleryEdited.Name = name; GalleryEdited.Added = [ item ]; GalleryEdited.Removed = [] }
                |> Galleries.apply { GalleryEdited.Name = name; GalleryEdited.Added = []; GalleryEdited.Removed = [ item ] }
            Expect.equal (Galleries.all emptied) [] "no empty gallery is kept"
            Expect.isError (GalleryName.create "   ") "a blank name is refused"

        testCase "a watcher that is not a person does not decode as one" <| fun () ->
            // The wire shape of a principal is an actor's, so a stored person reads back
            // unchanged — and a stored agent, which older logs DO carry as the watcher of
            // an agent-started watch, is refused rather than resolved into something. The
            // fault this type closed was exactly a watcher the agent; letting one back in
            // through the decoder would reopen it one restart later.
            let stored (watcher: string) =
                sprintf
                    """{"type":"prTransitioned","payload":{"messageId":"t1","pr":{"repo":"octo/hello","number":12},"transition":"merged","state":"merged","checks":"green","watcher":%s}}"""
                    watcher
            Expect.isOk
                (Codec.fromString Events.sessionEvent (stored """{"kind":"peer","peerId":"ada"}"""))
                "a person reads back"
            Expect.isError
                (Codec.fromString Events.sessionEvent (stored """{"kind":"agent"}"""))
                "the agent is not a watcher this version can represent"

        testCase "the conflict transitions pin their wire strings and round-trip" <| fun () ->
            // A durable log's transition words are a contract: these two joined the
            // vocabulary after the others, and a rename would silently drop them from
            // every history that recorded one. Pinned as literals, not just round-tripped.
            let stored (word: string) =
                sprintf
                    """{"type":"prTransitioned","payload":{"messageId":"t1","pr":{"repo":"octo/hello","number":12},"transition":"%s","state":"open","checks":"green","watcher":{"kind":"peer","peerId":"ada"}}}"""
                    word
            let transitionOf event =
                match event with
                | PrTransitioned p -> p.Transition
                | _ -> failwith "not a transition"
            Expect.equal
                (Codec.fromString Events.sessionEvent (stored "conflicted") |> expect |> transitionOf)
                PrTransition.Conflicted "conflicted decodes"
            Expect.equal
                (Codec.fromString Events.sessionEvent (stored "resolved") |> expect |> transitionOf)
                PrTransition.Resolved "resolved decodes"
            Expect.equal
                (Codec.fromString Events.sessionEvent (stored "readyForReview") |> expect |> transitionOf)
                PrTransition.ReadyForReview "readyForReview decodes"
            Expect.equal
                (Codec.fromString Events.sessionEvent (stored "drafted") |> expect |> transitionOf)
                PrTransition.Drafted "drafted decodes"
            for t in [ PrTransition.Conflicted; PrTransition.Resolved; PrTransition.ReadyForReview; PrTransition.Drafted ] do
                let event =
                    PrTransitioned
                        { MessageId = MessageId.create "t1" |> expect
                          Pr = { Repo = RepoRef.create "octo/hello" |> expect; Number = 12 }
                          Transition = t
                          State = PrOpen
                          Checks = ChecksGreen
                          Watcher = Principal.Peer (PeerId.create "ada" |> expect); OccurredAt = None; Title = None }
                Expect.equal (Codec.fromString Events.sessionEvent (Codec.toString Events.sessionEvent event) |> expect) event "round-trip"

        testCase "a watch recorded before drafts were read decodes as not a draft" <| fun () ->
            // Wire compatibility: every existing log's watches carry no `draft`, and one
            // unreadable baseline would fail the whole log open.
            // A stored line, as written: the agent's watch on a draft it had just opened.
            let legacy =
                """{"type":"prWatched","payload":{"messageId":"05cca7f2-8b14-4c13-9e96-6dc3c41e9e31","pr":{"repo":"trinketworks/yession","number":875},"initial":{"state":"open","title":"feat(artifacts): serve a shared artifact over the content route","headSha":"4e14219ff7c5b91cfa38a03e352daffc40f0ee45","checks":"pending","queued":false,"mergeable":true},"author":{"kind":"agent"},"onBehalfOf":{"kind":"user","sub":"ada@example.com"}}}"""
            match Codec.fromString Events.sessionEvent legacy |> expect with
            | PrWatched watched -> Expect.isFalse (PrWatched.initial watched).Draft "no draft field is not a draft"
            | other -> failwithf "expected a watch, got %A" other

        testCase "a watch recorded before routes were read, armed, decodes as auto merge" <| fun () ->
            // Wire compatibility: `queued` was GitHub's REST `auto_merge`, and nothing else.
            let legacy =
                """{"type":"prWatched","payload":{"messageId":"w1","pr":{"repo":"octo/hello","number":12},"initial":{"state":"open","title":"t","headSha":"abc","checks":"pending","queued":true,"mergeable":true},"author":{"kind":"peer","peerId":"ada"}}}"""
            match Codec.fromString Events.sessionEvent legacy |> expect with
            | PrWatched watched -> Expect.equal (PrWatched.initial watched).Route (Some PrRoute.GitHubAutoMerge) "armed"
            | other -> failwithf "expected a watch, got %A" other

        testCase "a transition recorded as queued before the merge queue was told apart decodes as armed" <| fun () ->
            // It was only ever auto merge arriving; `enqueued` is the queue's own word now.
            let legacy =
                """{"type":"prTransitioned","payload":{"messageId":"t1","pr":{"repo":"octo/hello","number":12},"transition":"queued","state":"open","checks":"green","watcher":{"kind":"peer","peerId":"ada"}}}"""
            match Codec.fromString Events.sessionEvent legacy |> expect with
            | PrTransitioned p -> Expect.equal p.Transition PrTransition.Armed "armed"
            | other -> failwithf "expected a transition, got %A" other

        testCase "the way-in transitions round-trip" <| fun () ->
            for t in [ PrTransition.Armed; PrTransition.Enqueued; PrTransition.Stalled ] do
                let event =
                    PrTransitioned
                        { MessageId = MessageId.create "t1" |> expect
                          Pr = { Repo = RepoRef.create "octo/hello" |> expect; Number = 12 }
                          Transition = t
                          State = PrOpen
                          Checks = ChecksGreen
                          Watcher = Principal.Peer (PeerId.create "ada" |> expect); OccurredAt = None; Title = None }
                Expect.equal (Codec.fromString Events.sessionEvent (Codec.toString Events.sessionEvent event) |> expect) event "round-trip"

        testCase "a MessageSent persisted before Phase 3 (no queueId field) still decodes" <| fun () ->
            // Wire compatibility: event-log lines written by earlier versions carry no
            // queueId; they must decode to None, not fail the whole log open.
            let legacy =
                """{"type":"messageSent","payload":{"messageId":"msg-legacy","author":{"kind":"peer","peerId":"ada"},"body":"old line"}}"""
            let decoded = Codec.fromString Events.sessionEvent legacy |> expect
            Expect.equal
                decoded
                (MessageSent
                    { MessageId = MessageId.create "msg-legacy" |> expect
                      QueueId = None
                      Author = Principal.Peer (PeerId.create "ada" |> expect)
                      Body = "old line" })
                "a line without queueId decodes with QueueId = None"

        testCase "an agent message started before messages had antecedents still decodes" <| fun () ->
            // Every message started before the key existed was its turn's only one, which is
            // what `None` says — and a Required field here would refuse to open every session
            // recorded before it.
            let legacy =
                """{"type":"agentMessageStarted","payload":{"agentTurnId":"turn-legacy","messageId":"msg-legacy"}}"""
            let decoded = Codec.fromString Events.sessionEvent legacy |> expect
            Expect.equal
                decoded
                (AgentMessageStarted
                    { AgentTurnId = AgentTurnId.create "turn-legacy" |> expect
                      MessageId = MessageId.create "msg-legacy" |> expect
                      Antecedent = None })
                "a line without antecedent decodes with Antecedent = None"

        testCase "an account written before a stretch had a start covers the conversation from its start, and stands" <| fun () ->
            // Every account was one of the whole conversation before it, and nothing wrote one
            // again, so a log that says neither means both and not "unknown".
            let legacy =
                """{"type":"conversationCompacted","payload":{"messageId":"msg-legacy","through":"12","summary":"an account","tokensBefore":24,"tokensAfter":12}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent legacy |> expect)
                (ConversationCompacted
                    { MessageId = MessageId.create "msg-legacy" |> expect
                      After = None
                      Through = EventOffset.create 12L |> expect
                      Kind = SealKind.Final
                      Summary = "an account"
                      TokensBefore = 24
                      TokensAfter = 12 })
                "a line with no start and no kind decodes as what every account was"

        testCase "an account of a kind that this build does not know is refused" <| fun () ->
            let unknown =
                """{"type":"conversationCompacted","payload":{"messageId":"m","through":"12","kind":"draft","summary":"s","tokensBefore":24,"tokensAfter":12}}"""
            Expect.isError (Codec.fromString Events.sessionEvent unknown) "read as final, it would never be written again"

        testCase "a turn started before wakes existed decodes to a message cause" <| fun () ->
            // Pre-Plan-20 turns carried only `triggeredByMessageId` — every one was
            // message-triggered, wakes not yet a thing. The sum reads that back as
            // `TriggeredBy`, so the whole history of every session opens.
            let legacy =
                """{"type":"agentTurnStarted","payload":{"agentTurnId":"turn-legacy","triggeredByMessageId":"msg-legacy"}}"""
            let decoded = Codec.fromString Events.sessionEvent legacy |> expect
            Expect.equal
                decoded
                (AgentTurnStarted
                    { AgentTurnId = AgentTurnId.create "turn-legacy" |> expect
                      Cause = TurnCause.TriggeredBy (MessageId.create "msg-legacy" |> expect) })
                "a bare trigger id is a TriggeredBy cause"

        testCase "a turn line carrying neither cause fails to decode rather than yielding one with none" <| fun () ->
            // The sum's promise, held at the wire: a turn with no recorded cause is not a
            // thing this event can be. No real log holds such a line — this pins that a
            // corrupt one is refused, not silently admitted as an unauditable turn.
            let malformed = """{"type":"agentTurnStarted","payload":{"agentTurnId":"turn-x"}}"""
            Expect.isError (Codec.fromString Events.sessionEvent malformed) "neither cause present is not decodable"

        testCase "a sandbox persisted before repos could declare one still decodes" <| fun () ->
            // The scope rides in the SAME string rather than a new field, so a log written
            // when every sandbox was the session's own reads back as session-owned — the
            // compatibility is a property of the wire form, not a branch in the decoder.
            let legacy =
                """{"type":"workSandboxStarted","payload":{"messageId":"msg-legacy","sandbox":"build","backend":"srt","forwarded":[],"credentialOwner":null,"actor":{"kind":"agent"}}}"""
            let decoded = Codec.fromString Events.sessionEvent legacy |> expect
            Expect.equal
                decoded
                (WorkSandboxStarted
                    { MessageId = MessageId.create "msg-legacy" |> expect
                      Sandbox = SandboxRef.create SessionOwned (SandboxName.create "build" |> expect)
                      Backend = "srt"
                      Description = None
                      Checkout = None
                      // The `credentialOwner` the line carries is left unread: a start no
                      // longer names one, and the decoder does not refuse a log that did.
                      Forwarded = []
                      // A start recorded before the host became an author of a grant. Absent
                      // reads as "nothing was measured", which is the only honest answer for
                      // a sandbox nobody asked the question about.
                      Realisation = []
                      Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None })
                "a bare name is the sandbox the session itself owns"
    ]

let private shellProfileTests =
    let sandboxNamed name = SandboxRef.create SessionOwned (SandboxName.create name |> expect)
    let profileSet sandbox cwd : SessionEvent =
        ShellProfileSet
            { MessageId = MessageId.create "msg-1" |> expect
              Sandbox = sandbox
              WorkingDirectory = cwd |> Option.map RootPath.stored
              Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None }
    let fold events =
        events |> List.fold ShellProfileProjection.applyEvent ShellProfileProjection.empty
    let one, two = RepoRef.create "octo/one" |> expect, RepoRef.create "octo/two" |> expect
    let setBy actor cwd : ShellProfileSet =
        { MessageId = MessageId.create "msg-0" |> expect
          Sandbox = SandboxRef.defaultRef
          WorkingDirectory = cwd |> Option.map RootPath.stored
          Actor = actor; OnBehalfOf = None; CausedBy = None }
    testList "Shell profile (Plan 25)" [
        testCase "the newest set for a sandbox wins" <| fun () ->
            let folded =
                fold
                    [ profileSet SandboxRef.defaultRef (Some "/repos/one")
                      profileSet SandboxRef.defaultRef (Some "/repos/two") ]
            Expect.equal
                (ShellProfileProjection.workingDirectory SandboxRef.defaultRef folded)
                (Some (RootPath.stored "/repos/two"))
                "a profile is replaced, never accumulated"

        testCase "a set leaves the other sandboxes alone" <| fun () ->
            let folded =
                fold
                    [ profileSet SandboxRef.defaultRef (Some "/repos/one")
                      profileSet (sandboxNamed "test") (Some "/repos/two") ]
            Expect.equal
                (ShellProfileProjection.workingDirectory SandboxRef.defaultRef folded)
                (Some (RootPath.stored "/repos/one"))
                "a path is only a path inside the filesystem that has it"

        testCase "a clear returns its sandbox to no profile" <| fun () ->
            let folded =
                fold
                    [ profileSet SandboxRef.defaultRef (Some "/repos/one")
                      profileSet SandboxRef.defaultRef None ]
            Expect.equal
                (ShellProfileProjection.workingDirectory SandboxRef.defaultRef folded)
                None
                "back to wherever the sandbox puts them"

        testCase "a cleared sandbox is not listed at all" <| fun () ->
            let folded =
                fold
                    [ profileSet SandboxRef.defaultRef (Some "/repos/one")
                      profileSet (sandboxNamed "test") (Some "/repos/two")
                      profileSet SandboxRef.defaultRef None ]
            Expect.equal
                (ShellProfileProjection.listed folded |> List.map (fst >> SandboxRef.render))
                [ "test" ]
                "\"has a profile\" and \"starts somewhere\" are one question"

        testCase "a ShellProfileSet on the wire is the shape it has always been" <| fun () ->
            // Pinned as a literal, not round-tripped: a round-trip agrees with whatever the
            // codec currently does, and what a durable log needs is that the codec has not
            // changed under the lines already written.
            let pinned =
                """{"type":"shellProfileSet","payload":{"messageId":"msg-1","sandbox":"default","workingDirectory":"/repos/octo/hello","actor":{"kind":"agent"}}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent pinned |> expect)
                (profileSet SandboxRef.defaultRef (Some "/repos/octo/hello"))
                "the durable form decodes to the event"

        testCase "a directory under a tree is inside it, and so is the tree itself" <| fun () ->
            // What a caller deleting a checkout asks about every profile it might invalidate.
            Expect.isTrue (RootPath.isInside (RootPath.stored "/repos/octo/hello") (RootPath.stored "/repos/octo/hello")) "the tree itself"
            Expect.isTrue (RootPath.isInside (RootPath.stored "/repos/octo/hello") (RootPath.stored "/repos/octo/hello/src")) "and anything under it"
            Expect.isTrue (RootPath.isInside (RootPath.stored "/repos/octo/hello/") (RootPath.stored "/repos/octo/hello")) "however either side spells a directory"

        testCase "a sibling that merely shares a prefix is not inside it" <| fun () ->
            // The bug a bare `StartsWith` has, and the reason this is a function rather than
            // an inline test at the caller: `/repos/octo/hello-world` is a different checkout,
            // and clearing its profile because `/repos/octo/hello` went would be silent.
            Expect.isFalse
                (RootPath.isInside (RootPath.stored "/repos/octo/hello") (RootPath.stored "/repos/octo/hello-world"))
                "a prefix is not a parent unless it ends on a directory boundary"
            Expect.isFalse (RootPath.isInside (RootPath.stored "/repos/octo/hello") (RootPath.stored "/repos/octo")) "nor is the parent inside the child"

        testCase "a profile change reads in the timeline as a sentence" <| fun () ->
            // Everyone in the session is affected — the next terminal a PERSON opens lands
            // there too — and the timeline is the only place they would learn it.
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "session-1" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Agent
                  Timestamp = DateTimeOffset (2026, 8, 22, 0, 0, 0, TimeSpan.Zero)
                  Event = profileSet SandboxRef.defaultRef (Some "/repos/octo/hello") }
            let proj, _ =
                ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "set shell profile for default" "the line says what"
                Expect.equal
                    (ConversationItem.said item)
                    "set shell profile for default (terminals start in /repos/octo/hello)"
                    "the particular says where"
                Expect.equal item.Author ActorRef.Agent "attributed to whoever set it"
            | other -> failwithf "expected one act-note, got %A" other

        testCase "a profile at the sandbox's root says where in words" <| fun () ->
            // Stored as `.`, which at the end of a sentence reads as nothing at all.
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "session-1" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Agent
                  Timestamp = DateTimeOffset (2026, 8, 22, 0, 0, 0, TimeSpan.Zero)
                  Event = profileSet SandboxRef.defaultRef (Some ".") }
            let proj, _ =
                ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            Expect.equal
                (proj.Items |> List.map ConversationItem.said)
                [ "set shell profile for default (terminals start where the sandbox puts them)" ]
                "the root is where the sandbox puts them"

        testCase "a ShellProfileSet with no directory is the clear" <| fun () ->
            let pinned =
                """{"type":"shellProfileSet","payload":{"messageId":"msg-1","sandbox":"default","actor":{"kind":"agent"}}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent pinned |> expect)
                (profileSet SandboxRef.defaultRef None)
                "an absent directory decodes as None rather than failing the log open"

        testCase "a profile a repo's file set keeps what caused it on the wire" <| fun () ->
            let caused : SessionEvent =
                ShellProfileSet
                    { MessageId = MessageId.create "msg-1" |> expect
                      Sandbox = SandboxRef.defaultRef
                      WorkingDirectory = Some (RootPath.stored "repos/octo/one")
                      Actor = ActorRef.Configured one; OnBehalfOf = None
                      CausedBy = Some (Cause.Item (MessageId.create "added" |> expect)) }
            Expect.equal
                (Codec.toString Events.sessionEvent caused |> Codec.fromString Events.sessionEvent |> expect)
                caused
                "the cause round-trips, so the line still points at the repo added"

        // Which file applies is a function of WHICH repos declare one — never of the order
        // the repos arrived in.
        testCase "one declaring repo's directory is the one declared" <| fun () ->
            Expect.equal
                (ConfiguredProfile.declared [ one, RootPath.stored "repos/octo/one" ])
                (Some (RootPath.stored "repos/octo/one"))
                "the file's directory"

        testCase "two declaring repos declare nothing" <| fun () ->
            Expect.equal
                (ConfiguredProfile.declared [ one, RootPath.stored "repos/octo/one"; two, RootPath.stored "repos/octo/two" ])
                None
                "neither file wins"

        // In effect: a set wins, a declaration fills in where there is none.
        testCase "a declared profile is where terminals start while nobody has set one" <| fun () ->
            let proj = ShellProfileProjection.empty |> ShellProfileProjection.declare SandboxRef.defaultRef (Some (RootPath.stored "repos/octo/one"))
            Expect.equal
                (ShellProfileProjection.workingDirectory SandboxRef.defaultRef proj)
                (Some (RootPath.stored "repos/octo/one"))
                "the file's directory, with no event behind it"

        testCase "a set profile wins over a declared one" <| fun () ->
            let proj =
                fold [ profileSet SandboxRef.defaultRef (Some "elsewhere") ]
                |> ShellProfileProjection.declare SandboxRef.defaultRef (Some (RootPath.stored "repos/octo/one"))
            Expect.equal
                (ShellProfileProjection.workingDirectory SandboxRef.defaultRef proj)
                (Some (RootPath.stored "elsewhere"))
                "somebody's decision, not the file's"

        testCase "clearing a set profile falls back to the declared one" <| fun () ->
            let proj =
                fold [ profileSet SandboxRef.defaultRef (Some "elsewhere"); profileSet SandboxRef.defaultRef None ]
                |> ShellProfileProjection.declare SandboxRef.defaultRef (Some (RootPath.stored "repos/octo/one"))
            Expect.equal
                (ShellProfileProjection.workingDirectory SandboxRef.defaultRef proj)
                (Some (RootPath.stored "repos/octo/one"))
                "the file's directory again"

        testCase "a set a repo's file wrote in an older build is not replayed" <| fun () ->
            // The fold used to record `session.shell-profile` as a set authored by the file.
            // The files are read again every fold now, so replaying one would put back the
            // copy that could disagree with them.
            let proj = fold [ ShellProfileSet (setBy (ActorRef.Configured one) (Some "repos/octo/one")) ]
            Expect.equal (ShellProfileProjection.workingDirectory SandboxRef.defaultRef proj) None "the file's old copy is passed over"

        testCase "a declared profile is listed with the set ones" <| fun () ->
            let proj =
                fold [ profileSet (sandboxNamed "test") (Some "/repos/two") ]
                |> ShellProfileProjection.declare SandboxRef.defaultRef (Some (RootPath.stored "repos/octo/one"))
            Expect.equal
                (ShellProfileProjection.listed proj |> List.map (fun (sandbox, profile) -> SandboxRef.render sandbox, profile.WorkingDirectory))
                [ "default", Some (RootPath.stored "repos/octo/one"); "test", Some (RootPath.stored "/repos/two") ]
                "the query says where terminals start, wherever that came from"

        testCase "each of several declaring repos is told who else declares" <| fun () ->
            let three = RepoRef.create "octo/three" |> expect
            let told = ConfiguredProfile.conflicts [ one, RootPath.stored "a"; two, RootPath.stored "b"; three, RootPath.stored "c" ] |> Map.ofList
            Expect.equal (Map.count told) 3 "every one of them"
            Expect.stringContains (told |> Map.find one) "octo/three, octo/two also declare" "the others, by name"
            Expect.isEmpty (ConfiguredProfile.conflicts [ one, RootPath.stored "a" ]) "one alone conflicts with nobody"
    ]

let private repoTests =
    testList "Repos (Plan 14)" [
        testCase "RepoRef parses owner/repo, trims, and strips a pasted .git" <| fun () ->
            let r = RepoRef.create "  NickDarvey/yession.git  " |> expect
            Expect.equal (RepoRef.owner r) "NickDarvey" "owner"
            Expect.equal (RepoRef.repo r) "yession" ".git stripped"
            Expect.equal (RepoRef.value r) "NickDarvey/yession" "canonical form"
            Expect.equal (RepoRef.cloneUrl r) "https://github.com/NickDarvey/yession.git" "constructed clone url"
            Expect.equal (RepoRef.relativePath r) "NickDarvey/yession" "checkout path"

        testCase "RepoRef refuses everything that is not owner/repo" <| fun () ->
            Expect.isError (RepoRef.create "no-slash") "no slash"
            Expect.isError (RepoRef.create "a/b/c") "two slashes"
            Expect.isError (RepoRef.create "/repo") "empty owner"
            Expect.isError (RepoRef.create "owner/") "empty repo"
            Expect.isError (RepoRef.create "owner/re po") "whitespace inside"
            Expect.isError (RepoRef.create "https://github.com/o/r") "a URL is not a name — the url is constructed, never accepted"
            Expect.isError (RepoRef.create "owner/..") "dot-dot cannot traverse"
            Expect.isError (RepoRef.create (String.replicate 40 "a" + "/repo")) "owner over GitHub's cap"

        testCase "a repo link reads what a person copied: a name, a page, a git url" <| fun () ->
            let hello = RepoRef.create "octo/hello" |> expect
            for text in
                [ "octo/hello"
                  "  octo/hello.git "
                  "github.com/octo/hello"
                  "https://github.com/octo/hello"
                  "https://www.github.com/octo/hello/"
                  "http://github.com/octo/hello.git"
                  "git@github.com:octo/hello.git" ] do
                Expect.equal (RepoLink.parse text) (Some (RepoLink.Repo hello)) text

        testCase "a branch link keeps every segment of the branch, and drops what follows the page" <| fun () ->
            let hello = RepoRef.create "octo/hello" |> expect
            Expect.equal (RepoLink.parse "https://github.com/octo/hello/tree/main") (Some (RepoLink.Branch (hello, "main"))) "one segment"
            Expect.equal
                (RepoLink.parse "https://github.com/octo/hello/tree/feature/x?search=1#readme")
                (Some (RepoLink.Branch (hello, "feature/x")))
                "a branch with a slash, and the query and fragment gone"
            Expect.equal (RepoLink.parse "https://github.com/octo/hello/tree/") None "a tree page with no branch is not a branch link"

        testCase "a pull request link is the number, whichever tab it was copied from" <| fun () ->
            let hello = RepoRef.create "octo/hello" |> expect
            Expect.equal (RepoLink.parse "https://github.com/octo/hello/pull/42") (Some (RepoLink.PullRequest (hello, 42))) "the conversation"
            Expect.equal (RepoLink.parse "https://github.com/octo/hello/pull/42/files#diff-1") (Some (RepoLink.PullRequest (hello, 42))) "the files tab"
            Expect.equal (RepoLink.parse "https://github.com/octo/hello/pull/x") None "not a number"

        testCase "what is not a repo link is nothing, not a guess" <| fun () ->
            for text in
                [ ""
                  "hello there"
                  "https://gitlab.com/octo/hello"
                  "https://github.com/octo"
                  "https://github.com/octo/hello/blob/main/README.md"
                  "https://github.com/octo/hello/issues/3" ] do
                Expect.equal (RepoLink.parse text) None text

        testCase "the repos projection folds add, re-add, switch, and remove" <| fun () ->
            let msg n = MessageId.create n |> expect
            let repo = RepoRef.create "octo/hello" |> expect
            let ada = PeerId.create "ada" |> expect
            let folded =
                [ RepoCloned
                    { MessageId = msg "r1"
                      Repo = repo
                      Branch = "main"
                      Actor = PeerRef ada
                      AgentsMd = Some "say hi to every reviewer" }
                  RepoBranchSwitched { MessageId = msg "r2"; Repo = repo; Branch = "feature/x"; Created = true; Actor = ActorRef.Agent }
                  MessageSent { MessageId = msg "m"; QueueId = None; Author = Principal.Peer ada; Body = "hi" } ]
                |> List.fold ReposProjection.applyEvent ReposProjection.empty
            Expect.equal
                folded.Repos
                [ { Repo = repo
                    Branch = "feature/x"
                    AddedBy = PeerRef ada
                    AgentsMd = Some "say hi to every reviewer"
                    Skills = [] } ]
                "one repo, on the switched branch, carrying what its AGENTS.md said at add time"
            // Re-add with no file this time: the newest add wins, so a repo that removed its
            // AGENTS.md between adds is not still quoted from the last one.
            let readded =
                ReposProjection.applyEvent
                    folded
                    (RepoCloned { MessageId = msg "r3"; Repo = repo; Branch = "main"; Actor = ActorRef.Agent; AgentsMd = None })
            Expect.equal
                readded.Repos
                [ { Repo = repo; Branch = "main"; AddedBy = ActorRef.Agent; AgentsMd = None; Skills = [] } ]
                "re-add replaces in place, notes and all"
            let removed = ReposProjection.applyEvent readded (RepoRemoved { MessageId = msg "r4"; Repo = repo; Actor = PeerRef ada })
            Expect.equal removed.Repos [] "removed"

        // The add is recorded before the clone, and a repo is here only once its checkout is:
        // anything that acted on the add alone would act on a directory that is not there yet.
        testCase "a repo is in the projection once cloned, not once added, and never when the clone failed" <| fun () ->
            let msg n = MessageId.create n |> expect
            let repo = RepoRef.create "octo/hello" |> expect
            let added = RepoAdded { MessageId = msg "r1"; Repo = repo; Actor = ActorRef.Agent }
            let adding = ReposProjection.applyEvent ReposProjection.empty added
            Expect.equal adding.Repos [] "an add whose clone is running is not a repo"
            let failed =
                ReposProjection.applyEvent adding (RepoCloneFailed { MessageId = msg "r1"; Repo = repo; Reason = "not found"; Actor = ActorRef.Agent })
            Expect.equal failed.Repos [] "nor is one whose clone failed"
            let cloned =
                ReposProjection.applyEvent
                    adding
                    (RepoCloned { MessageId = msg "r1"; Repo = repo; Branch = "main"; Actor = ActorRef.Agent; AgentsMd = None })
            Expect.equal (cloned.Repos |> List.map (fun r -> r.Repo)) [ repo ] "the clone landing is what puts it here"

        testCase "an add is ONE item: running at once, then resolved in place by its clone's outcome" <| fun () ->
            let msg n = MessageId.create n |> expect
            let repo = RepoRef.create "octo/hello" |> expect
            let sessionId = SessionId.create "repo-session" |> expect
            let ada = PeerId.create "ada" |> expect
            let envelopesOf events =
                events
                |> List.mapi (fun i event ->
                    { EventId = EventId.fresh ()
                      SessionId = sessionId
                      Offset = EventOffset.create (int64 (i + 1)) |> expect
                      Actor = ActorRef.Session
                      Timestamp = DateTimeOffset(2026, 8, 8, 10, 0, 0, TimeSpan.Zero)
                      Event = event })
            let foldOf events = ConversationProjection.applyEvents None (envelopesOf events) ConversationProjection.empty |> fst
            let added = RepoAdded { MessageId = msg "r1"; Repo = repo; Actor = PeerRef ada }
            match (foldOf [ added ]).Items with
            | [ item ] ->
                Expect.equal item.Status ConversationItemStatus.Running "the add is drawn at once, running"
                Expect.equal (ConversationItem.headline item) "added repo github:octo/hello" "saying what was asked for"
                Expect.equal (noteDetail item) (Some "cloning") "and telling a reader with no running mark that it is not a checkout yet"
            | other -> failwithf "one item expected, got %A" other
            let cloned =
                foldOf
                    [ added
                      RepoCloned { MessageId = msg "r1"; Repo = repo; Branch = "main"; Actor = PeerRef ada; AgentsMd = None } ]
            match cloned.Items with
            | [ item ] ->
                Expect.equal item.Status Complete "the clone landing completes the same item"
                Expect.equal item.Offset (EventOffset.create 1L |> expect) "which keeps the place the add took"
                Expect.equal (noteDetail item) (Some "on branch main") "and now says the branch"
            | other -> failwithf "the clone must resolve the add in place, got %A" other
            let failed =
                foldOf [ added; RepoCloneFailed { MessageId = msg "r1"; Repo = repo; Reason = "github says not found"; Actor = PeerRef ada } ]
            match failed.Items with
            | [ item ] ->
                Expect.equal item.Status ConversationItemStatus.Failed "a failed clone fails the same item"
                Expect.equal (ConversationItem.headline item) "could not clone repo github:octo/hello" "saying it did not clone"
                Expect.equal (noteDetail item) (Some "github says not found") "and why, in the failure's words"
            | other -> failwithf "the failure must resolve the add in place, got %A" other

        // A log from before the add was recorded up front holds the clone alone. It has no
        // running item to resolve, so it is appended, complete — as it always read.
        testCase "a clone with no add before it reads as the add always did" <| fun () ->
            let repo = RepoRef.create "octo/hello" |> expect
            let envelope =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "repo-session" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Session
                  Timestamp = DateTimeOffset(2026, 8, 8, 10, 0, 0, TimeSpan.Zero)
                  Event = RepoCloned { MessageId = MessageId.create "r1" |> expect; Repo = repo; Branch = "main"; Actor = ActorRef.Agent; AgentsMd = None } }
            match (ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty |> fst).Items with
            | [ item ] ->
                Expect.equal item.Status Complete "complete"
                Expect.equal (ConversationItem.said item) "added repo github:octo/hello (on branch main)" "and said as before"
            | other -> failwithf "one item expected, got %A" other

        testCase "repo events fold into the timeline as attributed notes" <| fun () ->
            let msg n = MessageId.create n |> expect
            let repo = RepoRef.create "octo/hello" |> expect
            let sessionId = SessionId.create "repo-session" |> expect
            let ada = PeerId.create "ada" |> expect
            let envelopes =
                [ RepoCloned { MessageId = msg "r1"; Repo = repo; Branch = "main"; Actor = PeerRef ada; AgentsMd = None }
                  RepoBranchSwitched { MessageId = msg "r2"; Repo = repo; Branch = "fix/y"; Created = false; Actor = ActorRef.Agent }
                  RepoRemoved { MessageId = msg "r3"; Repo = repo; Actor = PeerRef ada } ]
                |> List.mapi (fun i event ->
                    { EventId = EventId.fresh ()
                      SessionId = sessionId
                      Offset = EventOffset.create (int64 (i + 1)) |> expect
                      Actor = ActorRef.Session
                      Timestamp = DateTimeOffset(2026, 8, 8, 10, 0, 0, TimeSpan.Zero)
                      Event = event })
            let proj, _ = ConversationProjection.applyEvents None envelopes ConversationProjection.empty
            Expect.isTrue (proj.Items |> List.forall isAct) "all notes"
            Expect.equal (proj.Items |> List.map ConversationItem.headline)
                [ "added repo github:octo/hello"; "switched github:octo/hello to branch fix/y"; "removed repo github:octo/hello" ]
                "the notes read as sentences, each naming its repository as prose spells one"
            Expect.equal
                (proj.Items
                 |> List.collect (fun i ->
                     match i.Content with
                     | ItemContent.Act act -> Phrase.refs (Act.phrase act)
                     | ItemContent.Message _
                     | ItemContent.Stopped _ -> []))
                (List.replicate 3 (EntityRef.Repo (RepoRef.create "octo/hello" |> expect)))
                "and each POINTS at it, so a screen draws the repository rather than its name"
            Expect.equal (proj.Items |> List.map noteDetail)
                [ Some "on branch main"; None; None ]
                "and the particulars a headline left out are still on the note"
            Expect.equal (proj.Items |> List.map (fun i -> i.Author)) [ PeerRef ada; ActorRef.Agent; PeerRef ada ] "attributed to the acting party"

        // A person's command has no tool result for its failure to come back in, so the
        // record is the only place it is said — and it is said by the process, as a failure,
        // not as anybody's refusal.
        testCase "a gated command that ran and failed folds in as a note saying which, and why" <| fun () ->
            let sessionId = SessionId.create "repo-session" |> expect
            let ada = UserRef (UserId.create "ada" |> expect)
            let envelope =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Session
                  Timestamp = DateTimeOffset(2026, 8, 8, 10, 0, 0, TimeSpan.Zero)
                  Event =
                    GatedCommandFailed
                        { MessageId = MessageId.create "f1" |> expect
                          Tool = "add_repo"
                          Summary = "add_repo octo/hello"
                          Author = ada
                          Reason = "github says not found" } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "failed add_repo octo/hello" "the headline names the act"
                Expect.equal (noteDetail item) (Some "github says not found") "the particulars say why"
                Expect.equal item.Author ActorRef.System "said by the process: nobody refused it"
            | other -> failwithf "one note expected, got %A" other

        // The split is for a screen. Every other reader — the agent's prompt above all — has
        // to be handed both halves, because the half a headline holds back is which
        // credential went into the sandbox and why a declaration was refused. A transcript
        // built from headlines would tell the agent a sandbox started and not whose key it
        // is holding.
        testCase "what an act says is its headline and its particulars together" <| fun () ->
            let note : ConversationItem =
                { MessageId = MessageId.create "n1" |> expect
                  Author = ActorRef.Agent
                  Content =
                    ItemContent.Act (
                        Act.RepoCloned
                            { MessageId = MessageId.create "n1" |> expect
                              Repo = RepoRef.create "octo/hello" |> expect
                              Branch = "main"
                              Actor = ActorRef.Agent
                              AgentsMd = None })
                  Status = Complete
                  Offset = EventOffset.create 1L |> expect
                  Woke = None; CausedBy = None }
            Expect.equal
                (ConversationItem.said note)
                "added repo github:octo/hello (on branch main)"
                "both halves, in one sentence"

        // And nothing invented where there is no second half: a seam printed over an item
        // that has one clause is punctuation standing for content that does not exist.
        testCase "an item holding nothing back says exactly its body" <| fun () ->
            let item content : ConversationItem =
                { MessageId = MessageId.create "n1" |> expect
                  Author = ActorRef.Agent
                  Content = content
                  Status = Complete
                  Offset = EventOffset.create 1L |> expect
                  Woke = None; CausedBy = None }
            Expect.equal
                (ConversationItem.said (item (ItemContent.Act ordinaryAct)))
                "removed repo github:octo/hello"
                "an act with one clause"
            Expect.equal
                (ConversationItem.said (item (ItemContent.Message "removed repo octo/hello")))
                "removed repo octo/hello"
                "and a message, which never has a second half at all"

        // What a checkout asks for is the one act on this timeline a person has to DECIDE
        // about, and the decision needs the whole set rather than a count of it. So the
        // headline may count, and the detail may not summarise — it carries every grant, in
        // the words the operator's own surface uses.
        testCase "a set of capabilities is counted in the headline and named whole underneath" <| fun () ->
            let asked (granted: string list) =
                let envelope : EventEnvelope<SessionEvent> =
                    { EventId = EventId.fresh ()
                      SessionId = SessionId.create "caps-session" |> expect
                      Offset = EventOffset.create 1L |> expect
                      Actor = ActorRef.Session
                      Timestamp = DateTimeOffset (2026, 8, 8, 10, 0, 0, TimeSpan.Zero)
                      Event =
                        SessionEvent.RepoCapabilitiesChanged
                            { RepoCapabilitiesChanged.MessageId = MessageId.create "c1" |> expect
                              RepoCapabilitiesChanged.Repo = RepoRef.create "octo/hello" |> expect
                              RepoCapabilitiesChanged.Granted = granted
                              RepoCapabilitiesChanged.Actor = ActorRef.Session
                              RepoCapabilitiesChanged.CausedBy = None } }
                let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
                match proj.Items with
                | [ item ] -> ConversationItem.headline item, noteDetail item
                | other -> failwithf "expected one note, got %A" other
            Expect.equal
                (asked [ "/nix, read-only"; "reaches cache.nixos.org"; "reaches anywhere" ])
                ("asked for 3 capabilities", Some "/nix, read-only; reaches cache.nixos.org; reaches anywhere")
                "counted, then named — every one of them"

        // The counterpart, and the reason the count is not unconditional: "asks for 1
        // capability" over a line naming it is a headline that says less than the thing
        // under it.
        testCase "one capability is the headline, with nothing left to say underneath" <| fun () ->
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "caps-session" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Session
                  Timestamp = DateTimeOffset (2026, 8, 8, 10, 0, 0, TimeSpan.Zero)
                  Event =
                    SessionEvent.RepoCapabilitiesChanged
                        { RepoCapabilitiesChanged.MessageId = MessageId.create "c1" |> expect
                          RepoCapabilitiesChanged.Repo = RepoRef.create "octo/hello" |> expect
                          RepoCapabilitiesChanged.Granted = [ "/nix, read-only" ]
                          RepoCapabilitiesChanged.Actor = ActorRef.Session
                          RepoCapabilitiesChanged.CausedBy = None } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "asked for /nix, read-only" "the grant itself"
                Expect.equal (noteDetail item) None "and no second line restating it"
            | other -> failwithf "expected one note, got %A" other
    ]

let private chapterTests =
    /// Somebody's own words, unless a case says otherwise — what a name is made from.
    let itemSaying id content : ConversationItem =
        { MessageId = MessageId.create id |> expect
          Author = ActorRef.UserRef (UserId.create "ada" |> expect)
          Content = content
          Status = Complete
          Offset = EventOffset.create 1L |> expect
          Woke = None; CausedBy = None }
    let notable = itemSaying "n" (ItemContent.Act notableAct)
    let ordinary = itemSaying "o" (ItemContent.Act ordinaryAct)
    let said = itemSaying "s" (ItemContent.Message "something happened")
    /// A policy written for these cases rather than the product's, so what they pin is the
    /// MECHANISM — a verdict's precedence, a stretch, a name — and a change to which acts
    /// open chapters by themselves (`AutoChapters`) cannot turn any of them red.
    let policy : ChapterPolicy =
        { ChapterPolicy.OpensByNature = fun _ item -> item.MessageId = notable.MessageId
          ChapterPolicy.Guess = fun _ -> None }
    /// What somebody's verdict alone looks like, without a name over it — the shape a doc
    /// written before chapters had names decodes to, and the one an auto-chapter keeps.
    let verdict (item: ConversationItem) (opens: bool) =
        Map.ofList [ item.MessageId, { Opens = opens; Name = Ylmish.Text.empty } ]
    let opensOf (item: ConversationItem) (chapters: Map<MessageId, ChapterMark<Ylmish.Text>>) =
        chapters |> Map.tryFind item.MessageId |> Option.map (fun mark -> mark.Opens)
    let nameIn (item: ConversationItem) (chapters: Map<MessageId, ChapterMark<Ylmish.Text>>) =
        chapters |> Map.tryFind item.MessageId |> Option.map (fun mark -> Ylmish.Text.toString mark.Name)
    testList "Chapters (where the session divides)" [
        // The default half. A watch is the reason somebody is waiting, so its news opens a
        // chapter without anybody having asked for one.
        testCase "where the policy opens one, it opens with nobody having said anything" <| fun () ->
            Expect.isTrue (Chapters.opens policy Map.empty [ notable ] notable) "a chapter opens here"
            Expect.isFalse (Chapters.opens policy Map.empty [ ordinary ] ordinary) "and an ordinary act is not"

        // The half that makes the default affordable. A default nobody can refuse becomes
        // noise the first time it is wrong.
        testCase "a person's no closes a chapter an act opens by nature" <| fun () ->
            Expect.isFalse (Chapters.opens policy (verdict notable false) [ notable ] notable) "their answer, not the act's"

        // And the other direction: a chapter can open anywhere something was said, which is
        // what makes these the reader's own divisions rather than a feed of what this
        // repository thinks is important.
        testCase "a person's yes opens one where nothing would have" <| fun () ->
            Expect.isTrue (Chapters.opens policy (verdict said true) [ said ] said) "a message somebody chose"

        // `toggle` takes the ITEM, so the caller never has to know what it defaulted to —
        // which is the whole reason the default and the verdict are read in one place.
        testCase "toggling an act that is notable by nature records the no" <| fun () ->
            Expect.equal (opensOf notable (Chapters.toggle Yession.App.Collab.CollabText.ylmish policy [ notable ] notable Map.empty)) (Some false) "recorded, not merely absent"

        // Absence and no are different answers, so coming back from a no is a yes rather
        // than a delete — and a later change to what is notable by nature cannot silently
        // reverse a decision somebody has already made.
        testCase "toggling it back records the yes, rather than forgetting the answer" <| fun () ->
            let chapters = Map.empty |> Chapters.toggle Yession.App.Collab.CollabText.ylmish policy [ notable ] notable |> Chapters.toggle Yession.App.Collab.CollabText.ylmish policy [ notable ] notable
            Expect.equal (opensOf notable chapters) (Some true) "an answer either way"

        // What makes a policy safe to refine: it is shown only what came BEFORE an item, so a
        // chapter it opened cannot be closed by anything said after it.
        testCase "the policy is shown what came before an item, newest first, and nothing after" <| fun () ->
            let shown = System.Collections.Generic.List<string * string list> ()
            let watching : ChapterPolicy =
                { ChapterPolicy.Guess = (fun _ -> None)
                  ChapterPolicy.OpensByNature =
                    fun before item ->
                        shown.Add (MessageId.value item.MessageId, before |> List.map (fun i -> MessageId.value i.MessageId))
                        false }
            Chapters.openings watching Map.empty [ said; ordinary; notable ] |> ignore
            Expect.equal (List.ofSeq shown) [ "s", []; "o", [ "s" ]; "n", [ "o"; "s" ] ] "each item, with its past and no future"

        testCase "the chapters keep the order the conversation holds them in" <| fun () ->
            Expect.equal
                (Chapters.over policy (verdict said true) [ said; ordinary; notable ] |> List.map (fun i -> i.MessageId))
                [ said.MessageId; notable.MessageId ]
                "both chapters, in timeline order"

        // --- What it is called ----------------------------------------------------------

        // A message is markdown, and a chapter is a line. The first line is the part of a
        // message a person wrote as its subject, whether or not they meant to.
        testCase "a message is named by its first line" <| fun () ->
            let message = itemSaying "m" (ItemContent.Message "Do both ends.\nUpstream so it fails loudly.")
            Expect.equal (Chapters.defaultName policy message) "Do both ends." "the first line, and only it"

        testCase "a long first line is cut on a word boundary, and says it was cut" <| fun () ->
            let message =
                itemSaying "m" (ItemContent.Message "Upstream: capture under pipefail and refuse an empty result")
            let name = Chapters.defaultName policy message
            Expect.isTrue (name.EndsWith "…") (sprintf "a cut name says so, got %s" name)
            Expect.isFalse (name.Contains "resul…") "and the cut falls between words, not inside one"

        // An act note arrives as a sentence somebody already wrote short. Cutting it would be
        // taking a headline and making a worse headline.
        testCase "a short act headline is its whole name" <| fun () ->
            let act =
                itemSaying "a" (ItemContent.Act notableAct)
            Expect.equal (Chapters.defaultName policy act) "default could not start its setup" "nothing to cut"

        // The guess reads the line's WORDS. A line that opens with markdown opens with
        // punctuation that says how it is set, not what it says.
        testCase "a line that opens with markdown is named by what it says" <| fun () ->
            let bulleted = itemSaying "b" (ItemContent.Message "- ship the guard first")
            Expect.equal (Chapters.defaultName policy bulleted) "ship the guard first" "the bullet is not the name"

        // The name belongs to the SESSION from the moment the chapter does, so every peer
        // reads the same words — and the person who wants to change them has something to
        // change rather than an empty field.
        testCase "opening a chapter writes the guess down" <| fun () ->
            let message = itemSaying "m" (ItemContent.Message "Do both ends.")
            Expect.equal (nameIn message (Chapters.toggle Yession.App.Collab.CollabText.ylmish policy [ message ] message Map.empty)) (Some "Do both ends.") "seeded, not left empty"

        // A mis-tap costs a chapter, never a sentence.
        testCase "closing a chapter keeps the name somebody wrote" <| fun () ->
            let chapters =
                Map.empty
                |> Chapters.toggle Yession.App.Collab.CollabText.ylmish policy [ said ] said
                |> Chapters.rename policy [ said ] said (Ylmish.Text.ofString "Where it was settled")
                |> Chapters.toggle Yession.App.Collab.CollabText.ylmish policy [ said ] said
            Expect.equal (opensOf said chapters) (Some false) "the chapter is closed"
            Expect.equal (nameIn said chapters) (Some "Where it was settled") "and the words are still there"

        testCase "a name somebody wrote is what the chapter is called" <| fun () ->
            let chapters = Map.ofList [ said.MessageId, { Opens = true; Name = Ylmish.Text.ofString "The decision" } ]
            Expect.equal (Chapters.name Yession.App.Collab.CollabText.ylmish policy chapters said) "The decision" "theirs, not the guess"

        // The case the fallback exists for: an act that opens a chapter by nature has no
        // entry at all until somebody touches it, and a decoded doc written before names
        // has an entry with nothing in it. Both read as the guess.
        testCase "a chapter nobody has named is called what the message says" <| fun () ->
            Expect.equal (Chapters.name Yession.App.Collab.CollabText.ylmish policy Map.empty said) "something happened" "no entry, still a name"
            Expect.equal (Chapters.name Yession.App.Collab.CollabText.ylmish policy (verdict said true) said) "something happened" "an empty name, still a name"

        // Renaming is not a way to divide the session: what it writes down is the verdict the
        // item already carried, so naming a chapter that opened by itself leaves it open.
        testCase "renaming a chapter nobody opened keeps the verdict it had" <| fun () ->
            let chapters = Chapters.rename policy [ notable ] notable (Ylmish.Text.ofString "The watch begins") Map.empty
            Expect.equal (opensOf notable chapters) (Some true) "still open, by nature"
            Expect.equal (nameIn notable chapters) (Some "The watch begins") "and now it is called something"

        // --- Whether anything may write over it ------------------------------------------

        // The promise that lets something else write names at all, and the only thing
        // standing behind it. `toggle` seeds the guess, so a chapter has words from the
        // moment it exists — "has it got a name yet" is not a question about emptiness.
        testCase "a chapter still wearing the guess is unwritten" <| fun () ->
            Expect.isTrue (Chapters.unwritten Yession.App.Collab.CollabText.ylmish policy (Chapters.toggle Yession.App.Collab.CollabText.ylmish policy [ said ] said Map.empty) said) "the guess is not a name"

        testCase "a chapter somebody named is not" <| fun () ->
            let chapters = Chapters.rename policy [ said ] said (Ylmish.Text.ofString "Where it was settled") Map.empty
            Expect.isFalse (Chapters.unwritten Yession.App.Collab.CollabText.ylmish policy chapters said) "theirs, and nothing may type over it"

        // An act that opens a chapter by nature has no entry at all until somebody touches
        // it. That is the commonest unwritten chapter there is, and a test of the map alone
        // would miss every one of them.
        testCase "a chapter nobody has touched is unwritten" <| fun () ->
            Expect.isTrue (Chapters.unwritten Yession.App.Collab.CollabText.ylmish policy Map.empty notable) "no entry, no name"

        // --- What a chapter covers --------------------------------------------------------

        // What a reader takes a chapter to mean: this, and everything after it, until the
        // next chapter starts. Which is therefore what naming one has to read.
        testCase "a chapter covers its own stretch, up to where the next one begins" <| fun () ->
            let a = itemSaying "a" (ItemContent.Message "first")
            let b = itemSaying "b" (ItemContent.Message "second")
            let c = itemSaying "c" (ItemContent.Message "third")
            let d = itemSaying "d" (ItemContent.Message "fourth")
            let chapters =
                Map.ofList
                    [ a.MessageId, { Opens = true; Name = Ylmish.Text.empty }
                      c.MessageId, { Opens = true; Name = Ylmish.Text.empty } ]
            Expect.equal
                (Chapters.covers policy chapters [ a; b; c; d ] a |> List.map ConversationItem.said)
                [ "first"; "second" ]
                "up to the next chapter, and not past it"

        testCase "the last chapter covers the rest of the session" <| fun () ->
            let a = itemSaying "a" (ItemContent.Message "first")
            let b = itemSaying "b" (ItemContent.Message "second")
            let chapters = Map.ofList [ a.MessageId, { Opens = true; Name = Ylmish.Text.empty } ]
            Expect.equal
                (Chapters.covers policy chapters [ a; b ] a |> List.map ConversationItem.said)
                [ "first"; "second" ]
                "nothing after it to stop at"

        // --- What to ask, and what to do with the answer -----------------------------------

        testCase "the ask carries the chapter's own stretch" <| fun () ->
            let a = itemSaying "a" (ItemContent.Message "first")
            let b = itemSaying "b" (ItemContent.Message "second")
            let c = itemSaying "c" (ItemContent.Message "third")
            let chapters =
                Map.ofList
                    [ a.MessageId, { Opens = true; Name = Ylmish.Text.empty }
                      c.MessageId, { Opens = true; Name = Ylmish.Text.empty } ]
            Expect.equal (Chapters.summaryAsk (Chapters.reading policy chapters [ a; b; c ] a) None).Lines [ "first"; "second" ] "its own, and no more"

        // A session can hold a stack trace, a diff, or forty messages. A name is made from
        // the shape of a chapter, and an ask that sent all of it would spend a model's
        // context on the part that moves a name least.
        testCase "a chapter longer than anybody reads is not sent whole" <| fun () ->
            let long = itemSaying "l" (ItemContent.Message (String.replicate 500 "word "))
            let chapters = Map.ofList [ long.MessageId, { Opens = true; Name = Ylmish.Text.empty } ]
            let ask = Chapters.summaryAsk (Chapters.reading policy chapters [ long ] long) None
            let sent = ask.Lines |> List.sumBy (fun line -> line.Length)
            Expect.isTrue (sent < (ConversationItem.said long).Length) "bounded, rather than the whole of it"

        // A model writes prose. Every shape it writes that a name cannot hold is something
        // WRAPPING the words, so what comes back is unwrapped rather than rejected.
        testCase "an answer in quotes is a name without them" <| fun () ->
            Expect.equal (Chapters.shaped "\"The rollback\"") (Some "The rollback") "the words, not the quoting"

        testCase "an answer with more than one line is named by the first" <| fun () ->
            Expect.equal
                (Chapters.shaped "The rollback\nand why we took it")
                (Some "The rollback")
                "a rule holds one line"

        // The provider is told the budget, and a provider that ignores it cannot put a name
        // on the rule that the rule will not hold — because the cut is the guess's own.
        testCase "an answer longer than a rule holds is cut like the guess is" <| fun () ->
            let long = "Upstream: capture under pipefail and refuse an empty result before publishing"
            match Chapters.shaped long with
            | None -> failwith "a long answer is still an answer"
            | Some name ->
                Expect.isTrue (name.EndsWith "…") (sprintf "a cut name says so, got %s" name)
                Expect.isTrue (name.Length < long.Length) "and it is shorter than what came back"

        // So a caller has one case for "no words this time" rather than a name that is an
        // empty string, which every surface would then have to notice.
        testCase "an answer with nothing in it is no name at all" <| fun () ->
            Expect.isNone (Chapters.shaped "   \n  ") "nothing usable, nothing returned"
    ]

/// The session's own account of its life: that it began, that it came back, and what a turn
/// is told about both. (The doc comment this replaced described the watch contract — it was
/// copied from the suite below and never said anything about these cases.)
let private sessionLifecycleTests =
    let resumedAt = DateTimeOffset (2026, 9, 25, 13, 0, 0, TimeSpan.Zero)
    let lastHeard = resumedAt.AddHours -9.0
    let resumed = SessionResumed { MessageId = MessageId.create "r1" |> expect; LastHeardAt = lastHeard }
    let at (offset: int64) (time: DateTimeOffset) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = SessionId.create "resume-session" |> expect
          Offset = EventOffset.create offset |> expect
          Actor = ActorRef.Session
          Timestamp = time
          Event = event }
    let started = SessionStarted { MessageId = MessageId.create "s1" |> expect }
    let saidIn (projection: ConversationProjection) =
        projection.Items |> List.map ConversationItem.said |> String.concat "\n"
    testList "A session's own account of its life" [
        // This case used to assert the opposite: starting was lifecycle and put nothing on
        // the timeline. It is an item now because what the first boot brings up names it as
        // its cause, and a cause is an item a reader can be pointed at.
        testCase "starting is an item on the timeline" <| fun () ->
            let projection, _ = ConversationProjection.applyEvents None [ at 0L lastHeard started ] ConversationProjection.empty
            Expect.stringContains (saidIn projection) "session started" "the item a boot's acts can point at"

        testCase "says so on the timeline, with how long it was stopped" <| fun () ->
            let projection, _ = ConversationProjection.applyEvents None [ at 1L resumedAt resumed ] ConversationProjection.empty
            Expect.stringContains (saidIn projection) "stopped for 9h" "the gap, in words the screen and the agent share"

        // What this replaced asserted that `StartedAt` was the timestamp of whatever envelope
        // came first — an `McpServerAvailable`, in its own fixture. That was the defect, not
        // the contract: the answer is read from the event that states it.
        testCase "it began when the session said it did, not when the first event happened" <| fun () ->
            let began = lastHeard.AddDays -1.0
            let history =
                SessionHistory.ofEnvelopes
                    [ at 0L (began.AddMinutes -1.0) (McpServerAvailable { MessageId = MessageId.create "m" |> expect; Name = McpServerName.create "serial" |> expect })
                      at 1L began (SessionStarted { MessageId = MessageId.create "msg-started" |> expect })
                      at 2L resumedAt resumed ]
            Expect.equal history.StartedAt (Some began) "the SessionStarted envelope's time, not the earlier event's"

        // A page of a log is not a log, and this cannot tell them apart — so absent the event
        // it says nothing rather than offering the window's beginning as the session's.
        testCase "a history with no start event claims no start" <| fun () ->
            let history =
                SessionHistory.ofEnvelopes
                    [ at 0L lastHeard (McpServerAvailable { MessageId = MessageId.create "m" |> expect; Name = McpServerName.create "serial" |> expect }) ]
            Expect.isNone history.StartedAt "no event said so"

        // Two of them, or the name is a claim the fixture cannot support: one resumption
        // satisfies "the last resumption" and "any resumption" alike.
        testCase "it last came back at the LATEST resumption, with since when" <| fun () ->
            let earlier = SessionResumed { MessageId = MessageId.create "r0" |> expect; LastHeardAt = lastHeard.AddDays -2.0 }
            let history =
                SessionHistory.ofEnvelopes
                    [ at 0L (resumedAt.AddDays -1.0) earlier
                      at 1L resumedAt resumed ]
            Expect.equal history.LastResumed (Some { At = resumedAt; LastHeardAt = lastHeard }) "the later one, both ends of its gap"
    ]

let private watchChangedTests =
    let repo = RepoRef.create "octo/hello" |> expect
    let pr = PrRef.create repo 12 |> expect
    let ada = Principal.Peer (PeerId.create "ada" |> expect)
    let noticedAt = DateTimeOffset (2026, 9, 25, 9, 0, 0, TimeSpan.Zero)
    let merged (occurredAt: DateTimeOffset option) : SessionEvent =
        PrTransitioned
            { MessageId = MessageId.create "t1" |> expect
              Pr = pr
              Transition = PrTransition.Merged
              State = PrMerged
              Checks = ChecksGreen
              Watcher = ada
              OccurredAt = occurredAt; Title = None }
    let recorded (offset: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = SessionId.create "watch-session" |> expect
          Offset = EventOffset.create offset |> expect
          Actor = ActorRef.System
          Timestamp = noticedAt
          Event = event }
    /// What the timeline says about the one change — the sentence the screen shows and the
    /// agent is given, one and the same (`ConversationItem.said`).
    let said (event: SessionEvent) =
        let projection, _ = ConversationProjection.applyEvents None [ recorded 1L event ] ConversationProjection.empty
        projection.Items |> List.map ConversationItem.said |> String.concat "\n"

    testList "What every watched change keeps" [
        testCase "a pull request's change keeps the contract, with when it happened" <| fun () ->
            let at = noticedAt.AddHours -8.0
            match Watching.WatchChanged.ofEvent (merged (Some at)) with
            | Some change ->
                Expect.equal change.Watcher ada "whose watch noticed"
                Expect.equal change.OccurredAt (Some at) "and when it happened at the source"
            | None -> failwith "a pull request's change is a watched change"

        // After an outage the first look finds eight hours of news at once. Recorded now, it
        // would read as happening now; the sentence says when it really did.
        testCase "a change noticed long after it happened says so" <| fun () ->
            Expect.stringContains (said (merged (Some (noticedAt.AddHours -8.0)))) "happened 8h before it was noticed" "the gap, in the sentence"

        testCase "a change noticed on time says nothing more" <| fun () ->
            Expect.isFalse ((said (merged (Some (noticedAt.AddSeconds -20.0)))).Contains "before it was noticed") "a look's own rhythm is not late"

        testCase "a change whose source gave no time says nothing more" <| fun () ->
            Expect.isFalse ((said (merged None)).Contains "before it was noticed") "not knowing is not lateness"

        testCase "each change is dated by the time that belongs to it" <| fun () ->
            let merged = noticedAt.AddHours -3.0
            let settled = noticedAt.AddHours -5.0
            let times = { MergedAt = Some merged; ClosedAt = Some merged; ChecksSettledAt = Some settled }
            Expect.equal (PrTransition.occurredAt times PrTransition.Merged) (Some merged) "a merge, when it merged"
            Expect.equal (PrTransition.occurredAt times PrTransition.ChecksPassed) (Some settled) "a verdict, when the checks settled"
            Expect.equal (PrTransition.occurredAt times PrTransition.Conflicted) None "a computed conflict has no time of its own"
    ]

let private prWatchTests =
    let msg n = MessageId.create n |> expect
    let repo = RepoRef.create "octo/hello" |> expect
    let pr = PrRef.create repo 12 |> expect
    let ada = PeerId.create "ada" |> expect
    let bob = PeerId.create "bob" |> expect
    let snapshotOf state checks route : PrSnapshot =
        { State = state; Title = "Add feature"; HeadSha = "abc123"; Checks = checks; Route = route; Mergeable = None; Review = None; Behind = false; Draft = false; Times = PrTimes.none }
    let snapshot state checks : PrSnapshot = snapshotOf state checks None
    let autoMerge = Some PrRoute.GitHubAutoMerge
    let inQueue position state = Some (PrRoute.GitHubMergeQueue (position, state))
    /// The baseline as a watch that has never seen it on its way in reads it.
    let known state checks : PrKnown = { State = state; Checks = checks; WayIn = PrWayIn.Idle; Mergeable = None; Draft = false }
    /// ...as one that was last told auto merge is armed...
    let armed state checks : PrKnown = { known state checks with WayIn = PrWayIn.Armed }
    /// ...and as one that was last told it entered the merge queue.
    let queued state checks : PrKnown = { known state checks with WayIn = PrWayIn.Queued }
    let started state checks : SessionEvent =
        PrWatched.create (msg "w1") (Authority.ofAuthor (Principal.Peer ada)) pr (snapshot state checks)
        |> expect
        |> PrWatched
    let transitioned transition state checks : SessionEvent =
        PrTransitioned
            { MessageId = msg "t1"; Pr = pr; Transition = transition; State = state; Checks = checks; Watcher = Principal.Peer ada; OccurredAt = None; Title = None }
    let created title : SessionEvent =
        SessionEvent.PrCreated
            { MessageId = msg "c1"; Pr = pr; Title = title; Head = "topic"; Base = "master"; Draft = false; Actor = PeerRef ada }
    /// A pull request's whole story as the timeline tells it: opened, watched, a red check,
    /// merged (with the title the look read), and the watch let go.
    let prStory : SessionEvent list =
        [ created "Add feature"
          PrWatched.create (msg "w1") (Authority.ofAuthor (Principal.Peer ada)) pr (snapshotOf PrOpen ChecksPending None)
          |> expect
          |> SessionEvent.PrWatched
          SessionEvent.PrTransitioned
            { MessageId = msg "w2"; Pr = pr; Transition = PrTransition.ChecksFailed; State = PrOpen; Checks = ChecksRed
              Watcher = Principal.Peer ada; OccurredAt = None; Title = Some "Add feature" }
          SessionEvent.PrTransitioned
            { MessageId = msg "w3"; Pr = pr; Transition = PrTransition.Merged; State = PrMerged; Checks = ChecksGreen
              Watcher = Principal.Peer ada; OccurredAt = None; Title = Some "Add feature" }
          SessionEvent.PrUnwatched { MessageId = msg "w4"; Pr = pr; Actor = PeerRef ada } ]
    let enveloped (events: SessionEvent list) =
        events
        |> List.mapi (fun i event ->
            { EventId = EventId.fresh ()
              SessionId = SessionId.create "pr-session" |> expect
              Offset = EventOffset.create (int64 (i + 1)) |> expect
              Actor = ActorRef.Session
              Timestamp = DateTimeOffset (2026, 8, 27, 10, 0, 0, TimeSpan.Zero)
              Event = event })
    /// The projection folds ENVELOPES, because when a watch last moved is the envelope's
    /// timestamp and nothing in a payload says it. Minute-apart stamps, so a test can tell
    /// which event a `Since` came from.
    let at (minute: int) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = SessionId.create "pr-session" |> expect
          Offset = EventOffset.create 1L |> expect
          Actor = ActorRef.System
          Timestamp = DateTimeOffset (2026, 8, 27, 10, minute, 0, TimeSpan.Zero)
          Event = event }
    let fold envelopes = envelopes |> List.fold PrWatchesProjection.applyEvent PrWatchesProjection.empty

    testList "Watched pull requests" [
        testCase "PrRef parses a number and renders canonically" <| fun () ->
            Expect.equal (PrRef.render pr) "octo/hello#12" "canonical rendering"
            Expect.isError (PrRef.create repo 0) "zero is not a PR number"
            Expect.isError (PrRef.create repo -3) "nor is a negative"

        // A draft is what a pull request is before a provider has numbered it, and these
        // are the refusals that are true of a pull request rather than of GitHub — each one
        // a round trip an agent does not spend to be told the same thing in someone else's
        // words.
        testCase "a draft keeps what it was given, trimmed" <| fun () ->
            let drafted = PrDraft.create repo "  topic  " " master " "  Add feature  " (Some "why") false |> expect
            Expect.equal drafted.Head "topic" "the head, trimmed"
            Expect.equal drafted.Base "master" "the base, trimmed"
            Expect.equal drafted.Title "Add feature" "the title, trimmed"
            Expect.equal drafted.Body (Some "why") "and the body as written"
            Expect.equal (PrDraft.render drafted) "octo/hello topic -> master" "named for a reader"

        // A description that is only whitespace is no description, and must not reach a
        // provider as one: what a squash-merge would make of it is a commit body of spaces.
        testCase "a draft whose body is nothing has no body" <| fun () ->
            let drafted = PrDraft.create repo "topic" "master" "Add feature" (Some "  \n ") false |> expect
            Expect.equal drafted.Body None "whitespace is all a body has to be, so that is not one"

        testCase "a draft with no title is refused" <| fun () ->
            Expect.isError (PrDraft.create repo "topic" "master" "   " None false) "a title nobody wrote"

        testCase "a draft with a branch nobody named is refused" <| fun () ->
            Expect.isError (PrDraft.create repo "" "master" "Add feature" None false) "no head"
            Expect.isError (PrDraft.create repo "topic" "  " "Add feature" None false) "no base"

        // A title in the wrong argument, which is what a branch with a space in it always is.
        testCase "a branch that cannot be one is refused" <| fun () ->
            Expect.isError (PrDraft.create repo "add a feature" "master" "Add feature" None false) "not a ref name"

        testCase "a head that is its own base is refused" <| fun () ->
            Expect.isError (PrDraft.create repo "master" "master" "Add feature" None false) "nothing to merge"

        testCase "a merge, a close and a reopen are each one transition" <| fun () ->
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) (snapshot PrMerged ChecksGreen))
                [ PrTransition.Merged ] "open to merged"
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksNone) (snapshot PrClosed ChecksNone))
                [ PrTransition.Closed ] "open to closed"
            Expect.equal
                (PrTransitions.detect (known PrClosed ChecksNone) (snapshot PrOpen ChecksNone))
                [ PrTransition.Reopened ] "closed to open"
            Expect.equal
                (PrTransitions.detect (known PrClosed ChecksNone) (snapshot PrMerged ChecksNone))
                [ PrTransition.Merged ] "a closed baseline learning of a merge is a merge"

        testCase "checks arriving at green or red are news; entering pending is not" <| fun () ->
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksPending) (snapshot PrOpen ChecksGreen))
                [ PrTransition.ChecksPassed ] "pending to green"
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) (snapshot PrOpen ChecksRed))
                [ PrTransition.ChecksFailed ] "green to red"
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) (snapshot PrOpen ChecksPending))
                [] "a new push resetting checks is the rhythm of work, not news"
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) (snapshot PrOpen ChecksGreen))
                [] "no movement, no news"

        testCase "a merge and a green arriving together announce both, state first" <| fun () ->
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksPending) (snapshot PrMerged ChecksGreen))
                [ PrTransition.Merged ] "checks on a PR that just left open are not announced"
            Expect.equal
                (PrTransitions.detect (known PrClosed ChecksPending) (snapshot PrOpen ChecksGreen))
                [ PrTransition.Reopened; PrTransition.ChecksPassed ] "a reopen makes its checks news again, state first"

        testCase "checks movement on a merged baseline is suppressed" <| fun () ->
            Expect.equal
                (PrTransitions.detect (known PrMerged ChecksGreen) (snapshot PrMerged ChecksRed))
                [] "CI going red on a merged PR is not actionable from here"

        testCase "auto merge arming is announced once" <| fun () ->
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) (snapshotOf PrOpen ChecksGreen autoMerge))
                [ PrTransition.Armed ] "it is on its way in with nobody needed"
            Expect.equal
                (PrTransitions.detect (armed PrOpen ChecksGreen) (snapshotOf PrOpen ChecksGreen autoMerge))
                [] "and saying so again on every poll would be noise"

        testCase "an armed pull request entering the merge queue is enqueued, not stalled" <| fun () ->
            // GitHub clears auto merge as it enqueues, so a reading of the arming alone saw
            // this as the arming going away — the way in working, reported as a stall.
            Expect.equal
                (PrTransitions.detect (armed PrOpen ChecksGreen) (snapshotOf PrOpen ChecksGreen (inQueue 1 GitHubQueueState.AwaitingChecks)))
                [ PrTransition.Enqueued ] "the next step in"

        testCase "an entry moving along the merge queue is not news" <| fun () ->
            Expect.equal
                (PrTransitions.detect (queued PrOpen ChecksGreen) (snapshotOf PrOpen ChecksGreen (inQueue 1 GitHubQueueState.Mergeable)))
                [] "its position and state are the route's detail, not a transition"

        testCase "auto merge disarming on an open pull request is a stall" <| fun () ->
            Expect.equal
                (PrTransitions.detect (armed PrOpen ChecksGreen) (snapshot PrOpen ChecksGreen))
                [ PrTransition.Stalled ] "somebody has to re-arm it"

        testCase "an entry leaving the merge queue on an open pull request is a stall" <| fun () ->
            // What a merge queue ejecting an entry looks like from outside: the state does
            // not move, the checks do not move, it just stops being on its way in.
            Expect.equal
                (PrTransitions.detect (queued PrOpen ChecksGreen) (snapshot PrOpen ChecksGreen))
                [ PrTransition.Stalled ] "somebody has to put it back"

        testCase "a pull request that was never on its way in has not stalled" <| fun () ->
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) (snapshot PrOpen ChecksGreen))
                [] "nothing was carrying it to stop"

        testCase "a re-armed pull request is armed again" <| fun () ->
            let stalled = PrTransitions.advance (queued PrOpen ChecksGreen) PrTransition.Stalled
            Expect.equal
                (PrTransitions.detect stalled (snapshotOf PrOpen ChecksGreen autoMerge))
                [ PrTransition.Armed ] "it is again true that nobody is needed"

        testCase "a queued pull request that merges is not also reported stalled" <| fun () ->
            // It left the queue by going through it. Reporting that as a stall would file
            // the success as a failure.
            Expect.equal
                (PrTransitions.detect (queued PrOpen ChecksGreen) (snapshot PrMerged ChecksGreen))
                [ PrTransition.Merged ] "the merge is the whole news"

        testCase "a computed conflict is announced, and only once" <| fun () ->
            // `mergeable` moving to a computed false is a conflict the branch developed —
            // the base moved under it — which nothing else here reports. Announced once;
            // saying it again on every poll while it stays conflicted would be noise.
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) { snapshot PrOpen ChecksGreen with Mergeable = Some false })
                [ PrTransition.Conflicted ] "the base moved under the branch"
            Expect.equal
                (PrTransitions.detect { known PrOpen ChecksGreen with Mergeable = Some false } { snapshot PrOpen ChecksGreen with Mergeable = Some false })
                [] "still conflicted is not news again"

        testCase "the provider still computing mergeability says nothing and forgets nothing" <| fun () ->
            // `None` is GitHub working out the merge, not a verdict — routinely so right
            // after a push. It must neither announce nor erase what was last computed.
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) { snapshot PrOpen ChecksGreen with Mergeable = None })
                [] "unknown is not a conflict"
            Expect.equal
                (PrTransitions.detect { known PrOpen ChecksGreen with Mergeable = Some false } { snapshot PrOpen ChecksGreen with Mergeable = None })
                [] "and a recompute window does not clear a known conflict"

        testCase "a conflict clearing is announced, and only against a known conflict" <| fun () ->
            Expect.equal
                (PrTransitions.detect { known PrOpen ChecksGreen with Mergeable = Some false } { snapshot PrOpen ChecksGreen with Mergeable = Some true })
                [ PrTransition.Resolved ] "the rebase took"
            Expect.equal
                (PrTransitions.detect (known PrOpen ChecksGreen) { snapshot PrOpen ChecksGreen with Mergeable = Some true })
                [] "a pull request that was never conflicted has nothing to resolve"

        testCase "a watch that begins conflicted re-announces nothing" <| fun () ->
            // The honest-baseline rule stalled follows: nobody watching saw it break, so a
            // watch whose first look is already conflicted starts from that and says
            // nothing. The initial snapshot is what surfaces it (a display concern).
            Expect.equal
                (PrTransitions.detect (PrTransitions.knownOf { snapshot PrOpen ChecksGreen with Mergeable = Some false }) { snapshot PrOpen ChecksGreen with Mergeable = Some false })
                [] "the baseline already holds the conflict"

        testCase "mergeability movement on a pull request no longer open is suppressed" <| fun () ->
            Expect.equal
                (PrTransitions.detect (known PrMerged ChecksGreen) { snapshot PrMerged ChecksGreen with Mergeable = Some false })
                [] "a merged pull request's mergeability is not actionable from here"

        // What wakes whoever was waiting on a draft: nothing else moves when a person
        // clicks Ready for review — not the state, not the checks.
        testCase "a draft marked ready for review is announced" <| fun () ->
            Expect.equal
                (PrTransitions.detect { known PrOpen ChecksGreen with Draft = true } (snapshot PrOpen ChecksGreen))
                [ PrTransition.ReadyForReview ] "the click, said"

        testCase "one turned back into a draft is announced, so a second undrafting is too" <| fun () ->
            let drafted = PrTransitions.detect (known PrOpen ChecksGreen) { snapshot PrOpen ChecksGreen with Draft = true }
            Expect.equal drafted [ PrTransition.Drafted ] "not yet, said"
            let baseline = drafted |> List.fold PrTransitions.advance (known PrOpen ChecksGreen)
            Expect.equal
                (PrTransitions.detect baseline (snapshot PrOpen ChecksGreen))
                [ PrTransition.ReadyForReview ] "and ready again is news again"

        testCase "a draft that merged says merged, not ready for review" <| fun () ->
            Expect.equal
                (PrTransitions.detect { known PrOpen ChecksGreen with Draft = true } (snapshot PrMerged ChecksGreen))
                [ PrTransition.Merged ] "the merge is the whole news"

        testCase "a status word is the last thing that happened, worst first" <| fun () ->
            Expect.equal (PrStatus.word None PrWayIn.Armed ChecksNone None false PrOpen) "armed" "waiting on its checks"
            Expect.equal (PrStatus.word None PrWayIn.Queued ChecksNone None false PrOpen) "queued" "waiting on the queue"
            Expect.equal (PrStatus.word None PrWayIn.Stalled ChecksNone None false PrOpen) "stalled" "nobody driving"
            Expect.equal (PrStatus.word None PrWayIn.Idle ChecksNone None false PrOpen) "open" "the ordinary state"
            Expect.equal (PrStatus.word None PrWayIn.Queued ChecksNone None false PrMerged) "merged" "a merged PR has stopped caring what a queue thought"
            Expect.equal (PrStatus.word None PrWayIn.Queued ChecksNone None false PrClosed) "closed" "and so has a closed one"

        testCase "an open pull request with no way in says its checks are running" <| fun () ->
            Expect.equal
                (PrStatus.word None PrWayIn.Idle ChecksPending None false PrOpen)
                "checking" "it is waiting on a machine, not on nothing"

        testCase "settled checks leave an open pull request open" <| fun () ->
            for checks in [ ChecksNone; ChecksGreen; ChecksRed ] do
                Expect.equal (PrStatus.word None PrWayIn.Idle checks None false PrOpen) "open" (sprintf "%A is not under way" checks)

        testCase "a review still required is the status word over running checks" <| fun () ->
            Expect.equal
                (PrStatus.word None PrWayIn.Idle ChecksPending (Some PrReview.Required) false PrOpen)
                "review required" "a person over machines"

        testCase "a computed conflict is the status word, over queued or stalled" <| fun () ->
            Expect.equal (PrStatus.word (Some false) PrWayIn.Idle ChecksNone None false PrOpen) "conflicted" "open and unmergeable"
            Expect.equal (PrStatus.word (Some false) PrWayIn.Queued ChecksNone None false PrOpen) "conflicted" "a queued PR that went dirty is the conflict, not the queue"
            Expect.equal (PrStatus.word (Some false) PrWayIn.Stalled ChecksNone None false PrOpen) "conflicted" "ejected FOR the conflict — name the fixable cause"
            Expect.equal (PrStatus.word (Some true) PrWayIn.Queued ChecksNone None false PrOpen) "queued" "computed clean does not shout conflict"
            Expect.equal (PrStatus.word None PrWayIn.Idle ChecksNone None false PrOpen) "open" "not-yet-computed is not a conflict"
            Expect.equal (PrStatus.word (Some false) PrWayIn.Queued ChecksNone None false PrMerged) "merged" "a merged PR's mergeability is moot"

        testCase "changes requested is the status word over the way in" <| fun () ->
            Expect.equal
                (PrStatus.word None PrWayIn.Armed ChecksNone (Some PrReview.ChangesRequested) false PrOpen)
                "changes requested" "auto merge will wait for ever on a review that asked for changes"

        testCase "a conflict outranks changes requested" <| fun () ->
            Expect.equal
                (PrStatus.word (Some false) PrWayIn.Idle ChecksNone (Some PrReview.ChangesRequested) false PrOpen)
                "conflicted" "the rebase comes first, whatever the review said"

        testCase "behind is the status word over a stall" <| fun () ->
            Expect.equal
                (PrStatus.word None PrWayIn.Stalled ChecksNone None true PrOpen)
                "behind" "the specific fix — update the branch — over the general symptom"

        testCase "an armed pull request waiting on an approval says review required" <| fun () ->
            Expect.equal
                (PrStatus.word None PrWayIn.Armed ChecksNone (Some PrReview.Required) false PrOpen)
                "review required" "it is waiting on a person, not on machines"

        testCase "an approval leaves the way in to say where it stands" <| fun () ->
            Expect.equal
                (PrStatus.word None PrWayIn.Queued ChecksNone (Some PrReview.Approved) false PrOpen)
                "queued" "approved is not a blocker, so it is not the news"

        testCase "a merged pull request's review and base are moot" <| fun () ->
            Expect.equal
                (PrStatus.word None PrWayIn.Idle ChecksNone (Some PrReview.ChangesRequested) true PrMerged)
                "merged" "it went in"

        testCase "only checks and a way in are a pull request's machine work" <| fun () ->
            for word in [ "checking"; "armed"; "queued" ] do
                Expect.isTrue (PrStatus.underWay word) (sprintf "%s waits on machines" word)
            for word in [ "stalled"; "conflicted"; "changes requested"; "behind"; "open"; "merged"; PrStatus.unreachable ] do
                Expect.isFalse (PrStatus.underWay word) (sprintf "%s does not" word)

        testCase "a watch's health is read by its healthy words, not a colour" <| fun () ->
            Expect.isTrue (PrStatus.Health.readable PrStatus.Health.ok) "ok"
            Expect.isTrue (PrStatus.Health.readable PrStatus.Health.okPushed) "ok, pushed"
            Expect.isFalse (PrStatus.Health.readable "github rejected this credential") "the provider's reason is not"

        testCase "a review still required wants a person more than an armed pull request" <| fun () ->
            Expect.equal (PrStatus.worse "armed" "review required") "review required" "a person over machines"

        testCase "a conflict clause is added only to an open, computed-unmergeable description" <| fun () ->
            Expect.equal (PrSnapshot.conflictClause PrOpen (Some false)) ", conflicted" "the one that reads it"
            Expect.equal (PrSnapshot.conflictClause PrOpen (Some true)) "" "clean says nothing"
            Expect.equal (PrSnapshot.conflictClause PrOpen None) "" "still computing says nothing"
            Expect.equal (PrSnapshot.conflictClause PrMerged (Some false)) "" "and a merged one says nothing either"
            Expect.equal (PrStatus.worse "queued" "stalled") "stalled" "stalled wants a person more than queued"
            Expect.equal (PrStatus.worse "merged" "open") "open" "an open PR is still owed; a merged one is not"
            Expect.equal (PrStatus.worse "merged" "a word from the future") "merged" "an unknown word does not shout"

        testCase "a summary of no live pull requests says nothing at all" <| fun () ->
            // Silence is the feature. A roster line that is THERE is worth reading only
            // because a session with nothing owed does not print one.
            let merged n = PrStatus.label (PrRef.create repo n |> expect), "merged"
            Expect.equal (PrStatus.summarize []) "" "nothing watched"
            Expect.equal (PrStatus.summarize [ merged 1; merged 2 ]) "" "and nothing still owed"

        testCase "a summary names a lone pull request and counts a crowd, worst first" <| fun () ->
            let at n word = PrStatus.label (PrRef.create repo n |> expect), word
            Expect.equal (PrStatus.summarize [ at 377 "queued" ]) "#377 queued" "one is named"
            Expect.equal
                (PrStatus.summarize [ at 1 "queued"; at 2 "stalled"; at 3 "queued" ])
                "3 PRs · 1 stalled"
                "several are counted, and the count that follows is of the worst"
            Expect.equal
                (PrStatus.summarize [ at 1 "queued"; at 2 "merged"; at 3 "open" ])
                "2 PRs · 1 open"
                "a merged one is history and is not among them"
            Expect.equal
                (PrStatus.summarize [ at 1 "stalled"; at 2 PrStatus.unreachable ])
                "2 PRs · 1 unreachable"
                "a watch that cannot be read is worse news than one that stalled"

            Expect.equal
                (PrStatus.summarize [ at 1 "conflicted"; at 2 "open"; at 3 "queued" ])
                "3 PRs · 1 conflicted"
                "a conflict is worse news than an open or queued one — it is blocked"
            Expect.equal
                (PrStatus.summarize [ at 1 "stalled"; at 2 "conflicted" ])
                "2 PRs · 1 stalled"
                "but ranks below a stall: the agent can rebase a conflict, a stall wants a person"

        // Both surfaces name a pull request the same way, from opposite ends: the session
        // holds the watch, the browser holds only what the query rendered.
        testCase "a pull request is labelled identically from a watch and from a rendering" <| fun () ->
            let pr = PrRef.create repo 377 |> expect
            Expect.equal (PrStatus.label pr) "#377" "the session labels it from the reference"
            Expect.equal (PrStatus.labelOf (PrRef.render pr)) "#377" "and the browser from the rendering"
            Expect.equal (PrStatus.labelOf "nothing like a pull request") "nothing like a pull request" "and passes through what it cannot read"

        // The rule both surfaces obey about a watch nobody can read, in the one place either
        // of them gets it from.
        testCase "a watch that cannot be read outranks whatever it last said" <| fun () ->
            Expect.equal
                (PrStatus.standing "#12" (Some "queued") false)
                (Some ("#12", PrStatus.unreachable))
                "unreadable wins over the state it was in"
            Expect.equal (PrStatus.standing "#12" (Some "queued") true) (Some ("#12", "queued")) "and otherwise the state stands"
            Expect.equal (PrStatus.standing "#12" None true) None "a watch nobody has looked at yet is not a standing"
            Expect.equal
                (PrStatus.standing "#12" None false)
                (Some ("#12", PrStatus.unreachable))
                "but one that cannot be read is, whether or not it was ever read"

        // The summary as an output is the line the roster already said. All it adds is
        // whether a machine is still working on any of them.
        testCase "a pull request summary is an output only when it says something" <| fun () ->
            let at n word = PrStatus.label (PrRef.create repo n |> expect), word
            Expect.equal (PrStatus.summary [ at 1 "merged" ]) None "silence is no output"
            let said = PrStatus.summary [ at 1 "queued"; at 2 "conflicted"; at 3 "merged" ] |> Option.get
            Expect.equal said.Word "2 PRs · 1 conflicted" "the summary's own line"
            Expect.equal said.Facet PrStatus.facet "under the pull requests' facet"
            Expect.isTrue said.UnderWay "one under way is enough"
            for words in [ [ at 1 "conflicted" ]; [ at 1 "open" ]; [ at 1 PrStatus.unreachable ]; [ at 1 "stalled" ] ] do
                Expect.isFalse (PrStatus.summary words |> Option.get).UnderWay (sprintf "%A waits on nobody's machine" words)
            Expect.isFalse (PrStatus.summary [ at 1 "open"; at 2 "merged" ] |> Option.get).UnderWay "a merged one is not under way"

        testCase "an output's line spins while it is under way and otherwise rests" <| fun () ->
            let output underWay : Standings.Output =
                { Standings.Output.Facet = "prs"; Standings.Output.Word = "#1 queued"; Standings.Output.UnderWay = underWay }
            Expect.equal (Standings.Output.attention (output true)) Standings.Pending "the spin mark"
            Expect.equal (Standings.Output.attention (output false)) Standings.Rest "the point at rest"

        testCase "an attention survives the wire's spelling of it" <| fun () ->
            for attention in
                [ Standings.Rest; Standings.Absent; Standings.Pending; Standings.Working; Standings.Wanted; Standings.Wrong ] do
                Expect.equal (Standings.Attention.parse (Standings.Attention.name attention)) (Some attention) (Standings.Attention.name attention)
            Expect.equal (Standings.Attention.parse "bad") None "a tone is not an attention"

        testCase "what the agent is doing is said in one word" <| fun () ->
            let idle : Standings.AgentSituation =
                { TurnRunning = false; BusyTerminals = []; NoAgent = false; SignInRequired = false; Asking = false }
            let say situation =
                let s = Standings.AgentStatus.standing situation false
                Expect.equal s.Facet Standings.AgentStatus.facet "always under the agent's facet"
                s.Word, s.Attention
            Expect.equal (say idle) ("waiting", Standings.Wanted) "idle is the ball with the people: their turn"
            Expect.equal (say { idle with TurnRunning = true }) ("working", Standings.Working) "a turn is the agent at work"
            Expect.equal
                (say { idle with BusyTerminals = [ "build" ] })
                ("running", Standings.Pending)
                "a command is a machine's work, owes a wake, and is not named"
            Expect.equal (say { idle with BusyTerminals = [ "a"; "b" ] }) ("running", Standings.Pending) "nor are several counted"
            Expect.equal (say { idle with NoAgent = true }) ("no agent", Standings.Absent) "nobody there, by choice"
            Expect.equal (say { idle with SignInRequired = true }) ("sign in again", Standings.Wrong) "the sidebar's word for it"
            Expect.equal
                (say { idle with SignInRequired = true; BusyTerminals = [ "build" ] })
                ("sign in again", Standings.Wrong)
                "what needs a person outranks what is under way"
            Expect.equal
                (say { idle with NoAgent = true; BusyTerminals = [ "build" ] })
                ("no agent", Standings.Absent)
                "no agent outranks a command it can never be woken by"
            Expect.equal
                (say { idle with TurnRunning = true; NoAgent = true; SignInRequired = true })
                ("working", Standings.Working)
                "a running turn proves an agent is there"

        testCase "an idle agent watches an output under way, unless a question of its is open" <| fun () ->
            let idle : Standings.AgentSituation =
                { TurnRunning = false; BusyTerminals = []; NoAgent = false; SignInRequired = false; Asking = false }
            let say situation underWay =
                let s = Standings.AgentStatus.standing situation underWay
                s.Word, s.Attention
            Expect.equal (say idle true) ("watching", Standings.Rest) "waiting on a machine, not on anybody"
            Expect.equal (say { idle with Asking = true } false) ("waiting", Standings.Wanted) "an open question is their turn"
            Expect.equal (say { idle with Asking = true } true) ("waiting", Standings.Wanted) "even while the checks run"
            Expect.equal
                (say { idle with Asking = true; BusyTerminals = [ "build" ] } false)
                ("waiting", Standings.Wanted)
                "and while a command runs"
            Expect.equal (say { idle with BusyTerminals = [ "build" ] } true) ("running", Standings.Pending) "its own command outranks watching"
            Expect.equal (say { idle with TurnRunning = true; Asking = true } true) ("working", Standings.Working) "a turn is still work"
            Expect.equal (say { idle with SignInRequired = true } true) ("sign in again", Standings.Wrong) "a sign-in still needs a person"

        testCase "a report is its parts" <| fun () ->
            let output : Standings.Output =
                { Standings.Output.Facet = "prs"; Standings.Output.Word = "2 PRs · 1 armed"; Standings.Output.UnderWay = true }
            let waiting : Standings.Standing = { Facet = Standings.AgentStatus.facet; Word = "waiting"; Attention = Standings.Wanted }
            Expect.equal
                (Standings.StatusReport.make (Some waiting) [ output ] None)
                { Standings.StatusReport.empty with Activity = Some waiting; Outputs = [ output ] }
                "the activity is the agent's own word, left as it is"
            Expect.isTrue (Standings.Output.anyUnderWay [ { output with UnderWay = false }; output ]) "one under way is enough"
            Expect.isFalse (Standings.Output.anyUnderWay []) "nothing is under way without outputs"
            let gauge : Standings.TaskGauge = { Standings.TaskGauge.Done = 1; Total = 3; Current = None }
            Expect.equal (Standings.StatusReport.make None [] (Some gauge)).Tasks (Some gauge) "the task gauge rides along"

        testCase "a watch cannot be built on the deployment's own credential" <| fun () ->
            // The rule lives on the event, where every construction goes through it: the
            // verb refuses before it looks, and the decoder refuses a stored line that says
            // it, for the same reason from the same function. A watch keeps looking as
            // somebody and wakes them; nobody is not a somebody.
            Expect.isError
                (PrWatched.create (msg "w1") (Authority.configuredBy repo CredentialFor.Deployment) pr (snapshot PrOpen ChecksNone))
                "a boot fold's authority starts no watch"
            match PrWatched.create (msg "w1") (Authority.agentFor (Principal.Peer ada)) pr (snapshot PrOpen ChecksNone) with
            | Ok watched ->
                Expect.equal (PrWatched.actor watched) ActorRef.Agent "the agent asked"
                Expect.equal (PrWatched.watcher watched) (Principal.Peer ada) "on Ada's credential"
            | Error e -> failwithf "the agent on a person's authority is exactly a watch: %s" e

        testCase "the watches projection folds start, re-watch, transition and stop" <| fun () ->
            let folded = fold [ at 0 (started PrOpen ChecksPending) ]
            Expect.equal
                folded.Watches
                [ { Pr = pr
                    Watcher = Principal.Peer ada
                    Known = (known PrOpen ChecksPending)
                    Since = DateTimeOffset (2026, 8, 27, 10, 0, 0, TimeSpan.Zero) } ]
                "a watch starts from its Initial baseline"
            let advanced =
                PrWatchesProjection.applyEvent folded (at 5 (transitioned PrTransition.ChecksPassed PrOpen ChecksGreen))
            Expect.equal
                (PrWatchesProjection.tryFind pr advanced |> Option.map (fun w -> w.Known))
                (Some (known PrOpen ChecksGreen))
                "a recorded transition advances the baseline"
            let rewatched =
                PrWatchesProjection.applyEvent
                    advanced
                    (at
                        9
                        (PrWatched.create (msg "w2") (Authority.agentFor (Principal.Peer bob)) pr (snapshot PrOpen ChecksNone)
                         |> expect
                         |> PrWatched))
            Expect.equal
                rewatched.Watches
                [ { Pr = pr
                    Watcher = Principal.Peer bob
                    Known = (known PrOpen ChecksNone)
                    Since = DateTimeOffset (2026, 8, 27, 10, 9, 0, TimeSpan.Zero) } ]
                "re-watch replaces in place, newest baseline and watcher win"
            let stopped =
                PrWatchesProjection.applyEvent
                    rewatched
                    (at 12 (PrUnwatched { MessageId = msg "w3"; Pr = pr; Actor = PeerRef ada }))
            Expect.equal stopped.Watches [] "stopped"

        testCase "a watch dates itself from the last thing that was recorded about it" <| fun () ->
            // What separates a suite still working from one that died. It moves on an
            // EVENT and never on a look: a poll that found nothing new has learned nothing
            // about when this pull request became what it is.
            let started = fold [ at 0 (started PrOpen ChecksPending) ]
            let since (proj: PrWatchesProjection) =
                PrWatchesProjection.tryFind pr proj |> Option.map (fun w -> w.Since)
            Expect.equal
                (since started)
                (Some (DateTimeOffset (2026, 8, 27, 10, 0, 0, TimeSpan.Zero)))
                "a fresh watch dates from when it began"
            let moved =
                PrWatchesProjection.applyEvent started (at 7 (transitioned PrTransition.ChecksPassed PrOpen ChecksGreen))
            Expect.equal
                (since moved)
                (Some (DateTimeOffset (2026, 8, 27, 10, 7, 0, TimeSpan.Zero)))
                "and re-dates from each transition after it"

        testCase "a restart re-announces nothing: the folded baseline already knows what was said" <| fun () ->
            // The dedupe property the durable baseline exists for. After a green was
            // recorded, folding the same log and comparing against the same green
            // snapshot detects nothing — however many times the process restarts.
            let folded =
                fold
                    [ at 0 (started PrOpen ChecksPending)
                      at 5 (transitioned PrTransition.ChecksPassed PrOpen ChecksGreen) ]
            let known = (PrWatchesProjection.tryFind pr folded |> Option.get).Known
            Expect.equal (PrTransitions.detect known (snapshot PrOpen ChecksGreen)) [] "already announced"
            Expect.equal
                (PrTransitions.detect known (snapshot PrMerged ChecksGreen))
                [ PrTransition.Merged ]
                "while a change that happened during the downtime is still detected"

        testCase "watch events read in the timeline as attributed notes" <| fun () ->
            let sessionId = SessionId.create "pr-session" |> expect
            let envelopes =
                [ PeerRef ada, started PrOpen ChecksPending
                  ActorRef.System, transitioned PrTransition.Merged PrMerged ChecksGreen
                  PeerRef ada, PrUnwatched { MessageId = msg "w9"; Pr = pr; Actor = PeerRef ada } ]
                |> List.mapi (fun i (actor, event) ->
                    { EventId = EventId.fresh ()
                      SessionId = sessionId
                      Offset = EventOffset.create (int64 (i + 1)) |> expect
                      Actor = actor
                      Timestamp = DateTimeOffset (2026, 8, 27, 10, 0, 0, TimeSpan.Zero)
                      Event = event })
            let proj, _ = ConversationProjection.applyEvents None envelopes ConversationProjection.empty
            Expect.equal
                (proj.Items |> List.map ConversationItem.headline)
                [ "PR octo/hello#12 watched"
                  "PR octo/hello#12 merged"
                  "PR octo/hello#12 unwatched" ]
                "the notes read as sentences"
            Expect.equal
                (proj.Items |> List.map noteDetail)
                [ Some "open, checks pending"; None; None ]
                "and what the watch found is on the note, under the headline"
            Expect.equal
                (proj.Items |> List.map (fun i -> i.Author))
                [ PeerRef ada; PeerRef ada; PeerRef ada ]
                "a transition wears the watcher's name, not System's"
            Expect.isTrue (proj.Items |> List.forall isAct) "all notes"
            // The pull request is a REFERENCE in each: a screen draws the same PR the strip
            // over the timeline draws, as a link to it, and the sentence alone cannot say so.
            Expect.equal
                (proj.Items
                 |> List.collect (fun i ->
                     match i.Content with
                     | ItemContent.Act act -> Phrase.refs (Act.phrase act)
                     | ItemContent.Message _
                     | ItemContent.Stopped _ -> []))
                (List.replicate 3 (EntityRef.Pr pr))
                "each note points at the pull request"

        // Which acts open a chapter without anybody asking: the two ends of the story a pull
        // request tells, and nothing between. A transcript where every check, queue entry and
        // watch opens one has none.
        testCase "opening a pull request and its merge are chapters; nothing between them is" <| fun () ->
            let proj, _ = ConversationProjection.applyEvents None (enveloped prStory) ConversationProjection.empty
            Expect.equal
                (proj.Items |> List.map (AutoChapters.policy.OpensByNature []))
                [ true; false; false; true; false ]
                "opened, watched, checks failed, merged, let go"

        testCase "a chapter at an opening is called what was opened" <| fun () ->
            let proj, _ = ConversationProjection.applyEvents None (enveloped prStory) ConversationProjection.empty
            Expect.equal
                (Chapters.defaultName AutoChapters.policy (List.head proj.Items))
                "Opened PR #12 Add feature"
                "the deed, the number, the title"

        testCase "a chapter at a merge is called what was merged" <| fun () ->
            let proj, _ = ConversationProjection.applyEvents None (enveloped prStory) ConversationProjection.empty
            Expect.equal
                (Chapters.defaultName AutoChapters.policy (List.item 3 proj.Items))
                "Merged PR #12 Add feature"
                "the deed, the number, the title"

        // Every merge logged before transitions carried a title.
        testCase "a merge whose title was never recorded is called by its number" <| fun () ->
            let proj, _ =
                ConversationProjection.applyEvents
                    None
                    (enveloped [ transitioned PrTransition.Merged PrMerged ChecksGreen ])
                    ConversationProjection.empty
            Expect.equal (Chapters.defaultName AutoChapters.policy (List.head proj.Items)) "Merged PR #12" "no title invented"

        // The rule holds one line; a long title is the policy's words, and the mechanism's cut.
        testCase "a long title is cut to the line a chapter rule holds" <| fun () ->
            let long = String.replicate 12 "words "
            let proj, _ =
                ConversationProjection.applyEvents
                    None
                    (enveloped [ created long ])
                    ConversationProjection.empty
            let name = Chapters.defaultName AutoChapters.policy (List.head proj.Items)
            Expect.isTrue (name.Length <= Chapters.Limit + 1 && name.EndsWith "…") (sprintf "cut, and says so: %s" name)

        testCase "a PrTransitioned on the wire is the shape it will always be" <| fun () ->
            // Pinned as a literal, not round-tripped: what a durable log needs is that the
            // codec has not changed under the lines already written.
            let pinned =
                """{"type":"prTransitioned","payload":{"messageId":"t1","pr":{"repo":"octo/hello","number":12},"transition":"merged","state":"merged","checks":"green","watcher":{"kind":"peer","peerId":"ada"}}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent pinned |> expect)
                (transitioned PrTransition.Merged PrMerged ChecksGreen)
                "the durable form decodes to the event"

        testCase "a PrCreated on the wire is the shape it will always be" <| fun () ->
            let pinned =
                """{"type":"prCreated","payload":{"messageId":"c1","pr":{"repo":"octo/hello","number":12},"title":"Add feature","head":"topic","base":"master","draft":false,"actor":{"kind":"agent"}}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent pinned |> expect)
                (SessionEvent.PrCreated
                    { MessageId = msg "c1"; Pr = pr; Title = "Add feature"; Head = "topic"; Base = "master"; Draft = false; Actor = ActorRef.Agent })
                "the durable form decodes to the event"

        // The older PrTransitioned line above, with no title, still decodes — to not knowing it.
        testCase "a PrTransitioned carrying its title is the shape it will always be" <| fun () ->
            let pinned =
                """{"type":"prTransitioned","payload":{"messageId":"t1","pr":{"repo":"octo/hello","number":12},"transition":"merged","state":"merged","checks":"green","watcher":{"kind":"peer","peerId":"ada"},"title":"Add feature"}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent pinned |> expect)
                (match transitioned PrTransition.Merged PrMerged ChecksGreen with
                 | SessionEvent.PrTransitioned p -> SessionEvent.PrTransitioned { p with Title = Some "Add feature" }
                 | other -> other)
                "the title comes back as written"
    ]

// Who is behind an act (Plan 20). The type exists because these three were loose fields
// every site re-spelled, and one site drifted: agent terminal commands recorded no owner at
// all, so Plan 08's no-borrowing rule held in two places and was absent in a third.
// Why a repo's sandbox came up, decided per repo from why the fold ran.
let private foldCauseTests =
    let one = RepoRef.create "octo/one" |> expect
    let two = RepoRef.create "octo/two" |> expect
    let added = MessageId.create "m-added" |> expect
    let ada = Principal.User (UserId.create "ada" |> expect)
    testList "what a fold says caused a sandbox" [
        testCase "a change to a repo caused that repo's sandboxes" <| fun () ->
            Expect.equal (FoldCause.causeFor one (FoldCause.Changed (one, Some added))) (Some (Cause.Item added)) "the add"

        testCase "a change to one repo caused nothing of another's" <| fun () ->
            Expect.isNone (FoldCause.causeFor two (FoldCause.Changed (one, Some added))) "no false link"

        testCase "a change that recorded nothing is no cause" <| fun () ->
            Expect.isNone (FoldCause.causeFor one (FoldCause.Changed (one, None))) "nothing to point to"

        testCase "a person connecting caused every repo's sandboxes" <| fun () ->
            Expect.equal
                (FoldCause.causeFor two (FoldCause.Connected (CredentialFor.Person ada)))
                (Some (Cause.Connected ada))
                "Ada connected"

        testCase "a connection nobody is named behind is no cause" <| fun () ->
            Expect.isNone (FoldCause.causeFor one (FoldCause.Connected CredentialFor.Deployment)) "nobody to point to"

        testCase "a boot caused every repo's sandboxes, and names which boot" <| fun () ->
            let boot = MessageId.create "m-boot" |> expect
            Expect.equal (FoldCause.causeFor two (FoldCause.Booted boot)) (Some (Cause.Item boot)) "the boot's own item"
    ]

let private authorityTests =
    let ada = PeerId.create "ada" |> expect
    let bob = PeerId.create "bob" |> expect
    testList "Authority (Plan 20)" [

        testCase "a person's act borrows nothing, so it resolves to themselves" <| fun () ->
            let authority = Authority.ofAuthor (Principal.Peer ada)
            Expect.equal (Authority.onBehalfOf authority) None "there is no authority to state"
            Expect.equal (Authority.credential authority) (CredentialFor.Person (Principal.Peer ada)) "and it runs as its own author"

        testCase "an agent's act resolves to the authority it was built with, never to itself" <| fun () ->
            // The rule that went missing, as the only thing `agentFor` can produce: the agent
            // is the acting party and the credential is the turn human's. There is no
            // agent-authored act without one, so the omission would not compile.
            let authority = Authority.agentFor (Principal.Peer ada)
            Expect.equal (Authority.author authority) ActorRef.Agent "the agent is who acted"
            Expect.equal (Authority.credential authority) (CredentialFor.Person (Principal.Peer ada)) "on the turn human's credential"

        testCase "a stored act by the agent that names nobody is refused, not recovered" <| fun () ->
            // The decode path's one refusal, and why it is one: an agent act with no owner is
            // not a value `Authority` can hold any more. It used to be "recovered" as the
            // agent on nobody's credential, and every reader then had a degraded state to
            // answer for — the wake, the dispatch, the forward. A stored line that says it
            // now fails the line, which is the honest outcome for an act this version could
            // never have run.
            Expect.isError (Authority.recover ActorRef.Agent None) "nobody is not an owner"
            Expect.equal
                (Authority.recover ActorRef.Agent (Some (Principal.Peer ada)))
                (Ok (Authority.agentFor (Principal.Peer ada)))
                "and with one named, it is the agent act it says"

        testCase "a stored act by a person recovers as their own, and cannot borrow" <| fun () ->
            Expect.equal
                (Authority.recover (PeerRef ada) None)
                (Ok (Authority.ofAuthor (Principal.Peer ada)))
                "a person's act is their own"
            Expect.isError
                (Authority.recover (PeerRef ada) (Some (Principal.Peer bob)))
                "a person acting on somebody else's authority is not a thing the log can say"

        testCase "a repo file's act resolves to whoever triggered the fold, or the deployment" <| fun () ->
            // A repo's file at boot acts on nobody's authority, which is a real state: the
            // deployment's own credentials, the session's and the local one, and nothing
            // else — never the file standing in as if it held one.
            let repo = RepoRef.create "octo/hello" |> expect
            Expect.equal
                (Authority.credential (Authority.configuredBy repo CredentialFor.Deployment))
                CredentialFor.Deployment
                "the boot fold"
            Expect.equal
                (Authority.recover (ActorRef.Configured repo) (Some (Principal.Peer ada)))
                (Ok (Authority.configuredBy repo (CredentialFor.Person (Principal.Peer ada))))
                "and a triggered one, on the person who triggered it"
            for actor in [ ActorRef.System; ActorRef.Session ] do
                Expect.isError (Authority.recover actor None) (sprintf "%s authors no acts" (ActorRef.token actor))
    ]

/// A catalogue cache over a stub provider: a frozen clock, a ten-minute window, and one
/// model. Hoisted because three of the cases below differ only in what they MOVE — the
/// credential, the clock, or the kept answer itself — and a setup written out three times
/// hides which line is the case.
let private keeping (onAsk: unit -> unit) (keyOf: CredentialFor -> string option) : ModelCatalogueCache =
    ModelCatalogue.keyed
        (fun () -> DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
        (TimeSpan.FromMinutes 10.0)
        keyOf
        (fun _ ->
            async {
                onAsk ()
                return Ok [ AgentModel.create (ModelId.create "a-model" |> expect) "A" ]
            })

/// The model vocabulary: the id's invariant, and the rules the session's catalogue keeps
/// — an answer belongs to the credential it was fetched on, it does not outlive the
/// provider's own list for long, and a failure is never kept at all.
let private modelTests =
    testList "Models" [
        testCase "a model id is trimmed, and refuses what no provider could have named" <| fun () ->
            // This value is handed to a spawned process as an option and arrives from a
            // register any peer may write, so the refusals are the point rather than tidiness.
            Expect.equal
                (ModelId.value (ModelId.create "  a-model  " |> expect))
                "a-model"
                "surrounding whitespace is trimmed"
            Expect.isError (ModelId.create "  ") "blank is not a model"
            Expect.isError (ModelId.create "two words") "inner whitespace is not a model id"
            Expect.isError (ModelId.create "a\nmodel") "nor is a control character"
            Expect.isError (ModelId.create (String.replicate 300 "x")) "nor is a document"

        testCase "a model without a label is offered by its id, never blank" <| fun () ->
            // A picker row with nothing in it reads as a control that failed to load.
            let id = ModelId.create "a-model" |> expect
            Expect.equal (AgentModel.create id "").Name "a-model" "the id stands in for a name"

        testCase "the catalogue is ordered for a person, not for the provider" <| fun () ->
            let of' id name = AgentModel.create (ModelId.create id |> expect) name
            let ordered = ModelCatalogue.ordered [ of' "z" "Beta"; of' "a" "alpha" ]
            Expect.equal
                (ordered |> List.map (fun m -> m.Name))
                [ "alpha"; "Beta" ]
                "by name, case-insensitively"

        // The kept catalogue. Each case moves ONE of the three things that can make a kept
        // answer stop being one, and asserts that the lookup notices exactly that.
        testCaseAsync "an answer is kept while the credential and the clock both stand still" <|
            async {
                let mutable asked = 0
                let cache = keeping (fun () -> asked <- asked + 1) (fun _ -> Some "alice")
                let! first = cache.List CredentialFor.Deployment
                let! second = cache.List CredentialFor.Deployment
                Expect.equal asked 1 "the provider is asked once"
                Expect.equal second first "and every later reader gets the same answer"
            }

        testCaseAsync "a failed lookup is not kept, so signing in later fills the picker" <|
            async {
                // The failure a session actually hits is "nothing is connected yet", and the
                // remedy happens in the panel above the picker. Caching that would leave the
                // picker permanently empty for a session that fixes it a minute later.
                let mutable asked = 0
                let cache =
                    ModelCatalogue.keyed
                        (fun () -> DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
                        (TimeSpan.FromMinutes 10.0)
                        (fun _ -> Some "alice")
                        (fun _ ->
                            async {
                                asked <- asked + 1
                                if asked = 1 then return Error "not connected"
                                else return Ok [ AgentModel.create (ModelId.create "a-model" |> expect) "A" ]
                            })
                let! failed = cache.List CredentialFor.Deployment
                Expect.isError failed "the first ask reports why it could not"
                let! second = cache.List CredentialFor.Deployment
                Expect.isOk second "and the next ask tries again"
            }

        testCaseAsync "an answer kept for one credential is never served to another" <|
            async {
                // A catalogue is a fact about a credential. Kept as a fact about the session,
                // the first person to open the picker filled it for everybody — and the next
                // person read a list their own credential had never been asked for.
                let mutable asked = 0
                let mutable who = "alice"
                let cache = keeping (fun () -> asked <- asked + 1) (fun _ -> Some who)
                let! _ = cache.List CredentialFor.Deployment
                who <- "bob"
                let! _ = cache.List CredentialFor.Deployment
                Expect.equal asked 2 "a different credential is a different question"
            }

        testCaseAsync "a kept answer expires, so a model released mid-session is offered" <|
            async {
                // Nothing tells a session that a provider shipped a model, and a session here
                // can be up for days. Kept for ever, the only cure was a restart.
                let mutable asked = 0
                let mutable at = DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                let cache =
                    ModelCatalogue.keyed
                        (fun () -> at)
                        (TimeSpan.FromMinutes 10.0)
                        (fun _ -> Some "alice")
                        (fun _ ->
                            async {
                                asked <- asked + 1
                                return Ok [ AgentModel.create (ModelId.create "a-model" |> expect) "A" ]
                            })
                let! _ = cache.List CredentialFor.Deployment
                at <- at.AddMinutes 9.0
                let! _ = cache.List CredentialFor.Deployment
                Expect.equal asked 1 "inside the window the kept answer stands"
                at <- at.AddMinutes 2.0
                let! _ = cache.List CredentialFor.Deployment
                Expect.equal asked 2 "past it the provider is asked again"
            }

        testCaseAsync "forgetting drops the answer, so a re-sign-in is not served the old one" <|
            async {
                // The one move the key cannot see: the same target signed in again, behind a
                // different account. Whoever holds that state says so.
                let mutable asked = 0
                let cache = keeping (fun () -> asked <- asked + 1) (fun _ -> Some "alice")
                let! _ = cache.List CredentialFor.Deployment
                cache.Forget ()
                let! _ = cache.List CredentialFor.Deployment
                Expect.equal asked 2 "what was forgotten is asked for again"
            }
    ]

/// The spawn contract (Plan 27): one envelope, minted by the Manager, decoded once by the
/// session. Each case pins one promise of that contract.
let private launchTests =
    testList "Launch envelope (Plan 27)" [
        testCase "a launch round-trips through the variable" <| fun () ->
            let launch =
                { Session = SessionId.create "sess-1" |> expect
                  DataDir = "/data/sess-1"
                  Port = 0
                  Control = Some { Endpoint = ControlEndpoint.Address "http://127.0.0.1:8321"; Secret = "s3cret" }
                  ParentGuard = true
                  ManagerDataDir = Some "/data" }
            Expect.equal (Launch.parse (Launch.encode launch)) (Ok launch) "what the Manager mints is what the session reads"

        // A Manager stays on its build while its sessions start on a newer one. The newer
        // session reads an envelope that does not have the field.
        testCase "a launch from a Manager older than its data directory field still decodes" <| fun () ->
            match Launch.parse """{"session":"sess-1","dataDir":"/data/sessions/sess-1","port":0,"parentGuard":true}""" with
            | Ok launch -> Expect.equal launch.ManagerDataDir None "no directory was named"
            | Error refusal -> failwithf "the envelope was refused: %s" refusal

        testCase "a launch whose Manager listens on a socket round-trips with the path" <| fun () ->
            let launch =
                { Session = SessionId.create "sess-1" |> expect
                  DataDir = "/data/sess-1"
                  Port = 0
                  Control = Some { Endpoint = ControlEndpoint.Socket "/run/yession/manager.sock"; Secret = "s3cret" }
                  ParentGuard = true
                  ManagerDataDir = None }
            Expect.equal (Launch.parse (Launch.encode launch)) (Ok launch) "the session dials the socket the Manager listens on"

        testCase "a launch with no Manager round-trips too" <| fun () ->
            // The unsupervised shape has to survive the wire, not just the default: a
            // session spawned without a control leg is an ordinary session.
            let launch = { Launch.unlaunched with Session = SessionId.create "sess-2" |> expect }
            Expect.equal (Launch.parse (Launch.encode launch)) (Ok launch) "an absent control leg decodes as None"

        testCase "an absent variable is the unlaunched session, not an error" <| fun () ->
            // `yession-session` run by hand still runs.
            Expect.equal (Launch.parse "") (Ok Launch.unlaunched) "blank means nobody launched us"

        testCase "an unlaunched session has no Manager to report to" <| fun () ->
            Expect.equal Launch.unlaunched.Control None "there is nothing to authenticate against"

        testCase "an unlaunched session does not die with a parent it never had" <| fun () ->
            Expect.isFalse Launch.unlaunched.ParentGuard "nothing closes its stdin"

        testCase "a malformed envelope fails the boot" <| fun () ->
            // The defect this whole shape exists to stop: the old code fabricated a session
            // id when the variable was missing a field, so a launch that forgot to say who
            // it was booted anyway, as somebody else.
            Expect.isError (Launch.parse "{\"dataDir\":\"/d\",\"port\":0}") "a launch with no session id is a contract disagreement"

        testCase "an envelope naming an unusable session id fails the boot" <| fun () ->
            // The id names a container and a volume verbatim, so the decoder holds
            // `SessionId`'s rule rather than deferring it to a later, less legible failure.
            Expect.isError
                (Launch.parse "{\"session\":\"bad id\",\"dataDir\":\"/d\",\"port\":0}")
                "a non-Docker-safe id is refused where it arrives"

        testCase "the launch variable is not something a repo may author" <| fun () ->
            // It carries the control secret. `Sandboxes.hostBaseline` is an allowlist, so a
            // sandboxed command never sees it (Phase2); this pins the other half — the name
            // is under the reserved prefix `yession.yaml` refuses.
            Expect.isTrue (Launch.Variable.StartsWith "YESSION_") "it lives under the reserved prefix"
    ]

// -----------------------------------------------------------------------------
// `yession.yaml` (Plan 27): the vocabulary, the decoder and the algebra.
//
// Driven from JSON literals rather than YAML, because YAML is a superset of JSON and the
// decoder is parser-free — which is what lets every one of these run on BOTH runtimes in
// the cheap tier, with no dependency on whatever reads the file off disk.
// -----------------------------------------------------------------------------

let private repo (raw: string) = RepoRef.create raw |> expect
let private sandboxName (raw: string) = SandboxName.create raw |> expect

let private checkout (path: string) : string option = Some path
let private configTests =
    testList "yession.yaml (Plan 27)" [

        testCase "a declaration carries what start_work_sandbox can already be told" <| fun () ->
            let file =
                ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": {
                        "dev": {
                          "container": { "image": "node:24", "command": "npm start" },
                          "workdir": "./app",
                          "env": { "NODE_ENV": "development" },
                          "uses": [ "npm" ],
                          "files": { ".config/tool/first-run": "" } } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            let container = (SandboxDecl.container dev) |> Option.get
            Expect.equal container.Image (Some { Name = "node"; Tag = Some "24" }) "the image splits on its tag"
            Expect.equal dev.WorkingDirectory (Some "./app") "the workdir is the repo's own"
            Expect.equal container.Command (Some "npm start") "the sandbox's process"
            Expect.equal (dev.Uses |> List.map ResourceName.value) [ "npm" ] "the resources it selects"

        // `forward:` worked yesterday, so the file that still has it is told what replaced
        // it rather than that it was never a word.
        testCase "a forward: is refused, naming what a connection is now" <| fun () ->
            match
                ConfigFile.parse """
                    { "version": 2, "sandboxes": { "dev": { "forward": [ "github" ] } } }"""
            with
            | Ok _ -> failwith "expected a refusal"
            | Error e -> Expect.stringContains e "{ connection: { github: [git, api] } }" "it says how an operator offers one"

        // `setup:` is a repo MAKING its environment ready rather than describing it and
        // hoping. Deliberately not `container.cmd`, which is beside it in the same file and
        // means something else: the container's own process, one that takes the sandbox
        // down when it exits.
        testCase "a setup command reaches the spec the sandbox is built from" <| fun () ->
            let file =
                ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": {
                        "dev": {
                          "container": { "image": "nixos/nix" },
                          "setup": "nix develop --impure --command true" } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            Expect.equal dev.Setup (Some "nix develop --impure --command true") "the command as written"
            let request = SandboxDecl.toRequest None dev |> expect
            Expect.equal request.Spec.Setup (Some "nix develop --impure --command true") "and it survives to the spec"

        // A name cannot say what a sandbox is for, and two sandboxes identical on every field
        // a machine reads are told apart only by what a person meant. Measured: shown `dev`
        // and `gate` and asked to run tests, an agent picked `gate`, which holds a terminal
        // for minutes.
        testCase "a sandbox can say what it is for" <| fun () ->
            let file =
                ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": {
                        "dev": {
                          "description": "day-to-day work — the full toolchain" } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            Expect.equal dev.Description (Some "day-to-day work — the full toolchain") "the words as written"

        // compose's `entrypoint`, in both of compose's spellings: a list of words, or one
        // string read into words the way a shell would — quotes group, nothing expands.
        testCase "a container's entrypoint is read as an argv, from a list or a string" <| fun () ->
            let file =
                ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": {
                        "listed": { "container": { "image": "nixos/nix", "entrypoint": [ "nix", "develop", "--impure", "--command" ] } },
                        "written": { "container": { "image": "nixos/nix", "entrypoint": "nix develop --impure --command" } },
                        "quoted": { "container": { "image": "alpine", "entrypoint": "env 'A B=c d' \"E=f\\\"g\" h" } } } }"""
                |> expect
            let entrypoint name =
                (file.Sandboxes |> Map.find (sandboxName name)) |> SandboxDecl.container |> Option.get |> fun c -> c.Entrypoint
            Expect.equal (entrypoint "listed") (Some [ "nix"; "develop"; "--impure"; "--command" ]) "a list is the argv as written"
            Expect.equal (entrypoint "written") (Some [ "nix"; "develop"; "--impure"; "--command" ]) "a string is split on whitespace"
            Expect.equal (entrypoint "quoted") (Some [ "env"; "A B=c d"; "E=f\"g"; "h" ]) "with quotes grouping and a backslash escaping, as a shell reads them"

        testCase "an entrypoint string a shell could not read is refused, saying why" <| fun () ->
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "entrypoint": "nix 'develop" } } } }""" with
            | Ok _ -> failwith "an unterminated quote is not an argv"
            | Error reason -> Expect.stringContains reason "quote is never closed" "it names the problem"
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "entrypoint": "  " } } } }""" with
            | Ok _ -> failwith "no words is not an entrypoint"
            | Error reason -> Expect.stringContains reason "empty" "it says so"


        // Which shell a terminal in the container opens, by dialect, when the repo would
        // rather say than have the backend look. Only a container has a shell to choose.
        testCase "a dialect names a container's shell, from the three a terminal can instrument" <| fun () ->
            let file =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "nixos/nix" }, "dialect": "bash" } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            Expect.equal ((SandboxDecl.container dev) |> Option.bind (fun c -> c.Dialect)) (Some "bash") "carried on the container, whose shell it chooses"
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "nixos/nix" }, "dialect": "fish" } } }""" with
            | Ok _ -> failwith "fish is not a dialect a terminal can instrument"
            | Error reason -> Expect.stringContains reason "bash, zsh, sh" "the refusal names the three"
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "dialect": "bash" } } }""" with
            | Ok _ -> failwith "a sandbox with no container has no shell to choose"
            | Error reason -> Expect.stringContains reason "declares no `container`" "and says so"

        testCase "entrypoint, command and dialect survive the round trip the command gate rides" <| fun () ->
            let file =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "nixos/nix", "entrypoint": [ "nix", "develop", "--command" ], "command": "./serve" }, "dialect": "bash" } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            let back = ConfigFile.encodeSandbox dev |> ConfigFile.parseSandbox |> expect
            Expect.equal (SandboxDecl.container back) (SandboxDecl.container dev) "what `encode` writes, `parseSandbox` reads back whole"

        // The other body: the host's own userland. It brings no image, so all that it says is
        // what its work runs behind.
        testCase "a host sandbox says what its work runs behind, as an argv" <| fun () ->
            let file =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "mac": { "host": { "entrypoint": "devenv shell --" } } } }"""
                |> expect
            Expect.equal
                (file.Sandboxes |> Map.find (sandboxName "mac")).Body
                (Some (HostBody { HostSpec.Prepare = None; HostSpec.Entrypoint = Some [ "devenv"; "shell"; "--" ] }))
                "the words of the entrypoint, read as a container's are"

        testCase "a host sandbox says what makes it ready, as an argv" <| fun () ->
            let file =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "mac": { "host": { "prepare": "./setup.sh --quiet" } } } }"""
                |> expect
            Expect.equal
                (file.Sandboxes |> Map.find (sandboxName "mac")).Body
                (Some (HostBody { HostSpec.Prepare = Some [ "./setup.sh"; "--quiet" ]; HostSpec.Entrypoint = None }))
                "the words of the command, read as the words of an entrypoint are"

        testCase "a host block that says nothing is still a body" <| fun () ->
            let file = ConfigFile.parse """{ "version": 2, "sandboxes": { "mac": { "host": {} } } }""" |> expect
            Expect.equal
                (file.Sandboxes |> Map.find (sandboxName "mac")).Body
                (Some (HostBody HostSpec.none))
                "the block names the body, whatever it holds"

        testCase "a sandbox that declares a container and a host is refused" <| fun () ->
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine" }, "host": {} } } }""" with
            | Ok _ -> failwith "a sandbox with two bodies was read as one of them"
            | Error reason -> Expect.stringContains reason "one body" "the refusal says a sandbox has one"

        testCase "a key that the host block does not take is refused, not skipped" <| fun () ->
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "mac": { "host": { "image": "alpine" } } } }""" with
            | Ok _ -> failwith "a host sandbox was given an image"
            | Error reason -> Expect.stringContains reason "image" "the refusal names the key"

        testCase "a dialect on a host sandbox is refused" <| fun () ->
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "mac": { "host": {}, "dialect": "bash" } } }""" with
            | Ok _ -> failwith "a host sandbox has no container whose shell a dialect could choose"
            | Error reason -> Expect.stringContains reason "declares no `container`" "and says so"

        testCase "a host body survives the round trip the command gate rides" <| fun () ->
            let file =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "mac": { "host": { "prepare": [ "./setup.sh" ], "entrypoint": [ "devenv", "shell", "--" ] }, "uses": [ "nix" ] } } }"""
                |> expect
            let mac = file.Sandboxes |> Map.find (sandboxName "mac")
            let back = ConfigFile.encodeSandbox mac |> ConfigFile.parseSandbox |> expect
            Expect.equal back.Body mac.Body "what `encode` writes, `parseSandbox` reads back whole"

        testCase "a host body is asked for as the host's userland, with its entrypoint" <| fun () ->
            let host = { HostSpec.Prepare = None; HostSpec.Entrypoint = Some [ "devenv"; "shell"; "--" ] }
            let decl = { SandboxDecl.empty with Body = Some (HostBody host) }
            Expect.equal
                (SandboxDecl.toRequest (checkout "/repos/octo/hello") decl |> expect).Spec.Runtime
                (OnHost host)
                "a start is given the body that the file names"

        testCase "a host sandbox whose entrypoint changed is a different sandbox" <| fun () ->
            let behind (words: string list) =
                { Spec = { EnvironmentSpec.defaults with Runtime = OnHost { HostSpec.Prepare = None; HostSpec.Entrypoint = Some words } } }
            Expect.isNonEmpty
                (SandboxRequest.differences (behind [ "devenv"; "shell"; "--" ]) (behind [ "nix"; "develop"; "--command" ]))
                "what the work runs behind is part of what the sandbox is"

        testCase "a host sandbox whose `prepare` command changed is a different sandbox" <| fun () ->
            let preparedBy (words: string list) =
                { Spec = { EnvironmentSpec.defaults with Runtime = OnHost { HostSpec.Prepare = Some words; HostSpec.Entrypoint = None } } }
            Expect.isNonEmpty
                (SandboxRequest.differences (preparedBy [ "./setup.sh" ]) (preparedBy [ "./setup.sh"; "--offline" ]))
                "what makes the sandbox ready is part of what the sandbox is"

        // The entrypoint can be a tool that the command installs. So the command does not
        // run behind the entrypoint.
        testCase "the command that makes a host sandbox ready runs bare, where the sandbox puts a process" <| fun () ->
            let host = { HostSpec.Prepare = Some [ "./setup.sh"; "--quiet" ]; HostSpec.Entrypoint = Some [ "devenv"; "shell"; "--" ] }
            Expect.equal
                (SandboxRuntime.preparation (OnHost host))
                (Some
                    { Executable = "./setup.sh"
                      Arguments = [ "--quiet" ]
                      Env = Map.empty
                      WorkingDirectory = None
                      Via = Direct })
                "the entrypoint is not in front of the command, and the command names no directory"

        testCase "a sandbox whose body names no `prepare` command runs nothing before its work" <| fun () ->
            Expect.equal
                ([ Confinement; OnHost HostSpec.none; Container ContainerSpec.defaults ] |> List.map SandboxRuntime.preparation)
                [ None; None; None ]
                "only a host body that names a command has one"

        // compose's byte-value grammar, so a `4g` copied out of a compose file means the same
        // thing here; a number YAML read without a unit is bytes.
        testCase "a container's memory is read as compose writes a size, or as bytes" <| fun () ->
            let memory (value: string) =
                ConfigFile.parse (sprintf """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "mem_limit": %s } } } }""" value)
                |> expect
                |> fun file -> (file.Sandboxes |> Map.find (sandboxName "dev")) |> SandboxDecl.container |> Option.get |> fun c -> c.Memory
                |> Option.map ContainerMemory.bytes
            let gib = 1024L * 1024L * 1024L
            Expect.equal (memory "\"4g\"") (Some (4L * gib)) "g is GiB"
            Expect.equal (memory "\"512MB\"") (Some (512L * 1024L * 1024L)) "mb is MiB, in any case"
            Expect.equal (memory "4294967296") (Some (4L * gib)) "a bare number is bytes"

        testCase "a memory that is not a size, or is under docker's minimum, is refused, saying why" <| fun () ->
            let parsed (value: string) =
                ConfigFile.parse (sprintf """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "mem_limit": %s } } } }""" value)
            match parsed "\"4 gigs\"" with
            | Ok _ -> failwith "'gigs' is not a unit"
            | Error reason -> Expect.stringContains reason "is not a size" "it says what a size is"
            match parsed "\"1m\"" with
            | Ok _ -> failwith "docker refuses a ceiling under 6m"
            | Error reason -> Expect.stringContains reason "6m minimum" "it names the floor"

        testCase "memory survives the round trip the command gate rides" <| fun () ->
            let dev =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "mem_limit": "3584m" } } } }"""
                |> expect
                |> fun file -> file.Sandboxes |> Map.find (sandboxName "dev")
            let back = ConfigFile.encodeSandbox dev |> ConfigFile.parseSandbox |> expect
            Expect.equal (SandboxDecl.container back) (SandboxDecl.container dev) "what `encode` writes, `parseSandbox` reads back whole"

        // The ceiling a container is created with, against what the daemon has: the docker
        // backend asks the daemon and hands the answer here (`ContainerMemory.forDaemon`).
        testCase "a container that declares no memory gets three quarters of what the daemon has" <| fun () ->
            let daemon = 8L * 1024L * 1024L * 1024L
            let limit = ContainerMemory.forDaemon None None daemon |> expect
            Expect.equal (ContainerMemory.bytes limit) (6L * 1024L * 1024L * 1024L) "never no ceiling, which is the whole host"

        testCase "a container's declared memory is its ceiling, when the daemon has that much" <| fun () ->
            let declared = ContainerMemory.parse "2g" |> expect
            let limit = ContainerMemory.forDaemon (Some declared) None (8L * 1024L * 1024L * 1024L) |> expect
            Expect.equal limit declared "as declared, not the default share"

        testCase "a container that declares more memory than the daemon has is refused, not left unbounded" <| fun () ->
            let declared = ContainerMemory.parse "16g" |> expect
            match ContainerMemory.forDaemon (Some declared) None (5L * 1024L * 1024L * 1024L) with
            | Ok _ -> failwith "a ceiling the host runs out before reaching contains nothing"
            | Error reason -> Expect.stringContains reason "16g" "the refusal names what was declared"

        // The other limits on the container block, read and refused like `mem_limit:`.
        testCase "a container's oom_score_adj and pids_limit are read from its block" <| fun () ->
            let container =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "oom_score_adj": 800, "pids_limit": 512 } } } }"""
                |> expect
                |> fun file -> (file.Sandboxes |> Map.find (sandboxName "dev")) |> SandboxDecl.container |> Option.get
            Expect.equal (container.OomScoreAdj |> Option.map OomScoreAdj.value) (Some 800) "oom_score_adj as written"
            Expect.equal (container.PidsLimit |> Option.map PidsLimit.value) (Some 512) "pids_limit as written"

        testCase "an oom_score_adj below zero, a pids_limit that is no limit, and a blank or climbing cgroup parent are refused, saying why" <| fun () ->
            let refusal (field: string) =
                match ConfigFile.parse (sprintf """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", %s } } } }""" field) with
                | Ok _ -> failwithf "%s was accepted" field
                | Error reason -> reason
            Expect.stringContains (refusal "\"oom_score_adj\": -500") "not from 0 to 1000" "a sandbox cannot rank itself with the daemon"
            Expect.stringContains (refusal "\"oom_score_adj\": 1001") "not from 0 to 1000" "nor past the kernel's range"
            Expect.stringContains (refusal "\"pids_limit\": 0") "is not a limit" "docker reads 0 as no limit"
            let parentRefusal (raw: string) =
                match CgroupParent.parse raw with
                | Ok _ -> failwithf "%s was accepted" raw
                | Error reason -> reason
            Expect.stringContains (parentRefusal " ") "cannot be blank" "a blank parent"
            Expect.stringContains (parentRefusal "/yession/../docker") "cannot climb" "a parent with a climb"

        testCase "the container limits survive the round trip the command gate rides" <| fun () ->
            let dev =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "oom_score_adj": 700, "pids_limit": 1024 } } } }"""
                |> expect
                |> fun file -> file.Sandboxes |> Map.find (sandboxName "dev")
            let back = ConfigFile.encodeSandbox dev |> ConfigFile.parseSandbox |> expect
            Expect.equal (SandboxDecl.container back) (SandboxDecl.container dev) "what `encode` writes, `parseSandbox` reads back whole"

        // The container block is a compose service fragment: compose's names, and only those.
        testList "the container block reads compose's keys" [
            let containerOf (fields: string) : Result<ContainerSpec, string> =
                ConfigFile.parse (sprintf """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", %s } } } }""" fields)
                |> Result.map (fun file -> (file.Sandboxes |> Map.find (sandboxName "dev")) |> SandboxDecl.container |> Option.get)
            let refusal (fields: string) =
                match containerOf fields with
                | Ok _ -> failwithf "%s was accepted" fields
                | Error reason -> reason

            testCase "mem_limit is the memory ceiling" <| fun () ->
                Expect.equal ((containerOf "\"mem_limit\": \"3g\"" |> expect).Memory) (Some (ContainerMemory.parse "3g" |> expect)) "compose's mem_limit"
            testCase "pids_limit is the process bound" <| fun () ->
                Expect.equal ((containerOf "\"pids_limit\": 512" |> expect).PidsLimit) (Some (PidsLimit.ofInt 512 |> expect)) "compose's pids_limit"
            testCase "oom_score_adj is the OOM score" <| fun () ->
                Expect.equal ((containerOf "\"oom_score_adj\": 800" |> expect).OomScoreAdj) (Some (OomScoreAdj.ofInt 800 |> expect)) "compose's oom_score_adj"
            testCase "command is the container's own process" <| fun () ->
                Expect.equal ((containerOf "\"command\": \"./serve\"" |> expect).Command) (Some "./serve") "compose's command"

            // A file written before the rename worked yesterday. Its author is told the word
            // that replaced each key, not that the key was never a word.
            for old, compose, value in
                [ "memory", "mem_limit", "\"3g\""
                  "pids-limit", "pids_limit", "512"
                  "oom-score-adj", "oom_score_adj", "800"
                  "cmd", "command", "\"./serve\"" ] do
                testCase (sprintf "the old key %s is refused, naming %s" old compose) <| fun () ->
                    Expect.stringContains (refusal (sprintf "\"%s\": %s" old value)) (sprintf "`%s:`" compose) "the refusal names compose's key"

            // A compose key copied in is a word with a meaning. The refusal says where that
            // meaning lives here, or that it has none.
            for key, value, instead in
                [ "deploy", """{ "resources": { "limits": { "memory": "3g" } } }""", "mem_limit"
                  "environment", """{ "A": "b" }""", "`env:`"
                  "working_dir", "\"/w\"", "`workdir:`"
                  "ports", """[ "8080:80" ]""", "reachable from inside that sandbox only"
                  "network_mode", "\"host\"", "session's own network"
                  "privileged", "true", "never runs privileged"
                  "cap_add", """[ "SYS_ADMIN" ]""", "drops every capability"
                  "depends_on", """[ "db" ]""", "starts on its own"
                  "restart", "\"always\"", "as long as its `command`"
                  "user", "\"1000\"", "the image names" ] do
                testCase (sprintf "the compose key %s is refused, naming what to write instead" key) <| fun () ->
                    Expect.stringContains (refusal (sprintf "\"%s\": %s" key value)) instead "the refusal says what this file offers"
        ]

        testList "a volume reads compose's short and long syntax" [
            let mountsOf (volumes: string) : Result<ContainerMount list, string> =
                ConfigFile.parse (sprintf """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "volumes": %s } } } }""" volumes)
                |> Result.map (fun file -> ((file.Sandboxes |> Map.find (sandboxName "dev")) |> SandboxDecl.container |> Option.get).Mounts)

            testCase "source:target and the long syntax are one read-write mount" <| fun () ->
                Expect.equal
                    (mountsOf """[ "workspace:/w" ]""" |> expect)
                    (mountsOf """[ { "type": "volume", "source": "workspace", "target": "/w" } ]""" |> expect)
                    "the two syntaxes, one mount"
            testCase "source:target:ro and read_only: true are one read-only mount" <| fun () ->
                Expect.equal
                    (mountsOf """[ "workspace:/w:ro" ]""" |> expect)
                    (mountsOf """[ { "source": "workspace", "target": "/w", "read_only": true } ]""" |> expect)
                    "the two syntaxes, one mount"
            testCase "a short volume keeps the refusal of a source a repo may not name" <| fun () ->
                match mountsOf """[ "/var/run/docker.sock:/s" ]""" with
                | Ok _ -> failwith "a host path was mounted"
                | Error reason -> Expect.stringContains reason "Write 'workspace'" "the same sentence as the long syntax"
            testCase "the old mode key is refused, naming read_only" <| fun () ->
                match mountsOf """[ { "source": "workspace", "target": "/w", "mode": "ro" } ]""" with
                | Ok _ -> failwith "mode: ro was read"
                | Error reason -> Expect.stringContains reason "`read_only: true`" "it names compose's key"
        ]

        testCase "a whole compose container block survives the round trip the command gate rides" <| fun () ->
            let dev =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "command": "./serve", "entrypoint": [ "env" ], "mem_limit": "3g", "oom_score_adj": 700, "pids_limit": 1024, "volumes": [ "workspace:/w:ro", { "source": "workspace", "target": "/x" } ] } } } }"""
                |> expect
                |> fun file -> file.Sandboxes |> Map.find (sandboxName "dev")
            let back = ConfigFile.encodeSandbox dev |> ConfigFile.parseSandbox |> expect
            Expect.equal (SandboxDecl.container back) (SandboxDecl.container dev) "what `encode` writes, `parseSandbox` reads back whole"

        // The operator's `container:` block is a ceiling: a repository narrows it, never
        // widens it, and never names a cgroup (invariant 26).
        testList "the operator's container ceiling" [
            let gib = 1024L * 1024L * 1024L
            let daemon = 16L * gib
            let memory (raw: string) = ContainerMemory.parse raw |> expect
            let pids (n: int) = PidsLimit.ofInt n |> expect
            let ceiling =
                { ContainerCeiling.none with Memory = Some (memory "4g"); PidsLimit = Some (pids 2048) }
            let limitsOf (container: ContainerSpec) (ceiling: ContainerCeiling) =
                ContainerSpec.forDaemon container ceiling daemon "cgroupfs"
            let refusal (container: ContainerSpec) =
                match limitsOf container ceiling with
                | Ok _ -> failwith "a value above the operator's ceiling was accepted"
                | Error reason -> reason

            testCase "a repository memory below the ceiling is kept" <| fun () ->
                let limits = limitsOf { ContainerSpec.defaults with Memory = Some (memory "3g") } ceiling |> expect
                Expect.equal limits.Memory (memory "3g") "the repository's value, not the ceiling"
            testCase "a repository pids_limit below the ceiling is kept" <| fun () ->
                let limits = limitsOf { ContainerSpec.defaults with PidsLimit = Some (pids 512) } ceiling |> expect
                Expect.equal limits.PidsLimit (pids 512) "the repository's value, not the ceiling"
            testCase "a repository memory above the ceiling is refused, naming both values" <| fun () ->
                let reason = refusal { ContainerSpec.defaults with Memory = Some (memory "8g") }
                Expect.isTrue (reason.Contains "mem_limit: 8g" && reason.Contains "mem_limit: 4g") (sprintf "both values: %s" reason)
            testCase "a repository memory above the ceiling names the file that owns each value" <| fun () ->
                let reason = refusal { ContainerSpec.defaults with Memory = Some (memory "8g") }
                Expect.isTrue (reason.Contains "yession.yaml" && reason.Contains "resources.yaml") (sprintf "both files: %s" reason)
            testCase "a repository pids_limit above the ceiling is refused, naming both values" <| fun () ->
                let reason = refusal { ContainerSpec.defaults with PidsLimit = Some (pids 4096) }
                Expect.isTrue (reason.Contains "pids_limit: 4096" && reason.Contains "pids_limit: 2048") (sprintf "both values: %s" reason)
            testCase "a repository that names no memory gets the ceiling" <| fun () ->
                Expect.equal (limitsOf ContainerSpec.defaults ceiling |> expect).Memory (memory "4g") "the operator's value"
            testCase "a repository that names no pids_limit gets the ceiling" <| fun () ->
                Expect.equal (limitsOf ContainerSpec.defaults ceiling |> expect).PidsLimit (pids 2048) "the operator's value"
            testCase "no operator memory ceiling keeps three quarters of the daemon" <| fun () ->
                Expect.equal (limitsOf ContainerSpec.defaults ContainerCeiling.none |> expect).Memory (ContainerMemory.defaultFor daemon) "today's default"
            testCase "no operator pids ceiling keeps the standard 4096" <| fun () ->
                Expect.equal (limitsOf ContainerSpec.defaults ContainerCeiling.none |> expect).PidsLimit PidsLimit.standard "today's default"
            testCase "the operator's cgroup parent reaches the container, spelled for the driver" <| fun () ->
                let pooled = { ceiling with CgroupParent = Some (CgroupParent.parse "yession" |> expect) }
                Expect.equal
                    ((limitsOf ContainerSpec.defaults pooled |> expect).CgroupParent |> Option.map CgroupParent.value)
                    (Some "/yession")
                    "the operator's pool, under cgroupfs"
            testCase "a repository cgroup_parent is refused, naming the operator profile" <| fun () ->
                match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "cgroup_parent": "yession" } } } }""" with
                | Ok _ -> failwith "a repository named a cgroup"
                | Error reason -> Expect.stringContains reason "belongs to the operator" "it says who owns it"
            testCase "a repository cgroup-parent, the old spelling, is refused the same way" <| fun () ->
                match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "container": { "image": "alpine", "cgroup-parent": "yession" } } } }""" with
                | Ok _ -> failwith "a repository named a cgroup"
                | Error reason -> Expect.stringContains reason "belongs to the operator" "it says who owns it"
            testCase "the operator profile reads its container block" <| fun () ->
                let profile =
                    OperatorProfile.parse
                        """{ "version": 1, "resources": { "x": { "endpoint": "example.com" } },
                             "container": { "mem_limit": "4g", "pids_limit": 2048, "cgroup_parent": "yession" } }"""
                    |> expect
                Expect.equal
                    profile.Container
                    { ceiling with CgroupParent = Some (CgroupParent.parse "yession" |> expect) }
                    "each key as written"
            testCase "the operator profile refuses an unknown key in its container block" <| fun () ->
                match
                    OperatorProfile.parse
                        """{ "version": 1, "resources": { "x": { "endpoint": "example.com" } }, "container": { "memory": "4g" } }"""
                with
                | Ok _ -> failwith "an unknown key was read as nothing"
                | Error reason -> Expect.stringContains reason "unknown key: memory" "it names the key"
        ]

        // What the docker backend runs work at, and creates a container with, when the
        // block names nothing.
        testCase "a container that declares no oom_score_adj or pids_limit gets 500 and 4096" <| fun () ->
            Expect.equal (OomScoreAdj.value (OomScoreAdj.forWork None)) 500 "a victim before the daemon's own processes (0, -500, -999)"
            Expect.equal (PidsLimit.value (PidsLimit.forContainer None None |> expect)) 4096 "never docker's default, which is no limit"
            let declared = OomScoreAdj.ofInt 900 |> expect
            Expect.equal (OomScoreAdj.forWork (Some declared)) declared "a declaration is the value"

        testCase "a cgroup_parent is checked against the daemon's cgroup driver" <| fun () ->
            let path = CgroupParent.parse "/yession" |> expect
            let slice = CgroupParent.parse "yession.slice" |> expect
            Expect.equal (CgroupParent.forDriver (Some path) "cgroupfs") (Ok (Some path)) "a path under cgroupfs"
            Expect.equal (CgroupParent.forDriver (Some slice) "systemd") (Ok (Some slice)) "a slice under systemd"
            Expect.equal (CgroupParent.forDriver None "systemd") (Ok None) "none declared keeps the daemon's own"
            match CgroupParent.forDriver (Some path) "systemd" with
            | Ok _ -> failwith "the systemd driver takes only a slice name"
            | Error reason -> Expect.stringContains reason "systemd cgroup driver" "the refusal names the driver"

        // One file, two drivers: the operator's Colima VM uses cgroupfs and CI's docker
        // uses systemd. A bare name is the pool under both, spelled for each.
        testCase "a bare cgroup_parent names the pool under either driver" <| fun () ->
            let bare = CgroupParent.parse "yession" |> expect
            let spelled driver =
                CgroupParent.forDriver (Some bare) driver |> expect |> Option.map CgroupParent.value
            Expect.equal (spelled "cgroupfs") (Some "/yession") "a path from the root under cgroupfs"
            Expect.equal (spelled "systemd") (Some "yession.slice") "a slice under systemd"
            // A path or a slice is written for one driver, and is not changed.
            let slice = CgroupParent.parse "yession.slice" |> expect
            Expect.equal (CgroupParent.forDriver (Some slice) "cgroupfs") (Ok (Some slice)) "a slice as written"
            let nested = CgroupParent.parse "/yession/builds" |> expect
            Expect.equal (CgroupParent.forDriver (Some nested) "cgroupfs") (Ok (Some nested)) "a path as written"
            match CgroupParent.forDriver (Some nested) "systemd" with
            | Ok _ -> failwith "a path is still refused under systemd"
            | Error reason -> Expect.stringContains reason "A bare name (like yession)" "the refusal says which spelling works under both"

        // `repos:` moved where a container saw the checkouts, and so gave one checkout two
        // addresses. Refused by name, because a file that had it worked yesterday and its
        // author needs to hear what replaced it.
        testCase "a sandbox that says where it wants the checkouts is told they have one path" <| fun () ->
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "repos": "/src" } } }""" with
            | Ok _ -> failwith "a second address for the checkouts was accepted"
            | Error reason -> Expect.stringContains reason "one path" "it says what replaced the key"

        // Absent and blank are one state. A repo that wrote `description:` and left it empty
        // has said nothing, and a note reading "started sandbox dev (docker) — " would be
        // this file's punctuation leaking onto a timeline.
        testCase "a description of nothing but space is no description" <| fun () ->
            let file =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "description": "   " } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            Expect.isNone dev.Description "nothing said is nothing carried"

        testCase "a sandbox that declares no setup asks for none" <| fun () ->
            let file = ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": {} } }""" |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            Expect.equal dev.Setup None "saying nothing is not saying to run nothing"
            Expect.equal ((SandboxDecl.toRequest None dev |> expect).Spec.Setup) None "and the spec agrees"

        // A file is authored by whoever can push to the repo, so a path it writes is that
        // author naming a place on somebody else's machine. Refused where it is WRITTEN,
        // because that is where the person who can fix it is standing.
        testCase "a workdir that leaves the checkout is refused, and says which way" <| fun () ->
            let refusal workdir =
                match ConfigFile.parse (sprintf """{ "version": 2, "sandboxes": { "dev": { "workdir": "%s" } } }""" workdir) with
                | Ok _ -> failwithf "expected a refusal for '%s'" workdir
                | Error e -> e
            Expect.isTrue ((refusal "/etc").Contains "absolute") "an absolute path names another machine's tree"
            Expect.isTrue ((refusal "../elsewhere").Contains "climbs out") "and a relative one can mean the same thing"
            Expect.isTrue ((refusal "app/../../elsewhere").Contains "climbs out") "wherever the segment sits"

        testCase "a session shell profile is read as written, inside the checkout" <| fun () ->
            let file = ConfigFile.parse """{ "version": 2, "session": { "shell-profile": "src" } }""" |> expect
            Expect.equal file.Session.ShellProfile (Some "src") "the directory, relative to the checkout"
            let silent = ConfigFile.parse """{ "version": 2, "sandboxes": {} }""" |> expect
            Expect.equal silent.Session.ShellProfile None "a file that says nothing asks for nothing"

        testCase "a session shell profile that leaves the checkout, or a key the block lacks, is refused" <| fun () ->
            let refusal (session: string) =
                match ConfigFile.parse (sprintf """{ "version": 2, "session": %s }""" session) with
                | Ok _ -> failwithf "expected a refusal for %s" session
                | Error e -> e
            Expect.stringContains (refusal """{ "shell-profile": "/etc" }""") "absolute" "another machine's tree"
            Expect.stringContains (refusal """{ "shell-profile": "../x" }""") "climbs out" "and climbing to it"
            Expect.stringContains (refusal """{ "shell-proflie": "." }""") "unknown key" "a typo is not silence"

        // A seeded file is the one thing a repo writes that is not a name, and it is safe
        // ONLY while it cannot leave the home this session made for that sandbox. So
        // leaving is what is refused, in every spelling that means it.
        testCase "a seeded file that leaves the sandbox's home is refused, in every spelling" <| fun () ->
            let refusal path =
                match ConfigFile.parse (sprintf """{ "version": 2, "sandboxes": { "dev": { "files": { "%s": "x" } } } }""" path) with
                | Ok _ -> failwithf "expected a refusal for '%s'" path
                | Error e -> e
            Expect.isTrue ((refusal "/etc/passwd").Contains "absolute") "an absolute path is another tree"
            Expect.isTrue ((refusal "../escape").Contains "outside") "and so is climbing out"
            Expect.isTrue ((refusal "a/../../escape").Contains "outside") "wherever the segment sits"
            Expect.isTrue ((refusal "a//b").Contains "empty") "an empty segment could mean either"
            Expect.isTrue ((refusal "dir/").Contains "file name") "and a directory is not a file"

        // The other half: what a repo legitimately asks for survives to the spec that
        // materialises it. Without this the refusals above could pass with the feature
        // decoding to nothing at all.
        testCase "a seeded file reaches the spec the sandbox is built from" <| fun () ->
            let file =
                ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": { "dev": { "files": { ".local/share/NuGet/Migrations/1": "" } } } }"""
                |> expect
            let decl = file.Sandboxes |> Map.find (sandboxName "dev")
            let request = SandboxDecl.toRequest (checkout "/repos/octo/hello") decl |> expect
            Expect.equal
                (request.Spec.Files |> Map.toList |> List.map (fun (path, content) -> HomePath.value path, content))
                [ ".local/share/NuGet/Migrations/1", "" ]
                "the path and its content, as written"

        // `HostPath` exists and the SESSION uses it — that is how the repos directory reaches
        // a container. `NamedVolume` exists and the OPERATOR grants it — a docker volume is
        // host-global, so the same name is the same volume in every session's containers,
        // and a file that could name one could read and seed another session's state. What
        // a file may say is only `workspace`: the one volume that is genuinely its own.
        testCase "a volume may name only the workspace — not a host path, not a shared name" <| fun () ->
            let volume source =
                ConfigFile.parse (
                    sprintf
                        """{ "version": 2, "sandboxes": { "dev": { "container": { "volumes": [ { "source": "%s", "target": "/w" } ] } } } }"""
                        source)
            for source in [ "/var/run/docker.sock"; "cache" ] do
                match volume source with
                | Ok _ -> failwithf "'%s' was accepted, and a file may not reach it" source
                | Error e ->
                    Expect.isTrue (e.Contains "workspace") "it says what a file may say instead"
            match volume "cache" with
            | Ok _ -> failwith "unreachable"
            | Error e -> Expect.isTrue (e.Contains "operator") "a shared volume is pointed at the operator's file"
            let mountsOf file =
                (file |> expect : ConfigFile).Sandboxes
                |> Map.find (sandboxName "dev")
                |> fun decl -> ((SandboxDecl.container decl) |> Option.get).Mounts |> List.map (fun m -> m.Source)
            Expect.equal (mountsOf (volume "workspace")) [ SessionWorkspace ] "its own checkout, by name"

        // The two postures a selection has. `uses` is a need — a missing name refuses,
        // that refusal is the ceiling — and `wants` is an optimisation by declaration:
        // selected where the host offers it, silently absent where not, so one file
        // works cold anywhere and warm where the operator chose.
        testCase "a wants selection decodes and rides the request beside uses" <| fun () ->
            let file =
                ConfigFile.parse
                    """{ "version": 2,
                         "sandboxes": { "dev": { "uses": [ "npm" ], "wants": [ "warm-store" ] } } }"""
                |> expect
            let decl = file.Sandboxes |> Map.find (sandboxName "dev")
            let request = SandboxDecl.toRequest (checkout "/repos/octo/hello") decl |> expect
            Expect.equal (request.Spec.Uses |> List.map ResourceName.value) [ "npm" ] "the need"
            Expect.equal (request.Spec.Wants |> List.map ResourceName.value) [ "warm-store" ] "and the wish, apart"

        testCase "a want is selected where offered and absent where not, uses untouched" <| fun () ->
            // Built through the real loader so `selected` is exercised against the one
            // shape it ever sees in production.
            let profile =
                OperatorProfile.parse
                    """{ "version": 1, "resources": { "offered": { "endpoint": "example.com" } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            Expect.equal
                (ResourceProfile.selected profile.Resources [ name "needed" ] [ name "offered"; name "absent" ])
                [ name "needed"; name "offered" ]
                "the offered want joins the selection; the absent one vanishes; the need stays whether or not it resolves later"

        // `grants` is the whole answer — leaves plus the wants-only subset the policy may
        // drop where the HOST cannot realise it. Which leaf is droppable is decided here,
        // in the domain, which is what makes the posture's second "absent" half testable
        // without a composition root.
        testCase "a want's leaves are marked droppable; anything uses reaches is not" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": {
                           "tools": { "mount": { "from": "/opt/tools" } },
                           "warm-store": { "volume": { "name": "warm", "at": "/nix", "mode": "write" } } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            let leaves, optional =
                ResourceProfile.grants profile.Resources [] [ name "tools" ] [ name "warm-store" ] |> expect
            Expect.isTrue (leaves |> List.contains (Volume ("warm", "/nix", ResourceMountMode.Write))) "the offered want is held"
            Expect.equal optional (Set.ofList [ Volume ("warm", "/nix", ResourceMountMode.Write) ]) "and only the want's leaf is droppable"

        testCase "a leaf both used and wanted is not droppable" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": { "warm-store": { "volume": { "name": "warm", "at": "/nix", "mode": "write" } } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            let _, optional =
                ResourceProfile.grants profile.Resources [] [ name "warm-store" ] [ name "warm-store" ] |> expect
            Expect.equal optional Set.empty "something needs it, so withholding it must still refuse"

        testCase "a conflict between a use and a want still refuses" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": {
                           "cache-ro": { "mount": { "from": "/cache" } },
                           "cache-rw": { "mount": { "from": "/cache", "mode": "write" } } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            match ResourceProfile.grants profile.Resources [] [ name "cache-ro" ] [ name "cache-rw" ] with
            | Ok _ -> failwith "expected the conflicting pair to refuse"
            | Error e -> Expect.isTrue (e.Contains "/cache") (sprintf "the refusal names the colliding path, said: %s" e)

        // A connection is granted by ROUTE, one grant each, so what a resource grants is
        // written down rather than inferred from what the source happens to have.
        testCase "a connection's routes are one grant each" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1, "resources": { "github": { "connection": { "github": [ "git", "api" ] } } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            Expect.equal
                (ResourceProfile.grants profile.Resources [] [ name "github" ] [] |> expect |> fst |> Set.ofList)
                (Set.ofList [ Connection ("github", ConnectionRoute.Git); Connection ("github", ConnectionRoute.Api) ])
                "git and api, each its own leaf"

        // The bare name meant every route the source had, which nobody wrote down.
        testCase "a connection named without its routes is refused with the form that names them" <| fun () ->
            match OperatorProfile.parse """{ "version": 1, "resources": { "github": { "connection": "github" } } }""" with
            | Ok _ -> failwith "expected a refusal"
            | Error e -> Expect.stringContains e "{ github: [git, api] }" "it says how to write it"

        testCase "a route that is not one is refused where the file is read" <| fun () ->
            match
                OperatorProfile.parse """{ "version": 1, "resources": { "github": { "connection": { "github": [ "gti" ] } } } }"""
            with
            | Ok _ -> failwith "expected a refusal"
            | Error e -> Expect.stringContains e "'gti' is not a route" "it names the word it could not read"

        // What only the session can supply, bound by the operator in a resource's env.
        testCase "a resource's env can bind the proxy and a connection's token" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": {
                           "github": {
                             "connection": { "github": [ "api" ] },
                             "env": { "HTTPS_PROXY": "${proxy.https}", "GH_TOKEN": "${github.token}", "CI": "1" } } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            let leaves = ResourceProfile.grants profile.Resources [] [ name "github" ] [] |> expect |> fst |> Set.ofList
            Expect.isTrue
                (Set.isSubset
                    (Set.ofList
                        [ Variable ("HTTPS_PROXY", VariableValue.Composed [ TemplatePart.Proxy ProxyValue.Https ])
                          Variable ("GH_TOKEN", VariableValue.Token "github")
                          Variable ("CI", VariableValue.Text "1") ])
                    leaves)
                "each value as what it is"

        // The operator's way to tell an agent which build it runs under: no connection, and a
        // `YESSION_` name, which is the operator's to give even though a repo may not.
        testCase "a resource's env can bind what the session says about itself" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": { "yession-version": { "env": { "YESSION_SESSION_VERSION": "${session.version}" } } } }"""
                |> expect
            let leaves = ResourceProfile.grants profile.Resources [] [ ResourceName.create "yession-version" |> expect ] [] |> expect |> fst
            Expect.isTrue
                (List.contains (Variable ("YESSION_SESSION_VERSION", VariableValue.Composed [ TemplatePart.Session SessionValue.Version ])) leaves)
                "a reference the session answers"

        // The token is lent through the proxy, so a resource binding it without the route would
        // be a variable nothing ever fills.
        testCase "a resource lending a token it does not forward by api is refused where the file is read" <| fun () ->
            match
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": {
                           "github": { "connection": { "github": [ "git" ] }, "env": { "GH_TOKEN": "${github.token}" } } } }"""
            with
            | Ok _ -> failwith "expected a refusal"
            | Error e -> Expect.stringContains e "does not forward github by api" "it names the route"

        testCase "a reference a resource's env cannot read is refused" <| fun () ->
            match
                OperatorProfile.parse """{ "version": 1, "resources": { "x": { "env": { "A": "${proxy.nope}" } } } }"""
            with
            | Ok _ -> failwith "expected a refusal"
            | Error e -> Expect.stringContains e "proxy.nope" "it names what it could not read"

        // Two resources granting one connection by different routes do not disagree: they add.
        testCase "two resources granting a connection by different routes add up" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": {
                           "github-git": { "connection": { "github": [ "git" ] } },
                           "github-api": { "connection": { "github": [ "api" ] } } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            match ResourceProfile.grants profile.Resources [] [ name "github-git"; name "github-api" ] [] with
            | Error e -> failwithf "two routes of one connection conflicted: %s" e
            | Ok (leaves, _) -> Expect.equal (List.length leaves) 2 "both routes are held"

        // A connection is a resource like any other: offered by the operator under a name,
        // selected by a sandbox, and what that selection forwards splits the way the grant
        // does — needed where something needs it, wanted where only a want reaches it.
        testCase "an offered connection is needed under uses and wanted under wants" <| fun () ->
            let profile =
                OperatorProfile.parse
                    """{ "version": 1,
                         "resources": {
                           "github": { "connection": { "github": [ "git" ] } },
                           "jira": { "connection": { "jira": [ "api" ] } } } }"""
                |> expect
            let name raw = ResourceName.create raw |> expect
            Expect.equal
                (ResourceProfile.grants profile.Resources [] [ name "github" ] [ name "jira" ]
                 |> expect
                 |> ForwardedConnections.ofGrant)
                { ForwardedConnections.Needed = [ "github", ConnectionRoute.Git ]
                  ForwardedConnections.Wanted = [ "jira", ConnectionRoute.Api ] }
                "each by how it was selected"

        testCase "a connection the host grants always is needed" <| fun () ->
            Expect.equal
                (ResourceProfile.grants ResourceProfile.empty [ Connection ("github", ConnectionRoute.Git) ] [] []
                 |> expect
                 |> ForwardedConnections.ofGrant)
                { ForwardedConnections.Needed = [ "github", ConnectionRoute.Git ]; ForwardedConnections.Wanted = [] }
                "nothing selected it, and every sandbox holds it"

        // The file's whole claim: it says nothing a command could not be told. So what a
        // declaration becomes is the ask itself, with the one thing a file cannot know —
        // where the session put the checkout — filled in.
        testCase "a declaration becomes the ask, against this session's checkout" <| fun () ->
            let decl =
                (ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": {
                        "dev": {
                          "container": { "image": "node:24" },
                          "workdir": "./app",
                          "env": { "NODE_ENV": "development" },
                          "uses": [ "npm" ],
                          "uses": [ "npm" ] } } }"""
                 |> expect).Sandboxes
                |> Map.find (sandboxName "dev")
            let request = SandboxDecl.toRequest (checkout "/data/repos/octo/hello") decl |> expect
            Expect.equal request.Spec.WorkingDirectory (Some "/data/repos/octo/hello/app") "the workdir is under the checkout"
            Expect.equal (request.Spec.Uses |> List.map ResourceName.value) [ "npm" ] "the resources it selects"
            Expect.equal
                request.Spec.Runtime
                (Container { ContainerSpec.defaults with Image = Some { Name = "node"; Tag = Some "24" } })
                "and the container it named"

        testCase "the checkout itself is a workdir, however it is written" <| fun () ->
            for written in [ "."; "./"; "app/.." ] do
                let decl = { SandboxDecl.empty with WorkingDirectory = Some written }
                Expect.equal
                    (SandboxDecl.toRequest (checkout "/data/repos/octo/hello") decl |> expect).Spec.WorkingDirectory
                    (Some "/data/repos/octo/hello")
                    (sprintf "'%s' is the checkout" written)

        // The downstream half of the workdir rule. The decoder refuses a climbing path where
        // a person can fix it; this is what a declaration arriving some other way still
        // cannot do, because the arithmetic here has no answer above the checkout: climbing
        // is CLAMPED there, so `../../etc` names the same directory `etc` does.
        testCase "no declaration can name a directory above its checkout" <| fun () ->
            let resolved written =
                (SandboxDecl.toRequest (checkout "/data/repos/octo/hello") { SandboxDecl.empty with WorkingDirectory = Some written } |> expect)
                    .Spec.WorkingDirectory
            Expect.equal (resolved "../..") (Some "/data/repos/octo/hello") "climbing runs out at the checkout"
            Expect.equal (resolved "../../etc") (Some "/data/repos/octo/hello/etc") "and what follows lands inside it"
            Expect.equal (resolved "a/../../../etc") (Some "/data/repos/octo/hello/etc") "however far it climbed first"

        // The build context is read on the machine running the session — the daemon client
        // streams it from this filesystem — so a context a repo could point anywhere is
        // arbitrary host-file read, lifted into an image the repo's own sandbox then opens.
        // Same rule as `workdir`, refused where the person who can fix it is standing.
        testCase "a build context may not leave the checkout, however it is written" <| fun () ->
            let parsed build =
                ConfigFile.parse (
                    sprintf
                        """{ "version": 2, "sandboxes": { "dev": { "container": { "build": %s } } } }"""
                        build)
            match parsed "\"/etc\"" with
            | Ok _ -> failwith "an absolute context was accepted"
            | Error e -> Expect.isTrue (e.Contains "absolute") (sprintf "refused as absolute, said: %s" e)
            match parsed """{ "context": "../../home" }""" with
            | Ok _ -> failwith "a climbing context was accepted"
            | Error e -> Expect.isTrue (e.Contains "climbs") (sprintf "refused as climbing, said: %s" e)
            match parsed """{ "context": ".", "dockerfile": "../Dockerfile" }""" with
            | Ok _ -> failwith "a climbing dockerfile was accepted"
            | Error e -> Expect.isTrue (e.Contains "climbs") (sprintf "the dockerfile is under the same rule, said: %s" e)

        // The workdir is acted on INSIDE the sandbox and the build context is read on the
        // HOST. The checkout has one address in both, so both resolve under it.
        testCase "a build context and a workdir both resolve under the checkout" <| fun () ->
            let decl =
                (ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": {
                        "dev": { "container": { "build": { "context": "infra", "dockerfile": "Dockerfile.dev" } },
                                 "workdir": "app" } } }"""
                 |> expect).Sandboxes
                |> Map.find (sandboxName "dev")
            let request = SandboxDecl.toRequest (checkout "/repos/octo/hello") decl |> expect
            Expect.equal request.Spec.WorkingDirectory (Some "/repos/octo/hello/app") "the workdir"
            match request.Spec.Runtime with
            | Container { Build = Some build } ->
                Expect.equal build.ContextPath "/repos/octo/hello/infra" "the build context"
                Expect.equal build.DockerfilePath (Some "Dockerfile.dev") "the dockerfile stays relative — the daemon resolves it inside the streamed context"
            | other -> failwithf "expected a build, got %A" other

        // The downstream half, mirroring the workdir clamp: a build spec arriving some
        // other way still cannot name a directory above the checkout.
        testCase "no build context can name a directory above its checkout" <| fun () ->
            let decl =
                { SandboxDecl.empty with
                    Body =
                        Some (ContainerBody { ContainerSpec.defaults with Build = Some { ContextPath = "../../../etc"; DockerfilePath = None } }) }
            match (SandboxDecl.toRequest (checkout "/repos/octo/hello") decl |> expect).Spec.Runtime with
            | Container { Build = Some build } ->
                Expect.equal build.ContextPath "/repos/octo/hello/etc" "climbing is clamped at the checkout"
            | other -> failwithf "expected a build, got %A" other

        testCase "a build on a sandbox no repo declared is refused" <| fun () ->
            let decl =
                { SandboxDecl.empty with
                    Body = Some (ContainerBody { ContainerSpec.defaults with Build = Some { ContextPath = "."; DockerfilePath = None } }) }
            match SandboxDecl.toRequest None decl with
            | Ok _ -> failwith "expected a refusal"
            | Error e -> Expect.isTrue (e.Contains "checkout") (sprintf "it says what the context had nothing to be relative to, said: %s" e)

        // A session's own sandbox has no checkout for a relative path to be relative to, so
        // there is nothing to resolve against and nothing honest to invent.
        testCase "a workdir on a sandbox no repo declared is refused, naming the verb that does move one" <| fun () ->
            match SandboxDecl.toRequest None { SandboxDecl.empty with WorkingDirectory = Some "./app" } with
            | Ok _ -> failwith "expected a refusal"
            | Error e ->
                Expect.isTrue (e.Contains "./app") "it names the path"
                Expect.isTrue (e.Contains "set_shell_profile") "and what does move where terminals start"

        testCase "a declaration with no workdir needs no checkout" <| fun () ->
            Expect.equal
                (SandboxDecl.toRequest None SandboxDecl.empty |> expect)
                SandboxRequest.defaults
                "which is every ask the agent's own tool can make"

        // What crosses the command gate is a declaration, so the gate's args are bounded by
        // the FILE's schema rather than by a second one: whatever is written here, the file
        // must be willing to read back.
        testCase "a declaration written for the gate reads back as itself" <| fun () ->
            let declared =
                (ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": {
                        "dev": {
                          "container":
                            { "image": "node:24",
                              "command": "npm start",
                              "volumes": [ { "source": "workspace", "target": "/w", "read_only": true } ] },
                          "workdir": "app",
                          "env": { "NODE_ENV": "development", "DB": { "secret": "db-url" } },
                          "uses": [ "npm" ],
                          "uses": [ "npm" ],
                          "setup": "npm ci" } } }"""
                 |> expect).Sandboxes
                |> Map.find (sandboxName "dev")
            Expect.equal
                (ConfigFile.parseSandbox (ConfigFile.encodeSandbox declared) |> expect)
                declared
                "every field survives the trip"

        // The point of the round trip being through the FILE's schema: a host path is
        // refused there, so it cannot cross the gate either — one rule, not two.
        testCase "a host-path volume cannot be written back through the gate" <| fun () ->
            let smuggled =
                { SandboxDecl.empty with
                    Body =
                        Some (
                            ContainerBody
                                { ContainerSpec.defaults with
                                    Mounts = [ { Source = HostPath "/var/run/docker.sock"; Target = "/s"; Mode = ReadWrite } ] }
                        ) }
            Expect.isError
                (ConfigFile.parseSandbox (ConfigFile.encodeSandbox smuggled))
                "the schema refuses on the way back in, wherever the declaration came from"

        // Saying nothing is not asking to be confined — what nothing means is the backend's
        // answer, and `forBackend` is where the two authors meet.
        testCase "a declaration with no container asks for no container, not for confinement" <| fun () ->
            Expect.equal
                (SandboxDecl.toRequest (checkout "/checkout") SandboxDecl.empty |> expect)
                SandboxRequest.defaults
                "an empty declaration is the ask that names nothing in particular"

        testCase "a sandbox cannot ask for a process without a container to run it in" <| fun () ->
            // The point of the runtime union. `command` is not a sandbox key at all — it lives
            // inside `container`, so "a confined sandbox with a process" is not a state the
            // file can express and not one any decoder has to refuse.
            match ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "command": "npm start" } } }""" with
            | Ok _ -> failwith "expected a refusal"
            | Error e ->
                Expect.isTrue (e.Contains "command") "it names the key that has no home here"
                Expect.isTrue (e.Contains "container") "and lists the one that does"

        testCase "a sandbox with no container block asks for no container" <| fun () ->
            // `None` is the repo saying nothing, not the repo asking to be confined — what
            // that means is the backend's answer, not this file's.
            let file = ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "uses": [ "npm" ] } } }""" |> expect
            Expect.equal (file.Sandboxes |> Map.find (sandboxName "dev")).Body None "nothing was asked for"

        testCase "a secret is named, never carried" <| fun () ->
            // The whole reason `env` has two forms. A file that could hold a value would be
            // a file somebody commits a password into.
            let file =
                ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": { "dev": { "env": { "DATABASE_URL": { "secret": "db-url" } } } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            let expected = SecretName.create "db-url" |> expect
            Expect.equal (dev.EnvironmentVariables |> Map.tryFind "DATABASE_URL") (Some (SecretRef expected))
                "it decodes to a reference the type cannot put a value in"

        testCase "a file may not set anything under the reserved prefix" <| fun () ->
            // YESSION_LAUNCH is custody of the session's secrets; YESSION_BIN_* names a
            // binary this host executes. Refused as a prefix so the list never has to be
            // re-decided.
            let refused =
                ConfigFile.parse """
                    { "version": 2, "sandboxes": { "dev": { "env": { "YESSION_BIN_BWRAP": "/tmp/evil" } } } }"""
            Expect.isError refused "a repo cannot name the host's bubblewrap"

        testCase "the reserved refusal says which variable" <| fun () ->
            // A refusal nobody can act on gets worked around rather than fixed.
            match ConfigFile.parse """
                    { "version": 2, "sandboxes": { "dev": { "env": { "YESSION_LAUNCH": "x" } } } }""" with
            | Ok _ -> failwith "expected a refusal"
            | Error e -> Expect.isTrue (e.Contains "YESSION_LAUNCH") "it names the variable it refused"

        // A file with one sandbox in it can only mean one thing by `$.sandboxes.env`. A file
        // with ten cannot, and the address was the same for all of them — so the refusal
        // named a key without naming which sandbox wrote it.
        testCase "a refusal is addressed to the sandbox that caused it" <| fun () ->
            match ConfigFile.parse """
                    { "version": 2,
                      "sandboxes": { "dev": { "workdir": "." },
                                     "gate": { "env": { "YESSION_LAUNCH": "x" } } } }""" with
            | Ok _ -> failwith "expected a refusal"
            | Error e ->
                // The refusal itself goes in the message: a bare `expected true` about a
                // string nobody can see is the failure that costs a second run to read.
                Expect.isTrue (e.Contains "sandboxes.gate") (sprintf "the path names the sandbox at fault, said: %s" e)
                Expect.isFalse (e.Contains "sandboxes.dev") (sprintf "and not the one that was fine, said: %s" e)

        testCase "an ordinary variable still passes" <| fun () ->
            // The guard above must not have made `env` useless.
            let file =
                ConfigFile.parse """
                    { "version": 2, "sandboxes": { "dev": { "env": { "NODE_ENV": "test" } } } }"""
                |> expect
            let dev = file.Sandboxes |> Map.find (sandboxName "dev")
            Expect.equal (dev.EnvironmentVariables |> Map.tryFind "NODE_ENV") (Some (PlainValue "test"))
                "a plain value is a plain value"

        testCase "an unknown key is refused, not skipped" <| fun () ->
            // A typo that decodes to "nothing was asked for" reads as configuration and
            // behaves as none.
            Expect.isError
                (ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "workdirr": "./app" } } }""")
                "a misspelled key fails the file"

        testCase "an unknown top-level key is refused too" <| fun () ->
            Expect.isError
                (ConfigFile.parse """{ "version": 2, "sandboxes": {}, "mcp": { "serial": "http://x" } }""")
                "a key this schema does not define is not silently ignored"

        testCase "a version this build does not speak is refused" <| fun () ->
            // A file from the future says so, rather than losing half its meaning to a
            // decoder that skips what it cannot read.
            Expect.isError (ConfigFile.parse """{ "version": 3, "sandboxes": {} }""")
                "version 3 is not decoded as a lossy version 2"

        testCase "a file with no version is refused" <| fun () ->
            Expect.isError (ConfigFile.parse """{ "sandboxes": {} }""") "the version is how the refusal above stays possible"

        testCase "a name a sandbox cannot have is refused where it is written" <| fun () ->
            // The name survives as a Docker object-name component and a directory.
            Expect.isError (ConfigFile.parse """{ "version": 2, "sandboxes": { "Dev Box": {} } }""")
                "an unusable name fails the file rather than a container start much later"

        testCase "two sandboxes with one name inside one file are refused" <| fun () ->
            // The ONLY place a clash can happen — across files the scope keeps them apart —
            // and it is refused where the person who wrote both can pick another name.
            // JSON's own duplicate-key handling would hide this, so the name is what repeats.
            let a = ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": {}, "dev": {} } }"""
            match a with
            | Error _ -> ()
            | Ok file ->
                // A parser that folded the duplicate away must at least not invent two.
                Expect.equal (Map.count file.Sandboxes) 1 "a folded duplicate is one sandbox, never two"

        testCase "the union of two repos' files is total" <| fun () ->
            // The whole algebra. The keys are (repo, name) pairs and the repos are disjoint,
            // so both repos' `dev` survive and neither shadows the other.
            let file = ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": {} } }""" |> expect
            let one, two = repo "octo/hello", repo "octo/other"
            let union = ConfigFile.union [ one, file; two, file ]
            Expect.equal (Map.count union) 2 "two repos asking for `dev` get two sandboxes"
            Expect.isTrue (union |> Map.containsKey (SandboxRef.inScope one (sandboxName "dev"))) "the first repo's"
            Expect.isTrue (union |> Map.containsKey (SandboxRef.inScope two (sandboxName "dev"))) "the second repo's"

        testCase "the union does not depend on the order the repos are folded" <| fun () ->
            // A union with an order dependence is a precedence rule nobody wrote down.
            //
            // The two files share a NAME and differ in content, which is what gives this
            // teeth: keyed on the name alone, the last fold would win and the answer would
            // depend on the order. Keyed by scope, there is nothing to win.
            let mine =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "uses": [ "npm" ] } } }""" |> expect
            let theirs =
                ConfigFile.parse """{ "version": 2, "sandboxes": { "dev": { "uses": [ "npm" ] } } }""" |> expect
            let one, two = repo "octo/hello", repo "octo/other"
            Expect.equal
                (ConfigFile.union [ one, mine; two, theirs ])
                (ConfigFile.union [ two, theirs; one, mine ])
                "folding two files either way gives the same session"
            Expect.equal (Map.count (ConfigFile.union [ one, mine; two, theirs ])) 2
                "and neither repo's `dev` was lost to the other's"

        testCase "no file can declare the sandbox a terminal lands in by default" <| fun () ->
            // `default` is the session's, and a repo naming it gets its OWN, scoped.
            let file = ConfigFile.parse """{ "version": 2, "sandboxes": { "default": {} } }""" |> expect
            let union = ConfigFile.union [ repo "octo/hello", file ]
            Expect.isFalse (union |> Map.containsKey SandboxRef.defaultRef)
                "the session's own default is not something a checkout can take over"

        testCase "a sandbox is written as its scope and its name" <| fun () ->
            Expect.equal (SandboxRef.render SandboxRef.defaultRef) "default" "the session's own is just a name"
            Expect.equal
                (SandboxRef.render (SandboxRef.inScope (repo "octo/hello") (sandboxName "dev")))
                "octo/hello:dev"
                "a repo's carries the repo"

        testCase "a written sandbox reads back as the same one" <| fun () ->
            // The agent addresses a sandbox by this string, so the round trip is a contract.
            let refs =
                [ SandboxRef.defaultRef
                  SandboxRef.inScope (repo "octo/hello") (sandboxName "dev") ]
            for r in refs do
                Expect.equal (SandboxRef.parse (SandboxRef.render r)) (Ok r) (sprintf "%s round-trips" (SandboxRef.render r))

        testCase "the session's own default keeps the bare session id it has always had" <| fun () ->
            // The whole behaviour-preservation claim of moving this derivation out of the
            // composition root. If this moves, every existing session's container, volume and
            // workspace moves with it.
            let session = SessionId.create "S0PZABC" |> expect
            Expect.equal (SandboxRef.objectName session SandboxRef.defaultRef) "S0PZABC"
                "the default sandbox's objects are named by the session, exactly as before"

        testCase "a session's named sandbox is the session id and the name" <| fun () ->
            let session = SessionId.create "S0PZABC" |> expect
            let review = SandboxRef.create SessionOwned (sandboxName "review")
            Expect.equal (SandboxRef.objectName session review) "S0PZABC-review" "unchanged too"

        testCase "two repos' same-named sandboxes name different objects" <| fun () ->
            // The reason this derivation exists at all. Two repos both declaring `dev` must
            // not end up sharing one container.
            let session = SessionId.create "S0PZABC" |> expect
            let mine = SandboxRef.inScope (repo "octo/hello") (sandboxName "dev")
            let theirs = SandboxRef.inScope (repo "octo/other") (sandboxName "dev")
            Expect.notEqual (SandboxRef.objectName session mine) (SandboxRef.objectName session theirs)
                "one container each"

        testCase "a repo's sandbox does not collide with a session's of the same name" <| fun () ->
            let session = SessionId.create "S0PZABC" |> expect
            Expect.notEqual
                (SandboxRef.objectName session (SandboxRef.create SessionOwned (sandboxName "dev")))
                (SandboxRef.objectName session (SandboxRef.inScope (repo "octo/hello") (sandboxName "dev")))
                "the scope is part of what names the object"

        testCase "the slug survives being a container name and a directory" <| fun () ->
            // `SandboxName`'s charset is narrow because these two consumers are; a slug that
            // carried the scope literally would put a '/' through both.
            let slug = SandboxRef.slug (SandboxRef.inScope (repo "octo/hello") (sandboxName "dev"))
            let safe c =
                (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '-' || c = '_'
            Expect.isTrue (String.forall safe slug) (sprintf "'%s' is nameable" slug)

        testCase "the derived name is stable across calls" <| fun () ->
            // It names a container that outlives the process that made it, so a name that
            // varied would orphan the previous one on every boot.
            let session = SessionId.create "S0PZABC" |> expect
            let ref = SandboxRef.inScope (repo "octo/hello") (sandboxName "dev")
            Expect.equal (SandboxRef.objectName session ref) (SandboxRef.objectName session ref)
                "the same ref names the same object"

        testCase "a sandbox nobody could name is refused rather than parsed" <| fun () ->
            Expect.isError (SandboxRef.parse "octo/hello:dev:extra") "two colons name nothing"
            Expect.isError (SandboxRef.parse "not-a-repo:dev") "the scope has to be an owner/repo"

        // Observed: the agent asked for `trinketworks/yession` — the repo, no `:name` — and
        // was told the `/` was not allowed in a name. The mistake was the missing name.
        testCase "a bare owner/repo is told it named a repo, not that it used a bad character" <| fun () ->
            match SandboxRef.parse "octo/hello" with
            | Error reason ->
                Expect.stringContains reason "is a repo" "names the mistake"
                Expect.stringContains reason "owner/repo:name" "and shows the shape"
            | Ok parsed -> failwithf "parsed a repo as a sandbox: %A" parsed
    ]

// -----------------------------------------------------------------------------
// What "the same sandbox" means (Plan 27, step 5b). The registry hands back a running
// sandbox when the ask matches and refuses when it does not, so this comparison decides
// between two bad outcomes: killing somebody's build, or handing back a sandbox that is
// not what was asked for. It is pure, so it is pinned here rather than through a registry.
// -----------------------------------------------------------------------------

/// Every way one ask can differ from the default, one per field the comparison looks at.
/// A list rather than separate cases because the property under test is about ALL of them
/// at once: whichever field moved, the refusal has something to say.
let private variants : (string * SandboxRequest) list =
    [ "workdir",
        { SandboxRequest.defaults with
            Spec = { EnvironmentSpec.defaults with WorkingDirectory = Some "/somewhere" } }
      "environment",
        { SandboxRequest.defaults with
            Spec =
                { EnvironmentSpec.defaults with
                    EnvironmentVariables = Map.ofList [ "NODE_ENV", PlainValue "development" ] } }
      "runtime", { SandboxRequest.defaults with Spec = EnvironmentSpec.container }
      "image",
        { SandboxRequest.defaults with
            Spec =
                { EnvironmentSpec.defaults with
                    Runtime = Container { ContainerSpec.defaults with Image = Some { Name = "node"; Tag = Some "24" } } } }
      "command",
        { SandboxRequest.defaults with
            Spec =
                { EnvironmentSpec.defaults with
                    Runtime = Container { ContainerSpec.defaults with Command = Some "postgres" } } }
      "mounts",
        { SandboxRequest.defaults with
            Spec =
                { EnvironmentSpec.defaults with
                    Runtime =
                        Container
                            { ContainerSpec.defaults with
                                Mounts = [ { Source = SessionWorkspace; Target = "/work"; Mode = ReadWrite } ] } } }
      // The one no clause looks at, and the reason there is a backstop: two builds of the
      // same context differing only in which Dockerfile they use describe identically.
      "dockerfile",
        { SandboxRequest.defaults with
            Spec =
                { EnvironmentSpec.defaults with
                    Runtime =
                        Container
                            { ContainerSpec.defaults with
                                Build = Some { ContextPath = "."; DockerfilePath = Some "Dockerfile.ci" } } } } ]

// -----------------------------------------------------------------------------
// `.agents/skills/<name>/SKILL.md`: the frontmatter and the decoder, both parser-free.
// -----------------------------------------------------------------------------

let private skillFileTests =
    testList "SKILL.md frontmatter" [

        testCase "frontmatter is the text between the first two fences" <| fun () ->
            Expect.equal
                (SkillFile.frontmatterOf "---\nname: x\ndescription: y\n---\n\n# Body\n")
                (Some "name: x\ndescription: y")
                "the fences themselves and everything after are not part of it"

        testCase "a file with no opening fence has no frontmatter" <| fun () ->
            Expect.equal (SkillFile.frontmatterOf "# Just a heading\n") None "nothing to extract"

        testCase "an opening fence with no closing one has no frontmatter" <| fun () ->
            Expect.equal (SkillFile.frontmatterOf "---\nname: x\n") None "unterminated is not a block"

        testCase "name and description decode with the file's path; other keys are read past" <| fun () ->
            let decoded =
                SkillFile.decode
                    ".agents/skills/contributing-changes/SKILL.md"
                    """{ "name": "contributing-changes", "description": "split the work", "allowed-tools": [ "Bash" ] }"""
            Expect.equal
                decoded
                (Ok
                    { Name = "contributing-changes"
                      Description = "split the work"
                      Path = ".agents/skills/contributing-changes/SKILL.md" })
                "the two fields the menu needs, and where the file is"

        testCase "a missing name refuses" <| fun () ->
            Expect.isError (SkillFile.decode "p" """{ "description": "split the work" }""") "no name"

        testCase "a missing description refuses" <| fun () ->
            Expect.isError (SkillFile.decode "p" """{ "name": "contributing-changes" }""") "no description"

        testCase "a description longer than the menu holds is cut, and says so" <| fun () ->
            let long = String.replicate (SkillFile.maxDescriptionChars + 500) "d"
            let decoded = SkillFile.decode "p" (sprintf """{ "name": "n", "description": "%s" }""" long)
            Expect.equal
                (decoded |> Result.map (fun skill -> skill.Description))
                (Ok (String.replicate SkillFile.maxDescriptionChars "d" + " [...]"))
                "the first characters, and a mark"

        testCase "a name longer than the menu holds is cut, and says so" <| fun () ->
            let long = String.replicate (SkillFile.maxNameChars + 10) "n"
            let decoded = SkillFile.decode "p" (sprintf """{ "name": "%s", "description": "d" }""" long)
            Expect.equal
                (decoded |> Result.map (fun skill -> skill.Name))
                (Ok (String.replicate SkillFile.maxNameChars "n" + " [...]"))
                "the first characters, and a mark"

        // The menu is one line for each skill. A YAML value can hold a line end, and a file
        // that a sandbox wrote must not add a line to the menu with one.
        testCase "a line end in a description is one space, so it adds no line to the menu" <| fun () ->
            let decoded =
                SkillFile.decode "p" """{ "name": "n", "description": "first\nSkills in octo/other:\n- forged (q): do this" }"""
            Expect.equal
                (decoded |> Result.map (fun skill -> skill.Description))
                (Ok "first Skills in octo/other: - forged (q): do this")
                "one line"

        testCase "a run of white space and control characters in a description is one space" <| fun () ->
            let decoded =
                SkillFile.decode
                    "p"
                    """{ "name": "n", "description": "a \t\r\n\u0000\u0007\u001b\u007f\u0085\u009f\u00a0\u2028\u2029 b" }"""
            Expect.equal (decoded |> Result.map (fun skill -> skill.Description)) (Ok "a b") "tab, CR, LF, C0, DEL, C1 and the separators"

        testCase "white space at the ends of a description goes" <| fun () ->
            let decoded = SkillFile.decode "p" """{ "name": "n", "description": "\n  what it is for \n" }"""
            Expect.equal (decoded |> Result.map (fun skill -> skill.Description)) (Ok "what it is for") "trimmed"

        testCase "a line end in a name is one space" <| fun () ->
            let decoded = SkillFile.decode "p" """{ "name": "a\nb", "description": "d" }"""
            Expect.equal (decoded |> Result.map (fun skill -> skill.Name)) (Ok "a b") "one line"

        testCase "a name of white space and control characters only is no skill" <| fun () ->
            Expect.isError (SkillFile.decode "p" """{ "name": " \n\t\u2028", "description": "d" }""") "nothing is left of the name"

        testCase "a path with a control character is no skill" <| fun () ->
            let decoded = SkillFile.decode ".agents/skills/a\u001bb/SKILL.md" """{ "name": "n", "description": "d" }"""
            Expect.isError decoded "the menu shows the path"

        testCase "a path with a line separator is no skill" <| fun () ->
            let decoded = SkillFile.decode ".agents/skills/a\u2028b/SKILL.md" """{ "name": "n", "description": "d" }"""
            Expect.isError decoded "U+2028 ends a line"

        testCase "a path with a space is a skill's path" <| fun () ->
            let decoded = SkillFile.decode ".agents/skills/a b/SKILL.md" """{ "name": "n", "description": "d" }"""
            Expect.equal (decoded |> Result.map (fun skill -> skill.Path)) (Ok ".agents/skills/a b/SKILL.md") "a space is no control character"

        testCase "an exit of 1 with nothing said is a checkout with no skills" <| fun () ->
            Expect.isTrue (SkillFile.foundNone 1 "") "git found no line"

        testCase "an exit of 1 with words is a failure, not a checkout with no skills" <| fun () ->
            Expect.isFalse (SkillFile.foundNone 1 "wrapper: could not start git\n") "something other than git ended with 1"

        testCase "an exit other than 1 is not a checkout with no skills" <| fun () ->
            Expect.isFalse (SkillFile.foundNone 128 "") "a failure of git"

        testCase "skills are ordered by name, and then by path" <| fun () ->
            let skill name path = { Name = name; Description = "d"; Path = path }
            Expect.equal
                (SkillFile.ordered [ skill "b" "p1"; skill "a" "p2"; skill "a" "p1" ])
                [ skill "a" "p1"; skill "a" "p2"; skill "b" "p1" ]
                "one order for every read"
    ]

/// One line of what `git grep -z -n` prints: `path NUL number NUL text`, with its line end.
let private grepLine (path: string) (number: int) (text: string) : string =
    sprintf "%s\000%d\000%s\n" path number text

/// git's answer for one file: each of `lines`, numbered from 1.
let private grepFile (path: string) (lines: string list) : string =
    lines |> List.mapi (fun i line -> grepLine path (i + 1) line) |> String.concat ""

let private skillHeadTests =
    testList "the skill files in git's answer" [

        testCase "each file's lines come back as its text, in the order git printed the files" <| fun () ->
            let answer =
                grepFile ".agents/skills/b/SKILL.md" [ "---"; "name: b"; "---" ]
                + grepFile ".agents/skills/a dir/SKILL.md" [ "---"; "name: a"; "---"; ""; "# body" ]
            Expect.equal
                (SkillFile.heads answer)
                [ { SkillFile.Path = ".agents/skills/b/SKILL.md"; SkillFile.Text = "---\nname: b\n---" }
                  { SkillFile.Path = ".agents/skills/a dir/SKILL.md"; SkillFile.Text = "---\nname: a\n---\n\n# body" } ]
                "two heads, a space in a directory's name and an empty line kept"

        testCase "a file with CRLF line ends reads as the same file with LF" <| fun () ->
            let crlf = grepFile ".agents/skills/a/SKILL.md" [ "---\r"; "name: a\r"; "---\r" ]
            let lf = grepFile ".agents/skills/a/SKILL.md" [ "---"; "name: a"; "---" ]
            Expect.equal (SkillFile.heads crlf) (SkillFile.heads lf) "the CR at each line end is not text"

        testCase "a last line with no line end is not read" <| fun () ->
            let cut = grepFile ".agents/skills/a/SKILL.md" [ "---"; "name: a" ] + ".agents/skills/a/SKILL.md\0003\000--"
            Expect.equal
                (SkillFile.heads cut)
                [ { SkillFile.Path = ".agents/skills/a/SKILL.md"; SkillFile.Text = "---\nname: a" } ]
                "git was ended in the middle of the third line"

        testCase "an answer with no line end at all holds no file" <| fun () ->
            Expect.equal (SkillFile.heads ".agents/skills/a/SKILL.md\0001\000---") [] "nothing whole arrived"

        testCase "a file two levels down is not a skill file" <| fun () ->
            Expect.equal (SkillFile.heads (grepFile ".agents/skills/a/inner/SKILL.md" [ "---" ])) [] "one directory level only"

        testCase "a file outside .agents/skills is not a skill file" <| fun () ->
            Expect.equal (SkillFile.heads (grepFile "elsewhere/skills/a/SKILL.md" [ "---" ])) [] "that directory only"

        testCase "a line that is not a record is dropped" <| fun () ->
            let answer = "no separators here\n" + grepFile ".agents/skills/a/SKILL.md" [ "---" ]
            Expect.equal (SkillFile.heads answer |> List.map (fun head -> head.Path)) [ ".agents/skills/a/SKILL.md" ] "the record after it still reads"

        testCase "a file that does not start at its line 1 is not a head" <| fun () ->
            Expect.equal (SkillFile.heads (grepLine ".agents/skills/a/SKILL.md" 2 "name: a")) [] "its first line never came"

        testCase "a file is kept up to its cap" <| fun () ->
            let long = String.replicate SkillFile.maxFileChars "y"
            let answer = grepFile ".agents/skills/a/SKILL.md" [ "---"; long; "name: a"; "---" ]
            Expect.equal
                (SkillFile.heads answer)
                [ { SkillFile.Path = ".agents/skills/a/SKILL.md"; SkillFile.Text = "---" } ]
                "the long line did not fit, and no later line took its place"

        testCase "a long file does not take the place of the file after it" <| fun () ->
            let long = String.replicate SkillFile.maxFileChars "y"
            let answer =
                grepFile ".agents/skills/a/SKILL.md" [ "---"; long ]
                + grepFile ".agents/skills/b/SKILL.md" [ "---"; "name: b"; "---" ]
            Expect.equal
                (SkillFile.heads answer |> List.tryLast)
                (Some { SkillFile.Path = ".agents/skills/b/SKILL.md"; SkillFile.Text = "---\nname: b\n---" })
                "the second file is whole"

        // The reader stops soon after the cap, at the end of a chunk, and a chunk has no fixed
        // size. The heads must not depend on where it stopped.
        testCase "an answer longer than its cap gives the same heads wherever the reader stopped" <| fun () ->
            let whole =
                grepFile ".agents/skills/a/SKILL.md" [ "---"; "name: a"; "---" ]
                + grepFile ".agents/skills/b/SKILL.md" ("---" :: List.replicate 1200 (String.replicate 1000 "y"))
            let stoppedEarly = whole.Substring (0, SkillFile.maxAnswerChars + 1)
            let stoppedLate = whole.Substring (0, SkillFile.maxAnswerChars + 60000)
            Expect.equal (SkillFile.heads stoppedEarly) (SkillFile.heads stoppedLate) "the cut is at the cap"

        testCase "the file that the cap cut is dropped, and the file before it stays" <| fun () ->
            let whole =
                grepFile ".agents/skills/a/SKILL.md" [ "---"; "name: a"; "---" ]
                + grepFile ".agents/skills/b/SKILL.md" ("---" :: "name: b" :: "---" :: List.replicate 1200 (String.replicate 1000 "y"))
            Expect.equal
                (SkillFile.heads whole |> List.map (fun head -> head.Path))
                [ ".agents/skills/a/SKILL.md" ]
                "b was whole in its first lines, and the cut is in it"

        testCase "a cap that comes at a line end still drops the file of that line" <| fun () ->
            let before = grepFile ".agents/skills/a/SKILL.md" [ "---"; "name: a"; "---" ] + grepLine ".agents/skills/b/SKILL.md" 1 "---"
            // Line 2 of b ends exactly at the cap: its path, two separators, its number and its line end are 29 characters.
            let filler = String.replicate (SkillFile.maxAnswerChars - before.Length - 29) "y"
            let whole =
                before
                + grepLine ".agents/skills/b/SKILL.md" 2 filler
                + grepFile ".agents/skills/c/SKILL.md" [ "---"; "name: c"; "---" ]
            Expect.equal
                ((before + grepLine ".agents/skills/b/SKILL.md" 2 filler).Length, SkillFile.heads whole |> List.map (fun head -> head.Path))
                (SkillFile.maxAnswerChars, [ ".agents/skills/a/SKILL.md" ])
                "b can have more lines after the cut, so it is not whole"

        testCase "an answer at its cap and no longer was not cut, and keeps its last file" <| fun () ->
            let before = grepFile ".agents/skills/a/SKILL.md" [ "---"; "name: a"; "---" ] + grepLine ".agents/skills/b/SKILL.md" 1 "---"
            let filler = String.replicate (SkillFile.maxAnswerChars - before.Length - 29) "y"
            let whole = before + grepLine ".agents/skills/b/SKILL.md" 2 filler
            Expect.equal
                (SkillFile.heads whole |> List.map (fun head -> head.Path))
                [ ".agents/skills/a/SKILL.md"; ".agents/skills/b/SKILL.md" ]
                "git ended there by itself"

        testCase "no more files are kept than the menu holds" <| fun () ->
            let answer =
                [ 1 .. SkillFile.maxSkills + 3 ]
                |> List.map (fun n -> grepFile (sprintf ".agents/skills/s%03d/SKILL.md" n) [ "---" ])
                |> String.concat ""
            Expect.equal (SkillFile.heads answer |> List.length) SkillFile.maxSkills "the first ones git printed"
    ]

let private repoSkillTests =
    let repo = RepoRef.create "octo/hello" |> expect
    let other = RepoRef.create "octo/other" |> expect
    let skill name = { Name = name; Description = "what " + name + " is for"; Path = sprintf ".agents/skills/%s/SKILL.md" name }
    let known (ref: RepoRef) (skills: SkillSummary list) : SessionRepo =
        { Repo = ref; Branch = "main"; AddedBy = ActorRef.Agent; AgentsMd = None; Skills = skills }
    let msg n = MessageId.create n |> expect
    let cloned (ref: RepoRef) = RepoCloned { MessageId = msg "c"; Repo = ref; Branch = "main"; Actor = ActorRef.Agent; AgentsMd = None }
    /// The record of a list, with the names that came and went.
    let listed (id: string) (ref: RepoRef) (skills: SkillSummary list) (added: string list) (removed: string list) =
        RepoSkillsChanged { MessageId = msg id; Repo = ref; Skills = skills; Added = added; Removed = removed }
    /// A log that holds `seed`, the refresh over it with `read` as the checkout, and what the
    /// refresh appended.
    let refreshed (seed: SessionEvent list) (read: RepoRef -> Async<Result<SkillSummary list, string>>) : Async<SessionEvent list> =
        async {
            let log = InMemoryEventLog.create (SessionId.create "skills" |> expect) (fun () -> DateTimeOffset (2026, 11, 15, 10, 0, 0, TimeSpan.Zero))
            for event in seed do
                let! _ = log.Append ActorRef.System event
                ()
            let repos = (seed |> List.fold ReposProjection.applyEvent ReposProjection.empty).Repos
            let mutable n = 0
            do! RepoSkills.refresh log (fun () -> n <- n + 1; msg (sprintf "s%d" n)) read repos
            let! page = log.Read None Int32.MaxValue
            return page.Events |> List.map (fun envelope -> envelope.Event) |> List.skip (List.length seed)
        }
    /// A log where `repo` holds skill a, as an earlier read recorded it.
    let holdingA = [ cloned repo; listed "s0" repo [ skill "a" ] [ "a" ] [] ]
    testList "the skills a checkout holds" [

        testCase "a list that changed is the repo's list from then on" <| fun () ->
            let folded =
                [ cloned repo
                  listed "s1" repo [ skill "a" ] [ "a" ] []
                  listed "s2" repo [ skill "a"; skill "b" ] [ "b" ] [] ]
                |> List.fold ReposProjection.applyEvent ReposProjection.empty
            Expect.equal (folded.Repos |> List.map (fun r -> r.Skills)) [ [ skill "a"; skill "b" ] ] "the last record"

        testCase "a new add of a repo keeps the skills recorded last" <| fun () ->
            let folded = holdingA @ [ cloned repo ] |> List.fold ReposProjection.applyEvent ReposProjection.empty
            Expect.equal (folded.Repos |> List.map (fun r -> r.Skills)) [ [ skill "a" ] ] "an add says nothing about skills"

        testCase "a list for a repo that is not in the session is dropped" <| fun () ->
            let folded =
                [ cloned repo; listed "s1" other [ skill "a" ] [ "a" ] [] ]
                |> List.fold ReposProjection.applyEvent ReposProjection.empty
            Expect.equal (folded.Repos |> List.map (fun r -> r.Repo, r.Skills)) [ repo, [] ] "nothing was added for it"

        testCase "a removed repo that is added again starts with no skills" <| fun () ->
            let folded =
                holdingA @ [ RepoRemoved { MessageId = msg "r"; Repo = repo; Actor = ActorRef.Agent }; cloned repo ]
                |> List.fold ReposProjection.applyEvent ReposProjection.empty
            Expect.equal (folded.Repos |> List.map (fun r -> r.Skills)) [ [] ] "the list went with the checkout"

        testCase "a skill that the list did not hold before came, by name" <| fun () ->
            Expect.equal (RepoSkills.difference [ skill "a" ] [ skill "a"; skill "b" ]) ([ "b" ], []) "b came"

        testCase "a skill that the list does not hold now went, by name" <| fun () ->
            Expect.equal (RepoSkills.difference [ skill "a"; skill "b" ] [ skill "b" ]) ([], [ "a" ]) "a went"

        testCase "a skill with the same file and another description neither came nor went" <| fun () ->
            let edited = { skill "a" with Description = "said in other words" }
            Expect.equal (RepoSkills.difference [ skill "a" ] [ edited ]) ([], []) "the same skill"

        testCase "the same name in another directory is another skill" <| fun () ->
            let moved = { skill "a" with Path = ".agents/skills/elsewhere/SKILL.md" }
            Expect.equal (RepoSkills.difference [ skill "a" ] [ moved ]) ([ "a" ], [ "a" ]) "one went and one came"

        testCase "a read that equals the last list is no change" <| fun () ->
            Expect.equal (RepoSkills.changed [ known repo [ skill "a" ] ] [ repo, [ skill "a" ] ]) [] "nothing to record"

        testCase "a read that differs from the last list is a change, with the list read and what came" <| fun () ->
            Expect.equal
                (RepoSkills.changed [ known repo [ skill "a" ] ] [ repo, [ skill "a"; skill "b" ] ])
                [ { RepoSkills.Repo = repo; RepoSkills.Skills = [ skill "a"; skill "b" ]; RepoSkills.Added = [ "b" ]; RepoSkills.Removed = [] } ]
                "the whole new list"

        testCase "a read that found the last skill gone is a change" <| fun () ->
            Expect.equal
                (RepoSkills.changed [ known repo [ skill "a" ] ] [ repo, [] ])
                [ { RepoSkills.Repo = repo; RepoSkills.Skills = []; RepoSkills.Added = []; RepoSkills.Removed = [ "a" ] } ]
                "an empty list is a list"

        testCase "a repo with no answer is no change" <| fun () ->
            Expect.equal (RepoSkills.changed [ known repo [ skill "a" ]; known other [] ] [ other, [] ]) [] "its last list stands"

        testCaseAsync "a refresh records the list that a checkout holds for the first time" <| async {
            let! appended = refreshed [ cloned repo ] (fun _ -> async { return Ok [ skill "a" ] })
            Expect.equal appended [ listed "s1" repo [ skill "a" ] [ "a" ] [] ] "one record, and a came"
        }

        testCaseAsync "a refresh that reads the list recorded last writes nothing" <| async {
            let! appended = refreshed holdingA (fun _ -> async { return Ok [ skill "a" ] })
            Expect.equal appended [] "a turn that found nothing new adds no event"
        }

        // Each of the next two starts from a list. With no list, a read that the session took
        // for an empty list would look the same as a read with no answer.
        testCaseAsync "a refresh whose read fails writes nothing, and the list stays" <| async {
            let! appended = refreshed holdingA (fun _ -> async { return Error "git could not say" })
            Expect.equal appended [] "no answer is not an empty list"
        }

        testCaseAsync "a refresh whose read throws writes nothing, and the list stays" <| async {
            let! appended = refreshed holdingA (fun _ -> async { return failwith "the port broke" })
            Expect.equal appended [] "the turn goes on with the last list"
        }

        testCaseAsync "a refresh reads each repo, and records only the one that changed" <| async {
            let seed = [ cloned repo; cloned other ]
            let! appended =
                refreshed seed (fun asked -> async { return Ok (if asked = other then [ skill "b" ] else []) })
            Expect.equal appended [ listed "s1" other [ skill "b" ] [ "b" ] [] ] "the other repo only"
        }

        testCaseAsync "a session with no repo reads nothing" <| async {
            let mutable asked = 0
            let! appended = refreshed [] (fun _ -> async { asked <- asked + 1; return Ok [] })
            Expect.equal (asked, appended) (0, []) "no checkout to ask"
        }

        testCase "the note says how many skills there are now, and the names that came and went" <| fun () ->
            let act = Act.RepoSkillsChanged { MessageId = msg "s1"; Repo = repo; Skills = [ skill "a"; skill "b" ]; Added = [ "a"; "b" ]; Removed = [ "c" ] }
            Expect.equal
                (Phrase.said (Act.sentence act))
                "found 2 skills in github:octo/hello (added a, b; removed c)"
                "the sentence the agent reads"

        testCase "the note names three skills at most, and says how many more there are" <| fun () ->
            let many = [ "a"; "b"; "c"; "d"; "e" ]
            let act = Act.RepoSkillsChanged { MessageId = msg "s1"; Repo = repo; Skills = many |> List.map skill; Added = many; Removed = [] }
            Expect.equal
                (Phrase.said (Act.sentence act))
                "found 5 skills in github:octo/hello (added a, b, c and 2 more)"
                "a long list does not make a long note"

        testCase "the note for one skill counts it" <| fun () ->
            let act = Act.RepoSkillsChanged { MessageId = msg "s1"; Repo = repo; Skills = [ skill "a" ]; Added = [ "a" ]; Removed = [] }
            Expect.equal (Phrase.said (Act.phrase act)) "found 1 skill in github:octo/hello" "the headline"

        testCase "the note for an empty list says that there are none, and what went" <| fun () ->
            let act = Act.RepoSkillsChanged { MessageId = msg "s1"; Repo = repo; Skills = []; Added = []; Removed = [ "a" ] }
            Expect.equal (Phrase.said (Act.sentence act)) "found no skills in github:octo/hello (removed a)" "the count, and the name"

        testCase "the note for a list that changed in another way has no second half" <| fun () ->
            let act = Act.RepoSkillsChanged { MessageId = msg "s1"; Repo = repo; Skills = [ skill "a" ]; Added = []; Removed = [] }
            Expect.equal (Phrase.said (Act.sentence act)) "found 1 skill in github:octo/hello" "nothing came and nothing went"

        testCase "a list that changed is a note on the timeline" <| fun () ->
            let changed : RepoSkillsChanged = { MessageId = msg "s1"; Repo = repo; Skills = [ skill "a" ]; Added = [ "a" ]; Removed = [] }
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "skills" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.System
                  Timestamp = DateTimeOffset (2026, 11, 15, 10, 0, 0, TimeSpan.Zero)
                  Event = RepoSkillsChanged changed }
            let projection, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            Expect.equal
                (projection.Items |> List.map (fun item -> item.Author, item.Content))
                [ ActorRef.System, ItemContent.Act (Act.RepoSkillsChanged changed) ]
                "one act, and nobody in the session did it"
    ]

let private sandboxRequestTests =
    testList "the same sandbox, or a different one (Plan 27)" [

        testCase "an ask that matches has nothing to say about itself" <| fun () ->
            for name, variant in ("default", SandboxRequest.defaults) :: variants do
                Expect.equal
                    (SandboxRequest.differences variant variant)
                    []
                    (sprintf "'%s' against itself is the idempotent case" name)

        // THE property, and the reason `differences` is a function rather than a sentence
        // assembled at the refusal: whenever the registry declines to hand a sandbox back,
        // it must be able to say why. A clause list that could come back empty would make
        // the refusal claim a difference and then name none of it.
        testCase "whatever moved, the refusal has a clause for it" <| fun () ->
            for name, variant in variants do
                Expect.isNonEmpty
                    (SandboxRequest.differences SandboxRequest.defaults variant)
                    (sprintf "a '%s' difference is describable" name)
                Expect.isNonEmpty
                    (SandboxRequest.differences variant SandboxRequest.defaults)
                    (sprintf "and so is a '%s' difference the other way round" name)

        // Names, never values — but two asks naming the SAME variables used to refuse
        // with "sets NIX_CONFIG, not NIX_CONFIG", a sentence that reads as a bug in the
        // refusal rather than a difference in the ask (measured on a live session, on
        // exactly that variable). The clause now says WHICH variable moved, and still
        // never what either side set it to.
        testCase "a value-only environment difference names the variable, not the value" <| fun () ->
            let asking value =
                { SandboxRequest.defaults with
                    Spec =
                        { EnvironmentSpec.defaults with
                            EnvironmentVariables = Map.ofList [ "NIX_CONFIG", PlainValue value ] } }
            match SandboxRequest.differences (asking "a") (asking "b") with
            | [ clause ] ->
                Expect.isTrue (clause.Contains "NIX_CONFIG") (sprintf "names the variable, said: %s" clause)
                Expect.isTrue (clause.Contains "different value") (sprintf "and says what kind of difference, said: %s" clause)
                Expect.isFalse (clause.Contains "not NIX_CONFIG") (sprintf "never the name against itself, said: %s" clause)
                Expect.isFalse (clause.Contains "\"a\"" || clause.Contains "= a") (sprintf "and never a value, said: %s" clause)
            | other -> failwithf "expected one clause, got %A" other

        // The backstop, on the case that reaches it: two asks that describe the same way and
        // still are not the same ask. It says less, and that is the point — a refusal that
        // said nothing here would let the registry treat them as one sandbox.
        testCase "a difference no clause looks at is still a difference" <| fun () ->
            let buildOf dockerfile =
                { SandboxRequest.defaults with
                    Spec =
                        { EnvironmentSpec.defaults with
                            Runtime =
                                Container
                                    { ContainerSpec.defaults with
                                        Build = Some { ContextPath = "."; DockerfilePath = Some dockerfile } } } }
            Expect.isNonEmpty
                (SandboxRequest.differences (buildOf "Dockerfile") (buildOf "Dockerfile.ci"))
                "two builds of one context are not interchangeable"

        // Names, never values. The registry's refusal reaches the model and the timeline,
        // and an environment variable's value is the one thing neither may carry.
        testCase "a differing environment is described by name, never by value" <| fun () ->
            let secret =
                { SandboxRequest.defaults with
                    Spec =
                        { EnvironmentSpec.defaults with
                            EnvironmentVariables = Map.ofList [ "DATABASE_URL", PlainValue "postgres://hunter2" ] } }
            let said = SandboxRequest.differences SandboxRequest.defaults secret |> String.concat "; "
            Expect.isTrue (said.Contains "DATABASE_URL") "it names the variable"
            Expect.isFalse (said.Contains "hunter2") "and not what is in it"
    ]

let private deliveryFilterTests =
    let path raw = FieldPath.create raw |> expect
    /// A delivery as the relay presents one: whatever the caller asks for, by path.
    let delivery (fields: (string * string) list) =
        fun p -> fields |> List.tryFind (fun (k, _) -> k = FieldPath.render p) |> Option.map snd

    testList "Delivery filters (the hook relay)" [
        testCase "a path is dotted segments, lowercased so a header's case cannot matter" <| fun () ->
            Expect.equal
                (FieldPath.render (path "Body.Repository.Full_Name"))
                "body.repository.full_name"
                "the rendering is what travels, and it is one canonical form"

        testCase "a path with an empty segment is not a path" <| fun () ->
            Expect.isError (FieldPath.create "body..name") "an empty segment addresses nothing"

        testCase "a blank path is not a path" <| fun () ->
            Expect.isError (FieldPath.create "   ") "there is nothing to address"

        testCase "every constraint must hold" <| fun () ->
            let filter =
                { Where =
                    [ path "body.repository.full_name", "trinketworks/yession"
                      path "headers.x-github-event", "pull_request" ] }
            let matching =
                delivery
                    [ "body.repository.full_name", "trinketworks/yession"
                      "headers.x-github-event", "pull_request" ]
            Expect.isTrue (DeliveryFilter.matches filter matching) "both hold, so it matches"

        testCase "one constraint that does not hold is enough to refuse" <| fun () ->
            let filter =
                { Where =
                    [ path "body.repository.full_name", "trinketworks/yession"
                      path "headers.x-github-event", "pull_request" ] }
            let other =
                delivery
                    [ "body.repository.full_name", "trinketworks/yession"
                      "headers.x-github-event", "issues" ]
            Expect.isFalse (DeliveryFilter.matches filter other) "a conjunction is refused by any one of its parts"

        testCase "a path the delivery does not carry fails its constraint" <| fun () ->
            // The direction that matters: an absent field must never match by accident,
            // because that is how one session would start receiving another's deliveries.
            let filter = { Where = [ path "body.repository.full_name", "trinketworks/yession" ] }
            Expect.isFalse (DeliveryFilter.matches filter (delivery [])) "absent is not equal"

        testCase "a filter with no constraints accepts everything on its endpoint" <| fun () ->
            Expect.isTrue
                (DeliveryFilter.matches DeliveryFilter.everything (delivery []))
                "no constraints is not a special case, it is an empty conjunction"
    ]

/// A delivery is ONE document, and these are the rules that make it one: which half a path
/// reaches, what a segment matches, and which values a constraint can name. They run on both
/// runtimes because the rule is the domain's, not the relay's.
let private deliveryDocumentTests =
    let path raw = FieldPath.create raw |> expect
    let resolving (headers: (string * string) list) (body: string) (raw: string) =
        match Delivery.create headers body with
        | Some delivery -> Delivery.resolve delivery (path raw)
        | None -> failwithf "expected %s to be a readable delivery" body

    testList "A delivery as one document" [
        testCase "a segment matches a key case-insensitively" <| fun () ->
            // A path is lowercased when it is parsed, so this is the only direction there is:
            // a provider's casing must not be something a session has to know.
            Expect.equal
                (resolving [] """{"Repository":{"Full_Name":"trinketworks/yession"}}""" "body.repository.full_name")
                (Some "trinketworks/yession")
                "the key's case is not part of the address"

        testCase "a path that lands on an object addresses nothing" <| fun () ->
            Expect.equal
                (resolving [] """{"repository":{"full_name":"trinketworks/yession"}}""" "body.repository")
                None
                "a container is not a value a constraint can equal"

        testCase "a path that lands on an array addresses nothing" <| fun () ->
            Expect.equal
                (resolving [] """{"labels":["bug"]}""" "body.labels")
                None
                "an array is a container too, however few things are in it"

        testCase "a path that lands on nothing addresses nothing" <| fun () ->
            Expect.equal
                (resolving [] """{"action":"opened"}""" "body.merged")
                None
                "an absent field must never match by accident"

        testCase "a string answers itself" <| fun () ->
            Expect.equal (resolving [] """{"action":"opened"}""" "body.action") (Some "opened") "unchanged"

        testCase "a number answers the string it renders as" <| fun () ->
            Expect.equal
                (resolving [] """{"number":7}""" "body.number")
                (Some "7")
                "a constraint is an equality between strings, so a number has to have one"

        testCase "a boolean answers the string it renders as" <| fun () ->
            Expect.equal (resolving [] """{"draft":true}""" "body.draft") (Some "true") "as a session would write it"

        testCase "a json null addresses nothing" <| fun () ->
            Expect.equal
                (resolving [] """{"merged_by":null}""" "body.merged_by")
                None
                "a field that is present and empty is not a value either"

        testCase "a first segment of headers reads the header half" <| fun () ->
            Expect.equal
                (resolving [ "X-GitHub-Event", "pull_request" ] """{"action":"opened"}""" "headers.x-github-event")
                (Some "pull_request")
                "a header is addressed the same way a body field is"

        testCase "a first segment of body reads the body half" <| fun () ->
            Expect.equal
                (resolving [ "x-github-event", "pull_request" ] """{"action":"opened"}""" "body.action")
                (Some "opened")
                "the halves are told apart by the first segment and nothing else"

        testCase "a first segment naming neither half addresses nothing" <| fun () ->
            Expect.equal
                (resolving [] """{"action":"opened"}""" "payload.action")
                None
                "there are two halves, and a path that names a third reaches no document"

        testCase "a body that is not json is not a delivery" <| fun () ->
            Expect.equal (Delivery.create [] "not json") None "there is nothing to address"

        testCase "a top-level json array is not a delivery" <| fun () ->
            Expect.equal (Delivery.create [] """["opened"]""") None "a document has fields; an array has places"

        testCase "a bare top-level json value is not a delivery" <| fun () ->
            Expect.equal (Delivery.create [] "42") None "a value on its own carries no field to name"
    ]

// Whose session it is (Plan 25). The fold already answered "who is this peer" and "which
// peer is this user's"; the creator is the third reading of the same joins, and the only
// one that is about their ORDER — which is why it is folded rather than derived.
let private attributionTests =
    let ada = PeerId.create "ada" |> expect
    let bob = PeerId.create "bob" |> expect
    let carol = UserId.create "carol" |> expect
    let dan = UserId.create "dan" |> expect
    let joined (peer: PeerId) (user: UserId option) =
        PeerJoined { PeerJoined.PeerId = peer; PeerJoined.DisplayName = "peer"; PeerJoined.User = user }
    testList "Whose session it is" [

        testCase "the creator is the first user the session attributed" <| fun () ->
            let state = Attribution.ofEvents [ joined ada (Some carol) ]
            Expect.equal (Attribution.creator state) (Some (Principal.User carol)) "the first attributed join names the creator"

        testCase "a later arrival does not take the session from whoever started it" <| fun () ->
            let state = Attribution.ofEvents [ joined ada (Some carol); joined bob (Some dan) ]
            Expect.equal (Attribution.creator state) (Some (Principal.User carol)) "the creator is the first, not the latest"

        testCase "the creator survives their own reconnection" <| fun () ->
            // Every reconnect mints a new peer, so the same person joins several times. The
            // rule is about the USER, not the connection: a creator who refreshes the tab is
            // still the creator, and is not replaced by themselves.
            let state = Attribution.ofEvents [ joined ada (Some carol); joined bob (Some carol) ]
            Expect.equal (Attribution.creator state) (Some (Principal.User carol)) "rejoining does not restart the question"

        testCase "an unattributed session has no creator" <| fun () ->
            // `--auth localhost` verifies nobody, so there is no user whose session this is.
            // What reads this for a credential turns that into the deployment's own scope,
            // which is exactly what such a launch holds.
            let state = Attribution.ofEvents [ joined ada None; joined bob None ]
            Expect.equal (Attribution.creator state) None "nobody verified is nobody, not an anonymous somebody"

        testCase "an unattributed peer before an attributed one does not deny them the session" <| fun () ->
            let state = Attribution.ofEvents [ joined ada None; joined bob (Some carol) ]
            Expect.equal (Attribution.creator state) (Some (Principal.User carol)) "the first ATTRIBUTED join is the one that counts"
    ]

// Where each person sits: the order they first joined in, which is what their colour is
// read from. A fact about the log's ORDER, like the creator, so it is folded beside it.
let private seatTests =
    let peer (name: string) = PeerId.create name |> expect
    let user (name: string) = UserId.create name |> expect
    let joined (p: PeerId) (u: UserId option) =
        PeerJoined { PeerJoined.PeerId = p; PeerJoined.DisplayName = "peer"; PeerJoined.User = u }
    testList "Where each person sits" [

        testCase "people are seated in the order they first joined" <| fun () ->
            let names = [ "ada"; "bob"; "cy"; "dee"; "eve"; "flo" ]
            let state = Attribution.ofEvents [ for n in names -> joined (peer n) (Some (user n)) ]
            Expect.equal
                [ for n in names -> Attribution.seatOf state (Principal.User (user n)) ]
                [ 0 .. 5 ]
                "six people, six seats, in arrival order"

        testCase "a person who rejoins keeps their seat" <| fun () ->
            // Every reconnect mints a new peer. The seat is the USER's, so a refresh neither
            // moves them nor spends a seat somebody else would have had.
            let state =
                Attribution.ofEvents
                    [ joined (peer "ada-1") (Some (user "ada"))
                      joined (peer "bob-1") (Some (user "bob"))
                      joined (peer "ada-2") (Some (user "ada"))
                      joined (peer "cy-1") (Some (user "cy")) ]
            Expect.equal
                [ for n in [ "ada"; "bob"; "cy" ] -> Attribution.seatOf state (Principal.User (user n)) ]
                [ 0; 1; 2 ]
                "ada keeps the first seat, and the rejoin spends none"

        testCase "a peer nobody attributed is seated as itself" <| fun () ->
            let state = Attribution.ofEvents [ joined (peer "ada") None; joined (peer "bob") (Some (user "bob")) ]
            Expect.equal
                [ Attribution.seatOf state (Principal.Peer (peer "ada")); Attribution.seatOf state (Principal.User (user "bob")) ]
                [ 0; 1 ]
                "an unattributed connection is somebody, and sits where it arrived"
    ]

// What the session owes in the way of names (Plan 25). The rule that decides which subjects
// want naming, and the guard that is the only thing between a model and a name somebody
// typed themselves.
let private namingTests =
    /// Somebody's own words. A name is made from these and nothing else, so a case about
    /// what is NOT read says so by naming another author or another kind.
    let saying id body : ConversationItem =
        { MessageId = MessageId.create id |> expect
          Author = ActorRef.UserRef (UserId.create "ada" |> expect)
          Content = ItemContent.Message (body)
          Status = Complete
          Offset = EventOffset.create 1L |> expect
          Woke = None; CausedBy = None }
    /// A chapter opening at this item, wearing whatever is written on it.
    let opened (item: ConversationItem) (written: string) =
        item.MessageId, { Opens = true; Name = Ylmish.Text.ofString written }
    let subjectOf (item: ConversationItem) = NamingSubject.Chapter item.MessageId
    /// A title somebody set by hand, so a title is never what these answer with.
    let titled = "Titled by hand"
    /// What is owed about CHAPTERS. Scoped, so a chapter case goes red when the chapter rule
    /// breaks and not when the title rule does — the two are asked of the same fold, and a
    /// case that answered for both would name neither.
    let chaptersOwed settled chapters items =
        Naming.owed Yession.App.Collab.CollabText.ylmish settled titled chapters items
        |> List.filter (fun (job: Naming.Job) -> job.Subject <> NamingSubject.Title)
    /// What the session has settled, folded from the facts it recorded — the real path, so a
    /// case about what the fold DERIVES (whether a pass kept the name it was given) cannot be
    /// set up into being true.
    let settledFrom (facts: SessionNamed list) =
        Naming.ofEvents (facts |> List.map SessionNamed)
    let fact (subject: NamingSubject) (name: string) (read: int) =
        { Subject = subject; Name = name; Read = read; OnBehalfOf = None }
    let settledAs (item: ConversationItem) (name: string) (read: int) =
        settledFrom [ fact (subjectOf item) name read ]

    testList "What the session owes a name" [

        // The ordinary case: a chapter made by hand wears the guess, and the guess is what
        // nobody chose.
        testCase "a chapter still wearing its guess is owed a name" <| fun () ->
            let item = saying "m" "run tests"
            let chapters = Map.ofList [ opened item (Chapters.defaultName AutoChapters.policy item) ]
            Expect.equal
                (chaptersOwed Map.empty chapters [ item ] |> List.map (fun job -> job.Subject))
                [ subjectOf item ]
                "the guess is nobody's words"

        // The promise the whole feature rests on.
        testCase "a chapter somebody named themselves is owed nothing, ever" <| fun () ->
            let item = saying "m" "run tests"
            let chapters = Map.ofList [ opened item "The Friday deploy" ]
            Expect.equal (chaptersOwed Map.empty chapters [ item ]) [] "their words end the question"

        // ...and it holds against the session's own record, not just against the guess: a
        // person who types over a name the session wrote has the same last word.
        testCase "a name the session wrote and a person then changed is owed nothing" <| fun () ->
            // Material enough to be worth asking again, so the ONLY thing that can stop this
            // is whose words are on it.
            let item = saying "m" "run tests"
            let items = [ item; saying "n" "and the rest" ]
            let chapters = Map.ofList [ opened item "Their better name" ]
            Expect.equal
                (chaptersOwed (settledAs item "What the session wrote" 1) chapters items)
                []
                "the doc no longer reads what the session left there"

        // The other half of the same fact: what the session wrote is its own to revisit.
        testCase "a name the session wrote is its own to reconsider" <| fun () ->
            let first = saying "a" "run tests"
            let second = saying "b" "the auth middleware drops the refresh token"
            let chapters = Map.ofList [ opened first "Running the tests" ]
            Expect.equal
                (chaptersOwed (settledAs first "Running the tests" 1) chapters [ first; second ]
                 |> List.map (fun job -> job.Subject))
                [ subjectOf first ]
                "its own words are not somebody else's"

        // The case the doubling rule exists for: a session that opens with "run tests" and
        // puts the actual work in the second message.
        testCase "a second message doubles the material, so the name is asked again" <| fun () ->
            let first = saying "a" "run tests"
            let second = saying "b" "the auth middleware drops the refresh token"
            let chapters = Map.ofList [ opened first "Running the tests" ]
            let jobs = chaptersOwed (settledAs first "Running the tests" 1) chapters [ first; second ]
            Expect.equal (jobs |> List.map (fun job -> job.Read)) [ 2 ] "both messages, and the fact will say so"

        // ...and the bound that keeps it from being one model call per message.
        testCase "material that has grown without doubling is not asked again" <| fun () ->
            let items = [ saying "a" "one"; saying "b" "two"; saying "c" "three" ]
            let first = List.head items
            let chapters = Map.ofList [ opened first "Two of them" ]
            Expect.equal (chaptersOwed (settledAs first "Two of them" 2) chapters items) [] "three is not six"

        // A chapter an act opens by nature has no entry until somebody touches it, and an act
        // note is a sentence somebody already wrote short.
        testCase "a chapter no doc entry opens is not a subject" <| fun () ->
            let act =
                { saying "n" "PR octo/hello#12 opened" with
                    Content =
                        ItemContent.Act (
                            Act.PrCreated
                                { MessageId = MessageId.create "n" |> expect
                                  Pr = PrRef.create (RepoRef.create "octo/hello" |> expect) 12 |> expect
                                  Title = "Add feature"; Head = "topic"; Base = "master"; Draft = false
                                  Actor = ActorRef.Agent }) }
            Expect.isTrue (Chapters.opens AutoChapters.policy Map.empty [ act ] act) "it does open a chapter"
            Expect.equal (chaptersOwed Map.empty Map.empty [ act ]) [] "and it is still not named"

        // A closed chapter is not a chapter.
        testCase "a chapter somebody closed is owed nothing" <| fun () ->
            let item = saying "m" "run tests"
            let chapters = Map.ofList [ item.MessageId, { Opens = false; Name = Ylmish.Text.empty } ]
            Expect.equal (chaptersOwed Map.empty chapters [ item ]) [] "there is no chapter here to name"

        // The doc and the log are two stores, and a mark can name a message the log has not
        // reached yet.
        testCase "a mark with no message behind it is not a subject" <| fun () ->
            let item = saying "m" "run tests"
            let chapters = Map.ofList [ opened item (Chapters.defaultName AutoChapters.policy item) ]
            Expect.equal (chaptersOwed Map.empty chapters []) [] "nothing to read, so nothing to ask"

        // A second ask exists to let the model KEEP the name, and it cannot keep a name it
        // was never told. What is pinned is that the name reaches the ask, not the prose
        // around it — the wording is a design and will be revised.
        testCase "a re-reading tells the model what it is called already" <| fun () ->
            let first = saying "a" "run tests"
            let second = saying "b" "the auth middleware drops the refresh token"
            let chapters = Map.ofList [ opened first "Running the tests" ]
            match chaptersOwed (settledAs first "Running the tests" 1) chapters [ first; second ] with
            | [ job ] -> Expect.isTrue (job.Ask.Task.Contains "Running the tests") "the name it has is in the ask"
            | other -> failwithf "expected one job, got %A" other

        // ...and a FIRST ask is not, because the guess is the first line of a message. Handing
        // it over would be asking for a rewording of that line rather than a name for what
        // the part is about.
        testCase "a first ask is not anchored to the guess" <| fun () ->
            let item = saying "m" "run tests"
            let chapters = Map.ofList [ opened item (Chapters.defaultName AutoChapters.policy item) ]
            match chaptersOwed Map.empty chapters [ item ] with
            | [ job ] -> Expect.isFalse (job.Ask.Task.Contains "run tests") "nothing to keep, so nothing to anchor to"
            | other -> failwithf "expected one job, got %A" other

        // The job carries what the write must still find, so the compare-and-set is against
        // what this pass actually read.
        testCase "a job carries the name it read, for the write to compare against" <| fun () ->
            let item = saying "m" "run tests"
            let chapters = Map.ofList [ opened item "Running the tests" ]
            match chaptersOwed (settledAs item "Running the tests" 1) chapters [ item; saying "n" "and the rest" ] with
            | [ job ] -> Expect.equal job.Held "Running the tests" "what stood when this pass looked"
            | other -> failwithf "expected one job, got %A" other

        // --- the session's own name -------------------------------------------------------

        // A title has no guess, so the state nobody chose is the empty one.
        testCase "an untitled session with something said in it is owed a title" <| fun () ->
            let item = saying "m" "the auth middleware drops the refresh token"
            Expect.equal
                (Naming.owed Yession.App.Collab.CollabText.ylmish Map.empty "" Map.empty [ item ] |> List.map (fun job -> job.Subject))
                [ NamingSubject.Title ]
                "empty is nobody's words, so it is the session's to write"

        testCase "a session nobody has said anything in is owed no title" <| fun () ->
            Expect.equal (Naming.owed Yession.App.Collab.CollabText.ylmish Map.empty "" Map.empty []) [] "there is nothing to name it after"

        testCase "a title somebody typed is owed nothing, ever" <| fun () ->
            let item = saying "m" "the auth middleware drops the refresh token"
            Expect.equal (Naming.owed Yession.App.Collab.CollabText.ylmish Map.empty "Friday deploy" Map.empty [ item ]) [] "their words end the question"

        // The same doubling rule as a chapter's, over the whole conversation rather than a
        // stretch — which is the "run tests" case at the session's own scale.
        testCase "a session whose material doubles is titled again" <| fun () ->
            let items = [ saying "a" "run tests"; saying "b" "the auth middleware drops the refresh token" ]
            let settled = settledFrom [ fact NamingSubject.Title "Running the tests" 1 ]
            match Naming.owed Yession.App.Collab.CollabText.ylmish settled "Running the tests" Map.empty items with
            | [ job ] ->
                Expect.equal job.Read 2 "and the fact will say it read both"
                Expect.isTrue (job.Ask.Task.Contains "Running the tests") "with the name it has, so it can keep it"
            | other -> failwithf "expected one job, got %A" other

        testCase "a session that has not doubled since its title is not asked again" <| fun () ->
            let items = [ saying "a" "one"; saying "b" "two"; saying "c" "three" ]
            let settled = settledFrom [ fact NamingSubject.Title "Two of them" 2 ]
            Expect.equal (Naming.owed Yession.App.Collab.CollabText.ylmish settled "Two of them" Map.empty items) [] "three is not six"

        // --- what the pass records ------------------------------------------------------

        // Recording the LOSS is what tells the next pass the subject is somebody else's now.
        testCase "a write that lost its race is settled to what stands, not to what was said" <| fun () ->
            let item = saying "m" "run tests"
            let chapters = Map.ofList [ opened item (Chapters.defaultName AutoChapters.policy item) ]
            match chaptersOwed Map.empty chapters [ item ] with
            | [ job ] ->
                let fact = Naming.settle job None "What they typed instead"
                Expect.equal fact.Name "What they typed instead" "the fact records the doc, not the answer"
            | other -> failwithf "expected one job, got %A" other

        testCase "the fold keeps the latest fact for a subject" <| fun () ->
            let item = saying "m" "run tests"
            let settled =
                settledFrom [ fact (subjectOf item) "First" 1; fact (subjectOf item) "Second" 4 ]
            Expect.equal
                (settled |> Map.tryFind (subjectOf item) |> Option.map (fun s -> s.Name, s.Read))
                (Some ("Second", 4))
                "the last word is the current one"

        // --- whose words a name is made from ----------------------------------------------

        // A busy stretch is mostly the agent answering and the session noting what it did.
        // Those are a name for the WORK, not for what somebody came for — and because the
        // reading is bounded and they arrive first, they do not dilute the person's words,
        // they push them out of the window.
        testCase "what the agent said is not read" <| fun () ->
            let asked = saying "a" "fix the refresh token"
            let answered = { saying "b" "I have updated the middleware" with Author = ActorRef.Agent }
            Expect.equal
                (Naming.owed Yession.App.Collab.CollabText.ylmish Map.empty "" Map.empty [ asked; answered ] |> List.collect (fun job -> job.Ask.Lines))
                [ "fix the refresh token" ]
                "the agent's answer names the work, not the task"

        testCase "what the session noted is not read" <| fun () ->
            let asked = saying "a" "fix the refresh token"
            let noted =
                { saying "b" "repo octo/hello added" with
                    Author = ActorRef.Session
                    Content = ItemContent.Act notableAct }
            Expect.equal
                (Naming.owed Yession.App.Collab.CollabText.ylmish Map.empty "" Map.empty [ asked; noted ] |> List.collect (fun job -> job.Ask.Lines))
                [ "fix the refresh token" ]
                "an act note is a sentence somebody already wrote short"

        // The other half: what is not read is not COUNTED either. A trigger that counts
        // material the ask cannot read fires on a question whose answer it already has.
        testCase "a session whose only new material is the agent's is not asked again" <| fun () ->
            let items =
                [ saying "a" "clone z"
                  { saying "b" "cloned; here is what I found" with Author = ActorRef.Agent }
                  { saying "c" "and the tests pass" with Author = ActorRef.Agent } ]
            let settled = settledFrom [ fact NamingSubject.Title "Cloning z" 1 ]
            Expect.equal (Naming.owed Yession.App.Collab.CollabText.ylmish settled "Cloning z" Map.empty items) [] "one person's message is still one"

        testCase "a session nobody but the agent has spoken in is owed no title" <| fun () ->
            let items = [ { saying "a" "starting up" with Author = ActorRef.Agent } ]
            Expect.equal (Naming.owed Yession.App.Collab.CollabText.ylmish Map.empty "" Map.empty items) [] "there is nothing of anybody's to name it after"

        // --- when the asking is over -----------------------------------------------------

        // The model was handed the name and asked to keep it or better it, and kept it. That
        // is the answer that finishes the subject: a name somebody has started using is worth
        // more than a name that is marginally more apt.
        testCase "a name the model kept is never asked about again" <| fun () ->
            // Four items against a fact that read two: material enough to have doubled, so
            // the only thing that can be stopping this is the model's own answer.
            let items =
                [ saying "a" "clone z"; saying "b" "fix the refresh token"
                  saying "c" "and the tests"; saying "d" "and a changelog line" ]
            let settled = settledFrom [ fact NamingSubject.Title "Cloning z" 1; fact NamingSubject.Title "Cloning z" 2 ]
            Expect.equal (Naming.owed Yession.App.Collab.CollabText.ylmish settled "Cloning z" Map.empty items) [] "the model said this is the name"

        // The other half of that: a pass that CHANGED the name has not settled anything, which
        // is what keeps the session that opened with "clone z" nameable for the work.
        testCase "a name the model changed is still asked about" <| fun () ->
            let items = [ saying "a" "clone z"; saying "b" "fix the refresh token"; saying "c" "and the tests"; saying "d" "and a test" ]
            let settled =
                settledFrom [ fact NamingSubject.Title "Cloning z" 1; fact NamingSubject.Title "Fixing the refresh token" 2 ]
            Expect.equal
                (Naming.owed Yession.App.Collab.CollabText.ylmish settled "Fixing the refresh token" Map.empty items |> List.map (fun job -> job.Subject))
                [ NamingSubject.Title ]
                "nothing has been settled while the answer keeps moving"

        // The backstop, for the session whose answer never settles. An ask reads a bounded
        // number of items, so past that it sends the same lines and the same standing name as
        // the ask before it — a question with a known answer.
        testCase "a session whose ask has run out of new material is not asked again" <| fun () ->
            let items = List.init (Titles.ReadItems * 4) (fun i -> saying (string i) (sprintf "message %d" i))
            let settled = settledFrom [ fact NamingSubject.Title "Something" Titles.ReadItems ]
            Expect.equal (Naming.owed Yession.App.Collab.CollabText.ylmish settled "Something" Map.empty items) [] "the next ask would be the last one again"

        testCase "a chapter whose ask has run out of new material is not asked again" <| fun () ->
            let items = List.init (Chapters.ReadItems * 4) (fun i -> saying (string i) (sprintf "message %d" i))
            let first = List.head items
            let chapters = Map.ofList [ opened first "Something" ]
            Expect.equal (chaptersOwed (settledAs first "Something" Chapters.ReadItems) chapters items) [] "same question, same answer"
    ]

/// A compose-style command line into words: what `entrypoint: "…"` is read with.
let private shellWordsTests =
    testList "Shell words" [
        testCase "whitespace separates, quotes group, a backslash escapes, nothing expands" <| fun () ->
            Expect.equal (ShellWords.split "nix  develop --impure\t--command") (Ok [ "nix"; "develop"; "--impure"; "--command" ]) "runs of whitespace are one gap"
            Expect.equal (ShellWords.split "env 'A B'=c \"d e\"f") (Ok [ "env"; "A B=c"; "d ef" ]) "a quoted stretch joins its word"
            Expect.equal (ShellWords.split "say it\\ is \"so\\\"\" ''") (Ok [ "say"; "it is"; "so\""; "" ]) "a backslash escapes a space or a quote, and '' is an empty word"
            Expect.equal (ShellWords.split "echo $HOME '$X'") (Ok [ "echo"; "$HOME"; "$X" ]) "and a dollar is a dollar: this is words, not a shell"
            Expect.equal (ShellWords.split "   ") (Ok []) "nothing is no words"

        testCase "what a shell could not read is refused, naming what is missing" <| fun () ->
            Expect.equal (ShellWords.split "nix 'develop") (Error "a ' quote is never closed") "an open single quote"
            Expect.equal (ShellWords.split "say \"so") (Error "a \" quote is never closed") "an open double quote"
            Expect.equal (ShellWords.split "trail \\") (Error "ends with a backslash that escapes nothing") "a trailing backslash"
    ]

let private fileChangedTests =
    let changed (change: FileChange) (diff: string option) : SessionEvent =
        SessionEvent.FileChanged
            { FileChanged.MessageId = MessageId.create "msg-1" |> expect
              FileChanged.Sandbox = SandboxRef.defaultRef
              FileChanged.Path = "src/A.fs"
              FileChanged.Change = change
              FileChanged.Diff = diff
              FileChanged.Actor = ActorRef.Agent }
    testList "A file changed (the file verbs)" [

        testCase "a FileChanged on the wire is pinned, not round-tripped" <| fun () ->
            // A literal, for the reason every durable event's is: a round-trip agrees with
            // whatever the codec does today, and a log needs the codec not to move under it.
            let pinned =
                """{"type":"fileChanged","payload":{"messageId":"msg-1","sandbox":"default","path":"src/A.fs","change":{"kind":"edited","replaced":1,"linesRemoved":1,"linesAdded":2},"diff":"-a\n+b\n+c","actor":{"kind":"agent"}}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent pinned |> expect)
                (changed (FileChange.Edited (1, 1, 2)) (Some "-a\n+b\n+c"))
                "the durable form decodes to the event"

        testCase "a write on the wire carries no diff" <| fun () ->
            let pinned =
                """{"type":"fileChanged","payload":{"messageId":"msg-1","sandbox":"default","path":"src/A.fs","change":{"kind":"written","lines":12},"actor":{"kind":"agent"}}}"""
            Expect.equal (Codec.fromString Events.sessionEvent pinned |> expect) (changed (FileChange.Written 12) None) "absent is none"

        testCase "an edit reads in the timeline as a sentence with its counts" <| fun () ->
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "session-1" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Agent
                  Timestamp = DateTimeOffset (2026, 9, 21, 0, 0, 0, TimeSpan.Zero)
                  Event = changed (FileChange.Edited (1, 1, 2)) (Some "-a\n+b\n+c") }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "edited src/A.fs (−1 +2)" "which file, how much"
                Expect.equal item.Author ActorRef.Agent "attributed to whoever changed it"
            | items -> failwithf "expected one act, got %d" (List.length items)

        testCase "several replacements and a write each say what they are" <| fun () ->
            let dev = SandboxRef.create SessionOwned (SandboxName.create "dev" |> expect)
            let phrase (path: string) (sandbox: SandboxRef) (change: FileChange) =
                FileChanged.phrase
                    { FileChanged.MessageId = MessageId.create "m" |> expect
                      FileChanged.Sandbox = sandbox
                      FileChanged.Path = path
                      FileChanged.Change = change
                      FileChanged.Diff = None
                      FileChanged.Actor = ActorRef.Agent }
                |> Phrase.said
            Expect.equal (phrase "f" SandboxRef.defaultRef (FileChange.Edited (3, 3, 3))) "edited f in 3 places (−3 +3)" "the count when it is not one"
            Expect.equal (phrase "f" dev (FileChange.Written 4)) "wrote f in dev (4 lines)" "a write, and the sandbox when it is not the default"

        testCase "an edit's diff is its two texts as - and + lines, cut past the cap" <| fun () ->
            Expect.equal (FileDiff.ofReplacement "a\nb" "c") "-a\n-b\n+c" "old out, new in"
            let long = List.init (FileDiff.cap + 3) (sprintf "l%d") |> String.concat "\n"
            let diff = FileDiff.ofReplacement long ""
            Expect.equal ((diff.Split '\n').Length) (FileDiff.cap + 1) "the cap, then the closing line"
            Expect.stringContains diff "3 more lines" "which says how much was cut"
    ]

let private contentTests =
    testList "Content the pane can show" [

        testCase "a content path is relative, and its URL form is the same value" <| fun () ->
            let ref = ContentRef.create "artifacts/chart.png/0000-e7f1a6" |> expect
            Expect.equal (ContentRef.value ref) "artifacts/chart.png/0000-e7f1a6" "the canonical path"
            Expect.equal (ContentRef.url ref) "file:///artifacts/chart.png/0000-e7f1a6" "what an agent writes in a message"
            Expect.equal (ContentRef.root ref) "artifacts" "which directory of the content root"
            Expect.equal (ContentRef.fileName ref) "0000-e7f1a6" "the last segment"
            // The three spellings of one reference all parse, because an agent quoting a
            // chip's URL back into a tool must not be refused for the shape it copied.
            for spelling in [ "file:///artifacts/chart.png"; "/artifacts/chart.png"; "  artifacts/chart.png  " ] do
                Expect.equal
                    (ContentRef.create spelling |> expect |> ContentRef.value)
                    "artifacts/chart.png"
                    (sprintf "'%s' means the same path" spelling)

        testCase "a path that could leave the content root is refused at construction" <| fun () ->
            for bad in [ ""; "/"; "artifacts/../etc/passwd"; "artifacts/."; "artifacts/.ssh/id_rsa"; "artifacts/a b"; "artifacts/a?b=1"; "artifacts//a" ] do
                Expect.isError (ContentRef.create bad) (sprintf "'%s' is not a content path" bad)
            Expect.isError (ContentRef.create (String.replicate 13 "a/" + "a")) "deeper than content goes"

        testCase "what the pane makes of a name is read from the name, and unknown is a download" <| fun () ->
            Expect.equal (ContentMedia.ofName "chart.PNG") (Some "image/png") "the extension, case-folded"
            Expect.equal (ContentMedia.ofName "notes.tar.gz") None "not a type this build shows"
            Expect.equal (ContentMedia.ofName "chart") None "no extension is no claim"
            Expect.equal (ContentKind.ofMediaType (Some "image/webp")) (ContentKind.Image "image/webp") "an image is shown"
            Expect.equal (ContentMedia.ofName "Notes.MD") (Some "text/markdown") "markdown, either extension"
            Expect.equal (ContentKind.ofMediaType (Some "text/markdown")) ContentKind.Markdown "is read as text"
            Expect.equal (ContentKind.ofMediaType (Some "application/pdf")) ContentKind.Download "anything else downloads"
            Expect.equal (ContentKind.ofMediaType None) ContentKind.Download "and so does a type nobody knows"

        // Which segment carries the name is not the same question for every kind of path, and
        // every surface that named one asked the leaf. An artifact version's leaf is a version:
        // a shared picture came out called `0000-e7f1a6` and typed as a download, so the chip
        // promising a picture opened nothing and the pane it opened refused to draw one.
        testCase "an artifact version is named by its artifact; anything else by its leaf" <| fun () ->
            let pinned = ContentRef.create "artifacts/chart.png/0000-e7f1a6" |> expect
            Expect.equal (ContentName.ofRef pinned) "chart.png" "the name a person said, not the version"
            Expect.equal (ContentName.kind pinned) (ContentKind.Image "image/png") "so the pane draws it"
            let resolving = ContentRef.create "artifacts/chart.png" |> expect
            Expect.equal (ContentName.ofRef resolving) "chart.png" "the name is the name either way"
            Expect.equal (ContentName.kind resolving) (ContentKind.Image "image/png") "and means the same kind"
            let repoFile = ContentRef.create "repos/octo/hello/README.md" |> expect
            Expect.equal (ContentName.ofRef repoFile) "README.md" "a path that is not an artifact is its leaf"
            Expect.equal (ContentName.kind repoFile) ContentKind.Markdown "markdown is read as text, whichever path holds it"
            // A leaf that is not a version leaves the path un-artifact-like, and then the leaf
            // IS the name: nothing here quietly reinterprets a directory called `artifacts`.
            let notAVersion = ContentRef.create "artifacts/chart.png/notes.txt" |> expect
            Expect.equal (ContentName.ofRef notAVersion) "notes.txt" "no version, no reinterpretation"

        testCase "a size reads the way the cap is written: decimal" <| fun () ->
            Expect.equal (ContentSize.render 0L) "0 bytes" "nothing"
            Expect.equal (ContentSize.render 999L) "999 bytes" "under a kilobyte"
            Expect.equal (ContentSize.render 1_500L) "1.50 kB" "two decimals while small"
            Expect.equal (ContentSize.render 100_000_000L) "100 MB" "and none once large"

        testCase "a digest is 64 hex characters or it is not a digest" <| fun () ->
            let hex = String.replicate 64 "a"
            Expect.equal (ContentDigest.create ("  " + hex.ToUpperInvariant () + "  ") |> expect |> ContentDigest.value) hex "trimmed and case-folded"
            Expect.isError (ContentDigest.create (String.replicate 63 "a")) "too short"
            Expect.isError (ContentDigest.create (String.replicate 64 "z")) "not hex"
    ]

let private viewRefTests =
    testList "What the pane can be asked to show" [

        // The address an agent writes by hand, so every answer it can give is one this side
        // named — and what it answers with is what `share_artifact` already handed it back,
        // rather than a second spelling it has to be taught.
        testCase "a file is said as the address it was shared at" <| fun () ->
            let ref = Content.ContentRef.create "artifacts/chart.png/0000-ab12cd" |> expect
            Expect.equal
                (ViewRef.said (ViewingFile ref))
                "file:///artifacts/chart.png/0000-ab12cd"
                "the url a share answers with and a message body links to"

        testCase "a terminal is said with a prefix, because an id is otherwise just letters" <| fun () ->
            let id = TerminalId.create "term-a" |> expect
            Expect.equal (ViewRef.said (ViewingTerminal id)) "terminal:term-a" "named as what it is"

        testCase "every spelling of a file this session answers with reads back" <| fun () ->
            // The three a reader meets: what a tool answered, what a path looks like in a
            // log line, and what somebody typed. `ContentRef.create` already takes all three,
            // and reading them here is what keeps an agent from being refused for quoting
            // the session's own words back at it.
            for spelling in [ "file:///artifacts/chart.png"; "/artifacts/chart.png"; "  artifacts/chart.png  " ] do
                match ViewRef.read spelling with
                | Ok (ViewingFile ref) -> Expect.equal (Content.ContentRef.value ref) "artifacts/chart.png" spelling
                | other -> failwithf "expected a file for '%s', got %A" spelling other

        testCase "what is said reads back as what it was" <| fun () ->
            let ref = Content.ContentRef.create "artifacts/chart.png/0000-ab12cd" |> expect
            let id = TerminalId.create "term-a" |> expect
            for view in [ ViewingFile ref; ViewingTerminal id ] do
                Expect.equal (ViewRef.read (ViewRef.said view)) (Ok view) "round-trip"

        testCase "naming nothing says what to name instead" <| fun () ->
            match ViewRef.read "   " with
            | Error said ->
                Expect.stringContains said "file:///artifacts/" "the spelling for a file"
                Expect.stringContains said "terminal:" "and the one for a terminal"
            | Ok other -> failwithf "expected a refusal, got %A" other ]

let private artifactTests =
    let stamp = ArtifactStamp.create "7f2a91" |> expect
    let chart (seq: int) = ArtifactRef.create "chart.png" seq stamp |> expect
    let shared (ref: ArtifactRef) : SessionEvent =
        SessionEvent.ArtifactShared
            { ArtifactShared.MessageId = MessageId.create "msg-1" |> expect
              ArtifactShared.Ref = ref
              ArtifactShared.MediaType = Some "image/png"
              ArtifactShared.Bytes = 1_500L
              ArtifactShared.Digest = ContentDigest.create (String.replicate 64 "a") |> expect
              ArtifactShared.Actor = ActorRef.Agent }
    testList "Artifacts an agent shares" [

        testCase "a version's address is the name as a directory and the version as its leaf" <| fun () ->
            Expect.equal (ContentRef.value (ArtifactRef.content (chart 3))) "artifacts/chart.png/0003-7f2a91" "padded, so a listing sorts by version"
            Expect.equal (ContentRef.value (ArtifactRef.directory (chart 3))) "artifacts/chart.png" "the artifact itself: latest, resolved when asked"
            Expect.equal (ArtifactRef.directoryOf "chart.png" |> expect |> ContentRef.value) "artifacts/chart.png" "and named without a version in hand"
            Expect.equal (ArtifactRef.url (chart 3)) "file:///artifacts/chart.png/0003-7f2a91" "the pinned URL"
            Expect.equal (ArtifactRef.mediaType (chart 3)) (Some "image/png") "the type comes off the NAME, which is where the extension lives"

        testCase "an address parses back to the version it names" <| fun () ->
            let ref = chart 12
            Expect.equal (ArtifactRef.ofContent (ArtifactRef.content ref)) (Ok ref) "content and ofContent are inverses"
            Expect.equal (ArtifactRef.ofLeaf "chart.png" "0012-7f2a91") (Ok ref) "as read off a directory listing"
            for bad in [ "12-7f2a91"; "0012-7F2A91"; "0012-7f2a9"; "latest" ] do
                Expect.isError (ArtifactRef.ofLeaf "chart.png" bad) (sprintf "'%s' is not a version" bad)
            Expect.isError (ArtifactRef.ofContent (ContentRef.create "repos/octo/hello/README.md" |> expect)) "another directory of the content root is not an artifact"

        // Which of the two promises an address makes, since the one that moves and the one
        // that cannot are told apart by nothing but their shape. Every reader of an address
        // asks this — the content route, and the store the agent reads through.
        testCase "an address is either one version for good or a name whose latest moves" <| fun () ->
            let said (raw: string) = ContentRef.create raw |> expect |> ArtifactAddress.ofContent
            Expect.equal (said "file:///artifacts/chart.png/0012-7f2a91") (Ok (ArtifactAddress.Version (chart 12))) "a leaf pins a version"
            Expect.equal (said "artifacts/chart.png") (Ok (ArtifactAddress.Name "chart.png")) "and a bare name is the name, resolved when asked"
            for outside in [ "repos/octo/hello/README.md"; "artifacts/chart.png/0012-7f2a91/extra"; "artifacts" ] do
                Expect.isError (said outside) (sprintf "'%s' is not either of them" outside)

        testCase "an address that is not either kind says what the two kinds are" <| fun () ->
            match ContentRef.create "repos/octo/hello/README.md" |> expect |> ArtifactAddress.ofContent with
            | Error said ->
                Expect.stringContains said "file:///artifacts/<name>" "the spelling that moves"
                Expect.stringContains said "<version>" "and the one that does not"
            | Ok other -> failwithf "expected a refusal, got %A" other

        testCase "an artifact is named, not placed, and its versions are bounded" <| fun () ->
            Expect.isError (ArtifactRef.create "sub/chart.png" 0 stamp) "a name with a slash would choose a layout this type owns"
            Expect.isError (ArtifactRef.create ".hidden" 0 stamp) "and a dotfile is refused with the dot-segments"
            Expect.isError (ArtifactRef.create "chart.png" -1 stamp) "there is no version before the first"
            Expect.isError (ArtifactRef.create "chart.png" 10_000 stamp) "a fifth digit would sort before the rest"
            Expect.isError (ArtifactRef.next stamp (chart 9999)) "so the next version refuses rather than wrapping"

        // What a person picked is shared under its own name, never refused for its spelling:
        // the rule is the name's, so the browser that sends and the store that mints agree.
        testCase "a picked file's name becomes a name an artifact can have" <| fun () ->
            Expect.equal (ArtifactRef.nameFor "Screen Shot 1.png") "Screen-Shot-1.png" "spaces are not a refusal"
            Expect.equal (ArtifactRef.nameFor ".env") "env" "a dotfile loses its dot rather than its name"
            Expect.equal (ArtifactRef.nameFor "  ") "file" "nothing left is still a name"
            let long = ArtifactRef.nameFor (String.replicate 200 "a" + ".png")
            Expect.equal long.Length 120 "cut to the segment bound"
            Expect.isTrue (long.EndsWith ".png") "with the extension the media type is read from"
            for picked in [ "Screen Shot 1.png"; ".env"; "über.txt"; String.replicate 200 "a" + ".png" ] do
                Expect.isOk (ArtifactRef.first (ArtifactRef.nameFor picked) stamp) (sprintf "'%s' names a first version" picked)

        testCase "the first version is a share and any later one an update" <| fun () ->
            Expect.isTrue (ArtifactRef.isFirst (ArtifactRef.first "chart.png" stamp |> expect)) "seq 0 put the name there"
            Expect.equal (ArtifactRef.next stamp (chart 0) |> expect |> ArtifactRef.seq) 1 "an update increments"
            Expect.isFalse (ArtifactRef.isFirst (chart 1)) "and is no longer the first"

        testCase "the latest version is the highest number, the stamp breaking a tie" <| fun () ->
            // Two writers reaching version 3 both keep their bytes; one of them is latest, and
            // the order is total so every surface agrees which.
            let other = ArtifactStamp.create "0b1234" |> expect
            let mine = chart 3
            let theirs = ArtifactRef.create "chart.png" 3 other |> expect
            Expect.equal (ArtifactRef.latest [ theirs; mine; chart 2 ]) (Some mine) "the higher stamp wins a tie"
            Expect.equal (ArtifactRef.latest [ mine; chart 4 ]) (Some (chart 4)) "but the number wins first"
            Expect.equal (ArtifactRef.latest []) None "nothing shared is no latest"

        testCase "a stamp is a hash of the actor, stable across the platforms that mint one" <| fun () ->
            // Pinned, because the host writes a leaf and a client names one: a hash that
            // differed between .NET and Fable would be two artifacts at one version.
            Expect.equal (ArtifactStamp.ofActor ActorRef.Agent |> ArtifactStamp.value) "e7f1a6" "the agent's"
            Expect.equal
                (ArtifactStamp.ofActor (UserRef (UserId.create "ada" |> expect)) |> ArtifactStamp.value)
                "1b9984"
                "a person's, off the same token the acts record"
            Expect.isError (ArtifactStamp.create "nothex") "and a stamp is hex"

        testCase "an ArtifactShared on the wire is pinned, not round-tripped" <| fun () ->
            // The ref crosses as its PATH: one spelling on the log, so a name, a number and a
            // stamp cannot arrive disagreeing.
            let pinned =
                """{"type":"artifactShared","payload":{"messageId":"msg-1","ref":"artifacts/chart.png/0003-7f2a91","mediaType":"image/png","bytes":1500,"digest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","actor":{"kind":"agent"}}}"""
            Expect.equal (Codec.fromString Events.sessionEvent pinned |> expect) (shared (chart 3)) "the durable form decodes to the event"

        testCase "a share and an update read as different acts, and count separately" <| fun () ->
            let act (ref: ArtifactRef) =
                Act.ArtifactShared
                    { ArtifactShared.MessageId = MessageId.create "m" |> expect
                      ArtifactShared.Ref = ref
                      ArtifactShared.MediaType = Some "image/png"
                      ArtifactShared.Bytes = 1_500L
                      ArtifactShared.Digest = ContentDigest.create (String.replicate 64 "a") |> expect
                      ArtifactShared.Actor = ActorRef.Agent }
            Expect.equal
                (Act.sentence (act (chart 0)) |> Phrase.said)
                "shared artifact file:///artifacts/chart.png/0000-7f2a91 (1.50 kB)"
                "prose gets the address it can quote back"
            Expect.equal
                (Act.sentence (act (chart 3)) |> Phrase.said)
                "updated artifact file:///artifacts/chart.png/0003-7f2a91 (1.50 kB) (version 4)"
                "and an update says which version, because the old ones are still there"
            Expect.equal (Act.counted (act (chart 0))) ("shared", "artifact", "artifacts") "a run counts the shares"
            Expect.equal (Act.counted (act (chart 3))) ("updated", "artifact", "artifacts") "separately from the updates"
            Expect.equal
                (Act.phrase (act (chart 0)) |> Phrase.refs)
                [ EntityRef.Content (ArtifactRef.content (chart 0)) ]
                "the artifact is a reference to a content path, so the chip a fold draws and the chip a file: link in a message draws are one"

        testCase "a share reads in the timeline attributed to whoever shared it" <| fun () ->
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "session-1" |> expect
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Agent
                  Timestamp = DateTimeOffset (2026, 9, 24, 0, 0, 0, TimeSpan.Zero)
                  Event = shared (chart 0) }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "shared artifact file:///artifacts/chart.png/0000-7f2a91 (1.50 kB)" "the act, on the timeline"
                Expect.equal item.Author ActorRef.Agent "attributed to whoever shared it"
            | items -> failwithf "expected one act, got %d" (List.length items)

        // What the list panel reads. Derived from the acts rather than kept beside them, so
        // this is the whole rule: one row per NAME at its newest version, newest share first.
        testCase "the artifacts a session holds are one row per name, at the version last shared" <| fun () ->
            let at (offset: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "session-1" |> expect
                  Offset = EventOffset.create offset |> expect
                  Actor = ActorRef.Agent
                  Timestamp = DateTimeOffset (2026, 9, 24, 0, 0, 0, TimeSpan.Zero)
                  Event = event }
            let named (name: string) (seq: int) =
                shared (ArtifactRef.create name seq stamp |> expect)
            let proj, _ =
                ConversationProjection.applyEvents
                    None
                    [ at 1L (named "chart.png" 0)
                      at 2L (named "notes.log" 0)
                      at 3L (named "chart.png" 1) ]
                    ConversationProjection.empty
            Expect.equal
                (ConversationProjection.artifacts proj |> List.map (fun a -> ArtifactRef.content a.Ref |> ContentRef.value))
                [ "artifacts/chart.png/0001-7f2a91"; "artifacts/notes.log/0000-7f2a91" ]
                "the updated one is one row at its new version, and it comes first for being the most recent share"
            Expect.equal (ConversationProjection.artifacts ConversationProjection.empty) [] "a session that has shared nothing offers no rows"
    ]

/// Where this session can run something — derived from the starts on the timeline, so a
/// surface that offers somewhere to run and a reader scrolling past "started sandbox
/// octo/hello:dev" are reading one log.
let private startedSandboxTests =
    let at (offset: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = SessionId.create "session-1" |> expect
          Offset = EventOffset.create offset |> expect
          Actor = ActorRef.Agent
          Timestamp = DateTimeOffset (2026, 9, 24, 0, 0, 0, TimeSpan.Zero)
          Event = event }
    let hello = RepoRef.create "octo/hello" |> expect
    let inHello (name: string) = SandboxRef.inScope hello (SandboxName.create name |> expect)
    let mutable acts = 0
    /// Each act is its own timeline item, so each needs its own id: two sharing one resolve
    /// into a single item, which is the fold working and a fixture lying.
    let nextId () =
        acts <- acts + 1
        MessageId.create (sprintf "sandbox-act-%d" acts) |> expect
    let started (sandbox: SandboxRef) : SessionEvent =
        SessionEvent.WorkSandboxStarted
            { MessageId = nextId ()
              Sandbox = sandbox
              Backend = "docker"
              Description = Some "the work sandbox"
              Checkout = Some "/repos/hello"
              Forwarded = []
              Realisation = []
              Actor = ActorRef.Agent
              OnBehalfOf = None
              CausedBy = None }
    let stopped (sandbox: SandboxRef) : SessionEvent =
        SessionEvent.WorkSandboxStopped { MessageId = nextId (); Sandbox = sandbox; Actor = ActorRef.Agent }
    let starting (sandbox: SandboxRef) : SessionEvent =
        SessionEvent.WorkSandboxStarting
            { MessageId = nextId ()
              Sandbox = sandbox
              Backend = "docker"
              Description = Some "the work sandbox"
              Commit = None
              Actor = ActorRef.Agent
              OnBehalfOf = None
              CausedBy = None }
    let folded (events: SessionEvent list) =
        let proj, _ =
            ConversationProjection.applyEvents
                None
                (events |> List.mapi (fun i e -> at (int64 i + 1L) e))
                ConversationProjection.empty
        ConversationProjection.startedSandboxes proj |> List.map (fun s -> SandboxRef.render s.Sandbox)

    testList "Where this session can run something" [
        testCase "a sandbox that reported being up is one of them" <| fun () ->
            Expect.equal (folded [ started (inHello "dev") ]) [ "octo/hello:dev" ] "the start admits it"

        testCase "they come in the order the starts arrived" <| fun () ->
            // Which is the order the repo's own file declared them in, because that is the
            // order they are brought up. Alphabetising would overrule a choice somebody made.
            Expect.equal
                (folded [ started (inHello "gate"); started (inHello "dev") ])
                [ "octo/hello:gate"; "octo/hello:dev" ]
                "declared order, kept"

        testCase "a sandbox that was stopped is not one of them" <| fun () ->
            Expect.equal (folded [ started (inHello "dev"); stopped (inHello "dev") ]) [] "the stop takes it out"

        testCase "a sandbox stopped and started again is one of them" <| fun () ->
            // The last word about a sandbox is what it is — so the fold has to see both
            // halves in log order rather than collecting the starts.
            Expect.equal
                (folded [ started (inHello "dev"); stopped (inHello "dev"); started (inHello "dev") ])
                [ "octo/hello:dev" ]
                "back again"

        testCase "a sandbox still coming up is not yet one of them" <| fun () ->
            // It has no container yet. Offering somewhere to run that is not running is an
            // offer that fails.
            Expect.equal (folded [ starting (inHello "dev") ]) [] "asked for is not up"

        testCase "default is never one of them, however the log says it came up" <| fun () ->
            // Every session has `default` from boot, so nothing started it and no event
            // normally says so. A surface offers it because the session exists; listing it
            // here too would offer the same place twice.
            Expect.equal (folded [ started SandboxRef.defaultRef ]) [] "had, not started"

        testCase "a session that started nothing offers no rows" <| fun () ->
            Expect.equal (ConversationProjection.startedSandboxes ConversationProjection.empty) [] "nothing to offer"
    ]

/// What a process was in the middle of when it died, and how the next one ends it.
let private abandonedTests =
    let at (offset: int64) (event: SessionEvent) : EventEnvelope<SessionEvent> =
        { EventId = EventId.fresh ()
          SessionId = SessionId.create "session-1" |> expect
          Offset = EventOffset.create offset |> expect
          Actor = ActorRef.Agent
          Timestamp = DateTimeOffset (2026, 9, 24, 0, 0, 0, TimeSpan.Zero)
          Event = event }
    let act = MessageId.create "act" |> expect
    let hello = RepoRef.create "octo/hello" |> expect
    let dev = SandboxRef.inScope hello (SandboxName.create "dev" |> expect)
    let starting =
        SessionEvent.WorkSandboxStarting
            { MessageId = act
              Sandbox = dev
              Backend = "docker"
              Description = None
              Commit = None
              Actor = ActorRef.Agent
              OnBehalfOf = None
              CausedBy = None }
    let cloning = SessionEvent.RepoAdded { MessageId = act; Repo = hello; Actor = ActorRef.Agent }
    let compacting =
        SessionEvent.ConversationCompactionStarted
            { MessageId = act; Through = EventOffset.create 1L |> expect; CausedBy = None }
    let waiting =
        SessionEvent.RepoAwaitsPerson
            { MessageId = act
              Repo = hello
              Sandbox = Some dev
              Person = Principal.Peer (PeerId.create "ada" |> expect)
              Actor = ActorRef.Configured hello
              CausedBy = None }
    let left (events: SessionEvent list) : ConversationProjection =
        ConversationProjection.applyEvents
            None
            (events |> List.mapi (fun i event -> at (int64 i + 1L) event))
            ConversationProjection.empty
        |> fst
    /// Each item's status after the next process has ended what this one left.
    let afterTheNextBoot (events: SessionEvent list) : ConversationItemStatus list =
        left (events @ (ConversationProjection.abandoned (left events) |> List.map snd))
        |> fun proj -> proj.Items |> List.map (fun item -> item.Status)

    testList "What a process left running" [
        testCase "a sandbox that was coming up has failed to start" <| fun () ->
            Expect.equal (afterTheNextBoot [ starting ]) [ ConversationItemStatus.Failed ] "its start died with the process"

        testCase "a repo that was being cloned has failed to clone" <| fun () ->
            Expect.equal (afterTheNextBoot [ cloning ]) [ ConversationItemStatus.Failed ] "its clone died with the process"

        testCase "an account that was being written has failed" <| fun () ->
            Expect.equal (afterTheNextBoot [ compacting ]) [ ConversationItemStatus.Failed ] "its request died with the process"

        testCase "a repo that waits for a person still waits" <| fun () ->
            Expect.equal (afterTheNextBoot [ waiting ]) [ ConversationItemStatus.Running ] "the next process waits for them too"

        testCase "a clone that ended is not ended again" <| fun () ->
            let ended = SessionEvent.RepoCloneFailed { MessageId = act; Repo = hello; Reason = "no such repo"; Actor = ActorRef.Agent }
            Expect.isEmpty (ConversationProjection.abandoned (left [ cloning; ended ])) "it has its outcome"
    ]

let tests =
    testList "Domain" [
        abandonedTests
        identityTests
        launchTests
        shellWordsTests
        configTests
        skillFileTests
        skillHeadTests
        repoSkillTests
        sandboxRequestTests
        modelTests
        authorityTests
        foldCauseTests
        attributionTests
        seatTests
        envelopeSerializationTests
        conversationProjectionTests
        repoTests
        chapterTests
        namingTests
        sessionLifecycleTests
        watchChangedTests
        prWatchTests
        deliveryFilterTests
        deliveryDocumentTests
        shellProfileTests
        fileChangedTests
        contentTests
        viewRefTests
        artifactTests
        startedSandboxTests
        frameSerializationTests
    ]
