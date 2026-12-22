module Yession.Tests.InMemory

// Cheap-tier end-to-end coverage that drives the REAL Session host over an
// in-memory channel pair (`host.Connect` + `Client.connect`) instead of a WebRTC data channel.
// Same production code path — the peer handshake, the doc State relay, the queue drain, the
// cursor-presence relay, and the title→Manager report — but with no WebRTC, no HTTP, and no
// native addon, so it runs on every PR. Event-driven throughout via model waiters; the one
// host-side signal (the Manager report) is awaited through a one-shot continuation.
//
// These close the coverage gap left by the collaborative-title feature: the presence relay
// and the title report were previously reachable only through the verify tier.

open Fable.Pyxpecto
open Ylmish
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Link
open Yession.Domain.Terminals
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.App
open Yession.Host
open Yession.Session
open Yession.Tests.Support
open Yession.Peer

/// What the per-turn binding hands `Execute` in production (Plan 20): the agent acting, on
/// the turn human's authority. These cases drive the capability directly, so they stand in
/// for that binding — and there is no agent-shaped act without somebody named on it.
let private agentActing =
    Authority.agentFor (Principal.Peer (PeerId.create "turn-human" |> expect))

let private sid () = SessionId.create "in-memory-session" |> expect

/// Every lifecycle fact the log holds, in order: what the session has said about its own life
/// and nothing else. A list, because the invariant worth pinning is exhaustive — exactly one of
/// these is written per boot — and asserting the ABSENCE of one is satisfied by a boot that
/// wrote nothing at all, which is the bug it was supposed to catch.
let private lifecycleIn (events: EventEnvelope<SessionEvent> list) =
    events
    |> List.choose (fun e ->
        match e.Event with
        | SessionStarted _ -> Some "started"
        | SessionResumed _ -> Some "resumed"
        | _ -> None)

/// The item saying exactly this. Named rather than positioned, so what a case operates on is
/// what its own `WaitFor` just waited for — a session's own notes are items too, so the
/// timeline's head is no longer the first message anybody sent.
let private itemSaying (text: string) (model: ClientModel) =
    model.Conversation.Items
    |> List.tryFind (fun i -> Chat.ConversationItem.said i = text)
    |> Option.defaultWith (fun () -> failwithf "nothing on the timeline says %s" text)


/// A Host whose one sandbox runs every command as a server: it prints `lines`, then exits
/// with `exits` — or, with `None`, runs until the returned `finish` is called.
let private serving (lines: string list) (exits: int option) =
    async {
        let mutable finished : (unit -> unit) option = None
        let finish () = finished |> Option.iter (fun f -> f ())
        let environment : SessionEnvironment.SessionEnvironment =
            { Ensure = fun _ _ -> async { return EnvironmentAvailable }
              Spawn =
                fun _ onChunk ->
                    async {
                        for line in lines do onChunk (Stdout, line)
                        return
                            Ok
                                { WriteStdin = ignore
                                  CloseStdin = ignore
                                  Kill = finish
                                  Exited =
                                    async {
                                        match exits with
                                        | Some code -> return SandboxExited code
                                        | None ->
                                            do! Async.FromContinuations (fun (cont, _, _) -> finished <- Some cont)
                                            return SandboxExited 0
                                    } }
                    }
              SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
              SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
              Stop = fun () -> async { return () }
              CurrentRef = fun () -> Some "scripted"
              Shell = fun () -> None
              Realisation = fun () -> []
              WriteScope = fun () -> None }
        let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
        return host, finish
    }

let tests =
    testList "In-memory transport (cheap E2E through the real Host)" [
        testCaseAsync "two clients converge on the title through the Host's State relay" <|
            async {
                let! host = Host.start (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"
                // Ada names the session; the edit rides a State frame through the Host to Bob.
                a.Runner.Dispatch (user (EditTitleMsg (Text.insert 0 "launch plan" (a.Runner.Model ()).Synced.Title)))
                do! b.Runner.WaitFor (fun m -> Text.toString m.Synced.Title = "launch plan")
                Expect.equal (Text.toString (b.Runner.Model ()).Synced.Title) "launch plan" "B sees A's title via the Host relay"
                do! host.Stop ()
            }

        // The Host is what puts the scheduler's boot repair in front of the first drain, and
        // only a Host booted over the log a dead process left can say it does. The rule
        // itself is the scheduler's (`Scheduler.Boot`, pinned in `Agent.fs`).
        testCaseAsync "a Host booted over a turn the previous process died under closes it, and a client sees it end" <|
            async {
                let log = InMemoryEventLog.create (sid ()) (fun () -> System.DateTimeOffset.UtcNow)
                let turnId = AgentTurnId.create "turn-orphaned" |> expect
                let asked = MessageId.create "msg-asked" |> expect
                let! _ =
                    log.Append
                        ActorRef.Session
                        (AgentTurnStarted { AgentTurnId = turnId; Cause = TurnCause.TriggeredBy asked })
                let! host = Host.startWithEnvironment None None (Some log) (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                // What a client folds is the promise: no caret, no interrupt, over a turn
                // nothing is running.
                // Caught up past the failure the boot appended — the second event — rather
                // than merely not yet at the start that opened the turn.
                do! a.Runner.WaitFor (fun (m: ClientModel) -> m.EventConsumer.LastProcessedOffset |> Option.exists (fun o -> EventOffset.value o >= 1L))
                Expect.isNone (a.Runner.Model ()).Agent.ActiveTurn "the turn the log left open is over for every client"
                do! host.Stop ()
            }

        // The same catch-up for a COMMAND: the log says a background block was running in a
        // terminal the dead process held. What must survive the restart is the DEBT — the
        // agent walked away from that command and is owed word that it never finished. (A
        // client already stops showing it as running when its terminal closes; that guard
        // is the projection's, and says nothing to the agent.)
        testCaseAsync "a Host booted over a command the previous process died under owes the agent its end" <|
            async {
                let log = InMemoryEventLog.create (sid ()) (fun () -> System.DateTimeOffset.UtcNow)
                let terminal = TerminalId.create "term-cut" |> expect
                let ada = PeerId.create "ada-before" |> expect
                let! _ =
                    log.Append
                        (PeerRef ada)
                        (SessionEvent.TerminalOpened
                            { TerminalId = terminal
                              OpenedBy = PeerRef ada
                              Title = TerminalTitle.fromProse "build"
                              Sandbox = Some SandboxRef.defaultRef
                              Renewable = false })
                let! _ =
                    log.Append
                        (PeerRef ada)
                        (SessionEvent.TerminalBlockStarted
                            { TerminalId = terminal
                              BlockId = BlockId.create "b-cut" |> expect
                              QueueId = None
                              // The agent's, on Ada's turn: a command it set running and walked away from.
                              Authority = Authority.agentFor (Principal.Peer ada)
                              Command = "make"
                              FromSeq = 0
                              Description = None
                              Background = true
                              ToolUseId = None })
                let! host = Host.startWithEnvironment None None (Some log) (sid ()) 0
                let! page = log.Read None System.Int32.MaxValue
                let events = page.Events |> List.map (fun e -> e.Event)
                Expect.equal
                    (AgentWake.pendingReason events |> Option.map fst)
                    (Some CommandFinished)
                    "the agent is owed the command it was waiting on"
                do! host.Stop ()
            }

        // The session's own account of having been away: written first at boot, and dated from
        // the last thing the previous process wrote rather than from anything this one did.
        testCaseAsync "a Host booted over a previous process's log records that it resumed, and since when" <|
            async {
                let log = InMemoryEventLog.create (sid ()) (fun () -> System.DateTimeOffset.UtcNow)
                let! _ =
                    log.Append
                        ActorRef.System
                        (McpServerAvailable { MessageId = MessageId.create "mcp-1" |> expect; Name = McpServerName.create "serial" |> expect })
                let! before = log.Read None System.Int32.MaxValue
                let lastHeard = (List.last before.Events).Timestamp
                let! host = Host.startWithEnvironment None None (Some log) (sid ()) 0
                let! after = log.Read None System.Int32.MaxValue
                match after.Events |> List.skip (List.length before.Events) |> List.map (fun e -> e.Event) with
                | SessionResumed resumed :: _ -> Expect.equal resumed.LastHeardAt lastHeard "the gap runs from the last thing the previous process wrote"
                | other -> failwithf "expected the resume first, got %A" other
                do! host.Stop ()
            }

        // What the boot's own work names as its cause is the item the boot recorded — the
        // link from a sandbox the boot brought up back to the rule that says it began.
        testCaseAsync "a Host's boot is the item its boot recorded" <|
            async {
                let log = InMemoryEventLog.create (sid ()) (fun () -> System.DateTimeOffset.UtcNow)
                let! host = Host.startWithEnvironment None None (Some log) (sid ()) 0
                let! after = log.Read None System.Int32.MaxValue
                match after.Events |> List.map (fun e -> e.Event) with
                | SessionStarted started :: _ -> Expect.equal host.Boot started.MessageId "the start it recorded"
                | other -> failwithf "expected the start first, got %A" other
                do! host.Stop ()
            }

        // The other half of the decision above. A session beginning has nothing to have been
        // away from, so a resumption here would be a gap measured from nothing.
        testCaseAsync "a Host booted over an empty log starts the session, and resumes nothing" <|
            async {
                let log = InMemoryEventLog.create (sid ()) (fun () -> System.DateTimeOffset.UtcNow)
                let! host = Host.startWithEnvironment None None (Some log) (sid ()) 0
                let! after = log.Read None System.Int32.MaxValue
                Expect.equal (lifecycleIn after.Events) [ "started" ] "one lifecycle fact, and it is the start"
                do! host.Stop ()
            }

        // The session began ONCE. A second process says it came back — never that it started
        // again, which would put two beginnings in one life.
        testCaseAsync "a second Host over the same log resumes, and does not start the session again" <|
            async {
                let log = InMemoryEventLog.create (sid ()) (fun () -> System.DateTimeOffset.UtcNow)
                let! first = Host.startWithEnvironment None None (Some log) (sid ()) 0
                do! first.Stop ()
                let! second = Host.startWithEnvironment None None (Some log) (sid ()) 0
                let! after = log.Read None System.Int32.MaxValue
                Expect.equal (lifecycleIn after.Events) [ "started"; "resumed" ] "began once, came back once"
                do! second.Stop ()
            }

        testCaseAsync "a sent rich draft drains through the Host into both timelines as its markdown body" <|
            async {
                let! host = Host.start (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"
                let ada = a.Hello.PeerId
                // Ada composes a rich body and sends; the idle Host drains it to exactly one
                // MessageSent, snapshotted as MARKDOWN — visible in BOTH timelines (the sender's
                // too), queue cleared. Pins the send atomicity through the real drain: a split
                // send would either snapshot an empty body OR let the drain's removal Set clobber
                // the sender's freshly-consumed conversation (the top-level-root regression the
                // WebRTC E2E only caught in the verify tier).
                do! compose a ada "# ship it"
                a.Connection.SendDraft ada
                let settled (m: ClientModel) =
                    Map.isEmpty m.Synced.Queue
                    && Support.saidOn m = [ "# ship it" ]
                do! a.Runner.WaitFor settled
                do! b.Runner.WaitFor settled
                do! host.Stop ()
            }

        // Naming a chapter nobody named, through the whole path: a person divides the
        // session, the Session notices the doc write, asks whatever can write a few
        // words, and the answer comes back as the name every peer reads.
        //
        // Here rather than around the namer alone because what would break silently is the
        // WIRING — nothing announces a chapter but a doc update, and a namer nobody armed
        // leaves a session that works exactly as it did, with the guess standing.
        testCaseAsync "a chapter nobody has named takes the words written for it" <|
            async {
                let summarize : Summarize = fun _ -> async { return Ok "Where it was settled" }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                do! compose a ada "ship it"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "ship it"))
                let item = itemSaying "ship it" (a.Runner.Model ())
                // Ada divides the session here. The chapter is made wearing the guess, which
                // is what the process finds and what it is allowed to replace.
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Where it was settled")
                do! host.Stop ()
            }

        // The namer looks on every doc update, and almost every doc update is somebody
        // typing. A pass that read the whole log to discover it had nothing to do would cost
        // a session's events per keystroke, so what it reads first is the two things the
        // rule is about — the chapters, and how far the log has got.
        testCaseAsync "a doc update that changed nothing the rule reads asks nothing" <|
            async {
                let asked = ResizeArray<SummaryAsk> ()
                let summarize : Summarize =
                    fun ask ->
                        async {
                            asked.Add ask
                            return Ok "Where it was settled"
                        }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                // Titled by hand, so what is counted below is only ever asks about CHAPTERS:
                // a title the session did not write is never owed.
                a.Runner.Dispatch (user (EditTitleMsg (Text.insert 0 "Titled by hand" (a.Runner.Model ()).Synced.Title)))
                do! a.Runner.WaitFor (fun m -> Text.toString m.Synced.Title = "Titled by hand")
                do! compose a ada "ship it"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "ship it"))
                let item = itemSaying "ship it" (a.Runner.Model ())
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Where it was settled")
                // More doc updates, of the kind a session makes constantly: somebody typing.
                do! compose a ada "and then this"
                do! a.Runner.WaitFor (fun m -> Map.containsKey ada m.Synced.Drafts)
                Expect.equal asked.Count 1 "a draft is not a chapter, and it is not something said"
                do! host.Stop ()
            }

        // The case the whole re-reading rule is for: a session that opens with "run tests"
        // and puts the actual work in the message after it. The first name is made from a
        // line that said nothing; the second is made from the work.
        testCaseAsync "a chapter whose material doubles is named again from the whole of it" <|
            async {
                let asked = ResizeArray<SummaryAsk> ()
                let summarize : Summarize =
                    fun ask ->
                        async {
                            asked.Add ask
                            return Ok (sprintf "Name from %d" (List.length ask.Lines))
                        }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                do! compose a ada "run tests"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "run tests"))
                let item = itemSaying "run tests" (a.Runner.Model ())
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Name from 1")
                // ...and then the substance, inside the same chapter.
                do! compose a ada "the auth middleware drops the refresh token"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Name from 2")
                do! host.Stop ()
            }

        // Keeping the name is a real answer, and the commonest right one. A re-reading that
        // decides the name still fits must leave the session exactly as it was — and must
        // still count as having asked, or the next doc update asks the same question again.
        testCaseAsync "a re-reading that keeps the name changes nothing, and is not asked twice" <|
            async {
                let asked = ResizeArray<SummaryAsk> ()
                let summarize : Summarize =
                    fun ask ->
                        async {
                            asked.Add ask
                            return Ok "Where it was settled"
                        }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                // Titled by hand, so what is counted below is only ever asks about CHAPTERS:
                // a title the session did not write is never owed.
                a.Runner.Dispatch (user (EditTitleMsg (Text.insert 0 "Titled by hand" (a.Runner.Model ()).Synced.Title)))
                do! a.Runner.WaitFor (fun m -> Text.toString m.Synced.Title = "Titled by hand")
                do! compose a ada "run tests"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "run tests"))
                let item = itemSaying "run tests" (a.Runner.Model ())
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Where it was settled")
                // Twice the material, so it is re-read — and answered with the same words.
                do! compose a ada "the auth middleware drops the refresh token"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> List.length (Support.timelineOf m) = 2)
                do! a.Runner.WaitFor (fun _ -> asked.Count = 2)
                Expect.equal (Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy (a.Runner.Model ()).Synced.Chapters item) "Where it was settled" "unchanged, as the answer said"
                // A draft keystroke afterwards: the material has not doubled again, and the
                // pass that kept the name recorded that it had considered this much.
                do! compose a ada "typing"
                do! a.Runner.WaitFor (fun m -> Map.containsKey ada m.Synced.Drafts)
                Expect.equal asked.Count 2 "considered twice, not once per update afterwards"
                do! host.Stop ()
            }

        // The promise the feature rests on, through the whole path and across a re-reading:
        // a name somebody typed is never written over, however much is said afterwards.
        testCaseAsync "a name somebody typed is not written over when the material grows" <|
            async {
                let asked = ResizeArray<SummaryAsk> ()
                let summarize : Summarize =
                    fun ask ->
                        async {
                            asked.Add ask
                            return Ok "Where it was settled"
                        }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                // Titled by hand, so what is counted below is only ever asks about CHAPTERS:
                // a title the session did not write is never owed.
                a.Runner.Dispatch (user (EditTitleMsg (Text.insert 0 "Titled by hand" (a.Runner.Model ()).Synced.Title)))
                do! a.Runner.WaitFor (fun m -> Text.toString m.Synced.Title = "Titled by hand")
                do! compose a ada "run tests"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "run tests"))
                let item = itemSaying "run tests" (a.Runner.Model ())
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Where it was settled")
                // Ada does not like it, and says so.
                let named = (a.Runner.Model ()).Synced.Chapters |> Map.find item.MessageId
                a.Runner.Dispatch (user (EditChapterNameMsg (item.MessageId, Text.edit "Mine" named.Name)))
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Mine")
                // ...and then says twice as much, which would otherwise be worth re-reading.
                do! compose a ada "the auth middleware drops the refresh token"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> List.length (Support.timelineOf m) = 2)
                Expect.equal (Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy (a.Runner.Model ()).Synced.Chapters item) "Mine" "theirs, and nothing wrote over it"
                Expect.equal asked.Count 1 "and it was not even asked again"
                do! host.Stop ()
            }

        // The point of the whole redesign, through the real Host: a name does not appear, it
        // is TYPED — and while it is being typed the session wears a caret in that field,
        // which is how anybody watching knows who is writing there.
        testCaseAsync "a name is typed, and the session wears a caret while it types" <|
            async {
                let summarize : Summarize = fun _ -> async { return Ok "Where it was settled" }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                do! compose a ada "ship it"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "ship it"))
                let item = itemSaying "ship it" (a.Runner.Model ())
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                // A caret of the session's own, in the field it is writing — seen BEFORE the
                // words are all there, which is the promise.
                do! a.Runner.WaitFor (fun m ->
                        match Map.tryFind ActorRef.Agent m.Presence with
                        | Some p -> p.Field = Some (ChapterName item.MessageId)
                        | None -> false)
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy m.Synced.Chapters item = "Where it was settled")
                // ...and it is gone when the typing is. A caret left by a writer that has
                // stopped says somebody is still there.
                do! a.Runner.WaitFor (fun m -> not (Map.containsKey ActorRef.Agent m.Presence))
                do! host.Stop ()
            }

        // The courtesy half of the rule. Somebody with their caret in these words was here
        // first, and whatever they are doing there is about them.
        testCaseAsync "a field somebody's caret is already in is not typed into" <|
            async {
                let asked = ResizeArray<SummaryAsk> ()
                let summarize : Summarize =
                    fun ask -> async { asked.Add ask; return Ok "Where it was settled" }
                // A clock the case turns, so typing cannot progress unless this test says so
                // — which is what makes "nothing was typed" an assertion rather than a race
                // against a real forty-five milliseconds.
                let vc = virtualClock (System.DateTimeOffset (2026, 6, 14, 0, 0, 0, System.TimeSpan.Zero))
                let! host =
                    Host.startFull vc.Clock (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"
                let ada = a.Hello.PeerId
                do! compose a ada "ship it"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "ship it"))
                let item = itemSaying "ship it" (a.Runner.Model ())
                // Bob's caret goes into the chapter's name BEFORE the chapter is opened, so
                // the pass that the opening wakes finds him already there. Ordered this way
                // deliberately: opening is what makes the chapter owed a name, and a caret
                // arriving after that would be a different rule (stopping) than this one
                // (not starting).
                reportCaret b (Some { Field = ChapterName item.MessageId; Pos = { Anchor = "AQI="; Head = "AQI=" } })
                do! a.Runner.WaitFor (fun m -> Map.containsKey (PeerRef b.Hello.PeerId) m.Presence)
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                // It IS owed, and it IS asked — so the only thing left that can stop the
                // words landing is whose field it is.
                do! a.Runner.WaitFor (fun _ -> asked.Count >= 1)
                // Far more time than typing the whole name would take. Nothing of it lands,
                // because none of it was ever started.
                for _ in 1 .. 40 do vc.Advance (System.TimeSpan.FromMilliseconds 100.0)
                Expect.equal (Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy (a.Runner.Model ()).Synced.Chapters item) "ship it" "his field, so the guess stands"
                Expect.isFalse (Map.containsKey ActorRef.Agent (a.Runner.Model ()).Presence) "and it never put a caret there"
                do! host.Stop ()
            }

        // A session can end in the middle of a name. Typing takes time, and a pass in flight
        // is parked on the clock with a caret out on every connection — while the host's
        // shutdown waits for exactly those connections to report themselves closed. A writer
        // that went on writing into them is a shutdown that does not finish. It arrived as a
        // "libdatachannel cleanup deadlock" in the release gate and was recorded as one; that
        // reading was wrong (the library's cleanup closes its own connections and never waited
        // on ours), but a shutdown that cannot finish is a real fault and this case is its
        // guard — the red to read here is `host.Stop ()` never returning.
        testCaseAsync "stopping the session stops the typing, and keeps what it had written" <|
            async {
                let summarize : Summarize =
                    fun _ -> async { return Ok "A name long enough to still be arriving" }
                let vc = virtualClock (System.DateTimeOffset (2026, 6, 14, 0, 0, 0, System.TimeSpan.Zero))
                let! host =
                    Host.startFull vc.Clock (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                do! compose a ada "ship it"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "ship it"))
                let item = itemSaying "ship it" (a.Runner.Model ())
                let subject = Chat.NamingSubject.Chapter item.MessageId
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                // Part of the way through: the typing is parked on the clock mid-name.
                do! vc.Armed ()
                vc.Advance (System.TimeSpan.FromMilliseconds 200.0)
                let partway = SyncedStateSync.nameOf host.Doc subject
                Expect.isTrue (partway.Length > 0) "some of it has arrived"
                Expect.isTrue (partway.Length < "A name long enough to still be arriving".Length) "and not all of it"
                do! host.Stop ()
                // However much time passes now, nothing more is written — and what had
                // arrived is still there, because a session ending is not a write undone.
                for _ in 1 .. 40 do vc.Advance (System.TimeSpan.FromMilliseconds 100.0)
                Expect.equal (SyncedStateSync.nameOf host.Doc subject) partway "stopped where it was, and kept it"
            }

        // The session names ITSELF, not only its parts — and the name reaches the Manager
        // through the hook that already carries a typed title, so a session list shows what
        // a session is for without anybody having titled it.
        testCaseAsync "a session nobody titled names itself, and the Manager hears it" <|
            async {
                let summarize : Summarize = fun _ -> async { return Ok "The refresh-token bug" }
                let reported = ResizeArray<string> ()
                let report (name: string) = async { reported.Add name }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None (Some report) None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                do! compose a ada "the auth middleware drops the refresh token"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> Text.toString m.Synced.Title = "The refresh-token bug")
                do! a.Runner.WaitFor (fun _ -> reported |> Seq.contains "The refresh-token bug")
                do! host.Stop ()
            }

        // The promise, for the session's own name: a title somebody typed is theirs.
        testCaseAsync "a session somebody titled is not retitled" <|
            async {
                let asked = ResizeArray<SummaryAsk> ()
                let summarize : Summarize =
                    fun ask -> async { asked.Add ask; return Ok "The refresh-token bug" }
                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> Some summarize) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                // Titled before anything is said, which is when a person usually does it.
                a.Runner.Dispatch (user (EditTitleMsg (Text.insert 0 "Friday deploy" (a.Runner.Model ()).Synced.Title)))
                do! a.Runner.WaitFor (fun m -> Text.toString m.Synced.Title = "Friday deploy")
                do! compose a ada "the auth middleware drops the refresh token"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i).StartsWith "the auth"))
                Expect.equal (Text.toString (a.Runner.Model ()).Synced.Title) "Friday deploy" "theirs, and nothing wrote over it"
                Expect.isFalse (asked |> Seq.exists (fun ask -> ask.Task.Contains "working session is currently called")) "and it was never even asked about"
                do! host.Stop ()
            }

        // The deployment that cannot reach a model — no credential connected, nothing
        // ambient. It is not a broken session: the guess is what a chapter has always worn,
        // and it goes on wearing it.
        testCaseAsync "a session with nothing to write the words keeps the guess" <|
            async {
                let! host = Host.start (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let ada = a.Hello.PeerId
                do! compose a ada "ship it"
                a.Connection.SendDraft ada
                do! a.Runner.WaitFor (fun m -> m.Conversation.Items |> List.exists (fun i -> (Yession.Domain.Chat.ConversationItem.said i) = "ship it"))
                let item = itemSaying "ship it" (a.Runner.Model ())
                a.Runner.Dispatch (user (ToggleChapterMsg item.MessageId))
                do! a.Runner.WaitFor (fun m -> Chat.Chapters.opens Chat.AutoChapters.policy m.Synced.Chapters m.Conversation.Items item)
                Expect.equal (Chat.Chapters.name CollabText.ylmish Chat.AutoChapters.policy (a.Runner.Model ()).Synced.Chapters item) "ship it" "the guess, as before"
                do! host.Stop ()
            }

        testCaseAsync "two peers co-edit one draft and either can send it — once" <|
            async {
                let! host = Host.start (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"
                let ada = a.Hello.PeerId
                // Ada starts a message; Bob's composer opens on it rather than on a rival blank.
                do! compose a ada "we should ask it to"
                do! b.Runner.WaitFor (fun m -> Map.containsKey ada m.Synced.Drafts)
                Expect.equal
                    (ClientModel.composerTarget (b.Runner.Model ())) ada
                    "the draft already in flight IS Bob's composer"

                // Bob edits ADA's draft — the co-edit the read-only mirror used to forbid — and
                // the words converge on both replicas.
                do! compose b ada "we should ask it to re-run the migration"
                do! a.Runner.WaitFor (fun _ -> draftBody a ada = Some "we should ask it to re-run the migration")

                // Bob sends Ada's draft. One message, attributed to Ada, and the slot clears
                // everywhere: the send key came from the draft, not from Bob.
                b.Connection.SendDraft ada
                let settled (m: ClientModel) =
                    Map.isEmpty m.Synced.Queue
                    && not (Map.containsKey ada m.Synced.Drafts)
                    && Support.saidOn m = [ "we should ask it to re-run the migration" ]
                do! a.Runner.WaitFor settled
                do! b.Runner.WaitFor settled
                let! page = host.Log.Read None System.Int32.MaxValue
                let sent =
                    page.Events
                    |> List.choose (fun e -> match e.Event with MessageSent m -> Some m | _ -> None)
                match sent with
                | [ message ] ->
                    Expect.equal message.Author (Principal.Peer ada) "attributed to the peer whose draft it was"
                    Expect.equal message.Body "we should ask it to re-run the migration" "the co-written body"
                | other -> failwithf "expected exactly one MessageSent, got %A" other
                do! host.Stop ()
            }

        testCaseAsync "a draft box appears only for a peer that has typed, and goes when its composer empties" <|
            async {
                let! host = Host.start (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"
                let ada = a.Hello.PeerId
                // Ada types: her slot publishes and reaches Bob through the Host relay. Bob's
                // composer renders one box per slot, so his slot map IS what he shows.
                do! compose a ada "thinking out loud"
                do! b.Runner.WaitFor (fun m -> Map.containsKey ada m.Synced.Drafts)
                // Bob has been connected the whole time and never typed. Before publication
                // followed the body, merely mounting a composer published a slot — so every peer
                // that had ever opened the session showed an empty draft box on everyone's
                // composer, forever.
                Expect.equal
                    ((b.Runner.Model ()).Synced.Drafts |> Map.toList |> List.map fst)
                    [ ada ]
                    "the idle peer contributes no draft box"
                Expect.equal
                    ((a.Runner.Model ()).Synced.Drafts |> Map.toList |> List.map fst)
                    [ ada ]
                    "and none for itself on its own replica"
                // Ada empties her composer: the box goes away on Bob too.
                do! clearComposer a ada
                do! b.Runner.WaitFor (fun m -> not (Map.containsKey ada m.Synced.Drafts))
                do! host.Stop ()
            }

        testCaseAsync "a peer's cursor presence relays to others in any field and clears on disconnect" <|
            async {
                let! host = Host.start (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"
                // Ada's caret is in the title; the Host relays the presence frame to Bob.
                let titleFocus : Focus = { Field = Title; Pos = { Anchor = "AQI="; Head = "AwQ=" } }
                reportCaret a (Some titleFocus)
                do! b.Runner.WaitFor (fun m -> Map.containsKey (PeerRef a.Hello.PeerId) m.Presence)
                Expect.equal
                    (b.Carets.Remote (PeerRef a.Hello.PeerId))
                    (Some titleFocus)
                    "B sees A's title caret with the reported anchor/head"
                // Ada moves into her own draft body: the field changes, and it still relays.
                let bodyFocus : Focus = { Field = DraftBody a.Hello.PeerId; Pos = { Anchor = "BQY="; Head = "BQY=" } }
                reportCaret a (Some bodyFocus)
                do! b.Runner.WaitFor (fun m ->
                        Map.tryFind (PeerRef a.Hello.PeerId) m.Presence |> Option.bind (fun c -> c.Field) = Some bodyFocus.Field)
                Expect.equal
                    (Map.tryFind (PeerRef a.Hello.PeerId) (b.Runner.Model ()).Presence |> Option.bind (fun c -> c.Field))
                    (Some (DraftBody a.Hello.PeerId))
                    "B sees A's caret move into the draft-body field"
                // Ada leaves; the Host clears her cursor on the remaining peer.
                do! a.Channel.Close ()
                do! b.Runner.WaitFor (fun m -> not (Map.containsKey (PeerRef a.Hello.PeerId) m.Presence))
                Expect.isFalse (Map.containsKey (PeerRef a.Hello.PeerId) (b.Runner.Model ()).Presence) "A's caret vanishes when she disconnects"
                do! host.Stop ()
            }

        // A caret moving within its field is no message to its own model (`Carets`), so it
        // reaches the wire by the other road; this is that road, end to end.
        testCaseAsync "a peer's caret moving within its field relays to others" <|
            async {
                let! host = Host.start (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"
                let caretAt (anchor: string) : Focus = { Field = Title; Pos = { Anchor = anchor; Head = anchor } }
                // Where B keeps carets, which a move within a field reaches with no message.
                let seen () = b.Carets.Remote (PeerRef a.Hello.PeerId)
                reportCaret a (Some (caretAt "AQI="))
                do! waitUntil "A's caret at its first place" (fun () -> seen () = Some (caretAt "AQI="))
                reportCaret a (Some (caretAt "AwQ="))
                do! waitUntil "A's caret where it moved to" (fun () -> seen () = Some (caretAt "AwQ="))
                Expect.equal (seen ()) (Some (caretAt "AwQ=")) "B sees where in the title A's caret moved to"
                do! host.Stop ()
            }

        // The door into a NAMED sandbox (Plan 15, stage 2), end to end through the real
        // Host. Starting a sandbox is only worth anything if something can run in it, and
        // `execute_command` is the one door — so this is the test that makes named
        // sandboxes a feature rather than a listing: a command targeted at `test` runs in
        // the `test` sandbox's environment and NOT in `default`.
        testCaseAsync "a command targeted at a named sandbox runs in that sandbox, not the default one" <|
            async {
                let spawnedIn = ResizeArray<string> ()
                let environmentNamed (name: string) : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun _ onChunk ->
                            async {
                                spawnedIn.Add name
                                onChunk (Stdout, "ran in " + name + "\n")
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = async { return SandboxExited 0 } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some name
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let makeSandboxes log =
                    async {
                        return!
                            WorkSandboxes.create
                                { Backend = fun _ -> "scripted"
                                  Describe = fun _ -> None
                                  CommitOf = fun _ -> None
                                  Checkout = fun _ -> None
                                  Credentials = []
                                  Selection = fun _ -> Ok SelectionGrant.none
                                  Proxy = WorkSandboxes.ProxyProvider.none
                                  Identity = WorkSandboxes.IdentityProvider.none
                                  // The session's own sandboxes are the ones declared.
                                  Standing = [ SandboxName.create "test" |> expect, SandboxRequest.defaults ]
                                  Create = fun name _ _ -> Ok (environmentNamed (SandboxRef.render name))
                                  Log = log
                                  Clock = fun () -> System.DateTimeOffset (2026, 1, 1, 0, 0, 0, System.TimeSpan.Zero)
                                  Session = SessionId.create "sess-in-memory" |> expect }
                    }
                let! host = Host.startWithEnvironment None (Some makeSandboxes) None (sid ()) 0

                let caller = ActorRef.Agent
                let test = SandboxRef.parse "test" |> expect
                let! started = host.Sandboxes.Ensure (Authority.agentFor (Principal.Peer (PeerId.create "ada" |> expect))) None None test SandboxRequest.defaults
                Expect.isTrue (Result.isOk started) "the sandbox starts"

                match! host.TerminalCommands.Execute { CommandRequest.ofCommand "echo hi" with Target = Some (InSandbox test) } agentActing with
                | Error e -> failwithf "the command did not run: %s" e
                | Ok outcome ->
                    Expect.equal outcome.Status (TerminalCommandRan (CommandSucceeded 0)) "it ran"
                    Expect.isTrue (outcome.Output.Contains "ran in test") "and it ran in the named sandbox"
                Expect.equal (List.ofSeq spawnedIn) [ "test" ] "nothing was spawned in default"

                // And the terminal it opened records which sandbox it belongs to, so a
                // replayed log brings it back up in the same one rather than in default.
                let! page = host.Log.Read None 200
                match page.Events |> List.choose (fun e -> match e.Event with SessionEvent.TerminalOpened t -> Some t | _ -> None) with
                | [ opened ] -> Expect.equal opened.Sandbox (Some test) "the terminal is recorded as belonging to the named sandbox"
                | other -> failwithf "expected exactly one terminal to have opened, got %A" other
                do! host.Stop ()
            }

        // Terminals (Plan 13), end to end through the real Host: the command a peer types
        // in the composer, the `OpenTerminal` command frame, the drain, the block events,
        // and the transcript records broadcast back as `Terminal` frames. The sandbox is
        // scripted (a `SessionEnvironment` record), so this stays in the cheap tier while
        // exercising every seam between the browser client and the Session.
        testCaseAsync "a peer opens a terminal, runs a command, and both peers see the block and its output" <|
            async {
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun _ onChunk ->
                            async {
                                onChunk (Stdout, "hello from the sandbox\n")
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = async { return SandboxExited 0 } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! b = connectInMemoryClient host "bob" "Bob"

                // Opening is a COMMAND — the terminal's id is the Process's to mint — and it
                // arrives at every peer as an event, which is why B learns about it too.
                a.Connection.Ask (OpenTerminal ("build", SandboxRef.defaultRef)) |> ignore
                let hasOpenTerminal (m: ClientModel) = not (List.isEmpty (Projection.openTerminals m.Terminals))
                do! a.Runner.WaitFor hasOpenTerminal
                do! b.Runner.WaitFor hasOpenTerminal
                let terminal =
                    (Projection.openTerminals (a.Runner.Model ()).Terminals |> List.head).TerminalId

                // The publication rule, wired per open terminal exactly as the browser wires
                // it: Ada's slot appears when her command line has content and goes when it
                // empties. Without it a composer would never publish, and nobody could send.
                TerminalDraftSlot.follow a.Doc a.Texts terminal a.Hello.PeerId (user >> a.Runner.Dispatch) |> ignore

                // Ada types a command. The composer is a `Y.Text` root, exactly as the
                // browser's input writes it, and the slot publishes off its content.
                TerminalText.setTo a.Texts (BodyKey.terminalDraft terminal a.Hello.PeerId) "echo hello"
                do! b.Runner.WaitFor (fun m -> not (List.isEmpty (ClientModel.terminalDrafts terminal m)))
                Expect.equal
                    (TerminalText.read b.Texts (BodyKey.terminalDraft terminal a.Hello.PeerId))
                    "echo hello"
                    "Bob watches Ada write the command, exactly as he watches her write a message"

                // Sending enqueues it; the drain runs it straight away.
                a.Connection.SendTerminalDraft terminal a.Hello.PeerId
                let ranSuccessfully (m: ClientModel) =
                    match Projection.tryFind terminal m.Terminals with
                    | Some view ->
                        view.Blocks
                        |> List.exists (fun b -> b.Command = "echo hello" && b.Status = BlockFinished (CommandSucceeded 0))
                    | None -> false
                do! a.Runner.WaitFor ranSuccessfully
                do! b.Runner.WaitFor ranSuccessfully

                // The OUTPUT arrived over the terminal frames, keyed by transcript sequence —
                // and the block's recorded range is what selects it, on both peers.
                let outputOf (client: Client) =
                    let m = client.Runner.Model ()
                    let view = Projection.tryFind terminal m.Terminals |> Option.get
                    let block = view.Blocks |> List.find (fun b -> b.Command = "echo hello")
                    TerminalFeed.outputText block.FromSeq (Option.defaultValue 0 block.ToSeq) (ClientModel.terminalFeed terminal m)
                Expect.equal (outputOf a) "hello from the sandbox\r\n" "Ada sees the output"
                Expect.equal (outputOf b) "hello from the sandbox\r\n" "and so does Bob"

                // The composer emptied on send, and the queue is clear again.
                Expect.equal
                    (TerminalText.read a.Texts (BodyKey.terminalDraft terminal a.Hello.PeerId))
                    ""
                    "the composer clears on send"
                Expect.isTrue (Map.isEmpty (a.Runner.Model ()).Synced.Pending) "and the entry was consumed"
                do! host.Stop ()
            }

        testCaseAsync "the agent chains: it runs a command, reads the real output, and runs a second on it" <|
            async {
                // THE property PR 1 gave up and stage 3b bought back. `queue_terminal_command`
                // returned before anything had happened, so an agent that needed an answer
                // took `execute_command` — the ungated door — and `ApproveAgent` was
                // unenforceable as a result. One door only works if that door answers.
                let ran = ResizeArray<string> ()
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun exec onChunk ->
                            async {
                                let line =
                                    match exec.Arguments |> List.tryLast with
                                    | Some last -> last
                                    | None -> failwith "the fake spawn received no command line"
                                ran.Add line
                                onChunk (Stdout, sprintf "ran<%s>" line)
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = async { return SandboxExited 0 } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                // No terminal is open, so the FIRST call opens the agent's own — titled with
                // what it is for, and in `AutoRun`, which is what keeps the agent's autonomy
                // exactly what it was before the tool changed.
                match! host.TerminalCommands.Execute (CommandRequest.ofCommand "first") agentActing with
                | Error reason -> failwith reason
                | Ok first ->
                    Expect.equal first.Status (TerminalCommandRan (CommandSucceeded 0)) "it ran, inside the call"
                    // The fake echoes the line the shell was handed, which for the agent's
                    // block is the command with its stdin closed (`BlockStdinPolicy`) — so this
                    // also pins that the policy reaches the per-block path, not only the pty.
                    // Asserted in two halves: the answer is read back through the terminal
                    // emulator, where the wrapper's newline is a cursor movement, not a `\n`.
                    let handed = BlockStdin.wrap BlockStdin.Closed "first"
                    let cameBack = first.Output.Contains "ran<{ first" && first.Output.Contains "</dev/null>"
                    Expect.isTrue cameBack (sprintf "and its real output came back, wrapped; got: %s" first.Output)
                    // Conditioned on what the first one printed — the whole point of chaining.
                    let next = if cameBack then "second" else "wrong"
                    match! host.TerminalCommands.Execute { CommandRequest.ofCommand next with Target = Some (InTerminal first.Terminal) } agentActing with
                    | Error reason -> failwith reason
                    | Ok second ->
                        Expect.equal second.Status (TerminalCommandRan (CommandSucceeded 0)) "the second ran too"
                        Expect.equal (List.ofSeq ran) [ handed; BlockStdin.wrap BlockStdin.Closed "second" ] "both, in order, in that terminal"
                do! host.Stop ()
            }

        // The property stage 3 exists for, proved without a clock (Plan 20). Two of the
        // agent's terminals must run commands AT THE SAME TIME; a test that asserted it with
        // timings would be asserting this machine's scheduling, so the commands prove it to
        // each other instead: the first waits for a signal only the second can give. If the
        // manager serialized them, the first would never finish and the second would never
        // start — the case deadlocks rather than passing by luck.
        testCaseAsync "two of the agent's terminals run commands at the same time" <|
            async {
                // A rendezvous both runtimes have. `TaskCompletionSource` is .NET only, and
                // this suite runs on Node.
                let mutable released = false
                let mutable waiting : (unit -> unit) list = []
                let awaitRelease () =
                    Async.FromContinuations (fun (cont, _, _) ->
                        if released then cont () else waiting <- (fun () -> cont ()) :: waiting)
                let release () =
                    if not released then
                        released <- true
                        let held = waiting
                        waiting <- []
                        held |> List.iter (fun resume -> resume ())
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun exec onChunk ->
                            async {
                                let line =
                                    match exec.Arguments |> List.tryLast with
                                    | Some last -> last
                                    | None -> failwith "the fake spawn received no command line"
                                onChunk (Stdout, sprintf "ran<%s>" line)
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited =
                                            async {
                                                if line = "wait" then do! awaitRelease ()
                                                else release ()
                                                return SandboxExited 0
                                            } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                let! held = host.Terminals.OpenAgentTerminal SandboxRef.defaultRef "holds"
                let! frees = host.Terminals.OpenAgentTerminal SandboxRef.defaultRef "frees"
                let holds = held |> expect
                let releases = frees |> expect
                Expect.notEqual releases holds "two terminals, which is what makes the rest of this a question"
                // Backgrounded, so the call returns while the command is still going — the
                // agent is free to do the second thing, which is the whole point.
                match!
                    host.TerminalCommands.Execute
                        { CommandRequest.ofCommand "wait" with Target = Some (InTerminal holds); Background = true }
                        agentActing with
                | Error reason -> failwith reason
                | Ok waiting ->
                    // Waited for. It can only finish by releasing the first, and the first can
                    // only have been running for that to matter.
                    match!
                        host.TerminalCommands.Execute
                            { CommandRequest.ofCommand "release" with Target = Some (InTerminal releases) }
                            agentActing with
                    | Error reason -> failwith reason
                    | Ok freed ->
                        Expect.equal freed.Status (TerminalCommandRan (CommandSucceeded 0)) "the second ran while the first was running"
                        match! host.TerminalCommands.Read waiting.Handle None with
                        | Error reason -> failwith reason
                        | Ok resumed ->
                            Expect.equal
                                resumed.Status
                                (TerminalCommandRan (CommandSucceeded 0))
                                "and the first finished, because the second let it"
                do! host.Stop ()
            }

        // The answer to a backgrounded command is about what the CALLER does next, and that
        // differs from a waited-for command that outlasted its wait: nothing to pass, nothing
        // to poll. Told "STILL RUNNING — pass background: true" about one that already had,
        // an agent polled it for ten minutes (session NR5KB8B5).
        testCaseAsync "a backgrounded command answers that it started, not that it is still running" <|
            async {
                let mutable finish : (unit -> unit) option = None
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun _ _ ->
                            async {
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = fun () -> finish |> Option.iter (fun f -> f ())
                                          Exited =
                                            async {
                                                do! Async.FromContinuations (fun (cont, _, _) -> finish <- Some cont)
                                                return SandboxExited 0
                                            } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                match!
                    host.TerminalCommands.Execute { CommandRequest.ofCommand "serve" with Background = true } agentActing with
                | Error reason -> failwith reason
                | Ok started -> Expect.equal started.Status TerminalCommandStarted "the caller is told it started, and nothing else"
                finish |> Option.iter (fun f -> f ())
                do! host.Stop ()
            }

        // A picture's bytes cannot cross the sandbox as text, so a file named as one is asked
        // for as base64 — and what comes back is decided by those bytes. This drives that route
        // through the real Host with a sandbox that answers only `base64` with a PNG.
        testCaseAsync "a picture in a sandbox is read as its bytes, and comes back as a picture" <|
            async {
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun exec onChunk ->
                            async {
                                if exec.Arguments |> List.exists (fun a -> a.Contains "base64") then
                                    onChunk (Stdout, "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==\n")
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = async { return SandboxExited 0 } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                match! host.Files.Read SandboxRef.defaultRef "shot.png" with
                | Ok (FileContent.Image image) -> Expect.equal image.Type "image/png" "the picture, typed by its bytes"
                | other -> failwithf "expected a picture, got %A" other
                do! host.Stop ()
            }

        // `execute_command` tells an agent to write scratch under $TMPDIR; `read_file` then
        // handed `$TMPDIR/…` to `cat` as an argument, unexpanded, and answered "no such file"
        // (session NR5KB8B5). The variable is asked of the sandbox, by name, and the file
        // read is the one it names there.
        testCaseAsync "a path that starts with a variable reads the file the sandbox's variable names" <|
            async {
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun exec onChunk ->
                            async {
                                let script = exec.Arguments |> List.tryFind (fun a -> a.Contains "printenv" || a.Contains "cat")
                                let last = List.last exec.Arguments
                                let code =
                                    match script with
                                    | Some s when s.Contains "printenv" ->
                                        if last = "TMPDIR" then onChunk (Stdout, "/scratch/t\n"); 0 else 1
                                    // `cat` answers with the path it was handed, which is what this pins.
                                    | _ -> onChunk (Stdout, last); 0
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = async { return SandboxExited code } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                let! read = host.Files.Read SandboxRef.defaultRef "$TMPDIR/manager.log"
                Expect.equal read (Ok (FileContent.Text "/scratch/t/manager.log")) "the sandbox's own $TMPDIR, then the rest of the path"
                do! host.Stop ()
            }

        // What a hand-written `until curl …` loop was standing in for: carry on once a command
        // has SAID it is ready. The command keeps running — a server does not finish — so the
        // answer must be the match, not a timeout and not an end.
        testCaseAsync "a wait for what a running command says answers when it says it" <|
            async {
                let! host, finish = serving [ "booting\r\n"; "ready on 4100\r\n" ] None
                match! host.TerminalCommands.Execute { CommandRequest.ofCommand "serve" with Background = true } agentActing with
                | Error reason -> failwith reason
                | Ok started ->
                    match! host.TerminalCommands.Read started.Handle (Some { Until = MatchLiteral "ready on"; TimeoutSeconds = 30.0 }) with
                    | Error reason -> failwith reason
                    | Ok said -> Expect.equal said.Status (TerminalCommandSaid "ready on") "it said it, and it is still running"
                finish ()
                do! host.Stop ()
            }

        // Session NR5KB8B5's thirteen minutes: the server died at launch and the wait for its
        // ready line could not tell. A command that ENDS before saying it is the answer.
        testCaseAsync "a wait for what a command says answers with its exit when it dies first" <|
            async {
                let! host, _ = serving [ "YESSION_DATA_DIR is now --data-dir\r\n" ] (Some 2)
                match! host.TerminalCommands.Execute { CommandRequest.ofCommand "serve" with Background = true } agentActing with
                | Error reason -> failwith reason
                | Ok started ->
                    match! host.TerminalCommands.Read started.Handle (Some { Until = MatchLiteral "ready on"; TimeoutSeconds = 30.0 }) with
                    | Error reason -> failwith reason
                    | Ok ended -> Expect.equal ended.Status (TerminalCommandRan (CommandFailed 2)) "its exit, not a wait that ran out"
                do! host.Stop ()
            }

        testCaseAsync "the agent's command runs in the same call, visible to every peer" <|
            async {
                // Under the bypass classifier (Plan 23) the agent's call answers with the
                // outcome — never with "queued", and never with a wait on a person. The
                // queue is still the one door: the command is written where every peer can
                // read it before it runs, and the block it becomes is on the record.
                let spawns = ref 0
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun _ onChunk ->
                            async {
                                spawns.Value <- spawns.Value + 1
                                onChunk (Stdout, "classified output")
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = async { return SandboxExited 0 } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                a.Connection.Ask (OpenTerminal ("build", SandboxRef.defaultRef)) |> ignore
                do! a.Runner.WaitFor (fun m -> not (List.isEmpty (Projection.openTerminals m.Terminals)))
                let terminal =
                    (Projection.openTerminals (a.Runner.Model ()).Terminals |> List.head).TerminalId
                let! outcome = host.TerminalCommands.Execute { CommandRequest.ofCommand "rm -rf build" with Target = Some (InTerminal terminal) } agentActing
                match outcome with
                | Error reason -> failwith reason
                | Ok outcome ->
                    Expect.equal outcome.Status (TerminalCommandRan (CommandSucceeded 0)) "it ran, and the call carried the answer"
                    Expect.isTrue (outcome.Output.Contains "classified output") "with its output"
                    Expect.equal spawns.Value 1 "exactly once"
                // The record every peer reads: the block exists, attributed to the agent.
                let ran (m: ClientModel) =
                    match Projection.tryFind terminal m.Terminals with
                    | Some view -> view.Blocks |> List.exists (fun b -> b.Command = "rm -rf build")
                    | None -> false
                do! a.Runner.WaitFor ran
                do! host.Stop ()
            }

        // What the agent says a command is for is what every peer sees it called — through
        // the tool's request, the queue entry in the doc, the drain's block fact and the
        // client's fold, every seam the description crosses.
        testCaseAsync "the agent's command is called what the agent said it is for" <|
            async {
                let environment : SessionEnvironment.SessionEnvironment =
                    { Ensure = fun _ _ -> async { return EnvironmentAvailable }
                      Spawn =
                        fun _ onChunk ->
                            async {
                                onChunk (Stdout, "cleaned")
                                return
                                    Ok
                                        { WriteStdin = ignore
                                          CloseStdin = ignore
                                          Kill = ignore
                                          Exited = async { return SandboxExited 0 } }
                            }
                      SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
                      SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
                      Stop = fun () -> async { return () }
                      CurrentRef = fun () -> Some "scripted"
                      Shell = fun () -> None
                      Realisation = fun () -> []
                      WriteScope = fun () -> None }
                let! host = Host.startWithEnvironment None (Some (fun _ -> async { return WorkSandboxes.singleton "scripted" environment })) None (sid ()) 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let request = { CommandRequest.ofCommand "cd /ws && rm -rf build" with Description = Some "Clean the build" }
                match! host.TerminalCommands.Execute request agentActing with
                | Error reason -> failwith reason
                | Ok outcome -> Expect.equal outcome.Status (TerminalCommandRan (CommandSucceeded 0)) "it ran"
                let named (m: ClientModel) =
                    m.Terminals.Terminals
                    |> List.exists (fun view -> view.Blocks |> List.exists (fun b -> BlockLabel.ofBlock b = "Clean the build"))
                do! a.Runner.WaitFor named
                do! host.Stop ()
            }

        testCaseAsync "the settled title is reported to the Manager hook" <|
            async {
                // One-shot: the report continuation is registered (via StartChild) BEFORE the
                // edit is dispatched, so the host-side report can never fire before we listen.
                let mutable reportCont : (string -> unit) option = None
                let awaitReport = Async.FromContinuations (fun (cont, _, _) -> reportCont <- Some cont)
                let report (name: string) = async { match reportCont with Some c -> reportCont <- None; c name | None -> () }

                let! host = Host.startFull Clock.system (fun () -> None) (fun _ -> None) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None (Some report) None None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0
                let! a = connectInMemoryClient host "ada" "Ada"
                let! reportWaiter = Async.StartChild awaitReport
                a.Runner.Dispatch (user (EditTitleMsg (Text.insert 0 "ship it" (a.Runner.Model ()).Synced.Title)))
                let! reported = reportWaiter
                Expect.equal reported "ship it" "the Host reports the settled title to the Manager hook"
                do! host.Stop ()
            }

        // Plan 11's dangerous direction. Reaping an idle session costs a relaunch; reaping a
        // session someone is USING costs their turn and their connection, so the property
        // that has to hold is that a connected peer keeps the session busy. `Reaper.plan`
        // covers the Manager's half (it never reaps a launch reported busy); this covers the
        // half only the Host knows — that a peer arriving and leaving is what moves the
        // report.
        //
        // Synchronised on the Host's OWN completion points, not on the reports under test:
        // `connectInMemoryClient` returns once the peer is accepted, and
        // `WaitForNextSessionEnd` resolves once a peer session has torn down — and the busy
        // report is made inside each of those, before they complete. So every assertion here
        // reads a list that is already final.
        //
        // That distinction is what makes this diagnose rather than merely detect. An earlier
        // version awaited the REPORT itself; break the busy signal and it hung until the
        // suite's 240s timeout, which reads as infrastructure trouble rather than as the
        // property having broken. Waiting on something independent of the thing under test
        // means a regression fails an assertion, by name, immediately.
        testCaseAsync "a connected peer holds the session busy; the LAST one leaving releases it" <|
            async {
                let reports = ResizeArray<bool> ()
                let report (busy: bool) = async { reports.Add busy }

                let! host =
                    Host.startFull Clock.system (fun () -> None) (fun _ -> None) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) None None None None None None (Some report) None (fun _ _ -> ()) None McpClient.McpConnections.none None (sid ()) None "" None false 0

                // A session nobody has attached to is idle from the moment it boots — which
                // is what lets the Manager's window start at launch rather than at first
                // visitor, and what makes an abandoned launch collectable at all.
                Expect.equal (List.ofSeq reports) [ false ] "a freshly booted session reports itself idle"

                let! ada = connectInMemoryClient host "ada" "Ada"
                Expect.equal (Seq.last reports) true "a peer joining makes the session report busy"

                // A second peer joins and the first leaves: still occupied, so the session
                // must NOT release. This is the case a naive "someone disconnected, so we are
                // idle" gets wrong, and it is exactly how a reap lands on a live user.
                let! bob = connectInMemoryClient host "bob" "Bob"
                let departed = host.WaitForNextSessionEnd ()
                do! ada.Channel.Close ()
                do! departed
                Expect.isFalse
                    (Seq.contains false (Seq.skip 1 reports))
                    "with a peer still attached, a departure must never report idle"

                // The last one leaves, and only now does it release.
                let lastDeparted = host.WaitForNextSessionEnd ()
                do! bob.Channel.Close ()
                do! lastDeparted
                Expect.equal (Seq.last reports) false "the last peer leaving reports the session idle"

                do! host.Stop ()
            }
    ]
