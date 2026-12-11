module Yession.Tests.Terminals

// Terminals on the WorkSandbox (Plan 12). Everything here runs in the CHEAP tier:
// the sandbox is a scripted `SessionEnvironment` record, so a block's whole lifecycle —
// spawn, streamed output, exit code, transcript, events — is exercised deterministically
// with no process, port, or native addon in the loop. What a real sandbox adds is covered
// where sandboxes already are (`Ports`/`Docker`), and is not what these tests are about.

open System
open Fable.Pyxpecto
open Yjs
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Content
open Yession.Domain.Link
open Yession.Domain.Terminals
open Yession.Domain.Collab
open Yession.App.Collab
open Yession.Domain.Tools
open Yession.App
open Yession.Session
open Yession.Tests.Support
open Yession.App.Codecs

// Reading a transcript back as BYTES, for the one assertion that is about the file itself
// rather than about what the store returns from it.
let private expect =
    function
    | Ok v -> v
    | Error e -> failwith e


let private sessionId = SessionId.create "terminal-tests" |> expect
let private terminalA = TerminalId.create "term-a" |> expect
let private terminalB = TerminalId.create "term-b" |> expect
let private ada = PeerId.create "ada" |> expect
let private bob = PeerId.create "bob" |> expect

/// The authorities the fixtures below act under: a person for themselves, and the agent on
/// Ada's turn — the only agent-shaped authority there is.
let private byAda = Authority.ofAuthor (Principal.Peer ada)
let private byBob = Authority.ofAuthor (Principal.Peer bob)
let private agentForAda = Authority.agentFor (Principal.Peer ada)

let private queue (n: string) = QueueId.create ("q-" + n) |> expect
let private block (n: string) = BlockId.create ("b-" + n) |> expect

let private fixedClock () = DateTimeOffset (2026, 8, 2, 0, 0, 0, TimeSpan.Zero)
let private newLog () : EventLog<SessionEvent> = InMemoryEventLog.create sessionId fixedClock

let private eventsOf (log: EventLog<SessionEvent>) =
    async {
        let! page = log.Read None Int32.MaxValue
        return page.Events |> List.map (fun e -> e.Event)
    }

// --- Writing the doc as a remote peer would -------------------------------------------------
// A test driving the Session's own doc makes writes the way a peer's merged update
// would arrive. These are the only Yjs calls in this file, and they exist so no production
// API has to grow a setter that only a test would call. They go through the same typed
// binding the production writers use (`Collab/Sync.fs`), and deliberately without `doc.transact`
// under the process origin: what a peer's update arrives as is a write nothing here owns.

let private pendingMap (doc: Y.Doc) : Y.Map<'value> = doc.getMap "pending"

/// A queue entry field, set to whatever a peer we do not control might have written.
let private setQueuedFieldInDoc (doc: Y.Doc) (id: QueueId) (field: string) (value: string) : unit =
    (pendingMap doc).get (QueueId.value id)
    |> Option.bind Y.Map.tryOf
    |> Option.iter (fun entry -> entry.set (field, box value) |> ignore)

/// A raw pending entry, written the way a build we no longer ship would have written one.
/// No production writer has this shape any more — that is the point — so the only way to
/// test tolerance of it is to write it as that build did.
let private legacyPendingInDoc (doc: Y.Doc) (id: string) (subject: string) (author: string) : unit =
    let queue = pendingMap doc
    let entry : Y.Map<obj> = Y.Map.Create ()
    queue.set (id, box entry) |> ignore
    entry.set ("subject", box subject) |> ignore
    entry.set ("author", box author) |> ignore
    entry.set ("order", box 1) |> ignore


// --- The drain's decision ------------------------------------------------------------------

let private entry (id: string) (terminal: TerminalId) (authority: Authority) (order: float) =
    { QueueId = queue id
      Terminal = terminal
      Authority = authority
      Size = None
      Order = order
      Description = None
      Background = false
      Stdin = false
      ToolUseId = None }

let private queueOf entries =
    entries |> List.map (fun (e: PendingAct) -> e.QueueId, e) |> Map.ofList

let private allOpen (_: TerminalId) = true
/// No lane cap in play. These cases are about the drain's other holds; the cap has its own.
let private noLaneCap (_: TerminalId) = false
let private planWith consumed busy isOpen entries =
    TerminalQueueDrain.plan consumed Set.empty busy Set.empty Set.empty Set.empty isOpen (queueOf entries)

/// The same plan with a lease in play (Plan 13, stage 2e).
let private planLeased consumed busy leased isOpen entries =
    TerminalQueueDrain.plan consumed Set.empty busy leased Set.empty Set.empty isOpen (queueOf entries)

/// ...and with the shell's marks gone (Plan 13, stage 2f).
let private planLost consumed lost isOpen entries =
    TerminalQueueDrain.plan consumed Set.empty Set.empty Set.empty lost Set.empty isOpen (queueOf entries)

/// ...and with shells that are not at their prompt.
let private planAway awayFromPrompt entries =
    TerminalQueueDrain.plan Set.empty Set.empty Set.empty Set.empty Set.empty awayFromPrompt allOpen (queueOf entries)

let private drainTests =
    testList "Terminal drain plan" [
        testCase "one command per terminal, and terminals do not block each other" <| fun () ->
            let plan =
                planWith Set.empty Set.empty allOpen
                    [ entry "a1" terminalA byAda 1.0
                      entry "a2" terminalA byAda 2.0
                      entry "b1" terminalB byBob 1.0 ]
            Expect.equal
                (plan.Ready |> List.map (fun (_, e) -> QueueId.value e.QueueId))
                [ "q-a1"; "q-b1" ]
                "the head of each terminal runs; the second in a terminal waits its turn"

        testCase "a terminal with a block already running is skipped" <| fun () ->
            let plan =
                planWith Set.empty (Set.singleton (TerminalId.value terminalA)) allOpen
                    [ entry "a1" terminalA byAda 1.0
                      entry "b1" terminalB byBob 1.0 ]
            Expect.equal
                (plan.Ready |> List.map (fun (_, e) -> QueueId.value e.QueueId))
                [ "q-b1" ]
                "a busy terminal runs nothing more; its sibling is unaffected"

        testCase "a closed terminal runs nothing" <| fun () ->
            let plan =
                planWith Set.empty Set.empty (fun _ -> false)
                    [ entry "a1" terminalA byAda 1.0 ]
            Expect.isEmpty plan.Ready "nothing runs in a terminal that is not open"

        testCase "what is queued on a closed terminal is orphaned — every entry, and only those" <| fun () ->
            // A closed terminal never reopens, so its queue would say "queued" for ever. Both
            // of its entries go, not just the head: the drain refuses rather than runs, and
            // a refusal has no one-at-a-time rule to wait on. An open terminal's queue, and
            // an entry a start already consumed, are not the drain's to refuse.
            let plan =
                planWith (Set.singleton "q-a0") Set.empty (fun t -> t = terminalB)
                    [ entry "a0" terminalA byAda 0.0
                      entry "a1" terminalA byAda 1.0
                      entry "a2" terminalA byAda 2.0
                      entry "b1" terminalB byBob 1.0 ]
            Expect.equal
                (plan.Orphaned |> List.map (fun (_, e) -> QueueId.value e.QueueId))
                [ "q-a1"; "q-a2" ]
                "the closed terminal's unconsumed entries, in queue order"
            Expect.equal (plan.Ready |> List.map (fun (_, e) -> QueueId.value e.QueueId)) [ "q-b1" ] "the open one runs as before"
            Expect.equal (plan.Removals |> List.map QueueId.value) [ "q-a0" ] "and the consumed one is repaired, not refused"

        // A drain takes an entry some while before its block is on the record — the shell may
        // still be starting — and a drain re-entered in that window used to take the entry for
        // a crash's leftover and remove it: its block then started a moment later, but the
        // waiter had already read it gone, and answered that the command was withdrawn.
        testCase "an entry a drain has taken is not removed before its block is on the record" <| fun () ->
            let plan =
                TerminalQueueDrain.plan
                    Set.empty
                    (Set.singleton "q-a1")
                    (Set.singleton (TerminalId.value terminalA))
                    Set.empty
                    Set.empty
                    Set.empty
                    allOpen
                    (queueOf [ entry "a1" terminalA byAda 1.0 ])
            Expect.isEmpty plan.Removals "it is still queued, as far as anybody waiting on it can tell"

        testCase "an entry a drain has taken is not started a second time" <| fun () ->
            let plan =
                TerminalQueueDrain.plan
                    Set.empty
                    (Set.singleton "q-a1")
                    Set.empty
                    Set.empty
                    Set.empty
                    Set.empty
                    allOpen
                    (queueOf [ entry "a1" terminalA byAda 1.0 ])
            Expect.isEmpty plan.Ready "the taken one is not run again"

        testCase "an entry already named by a started block is repaired away, never re-run" <| fun () ->
            // The crash window: the block event was appended and the doc removal was not.
            let plan =
                planWith (Set.singleton "q-a1") Set.empty allOpen
                    [ entry "a1" terminalA byAda 1.0
                      entry "a2" terminalA byAda 2.0 ]
            Expect.equal (plan.Removals |> List.map QueueId.value) [ "q-a1" ] "the consumed entry is removed"
            Expect.equal
                (plan.Ready |> List.map (fun (_, e) -> QueueId.value e.QueueId))
                [ "q-a2" ]
                "and the next one becomes the head"

        testCase "exactly-once is anchored on the block event, not the doc" <| fun () ->
            let started =
                SessionEvent.TerminalBlockStarted
                    { TerminalId = terminalA
                      BlockId = block "1"
                      QueueId = Some (queue "a1")
                      Authority = Authority.ofAuthor (Principal.Peer ada)
                      Command = "ls"
                      FromSeq = 0
                      Description = None
                      Background = false
                      ToolUseId = None }
            Expect.equal (TerminalQueueDrain.consumedOf started) (Some "q-a1") "a started block consumes its entry"
            Expect.equal
                (TerminalQueueDrain.consumedOf (SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "x"; By = None }))
                None
                "nothing else consumes anything"
    ]

// --- The projection --------------------------------------------------------------------

let private opened (id: TerminalId) (title: string) =
    SessionEvent.TerminalOpened { TerminalId = id; OpenedBy = PeerRef ada; Title = (TerminalTitle.fromProse title); Sandbox = Some SandboxRef.defaultRef; Renewable = false }

let private started (id: TerminalId) (b: string) (command: string) (fromSeq: int) =
    SessionEvent.TerminalBlockStarted
        { TerminalId = id
          BlockId = block b
          QueueId = None
          Authority = Authority.ofAuthor (Principal.Peer ada)
          Command = command
          FromSeq = fromSeq
          Description = None
          Background = false
          ToolUseId = None }

let private completed (id: TerminalId) (b: string) (result: CommandResult) (toSeq: int) =
    SessionEvent.TerminalBlockCompleted { TerminalId = id; BlockId = block b; Result = result; ToSeq = toSeq }

/// Folded as one moment: what these cases ask of a block is never when it ran.
let private fold events =
    events |> List.fold (fun proj event -> Projection.applyEvent proj (fixedClock ()) event) Projection.empty

let private projectionTests =
    testList "Terminal projection" [
        testCase "terminals and their blocks project in order" <| fun () ->
            let proj =
                fold
                    [ opened terminalA "build"
                      opened terminalB "logs"
                      started terminalA "1" "make" 0
                      completed terminalA "1" (CommandSucceeded 0) 4 ]
            Expect.equal (proj.Terminals |> List.map (fun t -> t.Title)) [ TerminalTitle.fromProse "build"; TerminalTitle.fromProse "logs" ] "open order is kept"
            let a = Projection.tryFind terminalA proj |> Option.get
            Expect.equal (a.Blocks |> List.map (fun b -> b.Command)) [ "make" ] "the block is there"
            Expect.equal a.Blocks.Head.Status (BlockFinished (CommandSucceeded 0)) "with its exit code"
            Expect.equal a.Blocks.Head.ToSeq (Some 4) "and the transcript range it produced"

        // What the agent's standing calls "running": only a command that owes the
        // agent a wake, so not one a person is running and not one that has finished.
        testCase "the agent awaits only its own background commands still running" <| fun () ->
            let background event =
                match event with
                | SessionEvent.TerminalBlockStarted s -> SessionEvent.TerminalBlockStarted { s with Background = true }
                | other -> other
            let proj =
                fold
                    [ opened terminalA "build"
                      opened terminalB "logs"
                      background (started terminalA "1" "make" 0)
                      background (started terminalB "2" "make test" 0)
                      completed terminalB "2" (CommandSucceeded 0) 3
                      started terminalB "3" "tail -f log" 3 ]
            Expect.equal
                (Projection.awaitedByAgent proj)
                [ TerminalTitle.named (Some SandboxRef.defaultRef) (TerminalTitle.fromProse "build") ]
                "the running background command, and neither the finished one nor the person's"

        // The exit code says a command was interrupted; only the record says by whom.
        testCase "an interrupted block carries who stopped it" <| fun () ->
            let proj =
                fold
                    [ opened terminalA "build"
                      started terminalA "1" "sleep 600" 0
                      SessionEvent.TerminalBlockInterrupted { TerminalId = terminalA; BlockId = block "1"; By = PeerRef bob }
                      completed terminalA "1" (CommandFailed 130) 2 ]
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.get).Blocks.Head.StoppedBy
                (Some (PeerRef bob))
                "the block names the peer who interrupted it"

        testCase "a block still running when its terminal closes is ended BY the close, not failed" <| fun () ->
            // No process outlives its pty. The Process appends the completion itself when it
            // closes a terminal; this is the fold's own guard, for a log written before it did
            // and for the two events arriving the other way round. How the command went is
            // not something the close knows, so it says ended — never a guessed failure.
            let proj =
                fold
                    [ opened terminalA "build"
                      started terminalA "1" "perl -pi -e 1" 0
                      SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "stuck"; By = None } ]
            let a = Projection.tryFind terminalA proj |> Option.get
            Expect.equal a.Blocks.Head.Status (BlockEnded "stuck") "it ended with the terminal, and says why"
            let finished =
                fold
                    [ opened terminalA "build"
                      started terminalA "1" "make" 0
                      completed terminalA "1" (CommandFailed 2) 9
                      SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "done"; By = None } ]
            Expect.equal
                (Projection.tryFind terminalA finished |> Option.get).Blocks.Head.Status
                (BlockFinished (CommandFailed 2))
                "one that had already ended keeps its own ending"

        testCase "a completion folded after its terminal's close still says how the block went" <| fun () ->
            // The close and the completion are two appends. A shell that `exit`ed 0 under its
            // block brings a success; a close folded first must not have the last word.
            let proj =
                fold
                    [ opened terminalA "build"
                      started terminalA "1" "exit" 0
                      SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "the shell exited with code 0"; By = Some ActorRef.System }
                      completed terminalA "1" (CommandSucceeded 0) 1 ]
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.get).Blocks.Head.Status
                (BlockFinished (CommandSucceeded 0))
                "the completion is the answer"

        testCase "a closed terminal keeps its blocks — the audit outlives the process" <| fun () ->
            let proj =
                fold
                    [ opened terminalA "build"
                      started terminalA "1" "make" 0
                      completed terminalA "1" (CommandFailed 2) 9
                      SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "session restarted"; By = None } ]
            let a = Projection.tryFind terminalA proj |> Option.get
            Expect.isFalse a.IsOpen "it is closed"
            Expect.equal (a.Closed |> Option.map (fun c -> c.Reason)) (Some "session restarted") "with the reason recorded"
            Expect.equal (List.length a.Blocks) 1 "and its history intact"
            Expect.isEmpty (Projection.openTerminals proj) "it is not in the open list"

        testCase "the fold is idempotent, so overlapping event pages are safe" <| fun () ->
            let events = [ opened terminalA "build"; started terminalA "1" "make" 0 ]
            let once = fold events
            let twice = fold (events @ events)
            Expect.equal (List.length twice.Terminals) 1 "a replayed open is not a second terminal"
            Expect.equal
                (List.length (Projection.tryFind terminalA twice |> Option.get).Blocks)
                (List.length (Projection.tryFind terminalA once |> Option.get).Blocks)
                "and a replayed block start is not a second block"

        testCase "a truncation is a stated gap in the record" <| fun () ->
            let proj =
                fold
                    [ opened terminalA "build"
                      SessionEvent.TerminalTranscriptTruncated
                          { TerminalId = terminalA; BlockId = Some (block "1"); DroppedBytes = 512 } ]
            Expect.equal (Projection.tryFind terminalA proj |> Option.get).DroppedBytes 512 "the loss is counted"
    ]

// --- What a terminal is called ------------------------------------------------------------

let private openedIn (id: TerminalId) (sandbox: SandboxRef) (title: TerminalTitle) =
    SessionEvent.TerminalOpened { TerminalId = id; OpenedBy = PeerRef ada; Title = title; Sandbox = Some sandbox; Renewable = false }

/// A terminal opened by somebody who named nothing, where `TerminalTitle.inSandbox` puts it.
let private untitledIn (id: TerminalId) (sandbox: SandboxRef) = openedIn id sandbox (TerminalTitle.inSandbox sandbox "")

let private termN (n: int) = TerminalId.create (sprintf "term-%d" n) |> expect

let private devSandbox = SandboxRef.create SessionOwned (SandboxName.create "dev" |> expect)

let private nameIn (proj: Projection) (id: TerminalId) =
    TerminalName.display proj (Projection.tryFind id proj |> Option.get)

let private terminalNameTests =
    testList "What a terminal is called" [
        testCase "two terminals in the same sandbox are numbered in creation order" <| fun () ->
            let proj = fold [ untitledIn (termN 1) SandboxRef.defaultRef; untitledIn (termN 2) SandboxRef.defaultRef ]
            Expect.equal
                [ nameIn proj (termN 1); nameIn proj (termN 2) ]
                [ "term 1"; "term 2" ]
                "eight terminals are not eight identical words"

        testCase "a closed terminal keeps its number, and the next one does not reuse it" <| fun () ->
            // Numbered over the whole projection in open order, never over what is open now:
            // a name that changed under a close would rename somebody else's terminal.
            let proj =
                fold
                    [ untitledIn (termN 1) SandboxRef.defaultRef
                      untitledIn (termN 2) SandboxRef.defaultRef
                      SessionEvent.TerminalClosed { TerminalId = termN 1; Reason = "done"; By = None }
                      untitledIn (termN 3) SandboxRef.defaultRef ]
            Expect.equal
                [ nameIn proj (termN 1); nameIn proj (termN 2); nameIn proj (termN 3) ]
                [ "term 1"; "term 2"; "term 3" ]
                "every name is the one it was given"

        testCase "a terminal somebody titled keeps the title" <| fun () ->
            let proj = fold [ openedIn (termN 1) SandboxRef.defaultRef (TerminalTitle.create "build" |> expect) ]
            Expect.equal (nameIn proj (termN 1)) "build" "theirs, as written"

        testCase "a titled terminal takes no number from the untitled beside it" <| fun () ->
            // Only the untitled are counted, so the first unnamed terminal after a `build` is
            // the first, not the second of a pair whose other half is called something else.
            let proj =
                fold
                    [ openedIn (termN 1) SandboxRef.defaultRef (TerminalTitle.create "build" |> expect)
                      untitledIn (termN 2) SandboxRef.defaultRef ]
            Expect.equal (nameIn proj (termN 2)) "term 1" "the first untitled one"

        testCase "a title that only says the fallback word is numbered" <| fun () ->
            // Typing `terminal` into the name field said nothing a blank one did not.
            let proj = fold [ openedIn (termN 1) SandboxRef.defaultRef (TerminalTitle.create "terminal" |> expect) ]
            Expect.equal (nameIn proj (termN 1)) "term 1" "numbered like any other untitled terminal"

        testCase "a named sandbox's terminal is named after the sandbox" <| fun () ->
            // Numbered among its own sandbox's: a `default` terminal before it is no reason
            // for it to be the second of anything.
            let proj = fold [ untitledIn (termN 1) SandboxRef.defaultRef; untitledIn (termN 2) devSandbox ]
            Expect.equal (nameIn proj (termN 2)) "dev 1" "the sandbox, and its place there"

        // Terminals opened before the title stopped carrying the sandbox still have it in
        // their recorded `TerminalOpened`; the log is not rewritten, the reading is.
        testCase "a recorded title with its own sandbox in front displays as the name" <| fun () ->
            let proj = fold [ openedIn (termN 1) devSandbox (TerminalTitle.fromProse "[dev] check") ]
            Expect.equal (nameIn proj (termN 1)) "check" "the name, without where"

        testCase "a title whose bracket names a different sandbox is left alone" <| fun () ->
            // Only the exact prefix the old rule wrote for THIS terminal's sandbox comes off;
            // anything else in brackets is part of what somebody said.
            let proj = fold [ openedIn (termN 1) devSandbox (TerminalTitle.fromProse "[prod] check") ]
            Expect.equal (nameIn proj (termN 1)) "[prod] check" "as written"

        testCase "a terminal in a named sandbox says where, apart from its name" <| fun () ->
            let proj = fold [ openedIn (termN 1) devSandbox (TerminalTitle.fromProse "check") ]
            Expect.equal
                (TerminalName.place (Projection.tryFind (termN 1) proj |> Option.get))
                (Some "dev")
                "the sandbox, as its own fact"

        testCase "a terminal in the default sandbox has no place to say" <| fun () ->
            // Every session has it, so saying so on every terminal distinguishes nothing.
            let proj = fold [ openedIn (termN 1) SandboxRef.defaultRef (TerminalTitle.fromProse "check") ]
            Expect.isNone (TerminalName.place (Projection.tryFind (termN 1) proj |> Option.get)) "nothing to add"

        testCase "a terminal's hint says what it runs and where" <| fun () ->
            let proj =
                fold
                    [ openedIn (termN 1) devSandbox (TerminalTitle.fromProse "check")
                      started (termN 1) "1" "npm test" 0 ]
            Expect.equal
                (TerminalName.hint (Projection.tryFind (termN 1) proj |> Option.get))
                "npm test · in dev"
                "the command, then the sandbox"

        testCase "a terminal's summary names its block and leaves where to the hint" <| fun () ->
            let proj =
                fold
                    [ openedIn (termN 1) devSandbox (TerminalTitle.fromProse "check")
                      started (termN 1) "1" "cd /repo && npm test" 0 ]
            Expect.equal
                (TerminalName.summary (Projection.tryFind (termN 1) proj |> Option.get))
                "$ npm test"
                "the block's name alone"

        testCase "a terminal's latest block is the one it is running" <| fun () ->
            let proj =
                fold
                    [ untitledIn (termN 1) SandboxRef.defaultRef
                      started (termN 1) "1" "make" 0
                      completed (termN 1) "1" (CommandSucceeded 0) 3
                      started (termN 1) "2" "npm test" 3 ]
            Expect.equal
                (TerminalName.latest (Projection.tryFind (termN 1) proj |> Option.get) |> Option.map (fun b -> b.Command))
                (Some "npm test")
                "what it is doing now"

        testCase "with nothing running, a terminal's latest block is the last one it ran" <| fun () ->
            let proj =
                fold
                    [ untitledIn (termN 1) SandboxRef.defaultRef
                      started (termN 1) "1" "make" 0
                      completed (termN 1) "1" (CommandSucceeded 0) 3
                      started (termN 1) "2" "npm test" 3
                      completed (termN 1) "2" (CommandFailed 1) 9 ]
            Expect.equal
                (TerminalName.latest (Projection.tryFind (termN 1) proj |> Option.get) |> Option.map (fun b -> b.Command))
                (Some "npm test")
                "what it did last"
    ]

let private labelOf (command: string) = BlockLabel.ofCommand command

let private blockLabelTests =
    testList "What a block is called" [
        testCase "a leading cd is not the name" <| fun () ->
            Expect.equal (labelOf "cd /repos/trinketworks/yession && git fetch origin master -q") "git fetch origin master -q" "the part that does the work"

        testCase "an && inside quotes does not split the command" <| fun () ->
            Expect.equal (labelOf "cd /x && bash -c 'make && make test'") "bash -c 'make && make test'" "one command, quoted as written"

        testCase "an && inside a command substitution does not split the command" <| fun () ->
            Expect.equal (labelOf "echo $(cd /x && pwd)") "echo $(cd /x && pwd)" "the substitution is part of its word"

        testCase "a command that is all set-up keeps its last step" <| fun () ->
            Expect.equal (labelOf "cd /x && export FOO=1") "export FOO=1" "something, rather than nothing"

        testCase "set-up between two steps is dropped, and the operator after it kept" <| fun () ->
            Expect.equal (labelOf "make; cd sub || make again") "make || make again" "only the work, joined as it ran"

        testCase "a bare assignment is set-up" <| fun () ->
            Expect.equal (labelOf "FOO=1 BAR=2; make") "make" "an assignment alone runs nothing"

        testCase "an assignment in front of a command stays with it" <| fun () ->
            Expect.equal (labelOf "FOO=1 make") "FOO=1 make" "it is how that command was run"

        testCase "set -e is set-up" <| fun () ->
            Expect.equal (labelOf "set -euo pipefail; npm test") "npm test" "a shell option is not the work"

        testCase "a trailing tail pipe is dropped" <| fun () ->
            Expect.equal (labelOf "dotnet build 2>&1 | tail -20") "dotnet build" "trimming output is not the work"

        testCase "a pipe that does work is kept" <| fun () ->
            Expect.equal (labelOf "ls -la | grep fix | head -5") "ls -la | grep fix" "only the trimming stage goes"

        testCase "output sent to /dev/null is not the name" <| fun () ->
            Expect.equal (labelOf "make >/dev/null 2> /dev/null") "make" "silencing is not the work"

        testCase "only the first line names a multi-line command" <| fun () ->
            Expect.equal (labelOf "cat <<EOF > notes.txt\nhello\nEOF") "cat <<EOF > notes.txt" "a heredoc's body is not its name"

        testCase "a command nothing is left of names itself" <| fun () ->
            Expect.equal (labelOf "  2>&1  ") "2>&1" "never empty for a non-empty command"

        testCase "a block's name wears the prompt" <| fun () ->
            let proj = fold [ untitledIn (termN 1) SandboxRef.defaultRef; started (termN 1) "1" "cd /x && make" 0 ]
            let view = Projection.tryFind (termN 1) proj |> Option.get
            Expect.equal (view.Blocks |> List.map BlockLabel.ofBlock) [ "$ make" ] "named as a command"
    ]

/// A block the agent started, saying what it is for.
let private describedStart (b: string) (command: string) (description: string option) =
    SessionEvent.TerminalBlockStarted
        { TerminalId = terminalA
          BlockId = block b
          QueueId = Some (queue b)
          Authority = agentForAda
          Command = command
          FromSeq = 0
          Description = description
          Background = false
          ToolUseId = None }

/// A command of the agent's somebody refused, saying what it was for.
let private describedRefusal (description: string option) =
    SessionEvent.TerminalCommandRejected
        { TerminalId = terminalA
          QueueId = queue "no"
          BlockId = block "no"
          Authority = agentForAda
          RejectedBy = PeerRef bob
          Command = "rm -rf build"
          Description = description
          Reason = Some "not yet"
          ToolUseId = None }

/// The one block a fold of `events` into a fresh terminal holds.
let private onlyBlock events =
    fold (opened terminalA "build" :: events)
    |> Projection.tryFind terminalA
    |> Option.get
    |> fun view -> List.exactlyOne view.Blocks

let private roundTrip event = Codec.fromString Events.sessionEvent (Codec.toString Events.sessionEvent event)

let private blockDescriptionTests =
    testList "What the agent says a command is for" [
        testCase "a described block is called its description" <| fun () ->
            let named = onlyBlock [ describedStart "1" "cd /x && dotnet test 2>&1 | tail -20" (Some "Run the unit tests") ]
            Expect.equal (BlockLabel.ofBlock named) "Run the unit tests" "what it is for, not what it typed"

        testCase "a blank description is no name, so the command names the block" <| fun () ->
            let named = onlyBlock [ describedStart "1" "cd /x && make" (Some "   ") ]
            Expect.equal (BlockLabel.ofBlock named) "$ make" "the command's own name, prompt and all"

        testCase "a started block carries its description through the fold" <| fun () ->
            let named = onlyBlock [ describedStart "1" "make" (Some "Build it") ]
            Expect.equal named.Description (Some "Build it") "the block says what its fact said"

        testCase "a refused block carries its description through the fold" <| fun () ->
            let named = onlyBlock [ describedRefusal (Some "Clean the build") ]
            Expect.equal named.Description (Some "Clean the build") "called what it would have been, had it run"

        testCase "a described block crosses the wire" <| fun () ->
            let event = describedStart "1" "make" (Some "Build it")
            Expect.equal (roundTrip event) (Ok event) "the description survives"

        testCase "an undescribed block crosses the wire" <| fun () ->
            let event = describedStart "1" "make" None
            Expect.equal (roundTrip event) (Ok event) "and reads back as having none"

        testCase "an undescribed block writes no description key" <| fun () ->
            let encoded = Codec.toString Events.sessionEvent (describedStart "1" "make" None)
            Expect.isFalse (encoded.Contains "\"description\"") (sprintf "absent, as every block before it: %s" encoded)

        testCase "a block written before descriptions reads as having none" <| fun () ->
            let old =
                """{"type":"terminalBlockStarted","payload":{"terminalId":"term-a","blockId":"blk-1","""
                + """"queueId":null,"author":{"kind":"peer","peerId":"ada"},"command":"ls","fromSeq":0,"background":false}}"""
            match Codec.fromString Events.sessionEvent old with
            | Ok (SessionEvent.TerminalBlockStarted decoded) -> Expect.isNone decoded.Description "nobody said what it was for"
            | other -> failwithf "a block from before descriptions must still read back, got %A" other

        testCase "a described refusal crosses the wire" <| fun () ->
            let event = describedRefusal (Some "Clean the build")
            Expect.equal (roundTrip event) (Ok event) "the description survives"

        testCase "a refusal written before descriptions reads as having none" <| fun () ->
            let old =
                """{"type":"terminalCommandRejected","payload":{"terminalId":"term-a","queueId":"q-1","blockId":"blk-1","""
                + """"rejectedBy":{"kind":"system"},"command":"ls","reason":null,"author":{"kind":"peer","peerId":"ada"}}}"""
            match Codec.fromString Events.sessionEvent old with
            | Ok (SessionEvent.TerminalCommandRejected decoded) -> Expect.isNone decoded.Description "nobody said what it was for"
            | other -> failwithf "a refusal from before descriptions must still read back, got %A" other

        testCase "a description is its first line" <| fun () ->
            Expect.equal (BlockDescription.ofProse "Run the tests\nthen read what failed") (Some "Run the tests") "a name is one line"

        testCase "a long description is bounded" <| fun () ->
            let kept = BlockDescription.ofProse (String.replicate 200 "a") |> Option.get
            Expect.equal kept.Length BlockDescription.MaxLength "no longer than a name may be"

        testCase "a description that reads as a command loses the prompt" <| fun () ->
            Expect.equal (BlockDescription.ofProse "$ make") (Some "make") "only a command wears the prompt"

        testCase "bounding a description twice changes nothing" <| fun () ->
            let once = BlockDescription.ofProse (String.replicate 200 "a")
            Expect.equal (once |> Option.bind BlockDescription.ofProse) once "every reader agrees with the writer"
    ]

// --- OSC 133 marks and their integrity (Plan 13, stage 2d) -------------------------------

let private nonce = "n0nce"

/// A mark as our shell hooks emit it.
let private mark (body: string) = "]133;" + body + ";y=" + nonce + ""

/// A mark as anything ELSE emits it — a nested shell's own integration, or a file being
/// printed. Same bytes, no nonce.
let private foreign (body: string) = "]133;" + body + ""

/// The old three-valued reading of a scan — marks, text, carry — for the cases that ask
/// about recognition rather than order.
let private scan3 (carry: string) (data: string) =
    let scanned, rest = Marks.scan nonce carry data
    Marks.marksOf scanned, Marks.printedOf scanned, rest

let private scan1 (data: string) = scan3 "" data

let private blockStdinTests =
    testList "Where a block reads its input (BlockStdin)" [
        // The mechanism, on the three shapes a naive `</dev/null` suffix gets wrong: the
        // redirection has to cover the WHOLE command, survive a trailing comment, and not
        // land on a heredoc's delimiter line. One assertion on the exact text, because the
        // shell will read exactly this and nothing here is cosmetic.
        testCase "closing stdin wraps the whole command, past a comment and a heredoc" <| fun () ->
            Expect.equal
                (BlockStdin.wrap BlockStdin.Closed "a; b # check")
                "{ a; b # check\n} </dev/null"
                "the group covers both commands, and the brace is past the comment"
            Expect.equal
                (BlockStdin.wrap BlockStdin.Closed "cat > f <<'EOF'\nbody\nEOF")
                "{ cat > f <<'EOF'\nbody\nEOF\n} </dev/null"
                "the heredoc's body has ended before the shell reads the brace"

        testCase "leaving stdin on the terminal changes nothing" <| fun () ->
            Expect.equal (BlockStdin.wrap BlockStdin.Terminal "perl -pi -e 1") "perl -pi -e 1" "as authored"

        // The policy, apart from the mechanism: who gets a keyboard. Every author the log can
        // name, so a new case of `ActorRef` has to be placed here on purpose.
        testCase "the agent's blocks read end-of-file unless it asked; everyone else's read the terminal" <| fun () ->
            Expect.equal (BlockStdinPolicy.forAct ActorRef.Agent false) BlockStdin.Closed "nobody is at the agent's keyboard unless it says it will be"
            Expect.equal (BlockStdinPolicy.forAct ActorRef.Agent true) BlockStdin.Terminal "asked for, so the prompt is its to answer"
            for author in [ PeerRef ada; UserRef (UserId.create "u1" |> expect); ActorRef.System; ActorRef.Session; ActorRef.Configured (RepoRef.create "octo/hello" |> expect) ] do
                for asked in [ false; true ] do
                    Expect.equal (BlockStdinPolicy.forAct author asked) BlockStdin.Terminal (sprintf "%A keeps the terminal, asked or not" author)
    ]

let private markTests =
    testList "Terminal marks" [
        testCase "our marks are recognised and taken out of the output" <| fun () ->
            let marks, output, carry = scan1 (mark "C" + "hello" + mark "D;0")
            Expect.equal marks [ MarkCommandStart; MarkCommandDone 0 ] "both marks are read"
            Expect.equal output "hello" "and neither reaches the transcript"
            Expect.equal carry "" "nothing is left over"

        testCase "a mark WITHOUT our nonce is output, not a mark" <| fun () ->
            // The forgery case, and the reason the nonce exists. These bytes arrive from a
            // file someone printed, a build log, a filename — anything the terminal displays
            // that we did not write. Treating them as marks would close the running block
            // early with an exit code nobody produced.
            let marks, output, _ = scan1 (foreign "D;0")
            Expect.isEmpty marks "no mark is taken from it"
            Expect.equal output (foreign "D;0") "the bytes pass through verbatim, as output"

        testCase "a mark with the WRONG nonce is output too" <| fun () ->
            let marks, output, _ = scan1 ("]133;D;0;y=guessed")
            Expect.isEmpty marks "a guessed nonce is not our nonce"
            Expect.equal output "]133;D;0;y=guessed" "so it is just bytes"

        testCase "`cat` of a crafted file cannot forge a completion" <| fun () ->
            // The end-to-end shape of the attack: real output around a plausible-looking
            // mark. The block must not close, and the file's contents must survive intact
            // for whoever reads the transcript afterwards.
            let crafted = "build ok\n" + foreign "D;0" + "\nmore output"
            let marks, output, _ = scan1 crafted
            Expect.isEmpty marks "nothing is taken as a completion"
            Expect.equal output crafted "and the file reads back exactly as it was printed"

        testCase "a mark split across two chunks is still one mark" <| fun () ->
            // A pty delivers whatever the kernel had, so a mark can and will arrive in two
            // reads. Scanning each chunk alone would both miss the mark and leave half an
            // escape sequence in the transcript.
            let whole = mark "D;7"
            let first = whole.Substring (0, 8)
            let second = whole.Substring 8
            let marks1, out1, carry1 = scan3 "" ("x" + first)
            Expect.isEmpty marks1 "the first half is not a mark yet"
            Expect.equal out1 "x" "and the fragment is not emitted as output"
            let marks2, out2, carry2 = scan3 carry1 (second + "y")
            Expect.equal marks2 [ MarkCommandDone 7 ] "the halves join into one mark"
            Expect.equal out2 "y" "with only the real output around it"
            Expect.equal carry2 "" "and nothing left hanging"

        testCase "a bare prefix at the end of a chunk is carried, not printed" <| fun () ->
            let marks, output, carry = scan1 "done]133"
            Expect.isEmpty marks "not a mark yet"
            Expect.equal output "done" "the fragment is held back"
            Expect.equal carry "]133" "to be finished by the next chunk"

        testCase "both terminators are accepted, because a shell may print either" <| fun () ->
            let withSt = "]133;D;3;y=" + nonce + "\\"
            let marks, output, _ = scan1 withSt
            Expect.equal marks [ MarkCommandDone 3 ] "ST terminates a mark as well as BEL"
            Expect.equal output "" "and is stripped with it"

        testCase "an unreadable exit code still closes the block" <| fun () ->
            // Better than leaving a block open for ever over an unparseable integer: the
            // shell said the command ended and it held the nonce, so it ended.
            let marks, _, _ = scan1 (mark "D;notanumber")
            Expect.equal marks [ MarkCommandDone -1 ] "reported as 'the OS gave us none'"

        testCase "the prompt mark is what the open-probe waits for" <| fun () ->
            let marks, _, _ = scan1 (mark "A")
            Expect.equal marks [ MarkPromptStart None ] "A is the handshake that instrumentation took"

        testCase "a prompt mark carries the cycle it was printed for" <| fun () ->
            let marks, _, _ = scan1 (mark "A;n=7")
            Expect.equal marks [ MarkPromptStart (Some 7) ] "the cycle a redraw repeats"

        // bash with `promptvars` off prints the arithmetic unexpanded, the same text on every
        // prompt; read as one cycle, every prompt after the first would be a redraw.
        testCase "a cycle that is not a number is no cycle" <| fun () ->
            let marks, _, _ = scan1 (mark "A;n=$((__y_p+=1))")
            Expect.equal marks [ MarkPromptStart None ] "a prompt, counted as before"

        // A shell mid-command is not at a prompt anybody can type at, and reading its `PS2`
        // as an `A` would settle a block whose line it has not finished reading.
        testCase "a continuation prompt's mark is not the prompt mark" <| fun () ->
            let marks, _, _ = scan1 (mark "A;k=s")
            Expect.equal marks [ MarkContinuationPrompt ] "PS2 is told from PS1"

        // The count of lines against prompts (`PromptLedger`) holds only if EVERY prompt is
        // marked: a dialect whose continuation went unmarked would drift by one on each
        // multi-line block, and every agent block is one.
        testCase "every dialect marks its continuation prompt" <| fun () ->
            for dialect in [ "bash"; "zsh"; "sh" ] do
                match Marks.rcFor dialect nonce with
                | Some instrumentation ->
                    Expect.stringContains instrumentation.Rc "PS2=" (sprintf "%s arms PS2" dialect)
                    Expect.stringContains instrumentation.Rc "133;A;k=s;y=" (sprintf "%s marks it as a continuation" dialect)
                | None -> failwithf "%s has instrumentation" dialect

        testCase "the rc payload carries the nonce and reads $? first" <| fun () ->
            // Two properties of the emitted shell, both of which are silent when wrong.
            for shell in [ "bash"; "zsh" ] do
                let rc = (Marks.rcFor shell nonce |> Option.get).Rc
                Expect.isTrue (rc.Contains ("y=" + nonce)) (sprintf "%s marks carry the nonce" shell)
                Expect.isTrue (rc.Contains "__y_code=$?") (sprintf "%s captures $? as the first statement" shell)
                Expect.isTrue (rc.Contains "command -p") (sprintf "%s resolves binaries off a clobbered PATH" shell)
                for line in rc.Split '\n' do
                    Expect.isTrue (line.StartsWith " ") (sprintf "%s keeps its bootstrap out of history: %s" shell line)

        testCase "every dialect turns history expansion off before any other line" <| fun () ->
            // Expansion happens as a line is read, so it is off for every line after the
            // first only if the first is what turns it off. On, a `!` in a block's double
            // quotes discards the line and no start mark ever comes. sh asks first because
            // dash refuses `-H` and bash-as-sh still expands an unquoted `!word`.
            for shell, off in [ "bash", " set +H"; "zsh", " unsetopt BANG_HIST"; "sh", " [ -n \"$BASH_VERSION\" ] && set +H" ] do
                let first = (Marks.rcFor shell nonce |> Option.get).Rc.Split('\n').[0]
                Expect.equal first off (sprintf "%s's rc opens by turning history expansion off" shell)

        testCase "a shell we cannot instrument says so rather than guessing" <| fun () ->
            Expect.isNone (Marks.rcFor "fish" nonce) "fish is not one of the three yet"
            Expect.isNone (Marks.rcFor "" nonce) "and neither is nothing"
            Expect.isSome (Marks.rcFor "sh" nonce) "a POSIX sh rides its marks in PS1"

        testCase "every dialect marks a command's start, and sh does it from the line" <| fun () ->
            // What the drain gates block-completion on, what the integration detector waits
            // for, and where a block's output begins. bash and zsh have a hook to print `C`
            // from; a POSIX sh has none, so its line carries a call that prints it — and
            // hands `$?` through, because the command after it may be `echo $?`.
            for shell in [ "bash"; "zsh" ] do
                Expect.isTrue ((Marks.rcFor shell nonce |> Option.get).Rc.Contains ("\\033]133;C;y=" + nonce + "\\007"))
                    (sprintf "%s's hook prints C" shell)
            let sh = (Marks.rcFor "sh" nonce |> Option.get).Rc
            Expect.isTrue (sh.Contains ("__y_c() { __y_r=$?; command -p printf '\\033]133;C;y=" + nonce + "\\007'; return $__y_r; }"))
                (sprintf "sh defines the start mark as a function that keeps $?, got: %s" sh)
            Expect.equal (Marks.lineFor "sh" BlockStdin.Terminal BlockEnv.none "echo $?") "__y_c; echo $?" "and a block's line calls it first"
            Expect.equal (Marks.lineFor "dash" BlockStdin.Terminal BlockEnv.none "ls # note\nmore") "__y_c; ls # note\nmore"
                "as a prefix, so a comment and a second line are untouched"
            Expect.equal (Marks.lineFor "sh" BlockStdin.Closed BlockEnv.none "cat") "{ __y_c; cat\n} </dev/null"
                "inside the stdin wrapper, so the mark prints with the redirection in place"
            for shell in [ "bash"; "zsh" ] do
                Expect.equal (Marks.lineFor shell BlockStdin.Terminal BlockEnv.none "echo hi") "echo hi" (sprintf "%s types the command as written" shell)
                Expect.equal (Marks.lineFor shell BlockStdin.Closed BlockEnv.none "echo hi") (BlockStdin.wrap BlockStdin.Closed "echo hi")
                    (sprintf "%s wraps for stdin and nothing more" shell)

        testCase "every dialect defines the function a block is lent through, as one copy" <| fun () ->
            for shell in [ "bash"; "zsh"; "sh" ] do
                let rc = (Marks.rcFor shell nonce |> Option.get).Rc
                Expect.isTrue (rc.Contains (" " + Marks.envFunction)) (sprintf "%s's rc defines __y_env" shell)
            Expect.isTrue (Marks.envFunction.StartsWith "__y_env() { __y_r=$?;") "which reads $? first, like __y_c"
            Expect.isTrue (Marks.envFunction.EndsWith "return $__y_r; }") "and hands it back"

        testCase "a block's line exports what it was lent, quoted for the shell, before the command" <| fun () ->
            let lent =
                { BlockEnv.GitConfig = Some ("http.http://gw:1/.extraheader", "X-Yession-Loan: t1")
                  BlockEnv.Vars = [ "GIT_AUTHOR_NAME", Some "Ada O'Lovelace"; "GIT_COMMITTER_EMAIL", None ] }
            let expected =
                "__y_env '+http.http://gw:1/.extraheader=X-Yession-Loan: t1' 'GIT_AUTHOR_NAME=Ada O'\\''Lovelace' '-GIT_COMMITTER_EMAIL'; "
            Expect.equal (Marks.envLine lent) expected "git config as +key=value, a value to export, a name to unset — each one word"
            Expect.equal (Marks.lineFor "bash" BlockStdin.Terminal lent "git push") (expected + "git push") "bash: the loan, then the command"
            Expect.equal (Marks.lineFor "sh" BlockStdin.Terminal lent "git push") (expected + "__y_c; git push") "sh: the loan, then the start mark, then the command"
            Expect.equal
                (Marks.lineFor "sh" BlockStdin.Closed lent "git push")
                ("{ " + expected + "__y_c; git push\n} </dev/null")
                "inside the stdin wrapper with the rest"

        testCase "a block lent nothing is typed as written, and its own process is handed nothing extra" <| fun () ->
            Expect.equal (Marks.envLine BlockEnv.none) "" "no call for no loan"
            Expect.equal (Marks.spawnLineFor BlockStdin.Terminal BlockEnv.none "echo hi") "echo hi" "the degraded path likewise"

        testCase "a block as its own process defines the function in the line it is handed" <| fun () ->
            // No rc was typed at a process that IS the block, so the definition rides in
            // the one line `sh -c` gets.
            let lent = { BlockEnv.GitConfig = None; BlockEnv.Vars = [ "GIT_AUTHOR_NAME", Some "Ada" ] }
            Expect.equal
                (Marks.spawnLineFor BlockStdin.Closed lent "git commit")
                ("{ " + Marks.envFunction + "; __y_env 'GIT_AUTHOR_NAME=Ada'; git commit\n} </dev/null")
                "defined, called, then the command, all inside the wrapper"

        testCase "a scan keeps output and marks in the order the shell printed them" <| fun () ->
            // A command's last line, the `D` that ends its block and the next prompt can all
            // arrive in one read. Recorded in order, the line lands inside the block and the
            // prompt outside it; the old two-valued scan put the prompt in the block.
            let scanned, carry = Marks.scan nonce "" ("last\r\n" + mark "D;0" + mark "A" + "$ ")
            Expect.equal scanned [ Printed "last\r\n"; Marked (MarkCommandDone 0); Marked (MarkPromptStart None); Printed "$ " ]
                "each piece on its own side of the marks"
            Expect.equal carry "" "nothing hangs"

        testCase "a POSIX sh emits both its marks through printf" <| fun () ->
            // The one that was silently wrong on every box that ships. PS1 is expanded by the
            // SHELL, and interpreting a `\033` in a prompt is a bash extension dash lacks — so
            // a mark left as literal text never reached us from Debian's `/bin/sh`, the probe
            // never saw its `A`, and every terminal there fell back to a process per block.
            let prompt =
                (Marks.rcFor "sh" nonce |> Option.get).Rc.Split '\n'
                |> Array.find (fun line -> line.StartsWith " PS1=")
            Expect.isFalse (prompt.Contains "\\007'") "no mark is left outside the printf for the shell to expand"
            let outside =
                match List.ofArray (prompt.Split "$(command -p printf ") with
                | head :: substitutions -> head + String.concat "" (substitutions |> List.map (fun s -> s.Substring (s.IndexOf ')' + 1)))
                | [] -> prompt
            Expect.isFalse (outside.Contains "\\0") "and no escape is outside a printf substitution"

        testCase "a POSIX sh brackets its prompt marks so readline gives them no width" <| fun () ->
            // The failure this pins was invisible to every fixture with a short nonce.
            // bash-as-sh prints PS1 through readline, which measures a prompt by its bytes
            // unless told which to ignore: two marks with a UUID nonce are wider than an
            // 80-column terminal, so readline wrapped the prompt — typing a line break into
            // the middle of the `A` mark. `\001`/`\002` are readline's own ignore markers
            // (what bash's `\[`/`\]` become), and they have to enclose EVERYTHING printf
            // prints, or what is outside still counts.
            let rc = (Marks.rcFor "sh" nonce |> Option.get).Rc
            let printed = rc.Substring (rc.IndexOf "printf \"" + 8)
            let printed = printed.Substring (0, printed.IndexOf "\"")
            Expect.isTrue (printed.StartsWith "\\001\\033]133;") "the ignore-start bracket opens the printed text"
            Expect.isTrue (printed.EndsWith "\\007\\002") "and the ignore-end bracket closes it after the last mark"

        testCase "the readline brackets are stripped with a mark of ours and left with a foreign one" <| fun () ->
            // A shell without readline (dash) prints the brackets as bytes. Around our mark
            // they are protocol and come off with it; around anyone else's they are output.
            let marks, output, carry = scan1 ("out\u0001" + mark "D;0" + mark "A" + "\u0002")
            Expect.equal marks [ MarkCommandDone 0; MarkPromptStart None ] "both marks are read"
            Expect.equal output "out" "and neither bracket reaches the transcript"
            Expect.equal carry "" "nothing hangs"
            let _, foreignOut, _ = scan1 ("\u0001" + foreign "A" + "\u0002")
            Expect.equal foreignOut ("\u0001" + foreign "A" + "\u0002") "a foreign mark keeps its brackets, verbatim"

        testCase "an opening bracket split from its mark is carried with it" <| fun () ->
            // The pty can hand over the `\001` in one read and the mark in the next; a
            // bracket emitted as output on the first read would be a stray byte the next
            // read cannot take back.
            let marks1, out1, carry1 = scan3 "" "x\u0001"
            Expect.isEmpty marks1 "not a mark yet"
            Expect.equal out1 "x" "the bracket is held back"
            let marks2, out2, carry2 = scan3 carry1 (mark "A" + "\u0002y")
            Expect.equal marks2 [ MarkPromptStart None ] "the mark arrives whole"
            Expect.equal out2 "y" "with both brackets gone"
            Expect.equal carry2 "" "and nothing left hanging"
            let marks3, out3, carry3 = scan3 "" ("x\u0001" + (mark "A").Substring (0, 6))
            Expect.isEmpty marks3 "a truncated mark is not one yet"
            Expect.equal out3 "x" "and its bracket travels with the fragment"
            Expect.equal carry3 ("\u0001" + (mark "A").Substring (0, 6)) "to be finished by the next chunk"

        testCase "a bash with no readline prints its own bracket literally, and that is stripped too" <| fun () ->
            // bash's PS1 carries `\[ … \]` around a mark; readline turns that into the
            // \001/\002 bytes above, but a bash built without readline (nixpkgs' plain
            // `bash`, as against `bashInteractive`) does not know the escape and leaves
            // it exactly as written — the two literal characters `\` and `[` (or `]`),
            // visibly, around every mark on every prompt.
            let marks, output, carry = scan1 ("out\\[" + mark "D;0" + mark "A" + "\\]")
            Expect.equal marks [ MarkCommandDone 0; MarkPromptStart None ] "both marks are read"
            Expect.equal output "out" "and neither literal bracket reaches the transcript"
            Expect.equal carry "" "nothing hangs"
            let _, foreignOut, _ = scan1 ("\\[" + foreign "A" + "\\]")
            Expect.equal foreignOut ("\\[" + foreign "A" + "\\]") "a foreign mark keeps its literal brackets, verbatim"

        testCase "a bash bracket split from its mark is carried with it" <| fun () ->
            // The pty can hand over the `\` in one read and the `[` with the mark in the
            // next; held back whole, the same way a split `\001` is.
            let marks1, out1, carry1 = scan3 "" "x\\"
            Expect.isEmpty marks1 "not a mark yet, not even a bracket yet"
            Expect.equal out1 "x" "the lone backslash is held back, in case it is one of ours"
            let marks2, out2, carry2 = scan3 carry1 ("[" + mark "A" + "\\]y")
            Expect.equal marks2 [ MarkPromptStart None ] "the mark arrives whole"
            Expect.equal out2 "y" "with both brackets gone"
            Expect.equal carry2 "" "and nothing left hanging"
    ]

/// Which line a prompt answers, and what the shell said before it — the two things a refused
/// line is read off.
let private promptAnswerTests =
    let bashRc = Marks.rcFor "bash" nonce |> Option.get
    testList "What a prompt answers" [
        // bash arms `PS1` and then types two more rc lines, each answered by a marked prompt
        // that lands AFTER the probe has called the terminal ready.
        testCase "the bootstrap's leftover prompts come before the first block's" <| fun () ->
            let ready = PromptLedger.opened bashRc |> PromptLedger.prompted
            let handed = PromptLedger.handed 1 ready
            Expect.isFalse (PromptLedger.reaches 1 handed) "the next prompt is the rc's, not the block's"
            let leftovers = handed |> PromptLedger.prompted |> PromptLedger.prompted
            Expect.isTrue (PromptLedger.reaches 1 leftovers) "and once they are in, the next is the block's"

        // A refused brace group draws two: one for its first line, one for the `}` that
        // closes it, which a shell that refused the first reads afresh and refuses as well.
        testCase "a two-line block is answered only by its second prompt" <| fun () ->
            let first = PromptLedger.Owed 0 |> PromptLedger.handed 2 |> PromptLedger.prompted
            Expect.isFalse (PromptLedger.caughtUp first) "a prompt is still owed"
            Expect.isTrue (PromptLedger.caughtUp (PromptLedger.prompted first)) "until the second"

        // A person holding the terminal presses Enter at their own prompt; nobody typed that
        // line for a block, and it must not answer the next one.
        testCase "a prompt nobody typed for is not borrowed against the next line" <| fun () ->
            let after = PromptLedger.Owed 0 |> PromptLedger.prompted |> PromptLedger.handed 1
            Expect.isFalse (PromptLedger.caughtUp after) "the next line is still owed its own"

        testCase "after a re-arm, no prompt can be matched to a line" <| fun () ->
            let after = PromptLedger.Unknown |> PromptLedger.handed 1 |> PromptLedger.prompted
            Expect.isFalse (PromptLedger.caughtUp after) "nothing is known to be answered"
            Expect.isFalse (PromptLedger.reaches 1 after) "nor which line a prompt is for"

        // The shell's echo of the line is ours, not its: quoted, the loan in it was most of
        // what a fact used to carry, and the actual reason was what got cut.
        testCase "what a refused line said leaves out the shell's echo of it" <| fun () ->
            let said =
                LineAnswer.start "echo (" BlockEnv.none nonce
                |> LineAnswer.printed "\u0007echo (\r\nbash: syntax error near unexpected token `newline'\r\n"
                |> LineAnswer.answered
                |> LineAnswer.words
            Expect.equal said "bash: syntax error near unexpected token `newline'" "the shell's words, and only those"

        testCase "a refused two-line block is quoted for its first refusal, not its closing brace's" <| fun () ->
            let said =
                LineAnswer.start "{ echo (\n} </dev/null" BlockEnv.none nonce
                |> LineAnswer.printed "{ echo (\r\nbash: syntax error near unexpected token `newline'\r\n"
                |> LineAnswer.answered
                |> LineAnswer.printed "$ } </dev/null\r\nbash: syntax error near unexpected token `}'\r\n"
                |> LineAnswer.answered
                |> LineAnswer.words
            Expect.stringContains said "`newline'" "what was wrong with the command"
            Expect.isFalse (said.Contains "`}'") "not the error our own wrapper drew"

        testCase "what a refused line said never carries what the block was lent" <| fun () ->
            let lent : BlockEnv = { GitConfig = None; Vars = [ "GIT_TOKEN", Some "loan-secret-1" ] }
            let line = Marks.lineFor "bash" BlockStdin.Terminal lent "echo \"!p\""
            let said =
                LineAnswer.start line lent nonce
                // Behind something that makes the echo NOT a line the stripping recognises, so
                // the loan is still in what came back and only the redaction stands between.
                |> LineAnswer.printed ("#" + line + "\r\nbash: !p: event not found\r\n")
                |> LineAnswer.answered
                |> LineAnswer.words
            Expect.stringContains said "event not found" "the reason survives"
            Expect.isFalse (said.Contains "loan-secret-1") "and the loan does not"

        testCase "what a shell said never carries the terminal's nonce" <| fun () ->
            let answer =
                LineAnswer.start "ls" BlockEnv.none nonce
                |> LineAnswer.printed (" PS1='\\[\\033]133;A;y=" + nonce + "\\007\\]'\r\n")
            Expect.isFalse ((LineAnswer.evidence answer).Contains nonce) "not as evidence"
            Expect.isFalse ((LineAnswer.words answer).Contains nonce) "nor as words"

        // The real session's: a long echo, the loan inside it, and the error at the end. Bounded
        // from the front, the echo spent the budget and the error was cut.
        testCase "the evidence keeps the end of what the shell said" <| fun () ->
            let lent : BlockEnv = { GitConfig = None; Vars = [ "GIT_TOKEN", Some (String.replicate 600 "s") ] }
            let line = Marks.lineFor "bash" BlockStdin.Terminal lent ("echo " + String.replicate 400 "x")
            let evidence =
                LineAnswer.start line lent nonce
                |> LineAnswer.printed (line + "\r\nbash: !p: event not found\r\n")
                |> LineAnswer.evidence
            Expect.stringContains evidence "event not found" "the shell's last word is kept"
            Expect.isTrue (evidence.Length <= LineAnswer.cap) "and the whole is still bounded"

        testCase "the loan is taken out before the evidence is bounded" <| fun () ->
            // Redacted after bounding, a secret cut at the edge of the window would survive
            // in part — and a long one would spend the budget the error needed.
            let secret = String.replicate 2000 "s"
            let lent : BlockEnv = { GitConfig = None; Vars = [ "GIT_TOKEN", Some secret ] }
            let evidence =
                LineAnswer.start "ls" lent nonce
                |> LineAnswer.printed ("GIT_TOKEN=" + secret + "\r\nbash: oops\r\n")
                |> LineAnswer.evidence
            Expect.isFalse (evidence.Contains "sss") "no part of the loan"
            Expect.stringContains evidence "GIT_TOKEN=" "and the text around it intact"
    ]

// --- The headless emulator (Plan 13, stage 2b) -------------------------------------------

let private emulatorTests =
    testList "Terminal emulator" [
        testCaseAsync "folding a transcript through a fresh emulator reproduces the screen" <|
            async {
                // THE property stage 2d rests on. A joining peer is sent a snapshot instead
                // of every byte the terminal ever printed, and that is only sound if the
                // screen is a pure function of the output records — same bytes, same order,
                // same screen. If this ever fails, a snapshot and a replay show two
                // different terminals and the transcript stops being the authority.
                let output = [ "hello\r\n"; "[31mred[0m "; "and\tmore\r\n"; "[1mbold[0m" ]
                let live = Yession.Host.Emulator.openEmulator 80 24
                for chunk in output do live.Write chunk
                let fresh = Yession.Host.Emulator.openEmulator 80 24
                for chunk in output do fresh.Write chunk
                let! liveScreen = live.Serialize ()
                let! freshScreen = fresh.Serialize ()
                // Asserted non-empty first, because the interesting way for this test to
                // fail is to pass: `write` is asynchronous, so serializing without waiting
                // compares one blank screen to another and proves nothing at all.
                Expect.isTrue (liveScreen.Contains "bold") "the screen was actually drawn before it was read"
                Expect.equal freshScreen liveScreen "same bytes, same screen"
                live.Dispose ()
                fresh.Dispose ()
            }

        testCaseAsync "the screen is a projection, and the transcript is not" <|
            async {
                // Why both records exist. A carriage return overwrites what was printed, so
                // the SCREEN loses it while the transcript still has every byte — which is
                // exactly why the audit trail is the stream and never the rendered buffer.
                let emulator = Yession.Host.Emulator.openEmulator 80 24
                emulator.Write "secret\rpublic"
                let! screen = emulator.Serialize ()
                Expect.isFalse (screen.Contains "secret") "the overwritten text is gone from the screen"
                Expect.isTrue (screen.Contains "public") "what remains is what was drawn last"
                emulator.Dispose ()
            }

        testCaseAsync "cursor movement is applied, not recorded literally" <|
            async {
                let emulator = Yession.Host.Emulator.openEmulator 80 24
                emulator.Write "abc[2DX"
                let! screen = emulator.Serialize ()
                Expect.isTrue (screen.Contains "aXc") "the cursor moved back two and overwrote"
                emulator.Dispose ()
            }

        testCaseAsync "a resize keeps the screen usable" <|
            async {
                let emulator = Yession.Host.Emulator.openEmulator 80 24
                emulator.Write "hello"
                emulator.Resize 120 40
                let! screen = emulator.Serialize ()
                Expect.isTrue (screen.Contains "hello") "content survives a resize"
                emulator.Dispose ()
            }

        // Where the cursor stands, in the terms a renderer of the serialization can use: the
        // line `Ansi.parse` makes of it, and the column along that line.
        testCaseAsync "a screen's cursor is placed in the lines its serialization parses into" <|
            async {
                let emulator = Yession.Host.Emulator.openEmulator 80 24
                emulator.Write "$ ls\r\na b\r\n$ echo hi\u001b[4D"
                let! screen = emulator.Screen ()
                emulator.Dispose ()
                Expect.equal screen.Cursor (Some { ScreenCursor.Line = 2; ScreenCursor.Column = 5 }) "third line, on the o"
            }

        testCaseAsync "a row the emulator wrapped carries the cursor along the line it continues" <|
            async {
                let emulator = Yession.Host.Emulator.openEmulator 20 5
                emulator.Write ("$ " + String.replicate 30 "x")
                let! screen = emulator.Screen ()
                emulator.Dispose ()
                Expect.equal screen.Cursor (Some { ScreenCursor.Line = 0; ScreenCursor.Column = 32 }) "one line, written unbroken"
            }

        testCaseAsync "the alternate screen places no cursor" <|
            async {
                // Its serialization follows the normal screen's and parses as a continuation
                // of it, so there is no line of it a caret could honestly stand on.
                let emulator = Yession.Host.Emulator.openEmulator 80 24
                emulator.Write "$ vim\r\n\u001b[?1049h\u001b[H~ notes"
                let! screen = emulator.Screen ()
                emulator.Dispose ()
                Expect.equal screen.Cursor None "none drawn"
            }

        testCase "a command that claims no width is a command that resizes nothing" <| fun () ->
            // The agent's commands carry no size, and neither does a person whose terminals
            // column is shut. `None` has to mean "leave it alone" rather than "use the
            // default", or every agent command would drag a shared terminal back to 80x24
            // under whoever had just widened it.
            Expect.equal (Size.parse "") None "nothing is not a size"
            Expect.equal Size.default' { Cols = 80; Rows = 24 } "and what a terminal opens at is 80x24"

        testCase "an unusable size is refused, never rounded into a broken terminal" <| fun () ->
            // The size rides an entry in a doc shared with peers we do not control, and a
            // zero-column terminal is not a small terminal — it is one nothing can render.
            Expect.isFalse (Size.isValid { Cols = 0; Rows = 24 }) "no columns is not a size"
            Expect.isFalse (Size.isValid { Cols = 80; Rows = -1 }) "nor are negative rows"
            Expect.isTrue (Size.isValid Size.default') "the default is always valid"

        testCase "a size round-trips through the record a transcript writes it as" <| fun () ->
            // The two halves of this run in different processes — the Session writes
            // the record when it resizes a pty, a browser reads it to reshape the emulator
            // composing that terminal's screen — so the format is only ever right if one of
            // them cannot drift from the other.
            let size = { Cols = 132; Rows = 43 }
            Expect.equal (Size.format size) "132x43" "the asciicast `r` payload"
            Expect.equal (Size.parse (Size.format size)) (Some size) "and it reads back"

        testCase "a resize payload that is not a size is skipped, never guessed at" <| fun () ->
            // A transcript is replayed by clients that did not write it, so an unreadable
            // record is one to step over — the alternative is a screen reshaped to a number
            // nobody wrote.
            Expect.equal (Size.parse "") None "nothing is not a size"
            Expect.equal (Size.parse "80") None "one dimension is not a size"
            Expect.equal (Size.parse "80x24x2") None "nor are three"
            Expect.equal (Size.parse "eighty x twenty-four") None "nor words"
            Expect.equal (Size.parse "0x24") None "nor a dimension nothing can render"

        testCaseAsync "the no-op emulator answers everything without keeping a screen" <|
            async {
                // A host with no emulator still runs terminals; only the join snapshot is
                // missing. Same declare-and-skip honesty a backend without a pty gets.
                Emulator.none.Write "anything"
                Emulator.none.Resize 10 10
                let! screen = Emulator.none.Serialize ()
                Expect.equal screen "" "it keeps nothing, and says so"
                Emulator.none.Dispose ()
            }
    ]

// --- Rejection as an answer (Plan 13, stage 2a) ------------------------------------------

let private rejectedEvent (id: TerminalId) (q: string) (b: string) (by: PeerId) (reason: string option) =
    SessionEvent.TerminalCommandRejected
        { TerminalId = id
          QueueId = queue q
          BlockId = block b
          Authority = agentForAda
          RejectedBy = PeerRef by
          Description = None
          Command = "rm -rf /"
          Reason = reason
          ToolUseId = None }

let private rejectionTests =
    testList "Terminal rejection" [
        // The verdict itself comes from the classifier now (Plan 23), inside the run —
        // what these pin is the RECORD: the event anchors exactly-once, folds legibly,
        // and survives its wire form, whoever the rejecter was.

        testCase "a rejected QueueId folds into the consumed set, so it can never run after" <| fun () ->
            let consumed = rejectedEvent terminalA "a1" "1" bob None |> TerminalQueueDrain.consumedOf
            Expect.equal consumed (Some "q-a1") "the rejection is the exactly-once anchor"
            let plan =
                planWith (Set.singleton "q-a1") Set.empty allOpen
                    [ entry "a1" terminalA agentForAda 1.0 ]
            Expect.isEmpty plan.Ready "an entry already refused in the log never runs"
            Expect.equal
                (plan.Removals |> List.map QueueId.value)
                [ "q-a1" ]
                "it is simply swept out of the doc"

        testCase "the projection shows the refusal in line, with who and why" <| fun () ->
            let proj =
                fold
                    [ opened terminalA "build"
                      started terminalA "1" "make" 0
                      completed terminalA "1" (CommandSucceeded 0) 3
                      rejectedEvent terminalA "a1" "2" bob (Some "not on prod") ]
            let view = Projection.tryFind terminalA proj |> Option.get
            Expect.equal (view.Blocks |> List.map (fun b -> b.Command)) [ "make"; "rm -rf /" ] "beside what did run"
            let refusal = view.Blocks |> List.last
            Expect.equal refusal.Status (BlockRejected (PeerRef bob, Some "not on prod")) "named, with the reason"
            Expect.equal (Authority.author refusal.Authority) ActorRef.Agent "and whose command it was"
            Expect.equal (refusal.FromSeq, refusal.ToSeq) (0, Some 0) "an empty range, because it produced nothing"

        testCase "a block started when the log stamped its start" <| fun () ->
            let ranAt = DateTimeOffset (2026, 8, 2, 9, 30, 0, TimeSpan.Zero)
            let proj =
                Projection.applyEvent
                    (fold [ opened terminalA "build" ])
                    ranAt
                    (started terminalA "1" "make" 0)
            let block = (Projection.tryFind terminalA proj |> Option.get).Blocks |> List.exactlyOne
            Expect.equal block.StartedAt ranAt "the moment on its start"

        testCase "the rejection fold is idempotent, so overlapping pages are safe" <| fun () ->
            let events = [ opened terminalA "build"; rejectedEvent terminalA "a1" "2" bob None ]
            let twice = fold (events @ events)
            Expect.equal
                (List.length (Projection.tryFind terminalA twice |> Option.get).Blocks)
                1
                "a replayed refusal is not a second block"

        testCase "the event round-trips" <| fun () ->
            let event = rejectedEvent terminalA "a1" "2" bob (Some "not on prod")
            let encoded = Codec.toString Events.sessionEvent event
            match Codec.fromString Events.sessionEvent encoded with
            | Ok decoded -> Expect.equal decoded event "actor, reason and command all survive"
            | Error e -> failwith e
    ]

// --- The agent's terminal digest (Plan 13, stage 3a) -------------------------------------

// --- Live mode: leases, the flip, and the drain gate (Plan 13, stage 2e) -----------------

/// A fixed instant for the lease transitions: none of them reads the clock for a decision —
/// only the idle timeout does, and it gets its own tests.
let private at0 = System.DateTimeOffset (2026, 8, 7, 0, 0, 0, System.TimeSpan.Zero)

let private leaseTests =
    testList "Terminal leases" [
        testCase "taking an unheld terminal writes one event; re-taking it writes none" <| fun () ->
            let events, leases = TerminalLeases.take terminalA (PeerRef ada) false at0 0 TerminalLeases.empty
            Expect.equal (List.length events) 1 "one take"
            Expect.equal (TerminalLeases.holderOf terminalA leases) (Some (PeerRef ada)) "ada holds it"
            // Not a steal from yourself. A client re-sending the frame must not fill the log.
            let again, _ = TerminalLeases.take terminalA (PeerRef ada) false at0 0 leases
            Expect.isEmpty again "re-taking your own lease records nothing"

        testCase "a steal ENDS the old lease before it starts the new one" <| fun () ->
            let _, held = TerminalLeases.take terminalA (PeerRef ada) false at0 0 TerminalLeases.empty
            let events, leases = TerminalLeases.take terminalA (PeerRef bob) false at0 7 held
            Expect.equal
                events
                [ SessionEvent.TerminalLeaseReleased
                    { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseStolen (PeerRef bob); ToSeq = 7 }
                  SessionEvent.TerminalLeaseTaken { TerminalId = terminalA; By = PeerRef bob; FromSeq = 7 } ]
                "the release names who took it, and comes first; the two stretches abut at one seq"
            Expect.equal (TerminalLeases.holderOf terminalA leases) (Some (PeerRef bob)) "bob holds it now"
            // Folded in that order, a reader never sees two holders — and never none.
            let proj = fold [ opened terminalA "build"; yield! events ]
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.bind (fun t -> t.Lease))
                (Some (PeerRef bob))
                "the projection agrees"

        testCase "only the holder can release; a non-holder's release is not an event" <| fun () ->
            let _, held = TerminalLeases.take terminalA (PeerRef ada) false at0 0 TerminalLeases.empty
            let events, leases = TerminalLeases.release terminalA (PeerRef bob) 9 held
            Expect.isEmpty events "bob cannot release ada's lease"
            Expect.equal (TerminalLeases.holderOf terminalA leases) (Some (PeerRef ada)) "and ada still holds it"
            let events, leases = TerminalLeases.release terminalA (PeerRef ada) 9 held
            Expect.equal
                events
                [ SessionEvent.TerminalLeaseReleased
                    { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseReleased; ToSeq = 9 } ]
                "the holder's release is recorded as one, and bounds the stretch it ends"
            Expect.isEmpty (TerminalLeases.held leases) "and the terminal is free"

        testCase "a dropped peer's leases end, and only that peer's" <| fun () ->
            let _, leases = TerminalLeases.take terminalA (PeerRef ada) false at0 0 TerminalLeases.empty
            let _, leases = TerminalLeases.take terminalB (PeerRef bob) false at0 0 leases
            let events, leases = TerminalLeases.peerGone ada (fun _ -> 4) leases
            Expect.equal
                events
                [ SessionEvent.TerminalLeaseReleased
                    { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseHolderGone; ToSeq = 4 } ]
                "the reason says nobody decided anything"
            Expect.equal (TerminalLeases.held leases) (Set.singleton (TerminalId.value terminalB)) "bob's is untouched"

        testCase "a stale release does not clear the lease it names someone else holding" <| fun () ->
            // The guard that makes the fold independent of which order a steal's two events
            // are appended in: acting on this would drop the lease the take beside it granted.
            let proj =
                fold
                    [ opened terminalA "build"
                      SessionEvent.TerminalLeaseTaken { TerminalId = terminalA; By = PeerRef bob; FromSeq = 0 }
                      SessionEvent.TerminalLeaseReleased
                        { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseStolen (PeerRef bob); ToSeq = 0 } ]
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.bind (fun t -> t.Lease))
                (Some (PeerRef bob))
                "bob still holds it"

        testCase "closing a terminal clears its lease" <| fun () ->
            let proj =
                fold
                    [ opened terminalA "build"
                      SessionEvent.TerminalLeaseTaken { TerminalId = terminalA; By = PeerRef ada; FromSeq = 0 }
                      SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "closed by a peer"; By = None } ]
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.bind (fun t -> t.Lease))
                None
                "a closed terminal has no stdin to hold"
    ]

let private retentionTests =
    testList "Transcript retention (Plan 13, stage 3d; Plan 14, stage 0)" [
        testCase "output is kept up to the cap, then dropped — never renumbered away" <| fun () ->
            // A line index IS a sequence number, so nothing may ever be removed from the front
            // or the middle: that would renumber every block range in the log and every cached
            // chunk. What a ceiling gives up is the NEWEST output, which renumbers nothing.
            let cap = TranscriptRetention.outputCap
            Expect.equal
                (TranscriptRetention.admit 0 "hello")
                { Keep = "hello"; Dropped = 0 }
                "well under the cap, everything is kept"
            Expect.equal
                (TranscriptRetention.admit cap "hello")
                { Keep = ""; Dropped = 5 }
                "at the cap, nothing is kept and the loss is counted"

        testCase "the record that meets the cap is kept in PART, and says how much it lost" <| fun () ->
            // A `Result` could carry the kept part or the dropped count; the boundary record
            // needs both, and reporting only one would be a lie about the other.
            let admission = TranscriptRetention.admit (TranscriptRetention.outputCap - 3) "abcde"
            Expect.equal admission { Keep = "abc"; Dropped = 2 } "three kept, two dropped"

        testCase "closing a terminal takes nothing away from its recording" <| fun () ->
            // Plan 14, stage 0: a recording lives as long as its session does. There is no
            // age at which a closed terminal's transcript is deleted, because the chat now
            // carries a permanent, tappable item for every block — and a chip whose recording
            // a timer deleted underneath it is a dead end rather than an audit trail.
            let dir = sprintf "tests/Yession.Tests/out/.data/retention-%s" (string (System.Guid.NewGuid ()))
            let store = Yession.Host.TranscriptStore.openStore dir
            let transcript = store.Open terminalA { Width = 80; Height = 24; Timestamp = 0L }
            transcript.Append { At = 0.0; Kind = TranscriptOutput; Data = "still here" } |> ignore
            let proj = fold [ opened terminalA "build"; SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "closed by a peer"; By = None } ]
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.map (fun t -> t.IsOpen))
                (Some false)
                "the terminal is closed"
            Expect.isSome (store.BoundsAfter terminalA None) "and its recording is still served"
            Expect.equal
                (store.ReadRange terminalA 0 None |> List.map (fun r -> r.Data))
                [ "still here" ]
                "with every record it held"
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.map (fun t -> t.DroppedBytes))
                (Some 0)
                "and nothing counted as lost"

        testCase "the stated gap is the SAME event the live cap writes" <| fun () ->
            // One mechanism for "the transcript did not keep this", not two. The projection
            // already surfaces it, so a client that could render a truncated terminal renders
            // a forgotten one with no new case.
            let proj =
                fold
                    [ opened terminalA "build"
                      SessionEvent.TerminalTranscriptTruncated
                        { TerminalId = terminalA; BlockId = None; DroppedBytes = 10 }
                      SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "closed by a peer"; By = None }
                      SessionEvent.TerminalTranscriptTruncated
                        { TerminalId = terminalA; BlockId = None; DroppedBytes = 4096 } ]
            Expect.equal
                (Projection.tryFind terminalA proj |> Option.map (fun t -> t.DroppedBytes))
                (Some 4106)
                "both losses accumulate on the one number a reader looks at"
    ]

let private integrationTests =
    testList "Integration lost (Plan 13, stage 2f)" [
        testCase "a terminal that cannot run commands runs nothing" <| fun () ->
            // Typing into an unmarked shell types into whatever reads that pty now — ssh, a
            // REPL — and nothing would say when the command started or finished.
            let entries = [ entry "a1" terminalA byAda 1.0 ]
            let lost = Set.singleton (TerminalId.value terminalA)
            Expect.isEmpty (planLost Set.empty lost allOpen entries).Ready "nothing runs"

        testCase "what is queued on a terminal that cannot run commands is refused — every entry" <| fun () ->
            // Refused rather than held: nobody has to decide later whether an old command is
            // still wanted. Every entry, not just the head, because a refusal waits on nothing.
            let entries = [ entry "a1" terminalA byAda 1.0; entry "a2" terminalA byBob 2.0 ]
            let lost = Set.singleton (TerminalId.value terminalA)
            Expect.equal
                ((planLost Set.empty lost allOpen entries).CannotRun |> List.map (fun (_, e) -> QueueId.value e.QueueId))
                [ "q-a1"; "q-a2" ]
                "both, in queue order"

        testCase "a refusal is not stopped by the block the loss left open" <| fun () ->
            // That block keeps the terminal busy until the shell prompts again; the queue
            // behind it must still hear no, at once.
            let entries = [ entry "a1" terminalA byAda 1.0 ]
            let busyLost = Set.singleton (TerminalId.value terminalA)
            Expect.equal
                ((TerminalQueueDrain.plan Set.empty Set.empty busyLost Set.empty busyLost Set.empty allOpen (queueOf entries)).CannotRun
                 |> List.map (fun (_, e) -> QueueId.value e.QueueId))
                [ "q-a1" ]
                "refused while busy"

        testCase "a terminal whose shell came back runs its queue again" <| fun () ->
            let entries = [ entry "a1" terminalA byAda 1.0 ]
            Expect.equal
                ((planLost Set.empty Set.empty allOpen entries).Ready
                 |> List.map (fun (_, e) -> QueueId.value e.QueueId))
                [ "q-a1" ]
                "what is queued after it is back runs"

        testCase "a command queued on a terminal that cannot run commands is waited on until its refusal lands" <| fun () ->
            // The refusal is a moment away, and it is the answer. Returning a hold instead
            // would answer "waiting" about a command that is about to be refused.
            Expect.equal
                (TerminalCommandWait.step
                    false
                    { TerminalCommandWait.Observation.Block = None
                      TerminalCommandWait.Observation.InQueue = true
                      TerminalCommandWait.Observation.IsHead = true
                      TerminalCommandWait.Observation.Hold = Some TerminalQueueDrain.CannotRunHere
                      TerminalCommandWait.Observation.Interactive = false; AheadOutranDeadline = false })
                TerminalCommandWait.KeepWaiting
                "no answer of its own"

        testCase "the projection remembers, and forgets when the prompt returns" <| fun () ->
            let lost =
                fold
                    [ opened terminalA "build"
                      SessionEvent.TerminalIntegrationLost { TerminalId = terminalA; BlockId = Some (block "1"); Evidence = None; Refused = [] } ]
            Expect.isTrue
                (Projection.tryFind terminalA lost |> Option.exists (fun t -> Option.isSome t.Lost))
                "every client sees it, because it is an event rather than a screen"
            let back =
                fold
                    [ opened terminalA "build"
                      SessionEvent.TerminalIntegrationLost { TerminalId = terminalA; BlockId = None; Evidence = None; Refused = [] }
                      SessionEvent.TerminalIntegrationRestored { TerminalId = terminalA; How = PromptReturned } ]
            Expect.isTrue
                (Projection.tryFind terminalA back |> Option.exists (fun t -> Option.isNone t.Lost))
                "and stops seeing it once the shell prompts again"
    ]

let private idleLeaseTests =
    testList "The idle-lease timeout" [
        let idle (minutes: float) = System.TimeSpan.FromMinutes minutes
        let waiting = Some TerminalQueueDrain.AwaitingTerminal

        testCase "an idle lease with something queued behind it is reclaimed" <| fun () ->
            Expect.isTrue
                (TerminalLeaseIdle.shouldReclaim (idle 6.0) false waiting)
                "the bound on starvation, and the only case it fires in"

        testCase "an idle lease with NOTHING queued is left alone, however long it idles" <| fun () ->
            // The whole gate. A bare timer would take a terminal away from someone the moment
            // they stopped typing whether or not anything was waiting — a worse behaviour than
            // the starvation it prevents. It also dissolves the question a bare timer forces:
            // whether to reclaim from a peer reading a man page in `less` for ten minutes.
            for hold in [ None; Some TerminalQueueDrain.NotWaiting ] do
                Expect.isFalse
                    (TerminalLeaseIdle.shouldReclaim (idle 600.0) false hold)
                    "nothing is waiting on this terminal, so there is nothing to buy"

        testCase "a holder who is still typing keeps it" <| fun () ->
            Expect.isFalse (TerminalLeaseIdle.shouldReclaim (idle 0.0) false waiting) "just typed"
            Expect.isFalse
                (TerminalLeaseIdle.shouldReclaim (TerminalLeaseIdle.window - idle 0.1) false waiting)
                "and a moment short of the window is still inside it"

        testCase "a running block is never interrupted" <| fun () ->
            // It may be the holder's own long build. A busy terminal is a different wait with a
            // different answer — `AwaitingBlock`, bounded by the block's own deadline.
            Expect.isFalse
                (TerminalLeaseIdle.shouldReclaim (idle 600.0) true waiting)
                "typing stops while you watch a build; that is not abandoning the terminal"

        testCase "a reclaim ends the lease under its own reason" <| fun () ->
            let _, held = TerminalLeases.take terminalA (PeerRef ada) false at0 0 TerminalLeases.empty
            let events, leases = TerminalLeases.reclaimIdle terminalA 5 held
            Expect.equal
                events
                [ SessionEvent.TerminalLeaseReleased
                    { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseIdle; ToSeq = 5 } ]
                "not `LeaseReleased` — the holder decided nothing, they stopped"
            Expect.isEmpty (TerminalLeases.held leases) "and the terminal is free"

        testCase "typing resets the clock; a non-holder's keystroke does not" <| fun () ->
            let _, held = TerminalLeases.take terminalA (PeerRef ada) false at0 0 TerminalLeases.empty
            let later = at0.AddMinutes 4.0
            let touched = TerminalLeases.touch terminalA (PeerRef ada) later held
            Expect.equal
                (TerminalLeases.idleFor terminalA (later.AddMinutes 1.0) touched)
                (Some (idle 1.0))
                "the window runs from the last keystroke, not from when the lease was taken"
            // Bob's keystrokes are DROPPED by the lease check, so they must not keep ada's
            // lease alive either — a lease kept warm by input nobody accepted is a lease held
            // by nobody.
            let untouched = TerminalLeases.touch terminalA (PeerRef bob) (later.AddMinutes 10.0) touched
            Expect.equal
                (TerminalLeases.idleFor terminalA (later.AddMinutes 1.0) untouched)
                (Some (idle 1.0))
                "a non-holder cannot refresh it"
    ]

let private typingTests =
    testList "Who may reach into a shell terminal mid-block (BlockAccess)" [
        // The rule alone, and it is one rule for typing and for reading. Both admitted
        // parties are in the middle of something already on the record; the fourth case is
        // the door the rule exists to keep shut.
        testCase "the lease holder and the running block's author may type and read; nobody else, and nobody into an idle shell" <| fun () ->
            Expect.isTrue (BlockAccess.admits (Some (PeerRef ada)) None (PeerRef ada)) "the holder detection handed it to"
            Expect.isTrue (BlockAccess.admits None (Some ActorRef.Agent) ActorRef.Agent) "the author of the block running now"
            Expect.isFalse (BlockAccess.admits (Some (PeerRef ada)) (Some (PeerRef ada)) ActorRef.Agent) "not a third party, whoever holds and runs"
            Expect.isFalse (BlockAccess.admits None None ActorRef.Agent) "and not into a shell at its prompt — that is a command, and commands are blocks"
    ]

let private flipTests =
    testList "Alt-screen flip policy" [
        testCase "a peer's block entering the alt screen hands them the terminal" <| fun () ->
            Expect.equal
                (Flip.propose true None false (Some (PeerRef ada)))
                (FlipToLive (PeerRef ada))
                "the author of the command is the person who now needs the keyboard"

        testCase "an agent's block entering the alt screen hands the AGENT the terminal" <| fun () ->
            // The rule is the author's, not the human's (Plan 20, stage 6). Refusing here left
            // a wedge: a block waiting for a keystroke nobody was allowed to send never
            // finishes, so the terminal is busy for ever and its queue never moves.
            Expect.equal
                (Flip.propose true None false (Some ActorRef.Agent))
                (FlipToLive ActorRef.Agent)
                "the agent wrote the command, so the agent needs the keyboard"

        testCase "nothing flips to a party that cannot type" <| fun () ->
            // Not a policy: there is no surface anywhere that sends keystrokes as the process
            // or as the system, so a lease here would be held by nobody.
            Expect.equal (Flip.propose true None false (Some ActorRef.Session)) FlipNothing "nor the process"
            Expect.equal (Flip.propose true None false (Some ActorRef.System)) FlipNothing "nor the system"
            Expect.equal (Flip.propose true None false None) FlipNothing "nor with no block at all"

        testCase "detection never overrides a lease somebody is holding" <| fun () ->
            Expect.equal
                (Flip.propose true (Some (PeerRef bob)) false (Some (PeerRef ada)))
                FlipNothing
                "ada's command does not take the terminal out from under bob"

        testCase "detection only gives back what detection took" <| fun () ->
            // Leaving `vim` must not yank the keyboard from a peer who took the terminal by
            // hand and happened to run an editor in it.
            Expect.equal (Flip.propose false (Some (PeerRef ada)) true None) FlipToBlock "auto-held goes back"
            Expect.equal (Flip.propose false (Some (PeerRef ada)) false None) FlipNothing "asked-for does not"
            Expect.equal (Flip.propose false None false None) FlipNothing "and an unheld terminal is a no-op"
    ]

let private leaseGateTests =
    testList "The lease as a drain gate" [
        testCase "an approved entry in a leased terminal with NO block running is held" <| fun () ->
            // The case `busy` does not cover: someone pressed "take terminal" and is typing at
            // the shell. Nothing is running, the terminal is open, the entry is approved.
            let entries = [ entry "a1" terminalA byAda 1.0 ]
            let leased = Set.singleton (TerminalId.value terminalA)
            let plan = planLeased Set.empty Set.empty leased allOpen entries
            Expect.isEmpty plan.Ready "the queue waits for the terminal"
            Expect.equal
                (TerminalQueueDrain.holdOf Set.empty Set.empty leased Set.empty Set.empty allOpen (queueOf entries) terminalA)
                (Some TerminalQueueDrain.AwaitingTerminal)
                "and the hold names the terminal, not an approval"

        testCase "releasing the lease yields the entry Ready, unchanged" <| fun () ->
            let entries = [ entry "a1" terminalA byAda 1.0 ]
            let plan = planLeased Set.empty Set.empty Set.empty allOpen entries
            Expect.equal (plan.Ready |> List.map (fun (_, e) -> QueueId.value e.QueueId)) [ "q-a1" ] "it runs on release"
            Expect.equal
                (TerminalQueueDrain.holdOf Set.empty Set.empty Set.empty Set.empty Set.empty allOpen (queueOf entries) terminalA)
                None
                "nothing is holding it"

        testCase "a shell away from its prompt is not handed the queue's head" <| fun () ->
            // After a take, the holder may have left a program running that reads the
            // terminal: no block, and no lease any more. A line typed now would be its input.
            let away = Set.singleton (TerminalId.value terminalA)
            Expect.isEmpty (planAway away [ entry "a1" terminalA byAda 1.0 ]).Ready "the queue waits for the prompt"

        testCase "the hold on a shell away from its prompt names the prompt" <| fun () ->
            let entries = [ entry "a1" terminalA byAda 1.0 ]
            let away = Set.singleton (TerminalId.value terminalA)
            Expect.equal
                (TerminalQueueDrain.holdOf Set.empty Set.empty Set.empty Set.empty away allOpen (queueOf entries) terminalA)
                (Some TerminalQueueDrain.AwaitingPrompt)
                "not a person, not a block"

        testCase "a person typing outranks the prompt they took the shell from" <| fun () ->
            // Their own Enter left the prompt, and what holds the queue is still them.
            let entries = [ entry "a1" terminalA byAda 1.0 ]
            let both = Set.singleton (TerminalId.value terminalA)
            Expect.equal
                (TerminalQueueDrain.holdOf Set.empty Set.empty both Set.empty both allOpen (queueOf entries) terminalA)
                (Some TerminalQueueDrain.AwaitingTerminal)
                "the hold names the person"

        testCase "the holds are told apart" <| fun () ->
            let entries = [ entry "a1" terminalA agentForAda 1.0 ]
            let hold busy leased =
                TerminalQueueDrain.holdOf Set.empty busy leased Set.empty Set.empty allOpen (queueOf entries) terminalA
            let busyA = Set.singleton (TerminalId.value terminalA)
            Expect.equal (hold busyA Set.empty) (Some TerminalQueueDrain.AwaitingBlock) "a block is running"
            Expect.equal (hold Set.empty busyA) (Some TerminalQueueDrain.AwaitingTerminal) "a peer is typing"
    ]

// --- The two waits (Plan 13, stage 3b) ---------------------------------------------------

let private blockOf (status: BlockStatus) : Block =
    { BlockId = block "1"
      QueueId = Some (queue "a1")
      Authority = Authority.agentFor (Principal.Peer ada)
      Command = "make"
      Description = None
      Background = false
      FromSeq = 0
      ToSeq = None
      Status = status
      StoppedBy = None
      StartedAt = fixedClock () }

/// The observation of a request that is the head of its terminal's queue, held for `hold`.
let private waitingOn (hold: TerminalQueueDrain.TerminalHold option) : TerminalCommandWait.Observation =
    { Block = None; InQueue = true; IsHead = true; Hold = hold; Interactive = false; AheadOutranDeadline = false }

/// The observation of a request whose block exists — running or finished — with nothing left
/// in the queue. `interactive` is whether detection holds the terminal.
let private observing (status: BlockStatus) (interactive: bool) : TerminalCommandWait.Observation =
    { Block = Some (blockOf status); InQueue = false; IsHead = false; Hold = None; Interactive = interactive; AheadOutranDeadline = false }

let private waitTests =
    testList "The command wait" [
        testCase "a shell away from its prompt returns at once, naming the program" <| fun () ->
            // Whoever typed the program ends it, and the agent cannot hurry them.
            Expect.equal
                (TerminalCommandWait.step false (waitingOn (Some TerminalQueueDrain.AwaitingPrompt)))
                (TerminalCommandWait.Return (TerminalCommandAwaitingTerminal HeldByProgram))
                "no waiting at all"

        testCase "a held terminal returns at once rather than burning a deadline" <| fun () ->
            // A peer with a terminal open is mid-task and will not be done soon.
            Expect.equal
                (TerminalCommandWait.step false (waitingOn (Some TerminalQueueDrain.AwaitingTerminal)))
                (TerminalCommandWait.Return (TerminalCommandAwaitingTerminal HeldByPerson))
                "no waiting at all, and the answer names the person"

        // The deadline behind a block is there so a QUICK one ahead can finish and ours chain
        // onto it. One that has already run past a whole deadline is not quick; waiting a
        // second deadline on it only delays the answer that says how to get out.
        testCase "behind a block that has already outrun the deadline, the answer comes at once" <| fun () ->
            Expect.equal
                (TerminalCommandWait.step
                    false
                    { waitingOn (Some TerminalQueueDrain.AwaitingBlock) with AheadOutranDeadline = true })
                (TerminalCommandWait.Return (TerminalCommandAwaitingTerminal BehindBlock))
                "no second deadline spent on a block that already spent one"

        testCase "waiting on a PROCESS gets the process deadline" <| fun () ->
            // A command running ahead of ours in the same terminal, and our own command once
            // it starts: both are waits on a process, so a quick one still chains.
            for observation in
                [ waitingOn (Some TerminalQueueDrain.AwaitingBlock)
                  observing BlockRunning false ] do
                Expect.equal
                    (TerminalCommandWait.step false observation)
                    TerminalCommandWait.KeepWaiting
                    "inside the deadline it keeps waiting"
            Expect.equal
                (TerminalCommandWait.step true (waitingOn (Some TerminalQueueDrain.AwaitingBlock)))
                (TerminalCommandWait.Return (TerminalCommandAwaitingTerminal BehindBlock))
                "the terminal was never free, and the answer says what held it"
            Expect.equal
                (TerminalCommandWait.step true (observing BlockRunning false))
                (TerminalCommandWait.Return TerminalCommandRunning)
                "and a running block yields — the deadline is a yield, not a cancellation"

        testCase "a block that has taken the screen is reported at once, deadline or no" <| fun () ->
            // The one running block that will never finish on its own: it is waiting for the
            // caller. Burning two minutes and then saying "still running" would spend the
            // deadline telling the only party who can end it to be patient.
            Expect.equal
                (TerminalCommandWait.step false (observing BlockRunning true))
                (TerminalCommandWait.Return TerminalCommandInteractive)
                "no waiting at all"

        testCase "an entry BEHIND another waits for the queue, whatever the head waits for" <| fun () ->
            // Reporting the head's reason as ours would misattribute somebody else's wait.
            let behind : TerminalCommandWait.Observation =
                { Block = None; InQueue = true; IsHead = false; Hold = Some TerminalQueueDrain.AwaitingBlock; Interactive = false; AheadOutranDeadline = false }
            Expect.equal (TerminalCommandWait.step false behind) TerminalCommandWait.KeepWaiting "still queued"
            Expect.equal
                (TerminalCommandWait.step true behind)
                (TerminalCommandWait.Return (TerminalCommandAwaitingTerminal BehindQueue))
                "and it names the queue, not the head's block"

        testCase "an outcome ends the wait, deadline or no" <| fun () ->
            for status, expected in
                [ BlockFinished (CommandSucceeded 0), TerminalCommandRan (CommandSucceeded 0)
                  BlockFinished (CommandFailed 3), TerminalCommandRan (CommandFailed 3)
                  BlockRejected (PeerRef bob, Some "not on prod"), TerminalCommandRefused (PeerRef bob, Some "not on prod") ] do
                Expect.equal
                    (TerminalCommandWait.step false (observing status false))
                    (TerminalCommandWait.Return expected)
                    "an answer is returned the moment it exists"

        // A close and the completion it brings are two appends. The completion is the answer
        // (a shell's `exit 0` is a success), so a close folded first is not the end of the wait.
        testCase "a block its terminal closed under waits for its completion" <| fun () ->
            Expect.equal
                (TerminalCommandWait.step false (observing (BlockEnded "the shell exited with code 0") false))
                TerminalCommandWait.KeepWaiting
                "the completion may still say how it went"

        testCase "a block its terminal closed under, with no completion by the deadline, is told as ended" <| fun () ->
            Expect.equal
                (TerminalCommandWait.step true (observing (BlockEnded "stuck") false))
                (TerminalCommandWait.Return (TerminalCommandEnded "stuck"))
                "ended, not failed: nothing on the record says it failed"

        testCase "a withdrawn request is an absence, not an outcome" <| fun () ->
            // Deleting a queued entry is withdrawal and has no event. Reporting it as any
            // status would be inventing one.
            let withdrawn : TerminalCommandWait.Observation =
                { Block = None; InQueue = false; IsHead = false; Hold = None; Interactive = false; AheadOutranDeadline = false }
            Expect.equal
                (TerminalCommandWait.step false withdrawn)
                TerminalCommandWait.Gone
                "the caller is told the request is gone"

        testCase "every status the agent can be handed says which state it is in" <| fun () ->
            // The wording is the mechanism, not decoration: told "queued" when it is blocked
            // on something else, a model concludes after a silent pause that the command
            // failed and tries something else. Every case must be distinguishable, so none
            // may collapse into another.
            let statuses =
                [ TerminalCommandRan (CommandSucceeded 0)
                  TerminalCommandRan (CommandFailed 1)
                  TerminalCommandRunning
                  TerminalCommandStarted
                  TerminalCommandInteractive
                  TerminalCommandAwaitingTerminal BehindBlock
                  TerminalCommandAwaitingTerminal BehindQueue
                  TerminalCommandAwaitingTerminal HeldByPerson
                  TerminalCommandAwaitingTerminal HeldByProgram
                  TerminalCommandRefused (PeerRef bob, None) ]
            Expect.equal (List.distinct statuses |> List.length) (List.length statuses) "no two are the same value"

        // A wait loop polling for a server that died at launch and a build halfway through
        // are both "still running"; what tells them apart is how long since either printed.
        // Input is not printing — the command line a block opens with is its own record — so
        // a block that has said nothing since it was typed is quiet for its whole life.
        testCase "a running block's quiet is measured from what it last printed, not from its command line" <| fun () ->
            let record (at: float) (kind: TranscriptKind) = { At = at; Kind = kind; Data = "x" }
            let activity =
                BlockActivity.ofRecords
                    400.0
                    [ record 100.0 TranscriptInput
                      record 101.0 TranscriptOutput
                      record 102.0 TranscriptInput ]
            Expect.equal
                (activity |> Option.map (fun a -> a.Running, a.Quiet))
                (Some (System.TimeSpan.FromSeconds 300.0, System.TimeSpan.FromSeconds 299.0))
                "running since its first record, quiet since its last OUTPUT"
    ]

let private leaseCommandTests =
    testList "Lease commands" [
        testCaseAsync "take and release route to the lease, attributed to the peer who asked" <|
            async {
                let calls = ResizeArray<string> ()
                let handle =
                    SessionCommands.handle
                        (fun _ _ -> Ok ())
                        (fun _ _ _ -> async { return Error "not this test" })
                        (fun _ _ _ -> async { return Error "not this test" })
                        (fun id by -> async { calls.Add (sprintf "interrupt:%s:%A" (TerminalId.value id) by); return Ok () })
                        (fun id by -> async { calls.Add (sprintf "take:%s:%A" (TerminalId.value id) by); return Ok () })
                        (fun id by ->
                            async {
                                calls.Add (sprintf "release:%s:%A" (TerminalId.value id) by)
                                return Error "another peer holds this terminal"
                            })
                        (fun id ->
                            async {
                                calls.Add (sprintf "reattach:%s" (TerminalId.value id))
                                return Ok id
                            })
                        (fun _ _ _ _ -> async { return Error "no repos in this composition" })
                        (fun _ _ _ -> async { return Error "no repos in this composition" })
                        (fun _ _ _ _ -> async { return Error "no surfaces in this composition" })
                        (fun _ _ -> async { return Error "no surfaces in this composition" })
                        (fun _ _ -> async { return Error "no offline asks in this composition" })
                        Principal.Peer
                let! taken = handle ada (TakeTerminalLease terminalA)
                Expect.equal taken CommandAccepted "a take always succeeds — it steals rather than asks"
                let! released = handle ada (ReleaseTerminalLease terminalA)
                Expect.equal
                    released
                    (CommandRejected "another peer holds this terminal")
                    "and a release you are not entitled to is refused, with the reason"
                // An interrupt is somebody's act on somebody's command, so it carries them.
                let! interrupted = handle bob (InterruptTerminal terminalA)
                Expect.equal interrupted CommandAccepted "any peer may interrupt"
                Expect.equal
                    (List.ofSeq calls)
                    [ sprintf "take:%s:%A" (TerminalId.value terminalA) (PeerRef ada)
                      sprintf "release:%s:%A" (TerminalId.value terminalA) (PeerRef ada)
                      sprintf "interrupt:%s:%A" (TerminalId.value terminalA) (PeerRef bob) ]
                    "the lease commands and the interrupt carry the asking peer's actor"
            }
    ]

/// Where a PERSON's terminal lands. It used to be `default` and nothing else, on the reading
/// that naming a sandbox is a command and commands are the agent's — so somebody who wanted a
/// shell in `dev` asked for one and waited a turn. The set they can name is the set this
/// session already has, declared by a repo's own file and consented to here, so choosing
/// between them takes no judgement a turn could add.
let private peerOpenTests =
    let hello = RepoRef.create "octo/hello" |> expect
    let dev = SandboxRef.inScope hello (SandboxName.create "dev" |> expect)
    /// The handler with only its open wired up, recording what the terminal manager was asked
    /// for. `answer` is what the manager says back, so a refusal can be driven too.
    let handling (answer: Source -> Result<TerminalId, string>) =
        let asked = ResizeArray<Source * TerminalTitle> ()
        let handle =
            SessionCommands.handle
                (fun _ _ -> Ok ())
                (fun _ source title ->
                    async {
                        asked.Add (source, title)
                        return answer source
                    })
                (fun _ _ _ -> async { return Error "not this test" })
                (fun _ _ -> async { return Error "not this test" })
                (fun _ _ -> async { return Error "not this test" })
                (fun _ _ -> async { return Error "not this test" })
                (fun id -> async { return Ok id })
                (fun _ _ _ _ -> async { return Error "no repos in this composition" })
                (fun _ _ _ -> async { return Error "no repos in this composition" })
                (fun _ _ _ _ -> async { return Error "no surfaces in this composition" })
                (fun _ _ -> async { return Error "no surfaces in this composition" })
                (fun _ _ -> async { return Error "no offline asks in this composition" })
                Principal.Peer
        handle, asked

    testList "Where a person's terminal lands" [
        testCaseAsync "a peer may name a sandbox, and gets a shell in it" <|
            async {
                let handle, asked = handling (fun _ -> Ok terminalA)
                let! answer = handle ada (OpenTerminal ("build", dev))
                Expect.equal answer CommandAccepted "accepted"
                Expect.equal (asked |> Seq.map fst |> List.ofSeq) [ SandboxShell dev ] "a shell, where they said"
            }

        testCaseAsync "a peer's open is a shell whatever they named" <|
            async {
                // Plan 16, part D, intact and the whole of it: an attached source needs a
                // ticket from a provider, and a peer command carrying a URL would be a peer
                // choosing what this session connects to. Naming WHERE is not naming WHAT.
                let handle, asked = handling (fun _ -> Ok terminalA)
                let! _ = handle ada (OpenTerminal ("build", SandboxRef.defaultRef))
                Expect.equal
                    (asked |> Seq.map fst |> List.ofSeq)
                    [ SandboxShell SandboxRef.defaultRef ]
                    "a shell in default, as it always was"
            }

        testCaseAsync "a peer who named nothing gets the sandbox as the name" <|
            async {
                // The only thing they said was where, so where is what the tab says. This is
                // what a terminal opened by picking a sandbox and nothing else is called.
                let handle, asked = handling (fun _ -> Ok terminalA)
                let! _ = handle ada (OpenTerminal ("", dev))
                Expect.equal
                    (asked |> Seq.map (snd >> TerminalTitle.value) |> List.ofSeq)
                    [ "octo/hello:dev" ]
                    "named by where it is"
            }

        testCaseAsync "a title a peer typed is kept, with no sandbox put in front of it" <|
            async {
                // The bracket the agent's terminals wear is prose we wrote. In front of
                // somebody's own words it would make us the author of a title we would then
                // have to shorten to fit.
                let handle, asked = handling (fun _ -> Ok terminalA)
                let! _ = handle ada (OpenTerminal ("mine", dev))
                Expect.equal
                    (asked |> Seq.map (snd >> TerminalTitle.value) |> List.ofSeq)
                    [ "mine" ]
                    "theirs, untouched"
            }

        testCaseAsync "a sandbox this session does not have is refused in the manager's words" <|
            async {
                // Not checked in the handler: `Open` ensures the one named exists and says
                // what there is instead, for every caller alike. A second test here would be
                // a second answer to one question, and the one further from the state.
                let handle, _ = handling (fun _ -> Error "there is no sandbox named 'octo/hello:dev' in this session")
                let! answer = handle ada (OpenTerminal ("", dev))
                Expect.equal
                    answer
                    (CommandRejected "there is no sandbox named 'octo/hello:dev' in this session")
                    "the sentence that knows, passed through"
            }
    ]

let private turnStarted (n: string) =
    SessionEvent.AgentTurnStarted
        { AgentTurnId = AgentTurnId.create ("t-" + n) |> expect
          Cause = TurnCause.TriggeredBy (MessageId.create ("m-" + n) |> expect) }

/// A reader that answers from a per-terminal string, so the digest's own slicing is what
/// is under test rather than a transcript store's.
let private readsBack (text: string) : TerminalId -> int -> int option -> string =
    fun _ _ _ -> text

let private digestOf events =
    fold events |> Digest.build (readsBack "") (Digest.window events)

let private digestTests =
    testList "Terminal digest" [
        testCase "the window is everything since the PREVIOUS turn began" <| fun () ->
            let events =
                [ opened terminalA "build"
                  started terminalA "1" "old" 0
                  completed terminalA "1" (CommandSucceeded 0) 2
                  turnStarted "1"
                  started terminalA "2" "new" 2
                  completed terminalA "2" (CommandSucceeded 0) 5 ]
            Expect.equal
                (digestOf events |> List.map (fun d -> d.Command))
                [ "new" ]
                "a block that both started and finished before the last turn is old news"

        testCase "a block that finishes DURING the turn is reported, though it started before" <| fun () ->
            // The case the agent is actually waiting on: it queued something, the turn
            // ended, the command finished afterwards. Keying the window on starts alone
            // would drop precisely the outcome it asked for.
            let events =
                [ opened terminalA "build"
                  started terminalA "1" "make" 0
                  turnStarted "1"
                  completed terminalA "1" (CommandFailed 2) 7 ]
            let digest = digestOf events
            Expect.equal (digest |> List.map (fun d -> d.Command)) [ "make" ] "it is in the digest"
            Expect.equal digest.Head.Status (BlockFinished (CommandFailed 2)) "with the exit code it ended on"

        testCase "a still-running block is reported as running, not omitted" <| fun () ->
            let events = [ opened terminalA "build"; turnStarted "1"; started terminalA "1" "sleep 60" 0 ]
            let digest = digestOf events
            Expect.equal digest.Head.Status BlockRunning "the agent is told it has not finished"

        testCase "the digest carries who wrote the command" <| fun () ->
            let events =
                [ opened terminalA "build"
                  turnStarted "1"
                  SessionEvent.TerminalBlockStarted
                      { TerminalId = terminalA
                        BlockId = block "1"
                        QueueId = None
                        Authority = Authority.agentFor (Principal.Peer ada)
                        Command = "rm -rf build"
                        FromSeq = 0
                        Description = None
                        Background = false
                        ToolUseId = None }
                  completed terminalA "1" (CommandSucceeded 0) 3 ]
            let entry = (digestOf events).Head
            Expect.equal entry.Author ActorRef.Agent "the agent's own command"
            Expect.equal entry.Title (TerminalTitle.fromProse "build") "named by its terminal, not an opaque id"

        testCase "output is capped from the FRONT, and the loss is stated" <| fun () ->
            // Keeping the tail is the whole point: a build's verdict is its last lines,
            // and a cap that kept the head would hand the agent the part it can guess.
            let long = String.replicate (Digest.tailCap + 500) "x"
            let events = [ opened terminalA "build"; turnStarted "1"; started terminalA "1" "make" 0 ]
            let digest = fold events |> Digest.build (readsBack long) (Digest.window events)
            Expect.equal digest.Head.OutputTail.Length Digest.tailCap "the tail is capped"
            Expect.equal digest.Head.Elided 500 "and what was dropped is counted, not silently elided"

        testCase "output that fits is not elided at all" <| fun () ->
            let events = [ opened terminalA "build"; turnStarted "1"; started terminalA "1" "make" 0 ]
            let digest = fold events |> Digest.build (readsBack "ok\n") (Digest.window events)
            Expect.equal digest.Head.OutputTail "ok\n" "it arrives whole"
            Expect.equal digest.Head.Elided 0 "with nothing claimed to be missing"

        testCase "blocks across several terminals all appear, in the order they ran" <| fun () ->
            let events =
                [ opened terminalA "build"
                  opened terminalB "logs"
                  turnStarted "1"
                  started terminalA "1" "make" 0
                  started terminalB "2" "tail -f log" 0 ]
            Expect.equal
                (digestOf events |> List.map (fun d -> d.Command))
                [ "make"; "tail -f log" ]
                "a terminal is not a filter — the agent sees the session's work"

        testCase "what a block PRINTED excludes what was typed into it" <| fun () ->
            // The command already rides on the block. Echoing the input record back into
            // its own output would have a reader count the command twice.
            let printed =
                Transcript.printed
                    [ { At = 0.0; Kind = TranscriptInput; Data = "make\n" }
                      { At = 0.1; Kind = TranscriptOutput; Data = "building" }
                      { At = 0.2; Kind = TranscriptResize; Data = "80x24" }
                      { At = 0.3; Kind = TranscriptStderr; Data = "!" } ]
            Expect.equal printed "building!" "output and stderr, in order, and nothing else"
    ]

// --- ANSI -------------------------------------------------------------------------------

let private lineTexts (lines: AnsiLine list) =
    lines |> List.map (fun l -> l.Spans |> List.map (fun s -> s.Text) |> String.concat "")

let private ansiTests =
    testList "ANSI output parsing" [
        testCase "SGR colours a run and the reset ends it" <| fun () ->
            let lines = Ansi.parse "plain \u001b[31mred\u001b[0m done"
            let spans = lines.Head.Spans
            Expect.equal (spans |> List.map (fun s -> s.Text)) [ "plain "; "red"; " done" ] "three runs"
            Expect.equal spans.[1].Style.Foreground (IndexedColour 1) "the middle one is red"
            Expect.equal spans.[2].Style.Foreground DefaultColour "and the reset really resets"

        testCase "256-colour and 24-bit selectors are understood" <| fun () ->
            let byIndex = (Ansi.parse "\u001b[38;5;208mx").Head.Spans.Head
            Expect.equal byIndex.Style.Foreground (IndexedColour 208) "38;5;n is an index"
            let byRgb = (Ansi.parse "\u001b[38;2;10;20;30mx").Head.Spans.Head
            Expect.equal byRgb.Style.Foreground (RgbColour (10, 20, 30)) "38;2;r;g;b is a colour"

        testCase "a bare ESC[m is a reset" <| fun () ->
            let spans = (Ansi.parse "\u001b[1mbold\u001b[mplain").Head.Spans
            Expect.isTrue spans.Head.Style.Bold "bold applied"
            Expect.isFalse spans.[1].Style.Bold "and cleared by the empty SGR"

        testCase "carriage return rewrites the line, so a progress bar is one line" <| fun () ->
            Expect.equal (lineTexts (Ansi.parse "10%\r50%\r100%")) [ "100%" ] "only the final state survives"

        testCase "CRLF is one line break, not an erase" <| fun () ->
            Expect.equal (lineTexts (Ansi.parse "one\r\ntwo")) [ "one"; "two" ] "two lines"

        testCase "backspace erases the character before it" <| fun () ->
            Expect.equal (lineTexts (Ansi.parse "abc\b\bx")) [ "ax" ] "two characters removed, one added"

        testCase "cursor moves, mode sets and OSC titles never reach the screen as text" <| fun () ->
            // The rule this pins: an escape this does not implement must produce NOTHING,
            // because printing `ESC[?25l` at a person is worse than printing nothing.
            let lines = Ansi.parse "\u001b[?25lhidden\u001b[2K\u001b]0;a title end"
            Expect.equal (lineTexts lines) [ "hidden end" ] "only the real text remains"

        testCase "a cursor-forward is the gap it moves over" <| fun () ->
            // A serialized screen is mostly this: `@xterm/headless` writes every gap between
            // two pieces of content as `ESC[nC`, so a renderer that drops it puts a
            // full-screen program's whole layout against the left margin.
            Expect.equal (lineTexts (Ansi.parse "a\u001b[3Cb")) [ "a   b" ] "three cells of gap"
            Expect.equal (lineTexts (Ansi.parse "a\u001b[Cb")) [ "a b" ] "no parameter is one"
            Expect.equal (lineTexts (Ansi.parse "a\u001b[0Cb")) [ "a b" ] "and zero is one, as the control says"

        testCase "a cursor-forward wider than any screen is bounded" <| fun () ->
            // The one branch of this parser that turns a few bytes into many, over output
            // whatever ran wrote. A gap wider than a terminal is not a gap.
            let widest = (Ansi.parse "\u001b[999999Cx").Head.Spans.Head.Text
            Expect.isTrue (widest.Length <= 1001) (sprintf "bounded, not %d characters" widest.Length)

        testCase "plain text is recoverable from a styled parse" <| fun () ->
            let text = "\u001b[32mgreen\u001b[0m\nsecond"
            Expect.equal (Ansi.plainText (Ansi.parse text)) "green\nsecond" "the words without the paint"

        testCase "style carries across a chunk boundary" <| fun () ->
            // Live output arrives in arbitrary pieces; a colour opened in one must not
            // reset merely because the next byte came in a different frame.
            let first, style = Ansi.parseFrom AnsiStyle.plain "\u001b[31mred"
            let second, _ = Ansi.parseFrom style " still red"
            Expect.equal (List.head first).Spans.Head.Style.Foreground (IndexedColour 1) "opened in the first piece"
            Expect.equal (List.head second).Spans.Head.Style.Foreground (IndexedColour 1) "still set in the second"

        testCase "the arithmetic palette resolves; the sixteen named colours do not" <| fun () ->
            Expect.equal (AnsiColour.rgbOf (IndexedColour 196)) (Some (255, 0, 0)) "the cube is arithmetic"
            Expect.equal (AnsiColour.rgbOf (IndexedColour 232)) (Some (8, 8, 8)) "so is the grey ramp"
            Expect.equal
                (AnsiColour.rgbOf (IndexedColour 1))
                None
                "but 'red' is the theme's word, resolved where the contrast floor is known"
    ]

// --- The transcript ---------------------------------------------------------------------

/// An in-memory transcript of `records` output lines, plus the header at line 0 — the setup
/// the cursor cases share. Hoisted rather than repeated, because it is the ARRANGEMENT that
/// is common to them; what each one asserts is its own.
let private recorded (records: int) : Yession.Host.TranscriptStore.TranscriptStore =
    let store = Yession.Host.TranscriptStore.inMemory ()
    let transcript = store.Open terminalA { Width = 80; Height = 24; Timestamp = 0L }
    for i in 1 .. records do
        transcript.Append { At = 0.0; Kind = TranscriptOutput; Data = string i } |> ignore
    store

let private onlcrTests =
    testList "ONLCR at capture (Plan 25, stage 1)" [
        // What a tty's line discipline does to a bare LF on the way out, applied to the
        // sources that never had a tty. Without it a VT — the player, and the emulator the
        // keyframes are serialized from — starts every line where the last one ended.
        testCase "a lone newline becomes a carriage return and a newline" <| fun () ->
            Expect.equal (Onlcr.normalize false "total 4\nfile\n" |> fst) "total 4\r\nfile\r\n" "each LF gains its CR"

        testCase "a newline that already has its carriage return is left alone" <| fun () ->
            // Which is what lets pty bytes pass through untouched, and what makes normalizing
            // twice the same as normalizing once.
            Expect.equal (Onlcr.normalize false "done\r\n" |> fst) "done\r\n" "no second CR"

        testCase "a carriage return split across two chunks does not gain a second one" <| fun () ->
            // The one thing a chunk cannot see for itself. A progress bar rewriting its line
            // reads back at exactly this boundary, and a doubled CR is a byte the terminal
            // never printed sitting in the record whose purpose is fidelity.
            let first, carry = Onlcr.normalize false "done\r"
            Expect.equal first "done\r" "the CR passes through"
            Expect.isTrue carry "and is remembered"
            Expect.equal (Onlcr.normalize carry "\nnext" |> fst) "\nnext" "so the LF that follows is already paired"

        testCase "a carriage return without a newline is not a line ending" <| fun () ->
            // `\r` alone returns the cursor and keeps the row: how a progress bar overwrites
            // itself. Treating it as a line ending would insert breaks a reader never saw.
            Expect.equal (Onlcr.normalize false "50%\r100%" |> fst) "50%\r100%" "untouched"

        testCase "an empty chunk keeps the carry it was given" <| fun () ->
            // A stream can be read empty at any moment; forgetting the carry there would let
            // the next chunk double a CR that arrived before it.
            Expect.equal (Onlcr.normalize true "") ("", true) "nothing in, nothing changed"
    ]

let private transcriptTests =
    testList "Transcript" [
        // Plan 22. A client numbers an answer from what it ASKED, because a transcript line
        // cannot carry its own index — the file is an asciicast, and a private index field in
        // it would stop it being one. So the four cases below are the whole contract that
        // numbering rests on, and each is pinned alone.
        testCase "the answer to a cursor begins one line past it" <| fun () ->
            let store = recorded 10
            Expect.equal
                (store.BoundsAfter terminalA (Some 4) |> Option.map fst)
                (Some 5)
                "a client sitting at line 4 is answered from line 5"

        testCase "a cursor with no position is answered from the very start" <| fun () ->
            // Which is what puts the asciicast header — line 0, and nowhere else — in the
            // first answer, and so in the store of a client that has never read this before.
            let store = recorded 10
            Expect.equal
                (store.BoundsAfter terminalA None |> Option.map fst)
                (Some 0)
                "and line 0 is the header"

        testCase "a cursor at the tail asks for nothing rather than for an empty range" <| fun () ->
            // An empty range would be an address a client keeps for ever, and "nothing yet"
            // is exactly the thing that stops being true. `None` here is the `204`.
            let store = recorded 10
            Expect.equal
                (store.BoundsAfter terminalA (Some 10)) // the header plus ten records
                None
                "a client that has read every line is told to keep its cursor"

        testCase "a range the transcript has not reached is no answer at all" <| fun () ->
            // Answering short would put a partial answer at an address that named the whole
            // range — and the client keeps what it is given, for ever.
            let store = recorded 10
            Expect.equal
                (store.ReadLines terminalA 0 99)
                None
                "the address promised a hundred lines and the transcript has eleven"

        testCase "keyframes live in a SIDECAR, and survive the process that wrote them" <| fun () ->
            // Plan 14, stage 3. Never in the `.cast`: Plan 13 bought a standard, replayable
            // format on purpose, and a private record type inside it spends that — so the
            // transcript a stranger's player reads must be byte-identical with or without
            // keyframes beside it.
            let dir = sprintf "tests/Yession.Tests/out/.data/keyframes-%s" (string (System.Guid.NewGuid ()))
            let store = Yession.Host.TranscriptStore.openStore dir
            let transcript = store.Open terminalA { Width = 80; Height = 24; Timestamp = 0L }
            transcript.Append { At = 0.0; Kind = TranscriptOutput; Data = "before\r\n" } |> ignore
            transcript.Keyframe { Seq = 2; Cols = 100; Rows = 30; Screen = "SCREEN" }
            transcript.Append { At = 0.1; Kind = TranscriptOutput; Data = "after\r\n" } |> ignore

            let cast = TestFiles.read (sprintf "%s/%s.cast" dir (TerminalId.value terminalA))
            Expect.isFalse (cast.Contains "SCREEN") "the recording is exactly what the terminal printed"

            // Read back through a SECOND store over the same directory — the restart case,
            // and the only one that shows the sidecar is a file rather than a field.
            let reopened = Yession.Host.TranscriptStore.openStore dir
            Expect.equal
                (reopened.ReadKeyframe terminalA 2)
                (Some { Seq = 2; Cols = 100; Rows = 30; Screen = "SCREEN" })
                "the keyframe outlives the handle that wrote it"
            Expect.isNone (reopened.ReadKeyframe terminalA 1) "and a line with no keyframe says so"
            Expect.isNone (reopened.ReadKeyframe terminalB 2) "as does a terminal with no sidecar at all"

        testCase "records encode as asciicast v2, so any player can read a transcript" <| fun () ->
            let header = Codec.toString Transcripts.line (TranscriptHeaderLine { Width = 80; Height = 24; Timestamp = 1754092800L })
            Expect.isTrue (header.Contains "\"version\":2") "the header declares version 2"
            let record =
                Codec.toString Transcripts.line (TranscriptRecordLine { At = 1.5; Kind = TranscriptOutput; Data = "hi" })
            // A bare three-element array: `[time, code, data]`. Asserted on the TEXT because
            // the format is asciinema's, and matching it is the whole point of using it.
            Expect.equal record "[1.5,\"o\",\"hi\"]" "a record is a bare [time, code, data] array"

        testCase "every line round-trips" <| fun () ->
            let lines =
                [ TranscriptHeaderLine { Width = 120; Height = 40; Timestamp = 1L }
                  TranscriptRecordLine { At = 0.0; Kind = TranscriptOutput; Data = "out" }
                  TranscriptRecordLine { At = 0.25; Kind = TranscriptStderr; Data = "err" }
                  TranscriptRecordLine { At = 0.5; Kind = TranscriptInput; Data = "ls\n" }
                  TranscriptRecordLine { At = 0.75; Kind = TranscriptResize; Data = "100x30" } ]
            for line in lines do
                let encoded = Codec.toString Transcripts.line line
                Expect.equal (Codec.fromString Transcripts.line encoded) (Ok line) ("round-trips: " + encoded)

        // The replay (stage 3e) is built from what the client already fetched rather than
        // from a new whole-file route, and that is only sound if the reassembly is the FILE.
        // This drives the real route end to end — write through the store, read the chunks a
        // client reads, decode them as a client decodes them, rebuild — and compares against
        // the recording on disk byte for byte — every record in it as the player draws it
        // (`TranscriptReplay.drawn`, pinned on its own below), and nothing else changed.
        testCase "a replay rebuilt from fetched answers IS the recording on disk" <| fun () ->
            let dir = sprintf "tests/Yession.Tests/out/.data/replay-%s" (string (System.Guid.NewGuid ()))
            let store = Yession.Host.TranscriptStore.openStore dir
            let header = { Width = 120; Height = 40; Timestamp = 1754092800L }
            let transcript = store.Open terminalA header
            for record in
                [ { At = 0.0; Kind = TranscriptInput; Data = "ls -la\n" }
                  { At = 0.1; Kind = TranscriptOutput; Data = "[32mtotal 0[0m\n" }
                  { At = 0.2; Kind = TranscriptStderr; Data = "warning\n" }
                  { At = 0.3; Kind = TranscriptResize; Data = "100x30" } ] do
                transcript.Append record |> ignore
            // What a client holds after fetching: decoded lines, keyed by sequence number.
            let first, last =
                store.BoundsAfter terminalA None |> Option.defaultWith (fun () -> failwith "no lines")
            let lines =
                store.ReadLines terminalA first last
                |> Option.defaultWith (fun () -> failwith "the bounds named lines the store would not read")
            let decoded =
                lines
                |> List.mapi (fun i line -> first + i, Codec.fromString Transcripts.line line)
                |> List.choose (fun (seq, line) ->
                    match line with
                    | Ok (TranscriptRecordLine record) -> Some (seq, record)
                    | _ -> None)
            // Deliberately shuffled: chunks arrive in whatever order the fetches settle, and
            // the map a client keeps them in has no order at all. Sequence order is the
            // recording's order, and `cast` is what restores it.
            let cast = TranscriptReplay.cast header (List.rev decoded)
            let file =
                (TestFiles.read (sprintf "%s/%s.cast" dir (TerminalId.value terminalA))).Split '\n'
                |> Array.map (fun line ->
                    match Codec.fromString Transcripts.line line with
                    | Ok (TranscriptRecordLine record) ->
                        Codec.toString Transcripts.line (TranscriptRecordLine (TranscriptReplay.drawn record))
                    | Ok (TranscriptHeaderLine _) | Error _ -> line)
                |> String.concat "\n"
            Expect.equal cast file "the rebuilt cast is the file"

        // The player draws `"o"` events and nothing else. A block's command is recorded as its
        // input record and a piped block's stderr as `"e"`, and every other fold of a transcript
        // draws both — so a cast that handed them over as recorded replayed commands' output
        // with no command between them, and dropped what went to stderr.
        testCase "a replay hands the player every record a terminal draws, as output" <| fun () ->
            let cast =
                TranscriptReplay.cast
                    { Width = 80; Height = 24; Timestamp = 0L }
                    [ 0, { At = 0.0; Kind = TranscriptInput; Data = "ls -la\r\n" }
                      1, { At = 0.1; Kind = TranscriptOutput; Data = "total 0\r\n" }
                      2, { At = 0.2; Kind = TranscriptStderr; Data = "warning\r\n" }
                      3, { At = 0.3; Kind = TranscriptResize; Data = "100x30" } ]
            let kinds =
                cast.Split '\n'
                |> Array.toList
                |> List.choose (fun line ->
                    match Codec.fromString Transcripts.line line with
                    | Ok (TranscriptRecordLine record) -> Some (record.Kind, record.Data)
                    | Ok (TranscriptHeaderLine _) | Error _ -> None)
            Expect.equal
                kinds
                [ TranscriptOutput, "ls -la\r\n"
                  TranscriptOutput, "total 0\r\n"
                  TranscriptOutput, "warning\r\n"
                  TranscriptResize, "100x30" ]
                "the command and the stderr drawn, the resize still a resize"

        // A terminal can hold no records the client has: one that printed nothing, or one
        // whose output the cap (stage 3d) refused before a single chunk arrived. A cast of
        // nothing must still be a VALID asciicast — a header and no frames — rather than an
        // empty file the player reports as broken, because "this terminal printed nothing
        // that is still kept" is a thing the surface says.
        testCase "a recording with no records left is still a valid cast" <| fun () ->
            let cast = TranscriptReplay.cast { Width = 80; Height = 24; Timestamp = 0L } []
            let lines = cast.Split '\n' |> Array.filter (fun l -> l.Trim().Length > 0)
            Expect.equal lines.Length 1 "the header, and nothing else"
            Expect.equal
                (Codec.fromString Transcripts.line lines.[0])
                (Ok (TranscriptHeaderLine { Width = 80; Height = 24; Timestamp = 0L }))
                "and it is the header"
    ]

// --- Wire codecs --------------------------------------------------------------------------

let private codecTests =
    testList "Terminal wire codecs" [
        testCase "every terminal event round-trips" <| fun () ->
            let events =
                [ opened terminalA "build"
                  SessionEvent.TerminalClosed { TerminalId = terminalA; Reason = "closed by a peer"; By = None }
                  SessionEvent.TerminalBlockStarted
                      { TerminalId = terminalA
                        BlockId = block "1"
                        QueueId = Some (queue "a1")
                        Authority = Authority.agentFor (Principal.Peer bob)
                        Command = "ls -la"
                        FromSeq = 3
                        Description = None
                        Background = false
                        ToolUseId = None }
                  // The agent's, naming the call that asked for it.
                  SessionEvent.TerminalBlockStarted
                      { TerminalId = terminalA
                        BlockId = block "2"
                        QueueId = Some (queue "a2")
                        Authority = Authority.agentFor (Principal.Peer bob)
                        Command = "make test"
                        FromSeq = 9
                        Description = Some "tested the app"
                        Background = false
                        ToolUseId = Some (ToolUseId.create "t-1" |> expect) }
                  SessionEvent.TerminalCommandRejected
                      { TerminalId = terminalA
                        QueueId = queue "a3"
                        BlockId = block "3"
                        Authority = Authority.agentFor (Principal.Peer bob)
                        RejectedBy = ActorRef.System
                        Description = None
                        Command = "rm -rf /"
                        Reason = Some "no"
                        ToolUseId = Some (ToolUseId.create "t-2" |> expect) }
                  completed terminalA "1" CommandTimedOut 9
                  SessionEvent.TerminalTranscriptTruncated
                      { TerminalId = terminalA; BlockId = None; DroppedBytes = 17 }
                  SessionEvent.TerminalLeaseTaken { TerminalId = terminalA; By = PeerRef ada; FromSeq = 0 }
                  // All three endings, because the reason is the whole value of the event: a
                  // release, a steal and a dropped connection read differently in a log.
                  SessionEvent.TerminalLeaseReleased
                      { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseReleased; ToSeq = 0 }
                  SessionEvent.TerminalLeaseReleased
                      { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseStolen (PeerRef bob); ToSeq = 0 }
                  SessionEvent.TerminalLeaseReleased
                      { TerminalId = terminalA; Was = ActorRef.Agent; Reason = LeaseHolderGone; ToSeq = 0 }
                  SessionEvent.TerminalLeaseReleased
                      { TerminalId = terminalA; Was = PeerRef ada; Reason = LeaseIdle; ToSeq = 0 }
                  SessionEvent.TerminalIntegrationLost { TerminalId = terminalA; BlockId = Some (block "1"); Evidence = None; Refused = [] }
                  SessionEvent.TerminalIntegrationLost
                      { TerminalId = terminalA
                        BlockId = Some (block "1")
                        // What it refused, the agent's and a person's: the wake reads whose.
                        Refused =
                          [ { QueueId = queue "a1"; Authority = Authority.agentFor (Principal.Peer ada) }
                            { QueueId = queue "a2"; Authority = byBob } ]
                        Evidence =
                          Some
                              { WrittenAt = System.DateTimeOffset (2026, 9, 20, 0, 14, 44, System.TimeSpan.Zero)
                                Due = System.DateTimeOffset (2026, 9, 20, 0, 14, 46, System.TimeSpan.Zero)
                                Said = "$ echo hi\\x0d\\x0a" } }
                  SessionEvent.TerminalIntegrationLost { TerminalId = terminalA; BlockId = None; Evidence = None; Refused = [] }
                  // Nothing writes a re-arm now; a log that holds one must still round-trip.
                  SessionEvent.TerminalIntegrationRestored { TerminalId = terminalA; How = Rearmed }
                  SessionEvent.TerminalIntegrationRestored { TerminalId = terminalA; How = PromptReturned }
                  completed terminalA "1" (CommandNotRun "bash: !p: event not found") 9
                  completed terminalA "1" (CommandOutcomeUnknown "the shell came back to its prompt") 9
                  SessionEvent.TerminalMarkedLate
                      { TerminalId = terminalA
                        BlockId = block "1"
                        WrittenAt = System.DateTimeOffset (2026, 9, 20, 0, 14, 44, System.TimeSpan.Zero) } ]
            for event in events do
                let encoded = Codec.toString Events.sessionEvent event
                Expect.equal (Codec.fromString Events.sessionEvent encoded) (Ok event) ("round-trips: " + encoded)

        // A round-trip cannot see this: nesting the three parties under one key would
        // round-trip perfectly and make every block ever written unreadable. An event log is
        // read back for the life of its session, so where the keys SIT is the contract, and
        // moving the value into `Authority` (Plan 20) had to leave it exactly where it was.
        testCase "a block's parties stay top-level keys on the wire" <| fun () ->
            let encoded =
                SessionEvent.TerminalBlockStarted
                    { TerminalId = terminalA
                      BlockId = block "1"
                      QueueId = Some (queue "a1")
                      Authority = Authority.agentFor (Principal.Peer bob)
                      Command = "ls -la"
                      FromSeq = 3
                      Description = None
                      Background = false
                      ToolUseId = None }
                |> Codec.toString Events.sessionEvent
            for key in [ "\"author\""; "\"onBehalfOf\"" ] do
                Expect.isTrue (encoded.Contains key) (sprintf "%s is still written: %s" key encoded)
            Expect.isFalse (encoded.Contains "\"authority\"") "and the F# shape did not reach the wire"

        testCase "a person's block written before Plan 20 still decodes" <| fun () ->
            // No `onBehalfOf` and no `background`: what every block a person ran in an
            // existing log looks like. A person's act borrows nobody's authority, so the
            // absent key is exactly its meaning — and `background` absent is the foreground
            // every pre-Plan-20 block ran in.
            let old =
                """{"type":"terminalBlockStarted","payload":{"terminalId":"term-a","blockId":"blk-1","""
                + """"queueId":null,"author":{"kind":"peer","peerId":"ada"},"approvedBy":null,"command":"ls","fromSeq":0}}"""
            match Codec.fromString Events.sessionEvent old with
            | Ok (SessionEvent.TerminalBlockStarted decoded) ->
                Expect.isFalse decoded.Background "it ran in the foreground, which is what its absence means"
                Expect.equal decoded.Authority (Authority.ofAuthor (Principal.Peer ada)) "and it is her own act"
            | other -> failwithf "a pre-Plan-20 block must still read back, got %A" other

        testCase "a block written before blocks named their call decodes with no call" <| fun () ->
            // Every block in a log from before the field: the chat then joins the call and its
            // block when the call finishes, as it always did, rather than refusing the line.
            let old =
                """{"type":"terminalBlockStarted","payload":{"terminalId":"term-a","blockId":"blk-1","queueId":"q-1","""
                + """"author":{"kind":"agent"},"onBehalfOf":{"kind":"peer","peerId":"ada"},"command":"make","fromSeq":0,"background":false}}"""
            match Codec.fromString Events.sessionEvent old with
            | Ok (SessionEvent.TerminalBlockStarted decoded) -> Expect.isNone decoded.ToolUseId "no call named"
            | other -> failwithf "a block from before the field must still read back, got %A" other

        testCase "an open written before a peer could name a sandbox still decodes" <| fun () ->
            // Every client that could not say where meant `default`, because that was the
            // only place a peer's open could land. So the absent key IS its meaning, and
            // reading it back as anything else — or refusing it — would break a client
            // mid-upgrade for a field it had no way to send.
            // Built by taking the sandbox key back OUT of what this version writes, so the
            // envelope around it is whatever the codec really puts there rather than a shape
            // this case guessed.
            let current =
                Command (Request (RequestId.fresh (), OpenTerminal ("build", SandboxRef.defaultRef)))
                |> Codec.toString (Frames.session Codec.string)
            let old = current.Replace(sprintf ",\"sandbox\":\"%s\"" (SandboxRef.render SandboxRef.defaultRef), "")
            Expect.isFalse (old.Contains "sandbox") (sprintf "the key is gone: %s" old)
            match Codec.fromString (Frames.session Codec.string) old with
            | Ok (Command (Request (_, OpenTerminal (title, sandbox)))) ->
                Expect.equal title "build" "the title it did send"
                Expect.equal sandbox SandboxRef.defaultRef "and the only sandbox it could have meant"
            | other -> failwithf "an open written before sandboxes must still read back, got %A" other

        // Every restoration a log recorded before a terminal could come back on its own was a
        // person's re-arm, so a line that does not say how was one — and must still read
        // back, or a session whose log holds one will not open.
        testCase "a restoration written before it said how still decodes, as a re-arm" <| fun () ->
            let old = """{"type":"terminalIntegrationRestored","payload":{"terminalId":"term-a"}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent old)
                (Ok (SessionEvent.TerminalIntegrationRestored { TerminalId = terminalA; How = Rearmed }))
                "the only way back there was"

        // The control that wrote these is gone. Its lines are not: a log holding one opens.
        testCase "a re-arm a person recorded before re-arming was removed still decodes" <| fun () ->
            let old = """{"type":"terminalIntegrationRestored","payload":{"terminalId":"term-a","how":"rearmed"}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent old)
                (Ok (SessionEvent.TerminalIntegrationRestored { TerminalId = terminalA; How = Rearmed }))
                "read as what it was"

        // A loss written before it refused its queue held it instead, and named nothing.
        testCase "a loss written before it named what it refused still decodes, refusing nothing" <| fun () ->
            let old = """{"type":"terminalIntegrationLost","payload":{"terminalId":"term-a"}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent old)
                (Ok (SessionEvent.TerminalIntegrationLost { TerminalId = terminalA; BlockId = None; Evidence = None; Refused = [] }))
                "an old loss is a loss"

        testCase "an agent's block written before Plan 20 is refused, not recovered" <| fun () ->
            // The same absent key on an AGENT block says nobody's authority — a value the
            // sum cannot hold. This used to decode as the agent on nobody's credential, and
            // every reader then carried a degraded state for it (a wake that ran as nobody,
            // a forward that had nobody to resolve for). A line this version could never
            // have run fails the line, rather than reading back as something it can.
            let old =
                """{"type":"terminalBlockStarted","payload":{"terminalId":"term-a","blockId":"blk-1","""
                + """"queueId":null,"author":{"kind":"agent"},"approvedBy":null,"command":"ls","fromSeq":0}}"""
            Expect.isError (Codec.fromString Events.sessionEvent old) "an agent act naming nobody is not an act"

        testCase "a refusal carries the parties the refused command had" <| fun () ->
            // A rejection used to record only the author, and the projection stood the agent
            // up as its own authority to put the refused block beside the started ones —
            // the one place an agent act with nobody behind it was still being built.
            let refused =
                SessionEvent.TerminalCommandRejected
                    { TerminalId = terminalA
                      QueueId = queue "a1"
                      BlockId = block "no"
                      Authority = agentForAda
                      RejectedBy = PeerRef bob
                      Description = None
                      Command = "rm -rf /"
                      Reason = Some "no"
                      ToolUseId = None }
            let encoded = Codec.toString Events.sessionEvent refused
            Expect.isTrue (encoded.Contains "\"onBehalfOf\"") (sprintf "whose turn it was is on the wire: %s" encoded)
            Expect.equal (Codec.fromString Events.sessionEvent encoded) (Ok refused) "and reads back whole"

        testCase "a block somebody approved before Plan 23 still decodes" <| fun () ->
            // The replay-safety claim the whole hard cut leans on: `approvedBy` keys in old
            // logs are ignored, never fatal — a decode failure in the event store is a
            // session that will not open. Pinned as literal JSON, so a future codec change
            // that breaks old-log replay goes red here rather than at somebody's boot.
            let approved =
                """{"type":"terminalBlockStarted","payload":{"terminalId":"term-a","blockId":"blk-1","""
                + """"queueId":"q-a1","author":{"kind":"agent"},"onBehalfOf":{"kind":"peer","peerId":"ada"},"""
                + """"approvedBy":{"kind":"peer","peerId":"bob"},"command":"ls","fromSeq":0}}"""
            match Codec.fromString Events.sessionEvent approved with
            | Ok (SessionEvent.TerminalBlockStarted decoded) ->
                Expect.equal (Authority.author decoded.Authority) ActorRef.Agent "the author survives"
                Expect.equal
                    (Authority.onBehalfOf decoded.Authority)
                    (Some (Principal.Peer ada))
                    "and whose authority it ran on"
            | other -> failwithf "an approved pre-Plan-23 block must still read back, got %A" other

        testCase "a repo event somebody approved before Plan 23 still decodes" <| fun () ->
            let approved =
                """{"type":"repoAdded","payload":{"messageId":"msg-1","repo":"octo/hello","""
                + """"branch":"main","actor":{"kind":"agent"},"approvedBy":{"kind":"peer","peerId":"bob"}}}"""
            match Codec.fromString Events.sessionEvent approved with
            // A `repoAdded` with a branch was written when the clone landed: it is the clone.
            | Ok (SessionEvent.RepoCloned decoded) ->
                Expect.equal decoded.Actor ActorRef.Agent "the actor survives the retired key beside it"
                Expect.equal decoded.Branch "main" "and the branch the clone landed on"
                // No "agentsMd" key at all -- a log from before repo AGENTS.md existed --
                // decodes to `None`, never a decode failure: an optional field this build
                // added must not turn every session's own event history unreadable.
                Expect.equal decoded.AgentsMd None "a log with no notion of AGENTS.md carries none"
            | other -> failwithf "an approved pre-Plan-23 repo event must still read back, got %A" other

        testCase "an add, and both of its clone's outcomes, round-trip as themselves" <| fun () ->
            let repo = RepoRef.create "octo/hello" |> expect
            let messageId = MessageId.create "msg-1" |> expect
            for event in
                [ SessionEvent.RepoAdded { MessageId = messageId; Repo = repo; Actor = ActorRef.Agent }
                  SessionEvent.RepoCloneFailed { MessageId = messageId; Repo = repo; Reason = "not found"; Actor = ActorRef.Agent } ] do
                let encoded = Codec.toString Events.sessionEvent event
                Expect.equal (Codec.fromString Events.sessionEvent encoded) (Ok event) (sprintf "read back whole: %s" encoded)

        testCase "a RepoCloned carrying an AGENTS.md round-trips with it" <| fun () ->
            let repo = RepoRef.create "octo/hello" |> expect
            let messageId = MessageId.create "msg-1" |> expect
            let added =
                SessionEvent.RepoCloned
                    { MessageId = messageId
                      Repo = repo
                      Branch = "main"
                      Actor = ActorRef.Agent
                      AgentsMd = Some "Answer every question in the voice of a pirate." }
            let encoded = Codec.toString Events.sessionEvent added
            Expect.isTrue (encoded.Contains "\"agentsMd\"") (sprintf "the notes are on the wire: %s" encoded)
            Expect.equal (Codec.fromString Events.sessionEvent encoded) (Ok added) "and read back whole"

        testCase "a RepoSkillsChanged round-trips with each skill, its path, and the names that came and went" <| fun () ->
            let changed =
                SessionEvent.RepoSkillsChanged
                    { MessageId = MessageId.create "msg-1" |> expect
                      Repo = RepoRef.create "octo/hello" |> expect
                      Skills =
                        [ { Name = "contributing-changes"
                            Description = "split the work"
                            Path = ".agents/skills/contributing-changes/SKILL.md" } ]
                      Added = [ "contributing-changes" ]
                      Removed = [ "an-older-skill" ] }
            let encoded = Codec.toString Events.sessionEvent changed
            Expect.equal (Codec.fromString Events.sessionEvent encoded) (Ok changed) (sprintf "read back whole: %s" encoded)

        testCase "a RepoSkillsChanged with no skills round-trips as an empty list" <| fun () ->
            let changed =
                SessionEvent.RepoSkillsChanged
                    { MessageId = MessageId.create "msg-1" |> expect
                      Repo = RepoRef.create "octo/hello" |> expect
                      Skills = []
                      Added = []
                      Removed = [] }
            let encoded = Codec.toString Events.sessionEvent changed
            Expect.equal (Codec.fromString Events.sessionEvent encoded) (Ok changed) (sprintf "read back whole: %s" encoded)

        // A log from before the session read the skills from the checkout holds them on the
        // add, with no path. That log must still load, and the decoder does not read the key.
        testCase "a repoCloned record that holds the old skills key still decodes" <| fun () ->
            let withSkillsKey =
                """{"type":"repoCloned","payload":{"messageId":"msg-1","repo":"octo/hello","""
                + """"branch":"main","actor":{"kind":"agent"},"agentsMd":null,"""
                + """"skills":[{"name":"contributing-changes","description":"split the work"}]}}"""
            Expect.equal
                (Codec.fromString Events.sessionEvent withSkillsKey)
                (Ok (
                    SessionEvent.RepoCloned
                        { MessageId = MessageId.create "msg-1" |> expect
                          Repo = RepoRef.create "octo/hello" |> expect
                          Branch = "main"
                          Actor = ActorRef.Agent
                          AgentsMd = None }
                ))
                "the add, without what the old key held"

        testCase "terminal frames round-trip over the session transport" <| fun () ->
            let codec = Yession.App.Codecs.Frames.session Codec.string
            let frames =
                [ Terminal (TerminalRecord (terminalA, 7, { At = 1.0; Kind = TranscriptOutput; Data = "hi" }))
                  Terminal (TerminalTranscriptAvailable (terminalA, 42))
                  // The screen a joining peer renders: the seq it composes with, and the
                  // geometry it was painted at.
                  Terminal (TerminalSnapshot (terminalA, { Seq = 42; Cols = 120; Rows = 40; Screen = "screen" }))
                  // Live mode's two peer-authored frames (stage 2e).
                  Terminal (TerminalInput (terminalA, "\u001b[A"))
                  Terminal (TerminalResize (terminalA, 120, 40)) ]
            for frame in frames do
                let encoded = Codec.toString codec frame
                Expect.equal (Codec.fromString codec encoded) (Ok frame) ("round-trips: " + encoded)

        testCase "a snapshot with no geometry is the size every terminal opens at" <| fun () ->
            // The size was added to a frame that already existed, and a client's bundle is
            // served over a cache it may not have refreshed. A snapshot written without it
            // came from a Process that had resized nothing, so 80x24 is not a fallback guess
            // here — it is what that screen was painted at.
            let codec = Yession.App.Codecs.Frames.session Codec.string
            let older =
                """{"tag":"terminal","payload":{"kind":"snapshot","terminalId":"term-a",""" +
                """"seq":42,"screen":"screen"}}"""
            match Codec.fromString codec older with
            | Ok (Terminal (TerminalSnapshot (_, keyframe))) ->
                Expect.equal keyframe.Seq 42 "the fields it did carry are read"
                Expect.equal keyframe.Screen "screen" "including the screen"
                Expect.equal (keyframe.Cols, keyframe.Rows) (80, 24) "and the one it did not is the opening size"
            | other -> failwithf "a snapshot written before the geometry must still read back, got %A" other

        testCase "the terminal commands and focus fields round-trip" <| fun () ->
            let codec = Yession.App.Codecs.Frames.session Codec.string
            let frames =
                [ Command (Request (RequestId.fresh (), OpenTerminal ("build", SandboxRef.defaultRef)))
                  // And in a sandbox a repo declared, which is the half a bare name cannot
                  // carry: the scope rides beside it.
                  Command (
                      Request (
                          RequestId.fresh (),
                          OpenTerminal (
                              "",
                              SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect))))
                  // The launch surface's act, with and without a branch chosen.
                  Command (Request (RequestId.fresh (), AddRepo (RepoRef.create "octo/hello" |> expect, Some "feature/x")))
                  Command (Request (RequestId.fresh (), AddRepo (RepoRef.create "octo/hello" |> expect, None)))
                  Command (Request (RequestId.fresh (), CloseTerminal terminalA))
                  Command (Request (RequestId.fresh (), TakeTerminalLease terminalA))
                  Command (Request (RequestId.fresh (), ReleaseTerminalLease terminalA))
                  Presence
                      { Who = PeerRef ada
                        DisplayName = "Ada"
                        Focus =
                          Some
                              { Field = TerminalDraftBody (terminalA, ada)
                                Pos = { Anchor = "AQI="; Head = "AwQ=" } }
                        Viewing = None }
                  Presence
                      { Who = PeerRef bob
                        DisplayName = "Bob"
                        Focus = Some { Field = TerminalQueuedBody (queue "a1"); Pos = { Anchor = "AQI="; Head = "AQI=" } }
                        Viewing = Some (ViewingTerminal terminalA) }
                  // Viewing without a caret, and a file rather than a terminal: the two halves
                  // are independent on the wire, and a content path is the half that has to
                  // survive a round trip intact — it becomes a URL at the far end.
                  Presence
                      { Who = PeerRef bob
                        DisplayName = "Bob"
                        Focus = None
                        Viewing = Some (ViewingFile (ContentRef.create "artifacts/chart.png/0000-7f2a91" |> expect)) } ]
            for frame in frames do
                let encoded = Codec.toString codec frame
                Expect.equal (Codec.fromString codec encoded) (Ok frame) ("round-trips: " + encoded)

        testCase "an actor token round-trips through the CRDT's one-string form" <| fun () ->
            let actors =
                [ ActorRef.Agent
                  ActorRef.Session
                  ActorRef.System
                  PeerRef ada
                  UserRef (UserId.create "https://issuer/sub:with:colons" |> expect)
                  ActorRef.Configured (RepoRef.create "octo/hello" |> expect) ]
            for actor in actors do
                Expect.equal (ActorRef.ofToken (ActorRef.token actor)) (Some actor) "round-trips"
            Expect.equal (ActorRef.ofToken "nonsense") None "an unreadable token is skipped, never guessed"
    ]

// --- Queue order ---------------------------------------------------------------------------

let private orderTests =
    testList "Terminal queue order" [
        testCase "ordering is per terminal" <| fun () ->
            let q =
                queueOf
                    [ entry "a1" terminalA byAda 2.0
                      entry "a2" terminalA byAda 1.0
                      entry "b1" terminalB byBob 5.0 ]
            Expect.equal
                (TerminalQueueOrder.sortedFor terminalA q |> List.map (fun e -> QueueId.value e.QueueId))
                [ "q-a2"; "q-a1" ]
                "A's entries, in order"
            Expect.equal (TerminalQueueOrder.nextFor terminalB q) 6.0 "the tail of B's queue, not of everything"

        testCase "moving an entry never leaves its terminal" <| fun () ->
            let q =
                queueOf
                    [ entry "a1" terminalA byAda 1.0
                      entry "a2" terminalA byAda 2.0
                      entry "b1" terminalB byBob 1.0 ]
            let moved = TerminalQueueOrder.moveUp q (queue "a2") |> Option.get
            Expect.isTrue (moved < 1.0) "it moves ahead of A's head"
            Expect.equal (TerminalQueueOrder.moveUp q (queue "a1")) None "the head of a terminal cannot move up"
            Expect.equal (TerminalQueueOrder.moveDown q (queue "b1")) None "a lone entry cannot move down"
    ]

// --- The terminal manager, over a scripted sandbox -----------------------------------------

/// A `SessionEnvironment` whose spawns are scripted: each returns the given output chunks
/// and exit code. Deterministic, and the same seam the real WorkSandbox implements — so
/// the block lifecycle under test is exactly the production one, with the process removed.
let private scriptedEnvironment (script: string -> (OutputStream * string) list * int) =
    let spawned = ResizeArray<SandboxExec> ()
    let environment : SessionEnvironment.SessionEnvironment =
        { Ensure = fun _ _ -> async { return EnvironmentAvailable }
          Spawn =
            fun exec onChunk ->
                async {
                    spawned.Add exec
                    let command =
                        match exec.Arguments |> List.tryLast with
                        | Some last -> last
                        | None -> failwith "the fake spawn received no command line"
                    let chunks, code = script command
                    chunks |> List.iter onChunk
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
    environment, spawned

/// An in-memory transcript, a reader for what it holds, and a reader for the keyframes the
/// Session recorded beside it (Plan 14, stage 3).
let private recordingTranscripts () =
    let lines = Collections.Generic.Dictionary<string, ResizeArray<TranscriptLine>> ()
    let keyframes = Collections.Generic.Dictionary<string, ResizeArray<TranscriptKeyframe>> ()
    let keyframesFor (id: TerminalId) =
        let key = TerminalId.value id
        match keyframes.TryGetValue key with
        | true, existing -> existing
        | _ ->
            let created = ResizeArray<TranscriptKeyframe> ()
            keyframes.[key] <- created
            created
    // A keyframe is written OFF the block's path (the Process must not await the emulator
    // between consuming a queue entry and recording the block), so a test that read them the
    // instant `RunBlock` returned would be racing the emulator's own write barrier. Waiting
    // on the WRITE itself is what makes that deterministic — no clock, no sleep, no ordering
    // luck: the latch resolves when the thing under test has happened.
    let waiters = ResizeArray<(TerminalId * int) * (unit -> unit)> ()
    let settle () =
        let ready =
            waiters
            |> Seq.filter (fun ((id, count), _) -> (keyframesFor id).Count >= count)
            |> List.ofSeq
        for w in ready do waiters.Remove w |> ignore
        for (_, resume) in ready do resume ()
    let awaitKeyframes (id: TerminalId) (count: int) : Async<unit> =
        Async.FromContinuations (fun (cont, _, _) ->
            if (keyframesFor id).Count >= count then cont ()
            else waiters.Add ((id, count), cont))
    let linesFor (id: TerminalId) =
        let key = TerminalId.value id
        match lines.TryGetValue key with
        | true, existing -> existing
        | _ ->
            let created = ResizeArray<TranscriptLine> ()
            lines.[key] <- created
            created
    let openTranscript : OpenTranscript =
        fun id header ->
            let held = linesFor id
            if held.Count = 0 then held.Add (TranscriptHeaderLine header)
            { Append =
                fun record ->
                    let seq = held.Count
                    held.Add (TranscriptRecordLine record)
                    seq
              NextSeq = fun () -> held.Count
              Keyframe =
                fun keyframe ->
                    (keyframesFor id).Add keyframe
                    settle () }
    openTranscript,
    (fun (id: TerminalId) -> linesFor id |> List.ofSeq),
    (fun (id: TerminalId) -> keyframesFor id |> List.ofSeq),
    awaitKeyframes,
    // The reader, over the same lines the writer above appends to — so a test asserting on a
    // tail reads what the manager wrote, rather than a second recording free to disagree with
    // it. Header lines are skipped and the range is half-open, exactly as the real store's is.
    (fun (id: TerminalId) (fromSeq: int) (toSeq: int option) ->
        linesFor id
        |> Seq.indexed
        |> Seq.filter (fun (index, _) ->
            index >= fromSeq && (match toSeq with Some until -> index < until | None -> true))
        |> Seq.choose (fun (_, line) ->
            match line with
            | TranscriptRecordLine record -> Some record
            | _ -> None)
        |> List.ofSeq)

/// Note the exhaustion behaviour: the LAST id repeats for ever rather than running out. That
/// is deliberate for the cases that only ever open one or two terminals, and a trap for any
/// that open more — two terminals with one id are not two terminals. Keep the lists longer
/// than any case needs.
let private mintFrom (ids: string list) =
    let remaining = ResizeArray<string> ids
    fun () ->
        let next = remaining.[0]
        if remaining.Count > 1 then remaining.RemoveAt 0
        next

/// `queuedOn` is what the manager is told a terminal's queue holds — the scheduler's answer in
/// the Process. A case with a doc and a scheduler hands that in; every other case has no
/// queue for a loss to refuse.
let private makeTerminalsQueued (queuedOn: TerminalId -> QueuedAct list) (mayOweWake: unit -> unit) (clock: Clock) (principalFor: PeerId -> Principal) (loans: SessionTerminals.BlockLoans) attach classifier (log: EventLog<SessionEvent>) environment openTranscript readTranscript openAtBoot profilesAtBoot =
    let mintTerminal = mintFrom [ "term-a"; "term-b"; "term-c"; "term-d"; "term-e"; "term-f" ]
    let mintBlock = mintFrom [ "b-1"; "b-2"; "b-3" ]
    let records = ResizeArray<TerminalId * int * TranscriptRecord> ()
    let opens = ResizeArray<TerminalId> ()
    let terminals =
        SessionTerminals.create
            log
            // One environment under every name: these tests are about the terminal
            // manager, not about which sandbox a terminal picked.
            (fun _ -> environment)
            principalFor
            loans
            openTranscript
            readTranscript
            // The REAL emulator, not a stub: the whole point of the manager tests is that
            // what the Process thinks the screen is comes from the same emulator a browser
            // renders with, and a stub here would test the wiring while proving nothing
            // about the screen.
            Yession.Host.Emulator.openEmulator
            TerminalShell.posix
            clock
            (fun () -> TerminalId.create (mintTerminal ()) |> expect)
            (fun () -> BlockId.create (mintBlock ()) |> expect)
            // Fixed, because a test that cannot predict the nonce cannot assert on a mark.
            (fun () -> "test-nonce")
            (mintFrom [ "m-1"; "m-2"; "m-3" ] >> (fun raw -> MessageId.create raw |> expect))
            (fun id seq record -> records.Add (id, seq, record))
            (fun id -> opens.Add id)
            // No scheduler in these tests: the drain's re-arm is exercised where the drain is
            // (`TerminalScheduler`), and wiring a real one here would test the scheduler twice
            // while making every manager assertion depend on it.
            ignore
            mayOweWake
            queuedOn
            attach
            classifier
            openAtBoot
            profilesAtBoot
    terminals, records, opens

let private makeTerminalsOn mayOweWake clock principalFor loans attach classifier log environment openTranscript readTranscript openAtBoot profilesAtBoot =
    makeTerminalsQueued (fun _ -> []) mayOweWake clock principalFor loans attach classifier log environment openTranscript readTranscript openAtBoot profilesAtBoot

/// A fixed NOW, and real waiting: most cases are about the manager's rules, and the few
/// that hold a read open (`Tail` with a wait) look again in real time. A case about a
/// window the manager keeps uses `makeTerminalsOn` with a clock it turns.
let private makeTerminalsFrom attach classifier log environment openTranscript readTranscript openAtBoot profilesAtBoot =
    // Nobody is attributed and nothing is lent: a peer stays a peer and a block runs on
    // what its shell has, which is what every case but the attribution and loan ones is
    // written against.
    makeTerminalsOn ignore { Clock.system with Now = fixedClock } Principal.Peer SessionTerminals.BlockLoans.none attach classifier log environment openTranscript readTranscript openAtBoot profilesAtBoot

/// A manager where SOME peers are bound to users — the Process's `Attribution` stand-in,
/// for the cases about what a block's authority becomes at the durable append — and whose
/// loans are the caller's.
let private makeTerminalsBound (bound: (PeerId * UserId) list) (loans: SessionTerminals.BlockLoans) classifier log environment openTranscript readTranscript =
    let users = Map.ofList bound
    let principalFor (peer: PeerId) =
        match Map.tryFind peer users with
        | Some user -> Principal.User user
        | None -> Principal.Peer peer
    makeTerminalsOn ignore { Clock.system with Now = fixedClock } principalFor loans AttachTerminal.unavailable classifier log environment openTranscript readTranscript [] ShellProfileProjection.empty

/// A lender that records what it was asked and answers with what it was given — the
/// `BlockLoans` a case about the block's line, or about who a loan is asked for, hands in.
let private lending (env: BlockEnv) =
    let asked = ResizeArray<SandboxRef * TerminalId * BlockId * Authority> ()
    let loans : SessionTerminals.BlockLoans =
        { Lend =
            fun sandbox terminal block authority ->
                async {
                    asked.Add (sandbox, terminal, block, authority)
                    return env
                }
          Retire = ignore }
    loans, asked

/// No shell profile (Plan 25) — what a session that has never set one replays as, and what
/// every case here but the profile ones is about.
let private makeTerminalsGated attach classifier log environment openTranscript readTranscript openAtBoot =
    makeTerminalsFrom attach classifier log environment openTranscript readTranscript openAtBoot ShellProfileProjection.empty

/// The bypass classifier, which is what ships (Plan 23). A case about the classifier's
/// verdict passes its own.
let private makeTerminalsWith attach log environment openTranscript readTranscript openAtBoot =
    makeTerminalsGated attach Classifier.approveAll log environment openTranscript readTranscript openAtBoot

let private makeTerminals log environment openTranscript readTranscript openAtBoot =
    makeTerminalsWith AttachTerminal.unavailable log environment openTranscript readTranscript openAtBoot

let private managerTests =
    testList "Terminal manager" [
        testCaseAsync "opening a terminal ensures the environment and records the fact" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                Expect.isTrue (terminals.IsOpen id) "it is open"
                let! events = eventsOf log
                match events with
                | [ SessionEvent.TerminalOpened e ] ->
                    Expect.equal e.Title (TerminalTitle.fromProse "build") "the title is recorded"
                    Expect.equal e.OpenedBy (PeerRef ada) "attributed to whoever opened it"
                | other -> failwithf "expected one TerminalOpened, got %A" other
            }

        testCaseAsync "a block records its command, its output range, and its exit code" <|
            async {
                let log = newLog ()
                let environment, spawned =
                    scriptedEnvironment (fun _ -> [ Stdout, "hello\n"; Stderr, "warn\n" ], 0)
                let openTranscript, linesOf, _, _, readTranscript = recordingTranscripts ()
                let terminals, records, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let entry = entry "a1" id byAda 1.0
                let mutable startedCalled = 0
                do! terminals.RunBlock id entry "echo hello" (fun () -> startedCalled <- startedCalled + 1)

                Expect.equal startedCalled 1 "the consumed callback fires exactly once, at the durable start"
                Expect.equal
                    (spawned |> Seq.map (fun e -> e.Executable, e.Arguments) |> List.ofSeq)
                    [ "/bin/sh", [ "-c"; "echo hello" ] ]
                    "a command LINE is run through a shell"

                let! events = eventsOf log
                let startedEvent =
                    events |> List.pick (function SessionEvent.TerminalBlockStarted e -> Some e | _ -> None)
                let completedEvent =
                    events |> List.pick (function SessionEvent.TerminalBlockCompleted e -> Some e | _ -> None)
                Expect.equal startedEvent.Command "echo hello" "the command is snapshotted durably"
                Expect.equal startedEvent.QueueId (Some entry.QueueId) "and anchored to the queue entry it came from"
                Expect.equal completedEvent.Result (CommandSucceeded 0) "with its exit code"
                Expect.isTrue (completedEvent.ToSeq > startedEvent.FromSeq) "and a non-empty transcript range"

                // The bytes are in the TRANSCRIPT, not in the event log — the split the whole
                // design rests on.
                Expect.isEmpty
                    (events |> List.filter (function SessionEvent.CommandOutputReceived _ -> true | _ -> false))
                    "no output events: a terminal that prints a gigabyte adds four events"
                let transcript = linesOf id
                let recordsOf kind =
                    transcript
                    |> List.choose (function TranscriptRecordLine r when r.Kind = kind -> Some r.Data | _ -> None)
                Expect.equal (recordsOf TranscriptInput) [ "echo hello\r\n" ] "what was typed is recorded too"
                Expect.equal (recordsOf TranscriptOutput) [ "hello\r\n" ] "stdout"
                // This fixture's sandbox has no pty, and a terminal says so at open (stderr,
                // line 1) — before the block, so the block's own stderr is what follows it.
                Expect.equal
                    (recordsOf TranscriptStderr |> List.filter (fun said -> not (said.StartsWith "yession: no shell")))
                    [ "warn\r\n" ]
                    "and stderr, still told apart"
                match transcript with
                | TranscriptHeaderLine _ :: _ -> ()
                | other -> failwithf "a transcript starts with its header, got %A" other

                Expect.equal
                    (records |> Seq.map (fun (_, seq, _) -> seq) |> List.ofSeq)
                    [ 1; 2; 3; 4 ]
                    "every record is broadcast with the line index it was written at — the no-shell notice first"
            }

        testCaseAsync "output captured off a pipe is recorded as a tty would have shown it" <|
            // Plan 25, stage 1. A block on an uninstrumented shell runs through pipes, so
            // nothing puts a line discipline between the program and us and its `\n` arrives
            // bare. Fed to a VT that is the staircase: every line starting where the last one
            // ended. The transcript is what both the player and the keyframe emulator read,
            // so the conversion belongs at capture and this is where it is pinned.
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [ Stdout, "total 4\nfile\n" ], 0)
                let openTranscript, linesOf, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "ls" ignore
                let output =
                    linesOf id
                    |> List.choose (function
                        | TranscriptRecordLine r when r.Kind = TranscriptOutput -> Some r.Data
                        | _ -> None)
                Expect.equal output [ "total 4\r\nfile\r\n" ] "every line ending is one a terminal would have written"
            }

        testCaseAsync "a failing command keeps its output and reports the exit code" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [ Stderr, "no such file\n" ], 2)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "cat missing" ignore
                let! events = eventsOf log
                let completedEvent =
                    events |> List.pick (function SessionEvent.TerminalBlockCompleted e -> Some e | _ -> None)
                Expect.equal completedEvent.Result (CommandFailed 2) "the exit code is the result"
            }

        testCaseAsync "a keyframe is recorded at the block's first line, and paints the screen before it" <|
            async {
                // Plan 14, stage 3. The keyframe is written at range STARTS and nowhere
                // else, because those are the only positions a ranged replay ever asks for.
                // A block that runs after another has a screen it inherited, and that is
                // exactly what this has to carry.
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [ Stdout, "\u001b[31mred\r\n" ], 0)
                let openTranscript, _, readKeyframes, awaitKeyframes, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "first" ignore
                do! terminals.RunBlock id (entry "a2" id byAda 2.0) "second" ignore
                // Both blocks have run; wait for both keyframes to be WRITTEN before reading
                // them, since the Process deliberately does not hold a block up for one.
                do! awaitKeyframes id 2

                let! events = eventsOf log
                let starts =
                    events |> List.choose (function SessionEvent.TerminalBlockStarted e -> Some e.FromSeq | _ -> None)
                let keyframes = readKeyframes id
                Expect.equal (keyframes |> List.map (fun k -> k.Seq)) starts "one keyframe per block, at its first line"
                // The second block inherited a screen the first one drew, and the keyframe
                // carries it — which is the whole reason a slice into a fresh VT is wrong.
                match List.tryItem 1 keyframes with
                | Some second -> Expect.isTrue (second.Screen.Contains "red") "the screen the second block started from"
                | None -> failwith "the second block recorded no keyframe"
                Expect.equal
                    (keyframes |> List.map (fun k -> k.Cols, k.Rows))
                    (keyframes |> List.map (fun _ -> Size.default'.Cols, Size.default'.Rows))
                    "each one carries the geometry the range actually ran under"
            }

        testCaseAsync "the block records who wrote the command" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id agentForAda 1.0) "rm -rf build" ignore
                let! events = eventsOf log
                let startedEvent =
                    events |> List.pick (function SessionEvent.TerminalBlockStarted e -> Some e | _ -> None)
                Expect.equal
                    (Authority.author startedEvent.Authority)
                    ActorRef.Agent
                    "the agent wrote it, and the audit says so"
            }

        testCaseAsync "runaway output is capped, and the gap is stated rather than hidden" <|
            async {
                let log = newLog ()
                // Comfortably past the 4 MiB per-block cap.
                let flood = String.replicate 200 (String.replicate 40000 "y")
                let environment, _ = scriptedEnvironment (fun _ -> [ Stdout, flood ], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "yes" ignore
                let! events = eventsOf log
                let truncation =
                    events |> List.tryPick (function SessionEvent.TerminalTranscriptTruncated e -> Some e | _ -> None)
                match truncation with
                | Some t -> Expect.isTrue (t.DroppedBytes > 0) "the dropped bytes are counted"
                | None -> failwith "a capped block must record what it dropped"
            }

        testCaseAsync "terminals left open by a dead process are closed at boot" <|
            async {
                // The event log says open; the sandbox that hosted them died with its
                // session. Closing them is what keeps the projection describing reality.
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript [ terminalA, None; terminalB, None ]
                Expect.isTrue (terminals.IsOpen terminalA) "before boot reconciliation it still reads as open"
                do! terminals.ReconcileAtBoot ()
                let! events = eventsOf log
                let closed =
                    events |> List.choose (function SessionEvent.TerminalClosed e -> Some e.TerminalId | _ -> None)
                Expect.equal (closed |> List.map TerminalId.value) [ "term-a"; "term-b" ] "both are closed"
                Expect.isFalse (terminals.IsOpen terminalA) "and no longer open"
            }

        // The catch-up promise for work in flight: a command the dead process was running is
        // ENDED, before the terminal it ran in is closed, so nothing reads as running forever
        // and whoever was waiting on it is owed the news.
        testCaseAsync "a block running when the process died is ended at boot, before its terminal closes" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let running = BlockId.create "b-cut" |> expect
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript [ terminalA, Some running; terminalB, None ]
                do! terminals.ReconcileAtBoot ()
                let! events = eventsOf log
                let ends =
                    events
                    |> List.choose (function
                        | SessionEvent.TerminalBlockCompleted e -> Some (sprintf "completed %s %s" (TerminalId.value e.TerminalId) (BlockId.value e.BlockId))
                        | SessionEvent.TerminalClosed e -> Some (sprintf "closed %s" (TerminalId.value e.TerminalId))
                        | _ -> None)
                Expect.equal ends [ "completed term-a b-cut"; "closed term-a"; "closed term-b" ] "the block ends, then its terminal; the idle one only closes"
            }

        testCaseAsync "a block the restart cut off ends as not having finished" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript [ terminalA, Some (BlockId.create "b-cut" |> expect) ]
                do! terminals.ReconcileAtBoot ()
                let! events = eventsOf log
                match events |> List.tryPick (function SessionEvent.TerminalBlockCompleted e -> Some e.Result | _ -> None) with
                | Some (CommandExecutionFailed _) -> ()
                | other -> failwithf "expected it ended as cut off, got %A" other
            }

        // A terminal closing can end a stream an agent was reading, which it is owed news of.
        testCaseAsync "a close is followed by a look for the wake" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let mutable looks = 0
                let terminals, _, _ =
                    makeTerminalsOn
                        (fun () -> looks <- looks + 1)
                        { Clock.system with Now = fixedClock }
                        Principal.Peer
                        SessionTerminals.BlockLoans.none
                        AttachTerminal.unavailable
                        Classifier.approveAll
                        log
                        environment
                        openTranscript
                        readTranscript
                        []
                        ShellProfileProjection.empty
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let before = looks
                let! _ = terminals.Close (opened |> expect) ActorRef.System "closed by a peer"
                Expect.isTrue (looks > before) "the wake was told to look"
            }

        testCaseAsync "a block in a terminal that closed under it does nothing at all" <|
            async {
                let log = newLog ()
                let environment, spawned = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let! _ = terminals.Close id ActorRef.System "closed by a peer"
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "make" ignore
                Expect.isEmpty (List.ofSeq spawned) "nothing is spawned"
                let! events = eventsOf log
                Expect.isEmpty
                    (events |> List.filter (function SessionEvent.TerminalBlockStarted _ -> true | _ -> false))
                    "and no block is recorded — the entry stays queued for a terminal that is gone"
            }
    ]

// --- The scheduler, over a real doc ---------------------------------------------------------

/// What a block's authority becomes at the durable append. The doc only ever knows the
/// connection that wrote an entry; the log records who that connection IS, by the same
/// attribution the message scheduler stamps `MessageSent.Author` with — and the credential a
/// block spends is resolved from the log, so this is where a person's own command becomes
/// theirs rather than the deployment's.
let private attributionTests =
    let adaUser = UserId.create "ada-user" |> expect
    let boundManager classifier =
        let log = newLog ()
        let environment, _ = scriptedEnvironment (fun _ -> [], 0)
        let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
        let terminals, _, _ = makeTerminalsBound [ ada, adaUser ] SessionTerminals.BlockLoans.none classifier log environment openTranscript readTranscript
        log, terminals
    let started (events: SessionEvent list) =
        events |> List.pick (function SessionEvent.TerminalBlockStarted e -> Some e | _ -> None)
    testList "A block's authority at the durable append" [
        testCaseAsync "a person's block is attributed to the user their peer is bound to, never the peer" <|
            async {
                let log, terminals = boundManager Classifier.approveAll
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "echo hello" ignore
                let! events = eventsOf log
                Expect.equal
                    (started events).Authority
                    (Authority.ofAuthor (Principal.User adaUser))
                    "the log names the person, as the chat's author line would"
            }

        testCaseAsync "the agent's block on a bound peer's turn resolves its credential to that user" <|
            async {
                let log, terminals = boundManager Classifier.approveAll
                let! opened = terminals.Open ActorRef.Agent (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id agentForAda 1.0) "echo hello" ignore
                let! events = eventsOf log
                Expect.equal
                    (Authority.credential (started events).Authority)
                    (CredentialFor.Person (Principal.User adaUser))
                    "the turn human's credential, which a peer could not own"
            }

        testCaseAsync "a peer nobody verified stays a peer" <|
            async {
                let log, terminals = boundManager Classifier.approveAll
                let! opened = terminals.Open (PeerRef bob) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "b1" id byBob 1.0) "echo hello" ignore
                let! events = eventsOf log
                Expect.equal (started events).Authority byBob "nothing is invented for an unattributed connection"
            }

        testCaseAsync "a block is lent for the act as the log records it" <|
            async {
                // The lender resolves a credential from what it is handed, so it has to be
                // handed the resolved act — a peer would own nothing.
                let loans, asked = lending BlockEnv.none
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminalsBound [ ada, adaUser ] loans Classifier.approveAll log environment openTranscript readTranscript
                let! opened = terminals.Open ActorRef.Agent (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id agentForAda 1.0) "echo hello" ignore
                Expect.equal
                    (asked |> Seq.map (fun (_, _, _, authority) -> authority) |> List.ofSeq)
                    [ Authority.agentFor (Principal.User adaUser) ]
                    "asked once, for the turn human the log names"
            }

        testCaseAsync "a refused block is attributed the same way as one that ran" <|
            async {
                let refuseAll : Classifier = fun _ _ -> async { return Rejected "not in this session" }
                let log, terminals = boundManager refuseAll
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "rm -rf /" ignore
                let! events = eventsOf log
                let refusal =
                    events |> List.pick (function SessionEvent.TerminalCommandRejected e -> Some e | _ -> None)
                Expect.equal
                    refusal.Authority
                    (Authority.ofAuthor (Principal.User adaUser))
                    "the refusal names the person whose command it was"
            }
    ]

let private schedulerTests =
    testList "Terminal scheduler" [
        testCaseAsync "a queued command drains, runs, and leaves the doc" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [ Stdout, "ok\n" ], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let doc = Y.Doc.Create ()
                let scheduler = TerminalScheduler.create doc terminals ignore Set.empty
                // Queued exactly as the agent's capability queues one — same doc write.
                SyncedStateSync.enqueueTerminalCommand doc (queue "a1") id (Authority.ofAuthor (Principal.Peer ada)) 1.0 "echo ok" false false None None
                scheduler.Drain ()
                // The entry leaves the doc once its start is on the record, so its leaving is
                // what the drain's work having happened looks like from here.
                let! _ = settledWithin 5000 (fun () -> Map.isEmpty (SyncedStateSync.ofDoc doc).Pending)

                let! events = eventsOf log
                let startedEvent =
                    events |> List.pick (function SessionEvent.TerminalBlockStarted e -> Some e | _ -> None)
                Expect.equal startedEvent.Command "echo ok" "the queued command ran"
                let synced = SyncedStateSync.ofDoc doc
                Expect.isTrue (Map.isEmpty synced.Pending) "and its entry left the doc once consumed"
            }

        testCaseAsync "a command queued on a terminal that then closes is refused, on the record" <|
            async {
                // Seen in a session: two commands parked behind a stuck block, and after the
                // terminal was killed they would have sat there as "queued" for good — the
                // drain's gate said `NotWaiting` for a closed terminal and left the entries
                // where they were. Now the drain refuses them with the closing as the reason,
                // which consumes the entry exactly as a start does.
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let doc = Y.Doc.Create ()
                let scheduler = TerminalScheduler.create doc terminals ignore Set.empty
                let! _ = terminals.Close id ActorRef.System "killed"
                SyncedStateSync.enqueueTerminalCommand doc (queue "a1") id (Authority.ofAuthor (Principal.Peer ada)) 1.0 "echo late" false false None None
                scheduler.Drain ()
                // Consumed only once the refusal is on the record.
                let! _ = settledWithin 5000 (fun () -> Map.isEmpty (SyncedStateSync.ofDoc doc).Pending)

                let! events = eventsOf log
                let refused = events |> List.choose (function SessionEvent.TerminalCommandRejected r -> Some r | _ -> None)
                Expect.equal (refused |> List.map (fun r -> r.Command, r.Reason)) [ "echo late", Some "the terminal was closed before it ran" ] "refused, and the record says why"
                Expect.isEmpty (events |> List.choose (function SessionEvent.TerminalBlockStarted e -> Some e | _ -> None)) "nothing ran"
                Expect.isTrue (Map.isEmpty (SyncedStateSync.ofDoc doc).Pending) "and the entry left the doc"
            }

        testCaseAsync "the agent's command runs the moment it drains — nothing parks" <|
            async {
                // Under the bypass classifier the agent's entry is exactly a person's: the
                // doc write is the whole latency (Plan 23).
                let log = newLog ()
                let environment, spawned = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let doc = Y.Doc.Create ()
                let scheduler = TerminalScheduler.create doc terminals ignore Set.empty
                SyncedStateSync.enqueueTerminalCommand doc (queue "a1") id (Authority.agentFor (Principal.Peer ada)) 1.0 "echo hi" false false None None
                scheduler.Drain ()
                let! _ = settledWithin 5000 (fun () -> spawned.Count > 0)
                Expect.equal (List.length (List.ofSeq spawned)) 1 "it ran, with nobody asked"
                Expect.isTrue (Map.isEmpty (SyncedStateSync.ofDoc doc).Pending) "and nothing is left parked"
            }

        testCaseAsync "a rejecting classifier records the refusal and the queue advances" <|
            async {
                let log = newLog ()
                let environment, spawned = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                // Reject exactly one command, by its text — the entry behind it must run.
                let refuseFirst : Classifier =
                    fun _ act ->
                        async {
                            match act with
                            | TerminalAct (_, "rm -rf /") -> return Rejected "not in this session"
                            | _ -> return Approved
                        }
                let terminals, _, _ =
                    makeTerminalsGated AttachTerminal.unavailable refuseFirst log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let doc = Y.Doc.Create ()
                let scheduler = TerminalScheduler.create doc terminals ignore Set.empty
                SyncedStateSync.enqueueTerminalCommand doc (queue "a1") id (Authority.agentFor (Principal.Peer ada)) 1.0 "rm -rf /" false false None None
                SyncedStateSync.enqueueTerminalCommand doc (queue "a2") id (Authority.ofAuthor (Principal.Peer ada)) 2.0 "echo ok" false false None None
                scheduler.Drain ()
                // The entry behind the refused one spawning is the last thing the drain does.
                let! _ = settledWithin 5000 (fun () -> spawned.Count > 0)
                let! events = eventsOf log
                let refusal =
                    events |> List.pick (function SessionEvent.TerminalCommandRejected e -> Some e | _ -> None)
                Expect.equal refusal.RejectedBy ActorRef.System "attributed to the session, not a person"
                Expect.equal refusal.Command "rm -rf /" "with the command snapshotted"
                Expect.equal refusal.Reason (Some "not in this session") "and the classifier's reason"
                Expect.equal (List.length (List.ofSeq spawned)) 1 "the refused command never spawned"
                let started =
                    events |> List.pick (function SessionEvent.TerminalBlockStarted e -> Some e | _ -> None)
                Expect.equal started.Command "echo ok" "and the entry behind it ran"
                Expect.isTrue (Map.isEmpty (SyncedStateSync.ofDoc doc).Pending) "nothing is left parked"
            }

        testCaseAsync "the classifier reads the text as it stands at the drain, and who wrote it" <|
            async {
                // The queue stays editable until the drain takes it, so the classifier must
                // be shown what will RUN — never what was proposed.
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let asked = ResizeArray<ActorRef * ProposedAct> ()
                let recording : Classifier =
                    fun author act ->
                        async {
                            asked.Add (author, act)
                            return Approved
                        }
                let terminals, _, _ =
                    makeTerminalsGated AttachTerminal.unavailable recording log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let doc = Y.Doc.Create ()
                let scheduler = TerminalScheduler.create doc terminals ignore Set.empty
                SyncedStateSync.enqueueTerminalCommand doc (queue "a1") id (Authority.agentFor (Principal.Peer ada)) 1.0 "echo draft" false false None None
                // Edited after the enqueue, before the drain — a peer fixing the command.
                (doc.getText (BodyKey.terminalQueued (queue "a1"))).delete (0, 10)
                (doc.getText (BodyKey.terminalQueued (queue "a1"))).insert (0, "echo final")
                scheduler.Drain ()
                let! _ = settledWithin 5000 (fun () -> asked.Count > 0)
                match List.ofSeq asked with
                | [ author, TerminalAct (terminal, command) ] ->
                    Expect.equal command "echo final" "the text as it stood when the drain took it"
                    Expect.equal terminal id "about this terminal"
                    Expect.equal author ActorRef.Agent "and the author, not the credential it borrows"
                | other -> failwithf "expected one TerminalAct question, got %A" other
            }

        testCaseAsync "an entry the log already consumed is repaired away, never run twice" <|
            async {
                let log = newLog ()
                let environment, spawned = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let doc = Y.Doc.Create ()
                // The crash window: a block start reached the log, the doc removal did not.
                let scheduler = TerminalScheduler.create doc terminals ignore (Set.singleton "q-a1")
                SyncedStateSync.enqueueTerminalCommand doc (queue "a1") id (Authority.ofAuthor (Principal.Peer ada)) 1.0 "make" false false None None
                scheduler.Drain ()
                // A run that should not happen: only a window can show it did not.
                do! quietFor 20
                Expect.isEmpty (List.ofSeq spawned) "it does not run a second time"
                let synced = SyncedStateSync.ofDoc doc
                Expect.isTrue (Map.isEmpty synced.Pending) "and the leftover is cleaned out of the doc"
            }
    ]

// --- The synced state's codec ----------------------------------------------------------------

// --- The width a command claims (Plan 13, stage 2b) ----------------------------------------

/// A client that has published a composer slot for `terminalA`, which is the only state a send
/// can be made from: the queue entry inherits the slot's identity, so without one there is
/// nothing to send.
let private composing (model: ClientModel) : ClientModel =
    { model with
        Synced =
            { model.Synced with
                TerminalDrafts =
                    Map.ofList
                        [ (terminalA, ada), { Terminal = terminalA; Author = ada; QueueId = queue "term-a" } ] } }

/// Send that slot and read back the entry it queued.
let private sent (model: ClientModel) : PendingAct =
    let after = Support.step (SendTerminalDraftMsg (terminalA, ada)) model
    match after.Synced.Pending |> Map.toList |> List.map snd with
    | [ entry ] -> entry
    | other -> failwithf "expected one queued command, got %d" (List.length other)

let private terminalTitleTests =
    let valueOf = Result.map TerminalTitle.value

    testList "The label a terminal carries (Plan 22)" [
        testCase "a title a person typed is kept, trimmed" <| fun () ->
            Expect.equal (valueOf (TerminalTitle.create "  build  ")) (Ok "build") "theirs, without the whitespace"

        testCase "no title offered is not an error" <| fun () ->
            // Pressing New Terminal without naming one is the common case, not a mistake.
            // This rule used to live inline at the one caller that happened to hold it.
            Expect.equal (valueOf (TerminalTitle.create "   ")) (Ok "terminal") "the fallback name"

        testCase "a title too long to be a label is refused, not shortened" <| fun () ->
            // Refused because it is theirs: keeping a prefix in a durable event would be
            // inventing a fact nobody typed. The peer command has CommandRejected to say so.
            let tooLong = String.replicate (TerminalTitle.MaxLength + 1) "x"
            Expect.isError (TerminalTitle.create tooLong) "over the cap"
            Expect.isOk (TerminalTitle.create (String.replicate TerminalTitle.MaxLength "x")) "at the cap"

        testCase "prose we wrote ourselves is shortened rather than refused" <| fun () ->
            // The opposite treatment, and deliberately: an agent naming a terminal after its
            // own sentence cannot be asked to write a shorter one, and the reason is recorded
            // in full on the act that opened the terminal.
            let sentence = String.replicate (TerminalTitle.ProseLength + 40) "y"
            let got = TerminalTitle.value (TerminalTitle.fromProse sentence)
            Expect.equal got.Length TerminalTitle.ProseLength "cut to fit a tab"
            Expect.isTrue (got.EndsWith "...") "and says it was cut"

        testCase "prose short enough is left alone" <| fun () ->
            Expect.equal (TerminalTitle.value (TerminalTitle.fromProse "make")) "make" "untouched"

        testCase "empty prose falls back too" <| fun () ->
            Expect.equal (TerminalTitle.value (TerminalTitle.fromProse "")) "terminal" "the same fallback"

        // A title used to carry its sandbox in brackets, `[octo/hello:dev] npm test`, and a
        // tab truncated it to `[octo/hello…` — the half that said least. The sandbox is the
        // terminal's own field; the title is the name, in any sandbox, which is why there is
        // no separate case for `default` any more.
        testCase "a new terminal's title does not carry its sandbox" <| fun () ->
            let dev = SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect)
            Expect.equal
                (TerminalTitle.value (TerminalTitle.inSandbox dev "npm test"))
                "npm test"
                "what the opener had to say, and nothing about where"

        testCase "a named sandbox with nothing else to say is the whole title" <| fun () ->
            // What a terminal opened by picking a sandbox and nothing else is called. An
            // empty name is not a mistake here, so it is not an error.
            let dev = SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect)
            Expect.equal
                (TerminalTitle.value (TerminalTitle.inSandbox dev ""))
                "octo/hello:dev"
                "the sandbox is the name"

        testCase "no sandbox named and nothing to say is the fallback" <| fun () ->
            Expect.equal
                (TerminalTitle.value (TerminalTitle.inSandbox SandboxRef.defaultRef "  "))
                "terminal"
                "the same fallback every other way of asking gets"

        testCase "a long name is cut to fit a tab" <| fun () ->
            let dev = SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect)
            let got = TerminalTitle.value (TerminalTitle.inSandbox dev (String.replicate 200 "y"))
            Expect.equal got.Length TerminalTitle.ProseLength "prose, so truncated rather than refused"
    ]

let private transcriptCursorTests =
    // The read position is the NEXT unread line, never the last read one. Every case below
    // reads against a cursor of 7, meaning lines 0..6 are read and 7 is the first that is not.
    let readTo = 7

    testList "What a client has not read of a transcript (Plan 22)" [
        testCase "a live record at the read position has not been read" <| fun () ->
            // The case that shipped broken. The shell's output is the LAST record, so it
            // arrives at exactly the read position with nothing following to push the stream
            // ahead — and this path is the only trigger to fetch history for a terminal
            // opened mid-session. Answered `false` here, its bytes never reach the store and
            // a reload replays the command with no output.
            Expect.isTrue
                (TranscriptCursor.unread readTo (RecordAt readTo))
                "the first unread line is unread"

        testCase "a live record before the read position has been read" <| fun () ->
            Expect.isFalse
                (TranscriptCursor.unread readTo (RecordAt (readTo - 1)))
                "already read, so nothing to fetch"

        testCase "a live record beyond the read position leaves a gap" <| fun () ->
            Expect.isTrue
                (TranscriptCursor.unread readTo (RecordAt (readTo + 3)))
                "the records between are the ones to ask for"

        testCase "a length equal to the read position holds nothing unread" <| fun () ->
            // The other unit, and the reason the type exists: a COUNT of 7 means lines 0..6,
            // all of which are read. The same number as an INDEX means the opposite.
            Expect.isFalse
                (TranscriptCursor.unread readTo (AvailableLength readTo))
                "seven lines, all seven read"

        testCase "a length past the read position holds something unread" <| fun () ->
            Expect.isTrue
                (TranscriptCursor.unread readTo (AvailableLength (readTo + 1)))
                "an eighth line exists and has not been read"

        testCase "an unread client at the start has read nothing" <| fun () ->
            // A terminal whose transcript has never been read: the first record is unread and
            // an empty transcript is not.
            Expect.isTrue (TranscriptCursor.unread 0 (RecordAt 0)) "the very first record"
            Expect.isFalse (TranscriptCursor.unread 0 (AvailableLength 0)) "nothing recorded yet"
    ]

let private viewportTests =
    let client () = ClientModel.init { PeerId = ada; DisplayName = "ada" }

    testList "The width a command claims (Plan 13, stage 2b)" [
        testCase "a command claims the width of the box its author is looking at" <| fun () ->
            // The whole point of the field. A block that ran at 132 columns is 132-column text
            // in the transcript for ever, so the width belongs to whoever asked for it.
            let model =
                client ()
                |> Support.step (TerminalViewportMsg (terminalA, { Cols = 132; Rows = 43 }))
                |> composing
            Expect.equal (sent model).Size (Some { Cols = 132; Rows = 43 }) "the author's own viewport"

        testCase "a client that has measured nothing claims no width" <| fun () ->
            // A terminals column that was never opened has no box to measure, and no claim is
            // the honest answer: the terminal keeps the width it had rather than being
            // reshaped to a constant nobody chose.
            Expect.isNone (sent (composing (client ()))).Size "nothing measured, nothing claimed"

        testCase "a box measured as nothing is refused, not carried into a command" <| fun () ->
            // Zero cells is a box that is not in the document rather than a very small
            // terminal, and a command that ran at zero columns is a command whose output is
            // unreadable for ever.
            let model =
                client ()
                |> Support.step (TerminalViewportMsg (terminalA, { Cols = 132; Rows = 43 }))
                |> Support.step (TerminalViewportMsg (terminalA, { Cols = 0; Rows = 0 }))
                |> composing
            Expect.equal (sent model).Size (Some { Cols = 132; Rows = 43 }) "the last real measurement stands"

        testCase "one terminal's width is not another's" <| fun () ->
            // Two terminals are two panes, and the reader may have looked at only one of them.
            let model =
                client ()
                |> Support.step (TerminalViewportMsg (terminalB, { Cols = 132; Rows = 43 }))
                |> composing
            Expect.isNone (sent model).Size "terminal B's pane says nothing about terminal A's"
    ]

let private leaseRequestTests =
    let client () = ClientModel.init { PeerId = ada; DisplayName = "ada" }

    testList "Asking the session about a terminal's lease" [
        testCase "taking a terminal asks the session for its lease" <| fun () ->
            let _, effects = ClientModel.update (TakeTerminalMsg terminalA) (client ())
            Expect.equal effects [ ClientEffect.TakeTerminal terminalA ] "one request, for that terminal"

        testCase "a take is not a lease until the session says so" <| fun () ->
            // The lease arrives as `TerminalLeaseTaken`, which every peer folds alike. A client
            // that marked itself live on the press would be the one peer believing it held a
            // keyboard somebody else may already have taken.
            let before = client ()
            let after, _ = ClientModel.update (TakeTerminalMsg terminalA) before
            Expect.equal after.Terminals before.Terminals "no terminal changed on this side"
    ]

let private syncTests =
    testList "Terminal collaborative state" [
        testCase "a terminal queue entry survives a doc round-trip" <| fun () ->
            let doc = Y.Doc.Create ()
            SyncedStateSync.enqueueTerminalCommand doc (queue "a1") terminalA (Authority.agentFor (Principal.Peer ada)) 3.0 "git status" false false None None
            let synced = SyncedStateSync.ofDoc doc
            let entry = synced.Pending |> Map.find (queue "a1")
            Expect.equal entry.Terminal terminalA "the entry names its terminal"
            Expect.equal
                (Authority.author entry.Authority)
                ActorRef.Agent
                "the author, as an actor rather than a peer"
            Expect.equal entry.Order 3.0 "the order"
            Expect.equal (SyncedStateSync.terminalQueuedText doc (queue "a1")) "git status" "with its command text"

        // The ask rides the entry the way `background` does, and for the same reason: the
        // drain reads the doc. Absent — every entry written before the field, and every one a
        // person writes — reads as no ask, which is the state `BlockStdinPolicy` closes.
        testCase "an ask for stdin rides the queue entry, and no ask is no field" <| fun () ->
            let doc = Y.Doc.Create ()
            SyncedStateSync.enqueueTerminalCommand doc (queue "a1") terminalA (Authority.agentFor (Principal.Peer ada)) 1.0 "npx create-thing" false true None None
            SyncedStateSync.enqueueTerminalCommand doc (queue "a2") terminalA (Authority.agentFor (Principal.Peer ada)) 2.0 "ls" false false None None
            let synced = SyncedStateSync.ofDoc doc
            Expect.isTrue (synced.Pending |> Map.find (queue "a1")).Stdin "asked for, and read back"
            Expect.isFalse (synced.Pending |> Map.find (queue "a2")).Stdin "not asked for"

        testCase "a structured command parked by an old build is dropped, never run" <| fun () ->
            // Docs written before Plan 23 can hold `command:*` acts — structured commands a
            // person was still deciding on when the manual gate existed. Running one now
            // would carry out an act nobody released; dropping it at decode is the safe
            // direction, and the terminal entry beside it is untouched.
            let doc = Y.Doc.Create ()
            SyncedStateSync.enqueueTerminalCommand doc (queue "a1") terminalA (Authority.agentFor (Principal.Peer ada)) 1.0 "ls" false false None None
            legacyPendingInDoc doc "q-cmd" "command:add_repo" "agent"
            let synced = SyncedStateSync.ofDoc doc
            Expect.isTrue (Map.containsKey (queue "a1") synced.Pending) "the terminal entry survives"
            Expect.equal (Map.count synced.Pending) 1 "and the parked command act does not"

        testCase "a verdict register written by an old peer is ignored, never fatal" <| fun () ->
            // Docs written before Plan 23 carry `approvedBy`/`rejectedBy` registers, and an
            // old browser tab may still write them. Thoth-style structural reads ignore
            // fields nobody asks for — pinned, because replay depends on it.
            let doc = Y.Doc.Create ()
            SyncedStateSync.enqueueTerminalCommand doc (queue "a1") terminalA (Authority.agentFor (Principal.Peer ada)) 1.0 "x" false false None None
            setQueuedFieldInDoc doc (queue "a1") "approvedBy" "bob"
            setQueuedFieldInDoc doc (queue "a1") "rejectedBy" "bob"
            let synced = SyncedStateSync.ofDoc doc
            Expect.isTrue (Map.containsKey (queue "a1") synced.Pending) "the entry still decodes"

        testCase "the composer slot key round-trips both ids" <| fun () ->
            let key = SyncedStateSync.TerminalDraftKey.make terminalA ada
            Expect.equal (SyncedStateSync.TerminalDraftKey.parse key) (Some (terminalA, ada)) "both come back"
            Expect.equal (SyncedStateSync.TerminalDraftKey.parse "no-separator") None "and a malformed key is skipped"
    ]


// --- A command line's caret ---------------------------------------------------------------

/// Pushing the CRDT's value into the `<input>` showing it, which happens after every render
/// and every doc update. The DOM's half is one assignment; what can be WRONG is where the
/// caret ends up, and that is arithmetic (`TerminalText.lineWrite`) — so it is pinned here,
/// in the cheap tier, rather than inferred from a browser that typed something.
let private commandLineCaretTests =
    testList "A command line's caret when the root's value is pushed in" [
        testCase "a caret past the end of a shorter value clamps to the end" <| fun () ->
            Expect.equal
                (TerminalText.lineWrite "echo status" "echo" (Some (9, 9)))
                (TerminalText.LineWrite.ValueAndCaret (4, 4))
                "the caret lands at the end of what is now there, never past it"

        testCase "a selection's start and end clamp independently" <| fun () ->
            Expect.equal
                (TerminalText.lineWrite "echo status" "echo s" (Some (2, 9)))
                (TerminalText.LineWrite.ValueAndCaret (2, 6))
                "the start still fits and is kept; only the end comes back"

        testCase "a caret inside the new value is kept exactly" <| fun () ->
            Expect.equal
                (TerminalText.lineWrite "echo status" "echo statuses" (Some (4, 4)))
                (TerminalText.LineWrite.ValueAndCaret (4, 4))
                "a value that grew past the caret does not move it"

        testCase "an unchanged value is not written, so the caret is untouched" <| fun () ->
            Expect.equal
                (TerminalText.lineWrite "echo status" "echo status" (Some (4, 4)))
                TerminalText.LineWrite.Unchanged
                "not writing is the only thing that leaves a caret alone"

        testCase "a line nobody is typing in is written with no caret to put back" <| fun () ->
            Expect.equal
                (TerminalText.lineWrite "echo status" "echo done" None)
                TerminalText.LineWrite.Value
                "an unfocused line takes the value and claims no selection"
    ]


// --- Foreign sources (Plan 16, part D) ----------------------------------------------------

/// An environment that REFUSES to start, so "did the open ensure the sandbox?" is answerable
/// by whether the open succeeded rather than by counting calls.
let private refusingEnvironment () =
    let environment, spawned = scriptedEnvironment (fun _ -> [], 0)
    { environment with Ensure = fun _ _ -> async { return EnvironmentUnavailable "no sandbox here" } }, spawned

/// A stream that records what was written to it and never ends until a test says so.
///
/// The third member is that latch. `Exited` used to resolve immediately, which was harmless
/// while nobody awaited it and became a trap the moment something did: every attached
/// terminal would close the instant it opened, and nine tests about something else would
/// fail for a reason none of them names. A stream ending is now a thing a test DOES, which
/// is also the only way to pin what happens when one does.
let private loopback () =
    let written = ResizeArray<string> ()
    // What the device says, on demand. A fixture that could only speak once at attach could
    // not produce a transcript long enough to READ ACROSS, which is exactly where a cursor
    // is wrong or right.
    let mutable say : string -> unit = ignore
    let mutable ended : SandboxRun option = None
    let mutable resume : (SandboxRun -> unit) option = None
    // Both orders work: a test that ends the stream before anything awaits it, and one that
    // ends it after. A latch that only handled the second would turn a scheduling detail
    // into a hang.
    // A stream ends ONCE — `PtyHandle.Exited` says so, and a double that resolved twice sent
    // the real thing into a loop: closing a terminal kills its handle, the kill re-fired the
    // continuation, and the close ran again, for ever.
    let finish (run: SandboxRun) =
        match ended with
        | Some _ -> ()
        | None ->
            ended <- Some run
            match resume with
            | Some ok ->
                resume <- None
                ok run
            | None -> ()
    let exited =
        Async.FromContinuations (fun (ok, _, _) ->
            match ended with
            | Some run -> ok run
            | None -> resume <- Some ok)
    let attach : AttachTerminal =
        fun _ _ _ onData ->
            async {
                say <- onData
                return
                    Ok
                        { Write = fun text -> written.Add text
                          Resize = fun _ _ -> ()
                          Kill = fun () -> finish (SandboxExited 0)
                          Exited = exited
                          }
                    |> Result.map (fun handle ->
                        onData "ready\n"
                        handle)
            }
    attach, written, finish, (fun (text: string) -> say text)

/// A stream that will not dial — the provider is down, the url is wrong, nothing is
/// listening. `AttachWs` answers exactly this way, in the caller's own words.
let private refusingStream () : AttachTerminal =
    fun _ _ _ _ -> async { return Error "could not attach to ws://127.0.0.1:0/device" }

let private deviceTicket =
    { Url = "ws://127.0.0.1:0/device"
      Capabilities = SourceCapabilities.byteStream
      Label = Some "USB serial" }

/// A source that DID claim an exit code — a remote shell rather than a serial line — so
/// "is the code reported" and "is one invented" are two different questions with two
/// different tickets.
let private codedTicket =
    { deviceTicket with Capabilities = { SourceCapabilities.byteStream with HasExitCode = true } }

/// The reasons a terminal was closed for, in order.
let private closureReasons (log: EventLog<SessionEvent>) =
    async {
        let! events = eventsOf log
        return events |> List.choose (function SessionEvent.TerminalClosed e -> Some e.Reason | _ -> None)
    }

/// Until a closure is on the log, bounded — what a stream's end is followed by, some way off.
/// Not a failure when none comes: the case's own assertion says what it expected instead.
let private closureRecorded (log: EventLog<SessionEvent>) =
    settledWithinAsync 5000 (fun () -> async {
        let! reasons = closureReasons log
        return not (List.isEmpty reasons) })
    |> Async.Ignore

let private sourceTests =
    testList "Foreign terminal sources" [

        // The whole point of a second kind of source: a session that only talks to a serial
        // port should not start a container to do it.
        testCaseAsync "an attached source does NOT ensure the WorkSandbox" <|
            async {
                let log = newLog ()
                let environment, _ = refusingEnvironment ()
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! shell = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                Expect.isError shell "a shell terminal IS a need, so a refused sandbox refuses the open"
                let! device = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                Expect.isOk device "an attached one needs nothing this session runs"
            }

        // A peer already connected when a terminal opens was not there to be told at accept,
        // and `Screens.Sync` folds records only into an emulator a snapshot created — so
        // without this every record of a terminal opened mid-session is dropped on arrival.
        testCaseAsync "opening a terminal says so, so a peer already here can start a screen" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, opens = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                Expect.equal (List.ofSeq opens) [ id ] "exactly the terminal that opened"
            }

        // The other half of the same rule, and it fails separately: announcing a terminal
        // that does not exist would seed a screen for one, and every record that never comes
        // would be folded into it.
        testCaseAsync "a stream that will not open says nothing to anybody" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, opens = makeTerminalsWith (refusingStream ()) log environment openTranscript readTranscript []
                let! _ = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                Expect.isEmpty (List.ofSeq opens) "nothing opened, so nothing is announced"
            }

        // The splice: a client folds records from the snapshot's seq forward, so the two have
        // to be counted in the same currency. Report a seq from a different one and a joining
        // peer either redraws for ever or skips a record permanently.
        testCaseAsync "a snapshot's seq is the same number the length hint carries" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! snapshot = terminals.Snapshot id
                let length = terminals.Lengths () |> List.tryFind (fst >> (=) id) |> Option.map snd
                match snapshot, length with
                | Some keyframe, Some hinted ->
                    Expect.equal keyframe.Seq hinted "one currency, or the client splices at the wrong line"
                | other -> failwithf "expected a snapshot and a length, got %A" other
            }

        // An attached source has no degraded mode to fall back to, unlike a shell that would
        // not start — so a dial that fails is a failed OPEN. It used to be swallowed, and the
        // caller was handed an id for a terminal with nothing behind it.
        testCaseAsync "a stream that will not open is not a terminal" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminalsWith (refusingStream ()) log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                Expect.isError opened "the open carries the dial's own reason"
            }

        // The other half, and it fails separately: an open that reported an error while still
        // appending the event would leave an open-looking terminal in every projection,
        // reattachable, listed, and answering reads about a stream that never existed.
        testCaseAsync "a stream that will not open records no terminal either" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminalsWith (refusingStream ()) log environment openTranscript readTranscript []
                let! _ = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let! events = eventsOf log
                let opens =
                    events |> List.choose (function SessionEvent.TerminalOpened e -> Some e | _ -> None)
                Expect.isEmpty opens "nothing durable says a terminal was opened"
            }

        // `RunBlock` awaits `Exited` for the shells it spawns, which a live-only source never
        // reaches — it has no blocks. So a device that stopped used to leave its terminal open
        // for ever, and the only way back was pressing Kill on something already dead.
        testCaseAsync "a stream that ends closes its terminal" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, endStream, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                endStream (SandboxExited 0)
                let! _ = settledWithin 5000 (fun () -> not (terminals.IsOpen id))
                Expect.isFalse (terminals.IsOpen id) "the terminal goes with the stream that fed it"
            }

        // A serial line has no exit code, and `HasExitCode = false` is the source saying so.
        // Reporting "exit 0" for one that merely went quiet invents the exact fact that flag
        // exists to deny — and it is the fact somebody deciding whether to reattach reads.
        testCaseAsync "a source that claimed no exit code is not given one" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, endStream, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let _ = opened |> expect
                endStream (SandboxExited 0)
                do! closureRecorded log
                let! reasons = closureReasons log
                match reasons with
                | [ reason ] ->
                    Expect.stringContains reason "ended" "it says the stream ended"
                    Expect.isFalse (reason.Contains "code") "and claims no code it was never given"
                | other -> failwithf "expected one closure, got %A" other
            }

        testCaseAsync "a source that claimed an exit code reports it" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, endStream, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = codedTicket; Renewable = false }) (TerminalTitle.fromProse "remote shell")
                let _ = opened |> expect
                endStream (SandboxExited 7)
                do! closureRecorded log
                let! reasons = closureReasons log
                Expect.equal reasons [ "the stream ended with code 7" ] "the code it declared it would have"
            }

        // `{"type":"failed"}` and an abrupt close both arrive here as `SandboxRunFailed`, and
        // the provider's own words are the only thing worth putting in front of a person.
        // They used to reach no surface at all.
        testCaseAsync "a stream that failed says why, in the provider's words" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, endStream, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let _ = opened |> expect
                endStream (SandboxRunFailed "the exporter went away")
                do! closureRecorded log
                let! reasons = closureReasons log
                Expect.equal reasons [ "the exporter went away" ] "carried through unchanged"
            }

        // A `Kill` we sent resolves `Exited` too, so the watcher fires on a terminal already
        // closed. Two closures for one ending would be two answers to "when did this end".
        testCaseAsync "a terminal closed by hand is not closed twice by its own stream" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! closed = terminals.Close id ActorRef.System "closed by a peer"
                Expect.isOk closed "the hand close succeeds"
                // A second closure is what must NOT come, and only a window can show that.
                do! quietFor 20
                let! reasons = closureReasons log
                Expect.equal reasons [ "closed by a peer" ] "one closure, and it is the one a person asked for"
            }

        // The invariant that did not exist: an agent could only ever see the last 500 lines,
        // so a device that had been talking since before it arrived was unreadable from the
        // beginning however much of it was on disk.
        testCaseAsync "a read from the beginning returns the beginning" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! head = terminals.Tail id ActorRef.Agent (Some 0) None
                let page = head |> expect
                Expect.equal page.From 0 "it starts where it was asked to"
                Expect.stringContains page.Text "ready" "and carries what the device said first"
            }

        // Reading ACROSS a transcript, which is the only way a cursor can be caught being
        // wrong. Asserting `next.From = first.Through` checks the cursor against itself and
        // passes while off by one; the question that bites is whether the pages, laid end to
        // end, are the transcript — no line twice, none missing.
        //
        // This is the test that would have caught the off-by-one shipped in the paging step:
        // `readTranscript` indexes LINES and line 0 is the asciicast header, so a page that
        // counted the RECORDS it received reported a cursor one short, and the next read
        // handed back what the last one already had.
        testCaseAsync "pages laid end to end are the transcript, with nothing said twice" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, say = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                // Distinct lines, so a repeat is visible as a repeat rather than as a longer
                // run of the same thing.
                for line in [ "alpha\n"; "bravo\n"; "charlie\n"; "delta\n" ] do
                    say line
                let! whole = terminals.Tail id ActorRef.Agent (Some 0) None
                let whole = (whole |> expect).Text
                // Walk it in pages, following the cursor exactly as an agent would.
                let rec walk (at: int) (seen: string) (guard: int) =
                    async {
                        if guard <= 0 then return failwith "the cursor never reached the end"
                        let! page = terminals.Tail id ActorRef.Agent (Some at) None
                        let page = page |> expect
                        if page.Through >= page.Length then return seen + page.Text
                        else return! walk page.Through (seen + page.Text) (guard - 1)
                    }
                let! walked = walk 0 "" 20
                Expect.equal walked whole "the same bytes, in the same order, exactly once"
            }

        // The tail's promise, asked of a page: a window that reached the end says so. With
        // the cursor counted in the wrong currency this is off by exactly the header, so it
        // fails without needing a transcript long enough to page.
        testCaseAsync "a page that reached the end is up to date, exactly as a tail is" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, say = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                say "one\n"
                say "two\n"
                let! page = terminals.Tail id ActorRef.Agent (Some 0) None
                let page = page |> expect
                Expect.equal page.Through page.Length "a page holding everything has reached the live edge"
            }

        // The other direction, and it fails separately: a cursor that ran AHEAD would skip
        // lines silently, which is the failure a duplicate at least makes visible.
        testCaseAsync "a read from the cursor misses nothing the previous one did not return" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, say = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                say "before\n"
                let! first = terminals.Tail id ActorRef.Agent (Some 0) None
                let first = first |> expect
                say "after\n"
                let! second = terminals.Tail id ActorRef.Agent (Some first.Through) None
                let second = second |> expect
                Expect.stringContains second.Text "after" "what arrived since is returned"
                Expect.isFalse (second.Text.Contains "before") "and what was already handed over is not"
            }

        // How a reader tells a whole answer from the end of a long one. The tail reaches the
        // live edge by construction, and saying so is what stops a model reading "the last
        // 2000 characters of a day" as "everything this device ever said".
        testCaseAsync "the tail says it has reached the live edge" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! tail = terminals.Tail id ActorRef.Agent None None
                let tail = tail |> expect
                Expect.equal tail.Through tail.Length "a tail is up to date, and says so"
            }

        // A wait whose text is already there is not a wait at all. `loopback` says "ready\n"
        // on attach, so this answers from the transcript without holding anything.
        testCaseAsync "a wait for something already said returns it at once" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! answer = terminals.Tail id ActorRef.Agent (Some 0) (Some { Until = MatchLiteral "ready"; TimeoutSeconds = 5.0 })
                let answer = answer |> expect
                Expect.equal answer.Matched (Some true) "it arrived"
                Expect.stringContains answer.Text "ready" "and the text carries it"
            }

        // The bug this whole verb exists to make unexpressible. An agent that power-cycled a
        // board and waited for its login prompt used to match the one from BEFORE the reboot,
        // instantly, and carry on as though the board were up. A wait looks forward from the
        // caller's own cursor, so what it has already been handed cannot satisfy it.
        testCaseAsync "a wait cannot be satisfied by output the caller already read" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! first = terminals.Tail id ActorRef.Agent (Some 0) None
                let first = first |> expect
                Expect.stringContains first.Text "ready" "the caller has been handed it"
                // Waiting from where that read stopped: "ready" is behind the cursor now.
                let! again = terminals.Tail id ActorRef.Agent (Some first.Through) (Some { Until = MatchLiteral "ready"; TimeoutSeconds = 0.05 })
                let again = again |> expect
                Expect.equal again.Matched (Some false) "what it already saw does not count as having arrived"
            }

        // A timeout is an ANSWER: what was said while waiting is usually where the reason it
        // never came is written.
        testCaseAsync "a wait that times out says what was said instead" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! answer = terminals.Tail id ActorRef.Agent (Some 0) (Some { Until = MatchLiteral "never-appears"; TimeoutSeconds = 0.05 })
                let answer = answer |> expect
                Expect.equal answer.Matched (Some false) "it did not arrive"
                Expect.stringContains answer.Text "ready" "and what DID arrive is the answer"
            }

        // The cursor rule has to hold for a PATTERN too, and it gets its own case rather than
        // an assumption of symmetry: a pattern takes a different path through the matcher, and
        // "the stale match is unexpressible" would be a much weaker promise if it turned out to
        // be true only of literals.
        testCaseAsync "a pattern cannot be satisfied by output the caller already read" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, say = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                say "root@box:~# "
                let pattern = Pattern.compile "[#$>] $" |> expect
                let! first = terminals.Tail id ActorRef.Agent (Some 0) None
                let first = first |> expect
                Expect.stringContains first.Text "#" "the prompt has been handed over"
                let! again =
                    terminals.Tail
                        id
                        ActorRef.Agent
                        (Some first.Through)
                        (Some { Until = MatchPattern (pattern, "[#$>] $"); TimeoutSeconds = 0.05 })
                Expect.equal (again |> expect).Matched (Some false) "a prompt already read is not a prompt that just arrived"
            }

        testCaseAsync "a pattern matches output that arrives after the cursor" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, say = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! first = terminals.Tail id ActorRef.Agent (Some 0) None
                let first = first |> expect
                say "U-Boot 2024.01\n"
                let pattern = Pattern.compile "U-Boot \\d+\\.\\d+" |> expect
                let! found =
                    terminals.Tail
                        id
                        ActorRef.Agent
                        (Some first.Through)
                        (Some { Until = MatchPattern (pattern, "U-Boot"); TimeoutSeconds = 2.0 })
                Expect.equal (found |> expect).Matched (Some true) "what arrived since is what a wait is for"
            }

        // A read that was not waiting says so, rather than reporting a wait nobody asked for.
        testCaseAsync "a read that waited for nothing claims neither outcome" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! answer = terminals.Tail id ActorRef.Agent None None
                Expect.equal (answer |> expect).Matched None "no wait, no verdict"
            }

        testCaseAsync "an attached source's bytes reach the transcript" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, linesOf, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let printed =
                    linesOf id
                    |> List.choose (function TranscriptRecordLine record -> Some record.Data | _ -> None)
                    |> String.concat ""
                Expect.stringContains printed "ready" "the same output path a shell gets"
            }

        // Declared, not discovered at the third command: a source that cannot carry the
        // OSC 133 bootstrap has nothing that could ever report a command's outcome, so the
        // block is refused as a value instead of hanging forever.
        testCaseAsync "a live-only source refuses blocks rather than leaving them open" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, written, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "make" ignore
                let! events = eventsOf log
                let completed =
                    events
                    |> List.choose (function SessionEvent.TerminalBlockCompleted e -> Some e.Result | _ -> None)
                match completed with
                | [ CommandExecutionFailed reason ] ->
                    Expect.stringContains reason "live-only" "it says WHY, so the agent does not retry"
                | other -> failwithf "expected one refused block, got %A" other
                // Refused BEFORE the write: typing a shell command line at a serial device is
                // not a no-op.
                Expect.isFalse (written |> Seq.exists (fun w -> w.Contains "make")) "nothing was typed at the device"
            }

        // A serial line has no rows. Telling it it has 24 would be inventing a fact the
        // emulator would then draw against.
        testCaseAsync "a source that declared no size is not resized" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect
                let! taken = terminals.Take id (PeerRef ada)
                Expect.isOk taken "a device can still be typed at — the lease is what arbitrates"
                Expect.isFalse (terminals.Resize id (PeerRef ada) 132 43) "but it has no size to set"
            }

        // The agent's hand in a source with no blocks (Plan 19). What matters is not that
        // bytes moved — it is that they moved THROUGH the lease, so a human watching sees
        // who is typing and can take it straight back.
        testCaseAsync "the agent types into a live-only terminal by holding it, like anyone else" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, written, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = opened |> expect

                let! wrote = terminals.Write id ActorRef.Agent "AT\r"
                Expect.isOk wrote "the agent can talk to a device it was given"
                Expect.isTrue (written |> Seq.exists (fun w -> w.Contains "AT")) "the bytes reached the stream"
                Expect.equal (terminals.Leased ()) (Set.ofList [ TerminalId.value id ]) "and it holds the terminal"

                // Stealable, both ways: the lease means the same thing whoever is holding it.
                let! stolen = terminals.Take id (PeerRef ada)
                Expect.isOk stolen "a person takes it back without asking"
                Expect.isFalse (terminals.Input id ActorRef.Agent "more") "and the agent stops being able to type"
            }

        // The agent's eyes on a source with no blocks (Plan 19): it answers from the same
        // transcript the panel renders.
        testCaseAsync "a live-only terminal reads back what it said" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! device = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")

                match! terminals.Tail (expect device) ActorRef.Agent None None with
                | Error e -> failwithf "a device has nothing but its transcript to read: %s" e
                | Ok tail ->
                    // `loopback` greets with "ready\n" on attach, so there is something to read
                    // without typing at it first.
                    Expect.stringContains tail.Text "ready" "what the stream said comes back"
                    Expect.equal tail.Elided 0 "and nothing was left out of a short one"
            }

        // The recording outlives the terminal — and so does the reason it is readable at all,
        // which is that its source was never instrumented.
        testCaseAsync "a closed terminal still reads back, because its recording outlived it" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! device = terminals.Open (PeerRef ada) (Attached { Ticket = deviceTicket; Renewable = false }) (TerminalTitle.fromProse "USB serial")
                let id = expect device
                let! closed = terminals.Close id ActorRef.System "the device went away"
                Expect.isOk closed "the terminal closes"

                match! terminals.Tail id ActorRef.Agent None None with
                | Error e -> failwithf "a closed device still has a recording: %s" e
                | Ok tail -> Expect.stringContains tail.Text "ready" "and it still reads"
            }

        testCaseAsync "reading a terminal that runs blocks is refused, and says where the answer is" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! shell = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")

                match! terminals.Tail (expect shell) ActorRef.Agent None None with
                | Ok _ -> failwith "a shell's output is its blocks', and reading it twice is two answers to one question"
                | Error reason -> Expect.stringContains reason "execute_command" "and it says where the answer is"
            }

        // The other half of that refusal, and the reason it is a half: a command's answer
        // carries what it printed only up to `Digest.tailCap`, so past that the sentence
        // "run it with execute_command" sends a caller back to output it already has. A
        // `from` read is what recovers the rest, and the record type has always said so
        // ("the transcript keeps all of it").
        testCaseAsync "a shell terminal still pages from a line, which is how a long answer is read past its tail" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, _, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! shell = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                match! terminals.Tail (expect shell) ActorRef.Agent (Some 0) None with
                | Ok page -> Expect.equal page.From 0 "the page starts where it was asked to"
                | Error reason -> failwithf "a page of a shell's transcript is how its elided output is read: %s" reason
            }

        testCaseAsync "on an instrumented terminal nobody holds it is refused, because that is what blocks are for" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let attach, written, _, _ = loopback ()
                let terminals, _, _ = makeTerminalsWith attach log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                match! terminals.Write id ActorRef.Agent "rm -rf /\r" with
                | Ok () -> failwith "raw bytes into a shell would be the door around the approval gate"
                | Error reason -> Expect.stringContains reason "execute_command" "and it says where to go instead"
                Expect.isFalse (written |> Seq.exists (fun w -> w.Contains "rm -rf")) "nothing was typed"
            }
    ]

// --- What a terminal's state affords (Plan 20, stage 0) -------------------------------------

/// A terminal in whatever state a case is about. Written out rather than folded from events
/// because these tests are about the RULE, and building each state through the projection
/// would make them tests of the projection with the rule as an afterthought.
let private viewOf (isOpen: bool) (renewable: bool) : TerminalView =
    { TerminalId = terminalA
      Title = (TerminalTitle.fromProse "build")
      OpenedBy = PeerRef ada
      Sandbox = Some SandboxRef.defaultRef
      Renewable = renewable
      IsOpen = isOpen
      Closed = (if isOpen then None else Some { TerminalId = terminalA; Reason = "closed by a peer"; By = Some (PeerRef ada) })
      Lease = None
      Lost = None
      Blocks = []
      DroppedBytes = 0 }

let private affordanceTests =
    testList "What a terminal affords (Plan 20, stage 0)" [

        // Each of these is a BICONDITIONAL, and both halves are the invariant: a verb offered
        // where it works and absent everywhere else. Asserting only the presence would leave a
        // fold that returns `true` always looking correct, which is the failure mode a
        // loosened test reads as coverage for.

        testCase "the kill is offered exactly while the terminal is open" <| fun () ->
            let afforded (view: TerminalView) = (Affordances.ofView RecordingKnown.Recorded view).CanKill
            Expect.isTrue (afforded (viewOf true false)) "a running terminal can be killed"
            Expect.isFalse (afforded (viewOf false false)) "a closed one has nothing left to kill"

        testCase "the rewind is offered exactly while a live terminal has something recorded" <| fun () ->
            let afforded recorded view = (Affordances.ofView recorded view).CanRewind
            Expect.isTrue (afforded RecordingKnown.Recorded (viewOf true false)) "live, and there is something behind it"
            Expect.isFalse (afforded RecordingKnown.NotRecorded (viewOf true false)) "a DVR with nothing recorded has nothing to do"
            Expect.isFalse (afforded RecordingKnown.Recorded (viewOf false false)) "and a closed terminal is replayed, not rewound"

        testCase "the replay is offered exactly where a closed terminal's recording survives" <| fun () ->
            let afforded recorded view = (Affordances.ofView recorded view).CanReplay
            Expect.isTrue (afforded RecordingKnown.Recorded (viewOf false false)) "closed, with its recording"
            // The stated gap: the per-terminal cap ate it. Offering a player over nothing
            // would be indistinguishable from a terminal that printed nothing.
            Expect.isFalse (afforded RecordingKnown.NotRecorded (viewOf false false)) "closed, with nothing kept"
            Expect.isFalse (afforded RecordingKnown.Recorded (viewOf true false)) "and a live terminal is not a recording yet"

        // A reader who arrives after a terminal closed has heard nothing of its recording
        // until a read answers. That silence is not a loss: saying "recording lost" over a
        // `.cast` sitting intact in the store is a false statement about an audit trail.
        testCase "a recording is said to be lost exactly where the store is known not to hold it" <| fun () ->
            let afforded known view = (Affordances.ofView known view).RecordingLost
            Expect.isTrue (afforded RecordingKnown.NotRecorded (viewOf false false)) "closed, and the store has nothing"
            Expect.isFalse (afforded RecordingKnown.NotYetKnown (viewOf false false)) "not heard back yet is not lost"
            Expect.isFalse (afforded RecordingKnown.Recorded (viewOf false false)) "closed, with its recording"
            Expect.isFalse (afforded RecordingKnown.NotRecorded (viewOf true false)) "and a live terminal is still recording"

        testCase "attaching again is offered exactly on a closed stream whose provider allows it" <| fun () ->
            let afforded (view: TerminalView) = (Affordances.ofView RecordingKnown.Recorded view).CanReattach
            Expect.isTrue (afforded (viewOf false true)) "closed, and asking again is safe"
            Expect.isFalse (afforded (viewOf false false)) "a shell terminal has no provider to ask"
            Expect.isFalse (afforded (viewOf true true)) "and a stream still running needs no second one"

        // Not gated on the recording, and that is the point of asking the PROVIDER rather
        // than the store: a device is still on the other end of a stream whose recording the
        // cap ate, and refusing the way back because the RECORD is gone answers a question
        // nobody asked.
        testCase "attaching again survives a recording the cap ate" <| fun () ->
            Expect.isTrue
                ((Affordances.ofView RecordingKnown.NotRecorded (viewOf false true)).CanReattach)
                "the way back is about the stream, not about what was kept of it"

        testCase "the recording is the only read exactly where a closed terminal ran nothing" <| fun () ->
            // The rule that keeps a player from being redundant. A terminal with blocks has a
            // cheaper read of the same history — the commands and what they printed — so its
            // recording is somewhere you go. A terminal with none has no such read: a device
            // whose source could never be instrumented, or a shell that only ever held a
            // lease, is entirely in its recording, and an empty block list is not a read.
            let afforded recorded view = (Affordances.ofView recorded view).ReplayIsTheRead
            let ran =
                { viewOf false false with
                    Blocks =
                        [ { BlockId = block "1"
                            QueueId = None
                            Authority = Authority.ofAuthor (Principal.Peer ada)
                            Command = "make"
                            Description = None
                            Background = false
                            FromSeq = 1
                            ToSeq = Some 3
                            Status = BlockFinished (CommandSucceeded 0)
                            StoppedBy = None
                            StartedAt = fixedClock () } ] }
            Expect.isTrue (afforded RecordingKnown.Recorded (viewOf false false)) "closed, recorded, and nothing ran in it"
            Expect.isFalse (afforded RecordingKnown.Recorded ran) "the commands it ran are the read instead"
            Expect.isFalse (afforded RecordingKnown.NotRecorded (viewOf false false)) "and a recording the cap ate is no read at all"
            Expect.isFalse (afforded RecordingKnown.Recorded (viewOf true false)) "a live terminal is not a recording yet"

        testCase "the screen is the only read exactly where a live terminal has no blocks" <| fun () ->
            // The live twin, and the rule a device needs. Gated on the LEASE, the screen
            // appeared only while somebody was typing — so a serial port nobody had taken
            // rendered an empty block list beside a stream arriving the whole time, and the
            // only way to see anything was to claim the keyboard.
            let afforded view = (Affordances.ofView RecordingKnown.Recorded view).ScreenIsTheRead
            let device = { viewOf true false with Sandbox = None }
            Expect.isTrue (afforded device) "an open stream with no blocks is its screen"
            Expect.isFalse (afforded (viewOf true false)) "a shell's read is the blocks it is about to have"
            Expect.isFalse (afforded { device with IsOpen = false }) "a closed one is a recording, not a screen"

        testCase "a stream that resolves into blocks reads as its blocks, not its screen" <| fun () ->
            // Why the rule asks the BLOCKS as well as the sandbox. A source that declared
            // `instrument` has no sandbox either, so the sandbox alone would take the block
            // read away from exactly the source that has one.
            let afforded view = (Affordances.ofView RecordingKnown.Recorded view).ScreenIsTheRead
            let instrumented =
                { viewOf true false with
                    Sandbox = None
                    Blocks =
                        [ { BlockId = block "1"
                            QueueId = None
                            Authority = Authority.ofAuthor (Principal.Peer ada)
                            Command = "make"
                            Description = None
                            Background = false
                            FromSeq = 1
                            ToSeq = Some 3
                            Status = BlockFinished (CommandSucceeded 0)
                            StoppedBy = None
                            StartedAt = fixedClock () } ] }
            Expect.isFalse (afforded instrumented) "it has a cheaper read of the same history"
    ]

// The agent's own terminal (Plan 15, stage 2), as a rule the manager owns rather than one the
// composition root remembered. It used to be a `Map` in `Host.fs`; nothing below could be
// asserted without building a whole session.
let private agentTerminalTests =
    testList "The agent's terminal" [

        testCaseAsync "asking twice in one sandbox gets the same terminal" <|
            async {
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! first = terminals.AgentTerminal SandboxRef.defaultRef "npm test"
                let! again = terminals.AgentTerminal SandboxRef.defaultRef "npm run build"
                Expect.equal again first "the second command lands in the shell the first one used"
            }

        testCaseAsync "each sandbox gets its own" <|
            async {
                // The reason it is keyed at all: `execute_command` is the only door into a
                // sandbox, and one shared cell would run a command meant for `test` in
                // whichever sandbox happened to be first.
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let other = SandboxRef.parse "test" |> expect
                let! default' = terminals.AgentTerminal SandboxRef.defaultRef "npm test"
                let! test = terminals.AgentTerminal other "npm test"
                Expect.notEqual test default' "a command for `test` cannot land in `default`"
            }

        testCaseAsync "a closed one is replaced rather than handed back" <|
            async {
                // A terminal is a process; a closed one has none. Handing back the dead id
                // would make the next command fail in a way that reads as the command's fault.
                let log = newLog ()
                let environment, _ = scriptedEnvironment (fun _ -> [], 0)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! first = terminals.AgentTerminal SandboxRef.defaultRef "npm test"
                let id = first |> expect
                let! _ = terminals.Close id ActorRef.System "closed by a peer"
                let! next = terminals.AgentTerminal SandboxRef.defaultRef "npm test"
                Expect.notEqual next first "a fresh terminal, because the old one has no process"
            }

    ]

// --- The shell profile (Plan 25) -----------------------------------------------------------
//
// One durable fact about a sandbox's terminals: where a shell opened in it starts. What is
// worth pinning here is the SPAWN — the profile is applied by it and never as a `cd` typed at
// a prompt, so the assertions are about the exec the sandbox was handed.

/// A latch: something that has happened, and an async that resolves when it has. Both orders
/// work, which is what makes it a latch rather than a race — no clock, no sleep, no ordering
/// luck.
let private latch () : (unit -> unit) * Async<unit> =
    let mutable fired = false
    let mutable resume : unit -> unit = ignore
    (fun () ->
        if not fired then
            fired <- true
            resume ()),
    Async.FromContinuations (fun (cont, _, _) -> if fired then cont () else resume <- cont)

/// The argv `SetProfile` validates a directory with, as this fixture reads it back. The verb
/// asks the sandbox where it stands, to `cd` there, and where it landed — so this is also
/// where a RELATIVE path acquires its meaning.
let private validatedPath (exec: SandboxExec) : string option =
    match exec.Arguments with
    // `pwd` prints the directory without the `./` its `PathOperand` put in front.
    | [ "-c"; body; "sh"; path ] when body.Contains "cd -- \"$1\"" -> Some (if path.StartsWith "./" then path.Substring 2 else path)
    | _ -> None

/// This fixture's sandbox opens in `/ws`, so that is what a relative path resolves against —
/// standing in for the workspace a real terminal starts in.
let private fixtureWorkspace = "/ws"

/// What a spawn into this fixture really runs in: the backend's own job
/// (`SandboxPath.resolvedFrom`), done here because this fixture stands in for a backend.
let private resolvedIn (path: string) : string =
    SandboxPath.resolvedFrom (Some fixtureWorkspace) (Some path) |> Option.defaultValue path

/// The two lines `SetProfile`'s probe reads: where the sandbox stands, then where the `cd`
/// landed. A real shell prints one per `pwd`.
let private probeAnswer (resolved: string) : string = sprintf "%s\n%s\n" fixtureWorkspace resolved

/// A sandbox that CAN host an instrumented shell, and that knows which directories it has.
/// `present` is read on every call rather than captured, so a test can make a directory go
/// away between the profile being set and a terminal being opened in it — which is the one
/// thing the fallback exists for.
let private profileEnvironment (present: unit -> Set<string>) =
    let ptySpawned = ResizeArray<SandboxExec> ()
    /// Every line typed at a shell this fixture spawned, in order — the bootstrap included.
    let typed = ResizeArray<string> ()
    let exists path = Set.contains path (present ())
    let environment : SessionEnvironment.SessionEnvironment =
        { Ensure = fun _ _ -> async { return EnvironmentAvailable }
          Spawn =
            fun exec onChunk ->
                async {
                    let code =
                        match validatedPath exec with
                        | Some path ->
                            let resolved = resolvedIn path
                            if exists resolved then
                                // What the two `pwd`s print: where the sandbox stands, and
                                // where the `cd` landed. The verb keeps the second said
                                // relative to the first.
                                onChunk (Stdout, probeAnswer resolved)
                                0
                            else 1
                        | None -> 0
                    return
                        Ok
                            { WriteStdin = ignore
                              CloseStdin = ignore
                              Kill = ignore
                              Exited = async { return SandboxExited code } }
                }
          SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
          SpawnPty =
            fun exec _ _ onOutput ->
                async {
                    ptySpawned.Add exec
                    // A shell that stays up until it is killed — `Exited` is the latch a
                    // real shell's is, not a value — and reads the lines typed at it the way
                    // one does: the profile's own `cd` line ends the shell with its code when
                    // the directory is not there, exactly as `|| exit 97` would; anything
                    // else is a prompt cycle, and the next prompt carries the `A` mark that
                    // makes the terminal instrumented.
                    let exit, exited = latch ()
                    let mutable code = 0
                    return
                        Ok
                            { Write =
                                fun line ->
                                    typed.Add line
                                    match line.Trim().Split ' ' with
                                    | [| "cd"; "--"; quoted; "||"; "exit"; on |] ->
                                        let path = quoted.Trim '\''
                                        if exists (resolvedIn path) then onOutput "\u001b]133;A;y=test-nonce\u0007"
                                        else
                                            code <- int on
                                            exit ()
                                    | _ -> onOutput "\u001b]133;A;y=test-nonce\u0007"
                              Resize = fun _ _ -> ()
                              Kill = exit
                              Exited =
                                async {
                                    do! exited
                                    return SandboxExited code
                                } }
                }
          Stop = fun () -> async { return () }
          CurrentRef = fun () -> Some "scripted"
          Shell = fun () -> None
          Realisation = fun () -> []
          WriteScope = fun () -> None }
    environment, ptySpawned, typed

/// A sandbox whose BLOCKS do not finish until the test says so — the only way to hold a
/// terminal busy without a clock. Its `test -d` still answers, because the profile verb has to
/// be able to validate while a block runs.
let private blockingEnvironment () =
    let release, finished = latch ()
    let spawned = ResizeArray<SandboxExec> ()
    let environment : SessionEnvironment.SessionEnvironment =
        { Ensure = fun _ _ -> async { return EnvironmentAvailable }
          Spawn =
            fun exec onChunk ->
                async {
                    spawned.Add exec
                    let exited =
                        match validatedPath exec with
                        | Some path ->
                            onChunk (Stdout, probeAnswer (resolvedIn path))
                            async { return SandboxExited 0 }
                        | None ->
                            async {
                                do! finished
                                return SandboxExited 0
                            }
                    return Ok { WriteStdin = ignore; CloseStdin = ignore; Kill = ignore; Exited = exited }
                }
          SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
          SpawnPty = fun _ _ _ _ -> async { return Error "no pty in this fixture" }
          Stop = fun () -> async { return () }
          CurrentRef = fun () -> Some "scripted"
          Shell = fun () -> None
          Realisation = fun () -> []
          WriteScope = fun () -> None }
    environment, spawned, release

/// A terminal's shell is the sandbox's own when its backend found one, and a block that
/// arrives while the shell is starting waits for it.
let private shellStartTests =
    testList "The shell a terminal opens" [
        testCaseAsync "a terminal opens the shell its sandbox's backend found, and its blocks run through it" <|
            async {
                // A container backend looks behind the entrypoint and says what it found;
                // the terminal opens THAT, with that dialect's bootstrap, rather than the
                // session's `/bin/sh` — and a block on the degraded path runs it too.
                let log = newLog ()
                let environment, ptySpawned, typed = profileEnvironment (fun () -> Set.empty)
                let found = { TerminalShell.bash with Executable = "/nix/store/abc-bash/bin/bash" }
                let theirs = { environment with Shell = fun () -> Some found }
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log theirs openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let _ = opened |> expect
                Expect.equal (ptySpawned |> Seq.map (fun e -> e.Executable) |> List.ofSeq) [ found.Executable ] "the shell spawned is the one the backend found"
                Expect.equal (ptySpawned.[0].Arguments) found.InteractiveArguments "started the way that dialect is started"
                Expect.equal (ptySpawned.[0].Via) Entrypoint "behind the sandbox's entrypoint: a terminal's shell is work"
                Expect.isTrue (typed |> Seq.exists (fun line -> line.Contains "__y_pre")) "and bootstrapped in bash's dialect, not sh's"
            }

        testCaseAsync "a block that arrives while the shell is starting waits for it rather than running beside it" <|
            async {
                // The shell answers when the case says (a devshell takes what it takes); the
                // block queued meanwhile is typed into it once it is up, and never spawned as
                // its own process next to it.
                let log = newLog ()
                let environment, _, typed = profileEnvironment (fun () -> Set.empty)
                let mark, marked = latch ()
                let spawned = ResizeArray<SandboxExec> ()
                let slow : SessionEnvironment.SessionEnvironment =
                    { environment with
                        Spawn =
                            fun exec onChunk ->
                                spawned.Add exec
                                environment.Spawn exec onChunk
                        SpawnPty =
                            fun _ _ _ onOutput ->
                                async {
                                    let _, never = latch ()
                                    Async.StartImmediate (
                                        async {
                                            do! marked
                                            onOutput "\u001b]133;A;y=test-nonce\u0007"
                                        })
                                    return
                                        Ok
                                            { Write = fun line -> typed.Add line
                                              Resize = fun _ _ -> ()
                                              Kill = ignore
                                              Exited =
                                                async {
                                                    do! never
                                                    return SandboxExited 0
                                                } }
                                } }
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log slow openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                Expect.isTrue (terminals.IsOpen id) "the terminal is open before its shell is up"
                let started, awaitStarted = latch ()
                Async.StartImmediate (terminals.RunBlock id (entry "b1" id byAda 1.0) "echo waited" started)
                Expect.isTrue (terminals.Busy () |> Set.contains (TerminalId.value id)) "the block is this terminal's, waiting"
                Expect.isEmpty spawned "and has not been run as its own process meanwhile"
                Expect.isFalse (typed |> Seq.exists (fun line -> line.Contains "echo waited")) "nor typed into a shell that is not ready"
                mark ()
                do! awaitStarted
                Expect.isTrue (typed |> Seq.exists (fun line -> line.Contains "echo waited")) "once the shell marks its prompt, the block is typed into it"
                Expect.isEmpty spawned "and still not spawned beside it"
            }
    ]

/// A shell that renders a block's line the way one does — the echo, a prompt — and marks
/// its start only when the case says. The shape of a shell answering late over a slow
/// stream: nothing is wrong with its instrumentation, and nothing this process can see says
/// so until the mark arrives.
let private lateMarkingShell () =
    let environment, _, _ = profileEnvironment (fun () -> Set.empty)
    let mutable prints : string -> unit = ignore
    let mark (body: string) = prints (sprintf "\u001b]133;%s;y=test-nonce\u0007" body)
    let late : SessionEnvironment.SessionEnvironment =
        { environment with
            SpawnPty =
                fun _ _ _ onOutput ->
                    async {
                        prints <- onOutput
                        let _, never = latch ()
                        return
                            Ok
                                { Write =
                                    fun line ->
                                        // The block's line, rendered and not run; everything
                                        // else typed at this shell is bootstrap, answered with
                                        // the prompt mark that makes the terminal instrumented.
                                        if line.Contains "__y_c; " then onOutput ("$ " + line.Trim () + "\r\n")
                                        else mark "A"
                                  Resize = fun _ _ -> ()
                                  Kill = ignore
                                  Exited =
                                    async {
                                        do! never
                                        return SandboxExited 0
                                    } }
                    } }
    late, mark

/// A block typed at a late-marking shell and its detector left to fire: the terminal is lost,
/// and what the case gets back is the fact that said so, the moment the line went in, and
/// the shell's marks to type at will.
let private lostOverALateShellWaking (mayOweWake: unit -> unit) (loans: SessionTerminals.BlockLoans) =
    async {
        let log = newLog ()
        let shell, mark = lateMarkingShell ()
        let clock = virtualClock (fixedClock ())
        let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
        let terminals, _, _ =
            makeTerminalsOn mayOweWake clock.Clock Principal.Peer loans AttachTerminal.unavailable Classifier.approveAll log shell openTranscript readTranscript [] ShellProfileProjection.empty
        let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
        let id = opened |> expect
        let writtenAt = clock.Clock.Now ()
        Async.StartImmediate (terminals.RunBlock id (entry "b1" id byAda 1.0) "echo hi" ignore)
        do! clock.Armed ()
        clock.Advance (TimeSpan.FromSeconds 3.0)
        let! events = eventsOf log
        let lost =
            events
            |> List.pick (function
                | SessionEvent.TerminalIntegrationLost l when l.TerminalId = id -> Some l
                | _ -> None)
        return terminals, id, log, clock, mark, writtenAt, lost
    }

/// A shell the CASE ends — which `Kill` cannot express, because the question is what
/// happens when a shell goes without anybody closing the terminal: a command that reached
/// `exit`, an out-of-memory kill, a container that stopped. It marks its prompt, so the
/// terminal adopts it, and renders a block's line without ever marking it finished — what a
/// shell that died under a command leaves behind.
let private exitingShell () =
    let environment, _, _ = profileEnvironment (fun () -> Set.empty)
    let ending, ended = latch ()
    let mutable how = SandboxExited 0
    let shell : SessionEnvironment.SessionEnvironment =
        { environment with
            SpawnPty =
                fun _ _ _ onOutput ->
                    async {
                        return
                            Ok
                                { Write =
                                    fun line ->
                                        if line.Contains "__y_c; " then onOutput ("$ " + line.Trim () + "\r\n")
                                        else onOutput "\u001b]133;A;y=test-nonce\u0007"
                                  Resize = fun _ _ -> ()
                                  Kill = ending
                                  Exited =
                                    async {
                                        do! ended
                                        return how
                                    } } } }
    shell,
    fun (run: SandboxRun) ->
        how <- run
        ending ()

/// One block, typed at such a shell and still running, and the switch that ends the shell
/// under it.
///
/// Every wait here is BOUNDED and fails as itself. A latch would read more directly, and it
/// is the wrong tool for exactly this case: the thing under test is a block nothing finishes,
/// so a regression leaves the latch unfired, and an unfired latch schedules nothing — the
/// event loop empties, Node exits 0, and the run reports no verdict at all rather than a red
/// one. A poll keeps a timer on the loop and names what never happened.
let private blockOverAnExitingShell () =
    async {
        let log = newLog ()
        let shell, endShell = exitingShell ()
        let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
        let terminals, _, _ = makeTerminals log shell openTranscript readTranscript []
        let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
        let id = opened |> expect
        let mutable started = false
        Async.StartImmediate (terminals.RunBlock id (entry "b1" id byAda 1.0) "echo hi" (fun () -> started <- true))
        do! waitUntilWithin 2_000 "the block to be typed at the shell" (fun () -> started)
        Expect.isTrue (terminals.Busy () |> Set.contains (TerminalId.value id)) "the block is running before the shell goes"
        return terminals, id, log, endShell
    }

/// How the block running over an exiting shell ended, as the record says: the shell ends
/// `how`, and the answer is the block's completion once the terminal is no longer busy.
let private blockEndedByItsShell (how: SandboxRun) =
    async {
        let! terminals, id, log, endShell = blockOverAnExitingShell ()
        endShell how
        do!
            waitUntilWithin 2_000 "the block to end when its shell did" (fun () ->
                not (terminals.Busy () |> Set.contains (TerminalId.value id)))
        let! events = eventsOf log
        return events |> List.tryPick (function SessionEvent.TerminalBlockCompleted e -> Some e.Result | _ -> None)
    }

/// What a shell's exit does to the terminal it was the shell of. Two facts, because they
/// fail apart: a block left running for ever is an agent waiting on news that never comes,
/// and a terminal left open over a dead pty is a queue the drain keeps offering work to.
let private shellExitTests =
    testList "A shell that exits under its terminal" [
        // The block's end is the shell's `D` mark, so a shell that exits takes the only thing
        // that could have finished it. Nothing else settled a block, so the terminal never
        // left `busy` and every command queued behind it waited for ever.
        testCaseAsync "a shell that exits ends the block it was running" <|
            async {
                let! ended = blockEndedByItsShell (SandboxExited 0)
                Expect.isSome ended "the block's completion is on the record"
            }

        // The command that ends a shell is the command whose code the shell exits with:
        // `exit` never reaches the prompt hook that would have marked it, so the shell's code
        // is the only word on it. Read as a failure, a plain `exit` showed "failed" beside a
        // close notice saying the shell exited 0 — two surfaces, two answers.
        testCaseAsync "a block its shell exited 0 under ends ok" <|
            async {
                let! ended = blockEndedByItsShell (SandboxExited 0)
                Expect.equal ended (Some (CommandSucceeded 0)) "exit 0 is the command's exit 0"
            }

        testCaseAsync "a block its shell exited 3 under ends failed with 3" <|
            async {
                let! ended = blockEndedByItsShell (SandboxExited 3)
                Expect.equal ended (Some (CommandFailed 3)) "exit 3 is still a failure, with its code"
            }

        // A signal says nothing about how the command went, so no code is made up for it.
        testCaseAsync "a block its shell was signalled under ends naming the signal, with no code" <|
            async {
                match! blockEndedByItsShell (SandboxSignalled "SIGKILL") with
                | Some (CommandExecutionFailed reason) ->
                    Expect.isTrue (reason.Contains "the shell was ended by SIGKILL") "it says what ended the shell"
                | other -> failwithf "expected the block to end without an exit code, got %A" other
            }

        // A terminal whose pty is gone can run nothing — nothing to type into, nothing to
        // mark a command finished — so it closes, the way an attached source's terminal does
        // when its stream ends. That is also what refuses the queue: the drain leaves nothing
        // queued on a closed terminal.
        testCaseAsync "a shell that exits closes its terminal, saying how the shell went" <|
            async {
                let! terminals, id, log, endShell = blockOverAnExitingShell ()
                endShell (SandboxExited 3)
                do!
                    waitUntilWithin 2_000 "the terminal to close when its shell exited" (fun () ->
                        not (terminals.IsOpen id))
                let! reasons = closureReasons log
                Expect.equal reasons [ "the shell exited with code 3" ] "closed for the reason the shell gave"
            }

        // A signal is said by name. It used to be folded into "exited with code -1", which is
        // how a ^C that reached the sandbox's wrapper instead of the job closed terminals for
        // a reason nobody could act on: the name is what says something SENT it.
        testCaseAsync "a shell a signal ended closes its terminal, naming the signal" <|
            async {
                let! terminals, id, log, endShell = blockOverAnExitingShell ()
                endShell (SandboxSignalled "SIGINT")
                do!
                    waitUntilWithin 2_000 "the terminal to close when its shell was signalled" (fun () ->
                        not (terminals.IsOpen id))
                let! reasons = closureReasons log
                Expect.equal reasons [ "the shell was ended by SIGINT" ] "closed for the signal that ended the shell"
            }
    ]

/// A terminal over a shell whose every write is kept — what an interrupt types into it. The
/// shell renders a block's line and never finishes it, so a block runs for as long as the case
/// wants it to; `starts` is whether it also marks the command STARTED, which is what a shell
/// does the moment the command takes the foreground.
let private terminalOverAWatchedShell (starts: bool) =
    async {
        let log = newLog ()
        let shell, _ = exitingShell ()
        let written = ResizeArray<string> ()
        let watched : SessionEnvironment.SessionEnvironment =
            { shell with
                SpawnPty =
                    fun exec cols rows onOutput ->
                        async {
                            match! shell.SpawnPty exec cols rows onOutput with
                            | Ok pty ->
                                return
                                    Ok
                                        { pty with
                                            Write =
                                                fun data ->
                                                    written.Add data
                                                    pty.Write data
                                                    if starts && data.Contains "__y_c; " then
                                                        onOutput "\u001b]133;C;y=test-nonce\u0007" }
                            | Error reason -> return Error reason
                        } }
        let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
        let terminals, _, _ = makeTerminals log watched openTranscript readTranscript []
        let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
        let id = opened |> expect
        return terminals, id, log, written
    }

/// The same, with a block of Ada's typed at it and `started` once it has been.
let private blockOverAWatchedShell (starts: bool) =
    async {
        let! terminals, id, log, written = terminalOverAWatchedShell starts
        let mutable started = false
        Async.StartImmediate (terminals.RunBlock id (entry "b1" id byAda 1.0) "sleep 600" (fun () -> started <- true))
        do! waitUntilWithin 2_000 "the block to be typed at the shell" (fun () -> started)
        return terminals, id, log, written
    }

/// Stopping one command without ending the terminal it runs in. ^C goes through the pty, not
/// to a process, because the line discipline is what knows which job is in the foreground.
let private interruptTests =
    testList "Interrupting a running block" [
        testCaseAsync "an interrupt types ^C into the shell running the block" <|
            async {
                let! terminals, id, _, written = blockOverAWatchedShell true
                match! terminals.Interrupt id (PeerRef bob) with
                | Error reason -> failwithf "a running block may be interrupted: %s" reason
                | Ok () -> Expect.isTrue (written |> Seq.contains "\u0003") "^C went to the shell"
            }

        testCaseAsync "an interrupt is on the record, as the act of whoever sent it" <|
            async {
                let! terminals, id, log, _ = blockOverAWatchedShell true
                let! _ = terminals.Interrupt id (PeerRef bob)
                let! events = eventsOf log
                let running =
                    events |> List.pick (function SessionEvent.TerminalBlockStarted e -> Some e.BlockId | _ -> None)
                Expect.equal
                    (events |> List.choose (function SessionEvent.TerminalBlockInterrupted e -> Some (e.BlockId, e.By) | _ -> None))
                    [ running, PeerRef bob ]
                    "the running block, interrupted by the peer who asked"
            }

        // An idle shell's ^C discards a line nobody typed; refusing says there was nothing to
        // stop rather than reporting an act that did nothing.
        testCaseAsync "an interrupt with nothing running is refused, and types nothing" <|
            async {
                let! terminals, id, _, written = terminalOverAWatchedShell true
                let before = written.Count
                match! terminals.Interrupt id (PeerRef bob) with
                | Ok () -> failwith "an idle terminal accepted an interrupt"
                | Error _ -> Expect.equal written.Count before "nothing was typed into the shell"
            }

        // Typed but not yet started, a ^C is the line editor's: it discards the line, and the
        // block is left running over a prompt with nothing to finish it.
        testCaseAsync "an interrupt before the command has started is refused, and types nothing" <|
            async {
                let! terminals, id, _, written = blockOverAWatchedShell false
                let before = written.Count
                match! terminals.Interrupt id (PeerRef bob) with
                | Ok () -> failwith "a ^C was sent to a line the shell had not started"
                | Error _ -> Expect.equal written.Count before "nothing was typed into the shell"
            }
    ]

let private lostOverALateShellLent (loans: SessionTerminals.BlockLoans) = lostOverALateShellWaking ignore loans

let private lostOverALateShell () = lostOverALateShellLent SessionTerminals.BlockLoans.none

let private lostEvidenceTests =
    testList "What a loss says about itself" [
        // The loss is a debt the wake reads (an agent whose queue is HELD is owed a turn), and
        // this manager is the only thing that knows it just happened.
        testCaseAsync "a loss is followed by a look for the wake" <|
            async {
                let mutable looks = 0
                let! _ = lostOverALateShellWaking (fun () -> looks <- looks + 1) SessionTerminals.BlockLoans.none
                Expect.isTrue (looks > 0) "the wake was told to look"
            }

        // The fact without this read the same for a shell somebody had replaced and one that
        // answered ten seconds late over a container's stream: both said lost, one wrongly,
        // and telling them apart took the cast file, the event log and a stopwatch.
        testCaseAsync "a loss says when the line went in, when the mark was due, and what the shell said" <|
            async {
                let! _, _, _, _, _, writtenAt, lost = lostOverALateShell ()
                let evidence = lost.Evidence |> Option.defaultWith (fun () -> failwith "a loss the detector declared carries what it saw")
                Expect.equal evidence.WrittenAt writtenAt "the moment the block's line was handed to the shell"
                Expect.equal (evidence.Due - evidence.WrittenAt) (TimeSpan.FromSeconds 2.0) "and the moment its start mark was due — the write plus the window"
                Expect.stringContains evidence.Said "echo hi" "what the shell printed meanwhile: the line's echo, which the transcript never carries"
                Expect.stringContains evidence.Said "\\x0d" "with its control bytes escaped, not carried"
            }

        // The line that carries a loan is never recorded, and the shell's echo of it is what
        // the evidence quotes. A durable fact replays to every peer for the life of the
        // session, which is the one place a credential must not be.
        testCaseAsync "what the shell said never carries what the block was lent" <|
            async {
                let lent : BlockEnv =
                    { GitConfig = Some ("http.https://gateway/.extraheader", "X-Yession-Loan: loan-secret-1")
                      Vars = [ "GIT_AUTHOR_NAME", Some "Ada"; "GIT_COMMITTER_EMAIL", None ] }
                let loans : SessionTerminals.BlockLoans = { Lend = (fun _ _ _ _ -> async { return lent }); Retire = ignore }
                let! _, _, _, _, _, _, lost = lostOverALateShellLent loans
                let said = (lost.Evidence |> Option.get).Said
                Expect.stringContains said "echo hi" "the line's echo is what the evidence has to offer"
                Expect.isFalse (said.Contains "loan-secret-1") "and the loan in that line is not in it"
                Expect.isFalse (said.Contains "Ada") "nor anything else the block was lent"
            }

        testCaseAsync "a start mark arriving after the loss is recorded against the line it answers" <|
            async {
                let! _, id, log, _, mark, writtenAt, _ = lostOverALateShell ()
                mark "C"
                let! events = eventsOf log
                let late =
                    events
                    |> List.pick (function
                        | SessionEvent.TerminalMarkedLate l when l.TerminalId = id -> Some l
                        | _ -> None)
                Expect.equal late.WrittenAt writtenAt "naming the write it was late for, so how late is the envelope's own arithmetic"
            }

        // A start mark arrives in the middle of a command, so it says the shell marks and not
        // that it is back: the prompt after the command is what says that.
        testCaseAsync "a late start mark does not, by itself, clear the loss" <|
            async {
                let! terminals, id, _, _, mark, _, _ = lostOverALateShell ()
                mark "C"
                Expect.isTrue (Set.contains (TerminalId.value id) (terminals.Lost ())) "the terminal is still held"
            }
    ]

/// The ways a lost terminal comes back on its own (Plan 13, stage 2f): its shell prints a
/// primary prompt, with this terminal's nonce, having answered every line it was handed.
/// Before, the terminal stayed held over a shell that was plainly marking — a ^C at the
/// continuation that had swallowed the line put it back at its prompt — until a person
/// pressed re-arm to say what the marks already had.
let private comingBackTests =
    /// The prompt a ^C at the continuation draws, and what the record then says.
    let promptedAfterLoss () =
        async {
            let! terminals, id, log, _, mark, _, _ = lostOverALateShell ()
            mark "A"
            let! events = eventsOf log
            return terminals, id, events
        }
    testList "A lost terminal coming back" [
        testCaseAsync "a lost terminal whose shell prompts again is no longer held" <|
            async {
                let! terminals, id, _ = promptedAfterLoss ()
                Expect.isFalse (Set.contains (TerminalId.value id) (terminals.Lost ())) "the queue is released"
            }

        testCaseAsync "the record says the prompt brought it back, not a re-arm" <|
            async {
                let! _, id, events = promptedAfterLoss ()
                Expect.equal
                    (events |> List.choose (function SessionEvent.TerminalIntegrationRestored r when r.TerminalId = id -> Some r.How | _ -> None))
                    [ PromptReturned ]
                    "detected, and said to be"
            }

        // Its start mark never came, so nothing says it ran; and a shell can lose its start
        // hook and run commands unmarked, so nothing says it did not. Any exit code would be
        // invented — and the block left open held the terminal busy, so the queue the
        // restoration released could not move anyway.
        testCaseAsync "the block a loss left open ends with its outcome unknown" <|
            async {
                let! _, id, events = promptedAfterLoss ()
                match events |> List.choose (function SessionEvent.TerminalBlockCompleted c when c.TerminalId = id -> Some c.Result | _ -> None) with
                | [ CommandOutcomeUnknown _ ] -> ()
                | other -> failwithf "expected the open block to end with no outcome claimed, got %A" other
            }

        testCaseAsync "a block whose start mark came late keeps the code its shell gave" <|
            async {
                let! _, id, log, _, mark, _, _ = lostOverALateShell ()
                mark "C"
                mark "D;3"
                mark "A"
                let! events = eventsOf log
                Expect.equal
                    (events |> List.choose (function SessionEvent.TerminalBlockCompleted c when c.TerminalId = id -> Some c.Result | _ -> None))
                    [ CommandFailed 3 ]
                    "the shell's own word on it, not an unknown"
            }

    ]

/// A terminal whose shell stops marking, with two commands queued behind its open block in a
/// real doc — the agent's, then bob's — a scheduler to drain them, and the manager told what
/// the queue holds: the Process's own composition, without the Host. The manager's re-drain
/// is the scheduler's, as in the Process, so the loss refuses the queue on its own.
let private cannotRunHoldingTwo () =
    async {
        let log = newLog ()
        let shell, mark = lateMarkingShell ()
        let clock = virtualClock (fixedClock ())
        let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
        let queued = ref (fun (_: TerminalId) -> ([] : QueuedAct list))
        let drain = ref ignore
        let woken = ref 0
        let terminals, _, _ =
            makeTerminalsQueued
                (fun id -> queued.Value id)
                (fun () -> woken.Value <- woken.Value + 1)
                clock.Clock
                Principal.Peer
                SessionTerminals.BlockLoans.none
                AttachTerminal.unavailable
                Classifier.approveAll
                log
                shell
                openTranscript
                readTranscript
                []
                ShellProfileProjection.empty
        let doc = Y.Doc.Create ()
        let scheduler = TerminalScheduler.create doc terminals ignore Set.empty
        queued.Value <- scheduler.Queued
        let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
        let id = opened |> expect
        Async.StartImmediate (terminals.RunBlock id (entry "b1" id byAda 1.0) "echo hi" ignore)
        do! clock.Armed ()
        SyncedStateSync.enqueueTerminalCommand doc (queue "a1") id (Authority.agentFor (Principal.Peer ada)) 1.0 "echo one" false false None None
        SyncedStateSync.enqueueTerminalCommand doc (queue "a2") id byBob 2.0 "echo two" false false None None
        let wokenBefore = woken.Value
        clock.Advance (TimeSpan.FromSeconds 3.0)
        do! waitUntil "the terminal to be lost" (fun () -> Set.contains (TerminalId.value id) (terminals.Lost ()))
        // The Process re-drains on the loss (`reDrain`); this composition drains by hand.
        scheduler.Drain ()
        return terminals, scheduler, doc, id, log, mark, (fun () -> woken.Value > wokenBefore)
    }

/// The refusals on the log, as (queue id, refused by, reason).
let private refusalsOf (log: EventLog<SessionEvent>) =
    async {
        let! events = eventsOf log
        return
            events
            |> List.choose (function
                | SessionEvent.TerminalCommandRejected r -> Some (QueueId.value r.QueueId, r.RejectedBy, r.Reason)
                | _ -> None)
    }

/// Wait, bounded, until `count` refusals are on the log.
let private untilRefused (log: EventLog<SessionEvent>) (count: int) =
    async {
        let! held =
            settledWithinAsync 2000 (fun () -> async {
                let! refusals = refusalsOf log
                return List.length refusals >= count })
        if not held then
            let! refusals = refusalsOf log
            failwithf "expected %d refusals, got %A" count refusals
    }

/// What a terminal that cannot run commands does with its queue, and with itself.
let private cannotRunTests =
    testList "A terminal that cannot run commands" [
        testCaseAsync "the loss refuses everything queued there, the agent's and a person's, with the reason" <|
            async {
                let! _, _, _, _, log, _, _ = cannotRunHoldingTwo ()
                do! untilRefused log 2
                let! refusals = refusalsOf log
                Expect.equal
                    refusals
                    [ "q-a1", ActorRef.Session, Some TerminalQueueDrain.cannotRunReason
                      "q-a2", ActorRef.Session, Some TerminalQueueDrain.cannotRunReason ]
                    "both refused by the session, in queue order, saying where to run them instead"
            }

        // What a peer's chip reads is the doc's queue: a refusal that left the entry in the doc
        // would leave "queued" on every screen, under a command that will never run.
        testCaseAsync "after the loss, nothing it refused is left in the queue" <|
            async {
                let! _, _, doc, _, log, _, _ = cannotRunHoldingTwo ()
                do! untilRefused log 2
                Expect.isEmpty (SyncedStateSync.ofDoc doc).Pending "both entries left the doc with their refusal"
            }

        testCaseAsync "a client built from that doc and log shows no queued command" <|
            async {
                let! _, _, doc, id, log, _, _ = cannotRunHoldingTwo ()
                do! untilRefused log 2
                let! events = eventsOf log
                let model =
                    { ClientModel.init { PeerId = ada; DisplayName = "ada" } with
                        Synced = SyncedStateSync.ofDoc doc
                        Terminals = fold events }
                Expect.isEmpty (ClientModel.pendingActs model) "no chip in the chat"
                Expect.isEmpty (ClientModel.terminalQueue id model) "and no card in the terminal"
            }

        testCaseAsync "the loss names what it refused, for the wake to read whose it was" <|
            async {
                let! _, _, _, id, log, _, _ = cannotRunHoldingTwo ()
                let! events = eventsOf log
                let lost = events |> List.pick (function SessionEvent.TerminalIntegrationLost l when l.TerminalId = id -> Some l | _ -> None)
                Expect.equal (lost.Refused |> List.map (fun act -> QueueId.value act.QueueId)) [ "q-a1"; "q-a2" ] "both, the agent's first"
            }

        testCaseAsync "a command queued after the loss is refused, not held" <|
            async {
                let! _, scheduler, doc, id, log, _, _ = cannotRunHoldingTwo ()
                do! untilRefused log 2
                SyncedStateSync.enqueueTerminalCommand doc (queue "a3") id (Authority.agentFor (Principal.Peer ada)) 3.0 "echo three" false false None None
                scheduler.Drain ()
                do! untilRefused log 3
                let! refusals = refusalsOf log
                Expect.equal (refusals |> List.last) ("q-a3", ActorRef.Session, Some TerminalQueueDrain.cannotRunReason) "at once, with the same reason"
                Expect.isEmpty (SyncedStateSync.ofDoc doc).Pending "and nothing is left waiting in the queue"
            }

        testCaseAsync "the terminal is not killed: it stays open, and a person can take its keyboard" <|
            async {
                let! terminals, _, _, id, _, _, _ = cannotRunHoldingTwo ()
                Expect.isTrue (terminals.IsOpen id) "still open"
                let! taken = terminals.Take id (PeerRef ada)
                Expect.isOk taken "and typeable"
            }

        testCaseAsync "the manager says the wake may be owed when the loss refuses the queue" <|
            async {
                let! _, _, _, _, _, _, woke = cannotRunHoldingTwo ()
                Expect.isTrue (woke ()) "the wake is asked to look"
            }

        testCaseAsync "when the prompt returns, the terminal runs commands again" <|
            async {
                let! terminals, scheduler, doc, id, log, mark, _ = cannotRunHoldingTwo ()
                do! untilRefused log 2
                // The instrumented shell's own primary prompt: the only thing that brings it back.
                mark "A"
                do! waitUntil "the terminal to come back" (fun () -> not (Set.contains (TerminalId.value id) (terminals.Lost ())))
                do! waitUntil "the open block to be settled" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
                SyncedStateSync.enqueueTerminalCommand doc (queue "a4") id byAda 4.0 "echo four" false false None None
                scheduler.Drain ()
                let! started =
                    settledWithinAsync 2000 (fun () -> async {
                        let! events = eventsOf log
                        return events |> List.exists (function SessionEvent.TerminalBlockStarted b -> b.QueueId = Some (queue "a4") | _ -> false) })
                Expect.isTrue started "the command queued after the prompt returned started"
            }

        testCaseAsync "what the loss refused is not run when the prompt returns" <|
            async {
                let! terminals, scheduler, _, id, log, mark, _ = cannotRunHoldingTwo ()
                do! untilRefused log 2
                mark "A"
                do! waitUntil "the terminal to come back" (fun () -> not (Set.contains (TerminalId.value id) (terminals.Lost ())))
                scheduler.Drain ()
                let! events = eventsOf log
                Expect.isFalse
                    (events
                     |> List.exists (function
                         | SessionEvent.TerminalBlockStarted b -> b.QueueId = Some (queue "a1") || b.QueueId = Some (queue "a2")
                         | _ -> false))
                    "its author decides whether to send it again"
            }
    ]

/// A shell the CASE speaks for. Its bootstrap is answered the way the dialect's is — the
/// prompt mark once the line arming `PS1` goes in, and nothing for the lines behind it, whose
/// prompts are the case's to deliver whenever it likes — and a block's line (the one
/// `writeFor` begins with a line-kill) is answered with nothing until the case says what.
let private speakingShell (dialect: TerminalShell) =
    let environment, _, _ = profileEnvironment (fun () -> Set.empty)
    let mutable prints : string -> unit = ignore
    let lines = ResizeArray<string> ()
    let shell : SessionEnvironment.SessionEnvironment =
        { environment with
            Shell = fun () -> Some dialect
            SpawnPty =
                fun _ _ _ onOutput ->
                    async {
                        prints <- onOutput
                        let _, never = latch ()
                        return
                            Ok
                                { Write =
                                    fun line ->
                                        if line.StartsWith "\u0015" then lines.Add line
                                        elif line.StartsWith " PS1=" then onOutput "\u001b]133;A;y=test-nonce\u0007"
                                  Resize = fun _ _ -> ()
                                  Kill = ignore
                                  Exited =
                                    async {
                                        do! never
                                        return SandboxExited 0
                                    } }
                    } }
    let say (text: string) = prints text
    let mark (body: string) = prints (sprintf "\u001b]133;%s;y=test-nonce\u0007" body)
    shell, lines, say, mark

/// One block, typed at a speaking shell of `dialect` and not yet answered: what the case gets
/// back is the manager, the terminal, its log, the clock its detector waits on, the lines the
/// shell has been handed, and the shell's voice.
let private blockAtASpeakingShell (dialect: TerminalShell) (authority: Authority) (command: string) =
    async {
        let log = newLog ()
        let shell, lines, say, mark = speakingShell dialect
        let clock = virtualClock (fixedClock ())
        let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
        let terminals, _, _ =
            makeTerminalsOn ignore clock.Clock Principal.Peer SessionTerminals.BlockLoans.none AttachTerminal.unavailable Classifier.approveAll log shell openTranscript readTranscript [] ShellProfileProjection.empty
        let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
        let id = opened |> expect
        Async.StartImmediate (terminals.RunBlock id (entry "b1" id authority 1.0) command ignore)
        do! waitUntil "the block's line to be typed" (fun () -> lines.Count = 1)
        return terminals, id, log, clock, lines, say, mark
    }

/// How every block on a terminal ended, off its log, in order.
let private completionsOf (log: EventLog<SessionEvent>) (id: TerminalId) =
    async {
        let! events = eventsOf log
        return events |> List.choose (function SessionEvent.TerminalBlockCompleted c when c.TerminalId = id -> Some c.Result | _ -> None)
    }

/// A line the shell REFUSES — a syntax error, a quote left open at the end, a `!` expansion
/// that found no event — runs nothing, so no start mark ever comes; the prompt after it is
/// the shell's whole answer. It used to be read as a shell that had stopped marking: the
/// terminal was declared lost, the queue held, and the agent told its command was STILL
/// RUNNING when it had been thrown away at the prompt.
let private refusedLineTests =
    /// `sh`'s refusal of `echo (`, as dash prints it, with the line echoed ahead of it.
    let refuse (say: string -> unit) (mark: string -> unit) =
        say "__y_c; echo (\r\nsh: 1: Syntax error: newline unexpected\r\n"
        mark "D;2"
        mark "A"
    let refusedOnce () =
        async {
            let! terminals, id, log, clock, lines, say, mark = blockAtASpeakingShell TerminalShell.posix byAda "echo ("
            refuse say mark
            do! waitUntil "the refused block to end" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
            return terminals, id, log, clock, lines, say, mark
        }
    testList "A line the shell refuses" [
        testCaseAsync "a refused line ends its block as not run, in the shell's words" <|
            async {
                let! _, id, log, _, _, _, _ = refusedOnce ()
                let! completions = completionsOf log id
                Expect.equal completions [ CommandNotRun "sh: 1: Syntax error: newline unexpected" ] "what the shell said, without its echo of the line"
            }

        testCaseAsync "a refused line does not lose the terminal" <|
            async {
                let! terminals, id, _, clock, _, _, _ = refusedOnce ()
                // The detector's window passes too: a block that is over is not one whose
                // start mark is missing.
                clock.Advance (TimeSpan.FromSeconds 3.0)
                Expect.isFalse (Set.contains (TerminalId.value id) (terminals.Lost ())) "nothing was lost; the shell answered"
            }

        testCaseAsync "the block after a refused line runs" <|
            async {
                let! terminals, id, log, _, lines, say, mark = refusedOnce ()
                Async.StartImmediate (terminals.RunBlock id (entry "b2" id byAda 2.0) "echo ok" ignore)
                do! waitUntil "the next block's line to be typed" (fun () -> lines.Count = 2)
                mark "C"
                say "ok\r\n"
                mark "D;0"
                mark "A"
                do! waitUntil "the next block to end" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
                let! completions = completionsOf log id
                Expect.equal (List.last completions) (CommandSucceeded 0) "it ran, and finished on its own marks"
            }

        // bash arms `PS1` and then reads two more rc lines; the probe calls the shell ready on
        // the first marked prompt, so the other two can land after the first block's line.
        // Read as that block's answer, either would settle it before its line was read.
        testCaseAsync "the bootstrap's leftover prompts do not answer the first block" <|
            async {
                let! terminals, id, log, _, _, say, mark = blockAtASpeakingShell TerminalShell.bash byAda "echo ("
                for _ in 1..2 do
                    mark "D;0"
                    mark "A"
                    say "$ "
                say "echo (\r\nbash: syntax error near unexpected token `newline'\r\n"
                mark "D;2"
                mark "A"
                do! waitUntil "the block to end" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
                let! completions = completionsOf log id
                Expect.equal completions [ CommandNotRun "bash: syntax error near unexpected token `newline'" ] "settled by its own prompt, with its own words"
            }

        testCaseAsync "a leftover prompt does not end a block that runs" <|
            async {
                let! terminals, id, log, _, _, say, mark = blockAtASpeakingShell TerminalShell.bash byAda "echo ok"
                for _ in 1..2 do
                    mark "D;0"
                    mark "A"
                mark "C"
                say "ok\r\n"
                mark "D;0"
                mark "A"
                do! waitUntil "the block to end" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
                let! completions = completionsOf log id
                Expect.equal completions [ CommandSucceeded 0 ] "it ran"
            }

        // A resize sends the shell SIGWINCH, and readline answers it at its idle prompt by
        // printing that prompt again — mark and all, with the counter it was expanded with —
        // when the block's line is already on its way. That prompt answers no line.
        testCaseAsync "a prompt redrawn after a resize does not answer the block's line" <|
            async {
                let! terminals, id, log, _, _, say, mark = blockAtASpeakingShell TerminalShell.bash byAda "echo ok"
                for cycle in 2..3 do
                    mark "D;0"
                    mark (sprintf "A;n=%d" cycle)
                    say "$ "
                say "\r\u001b[K\r"
                mark "A;n=3"
                say "$ echo ok\r\n"
                mark "C"
                say "ok\r\n"
                mark "D;0"
                mark "A;n=4"
                do! waitUntil "the block to end" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
                let! completions = completionsOf log id
                Expect.equal completions [ CommandSucceeded 0 ] "it ran"
            }

        testCaseAsync "a prompt of a new cycle still answers the block's line" <|
            async {
                let! terminals, id, log, _, _, say, mark = blockAtASpeakingShell TerminalShell.bash byAda "echo ("
                for cycle in 2..3 do
                    mark "D;0"
                    mark (sprintf "A;n=%d" cycle)
                    say "$ "
                say "echo (\r\nbash: syntax error near unexpected token `newline'\r\n"
                mark "D;2"
                mark "A;n=4"
                do! waitUntil "the block to end" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
                let! completions = completionsOf log id
                Expect.equal completions [ CommandNotRun "bash: syntax error near unexpected token `newline'" ] "refused"
            }

        // The agent's lines are a brace group over two lines (`BlockStdin.wrap`), and a shell
        // that refuses the first reads the `}` afresh and refuses that too: two prompts. The
        // first is not the block's last word, and taken for it, the second would be read as
        // the NEXT block's.
        testCaseAsync "a refused two-line block is not over until its last line is answered" <|
            async {
                let! _, id, log, _, _, say, mark = blockAtASpeakingShell TerminalShell.posix agentForAda "echo ("
                say "{ __y_c; echo (\r\nsh: 1: Syntax error: newline unexpected\r\n"
                mark "D;2"
                mark "A"
                let! completions = completionsOf log id
                Expect.isEmpty completions "a prompt is still owed for the `}`"
            }

        testCaseAsync "a refused two-line block is quoted for its first refusal" <|
            async {
                let! terminals, id, log, _, _, say, mark = blockAtASpeakingShell TerminalShell.posix agentForAda "echo ("
                say "{ __y_c; echo (\r\n} </dev/null\r\nsh: 1: Syntax error: newline unexpected\r\n"
                mark "D;2"
                mark "A"
                say "sh: 2: Syntax error: \"}\" unexpected\r\n"
                mark "D;2"
                mark "A"
                do! waitUntil "the block to end" (fun () -> not (terminals.Busy () |> Set.contains (TerminalId.value id)))
                let! completions = completionsOf log id
                Expect.equal completions [ CommandNotRun "sh: 1: Syntax error: newline unexpected" ] "what was wrong with the command, not with our brace"
            }

        // A continuation prompt is a shell waiting for the rest of a command — a quote left
        // open, say. The line has been neither run nor refused, so the block stays the
        // detector's, and a ^C is what brings the shell back (`comingBackTests`).
        testCaseAsync "a line left at a continuation prompt is still the detector's to call lost" <|
            async {
                let! terminals, id, _, clock, _, say, mark = blockAtASpeakingShell TerminalShell.posix byAda "echo 'open"
                say "__y_c; echo 'open\r\n"
                mark "A;k=s"
                say "> "
                clock.Advance (TimeSpan.FromSeconds 3.0)
                Expect.isTrue (Set.contains (TerminalId.value id) (terminals.Lost ())) "no start mark, and no prompt to say it was refused"
            }
    ]

let private shellProfileTests =
    /// The checkout the way everything in this session says it: as a terminal reaches it,
    /// which is what `add_repo` answers with and what the profile holds.
    let checkout = "repos/octo/hello"
    /// The same directory as this fixture's sandbox resolves it. The absolute form belongs
    /// to the sandbox — no projection, note or answer under test may be wearing it.
    let checkoutAt = resolvedIn checkout
    /// A manager over a sandbox that has the checkout and can host a shell.
    let fixture () =
        let log = newLog ()
        let mutable present = Set.singleton checkoutAt
        let environment, ptySpawned, typed = profileEnvironment (fun () -> present)
        let openTranscript, linesOf, _, _, readTranscript = recordingTranscripts ()
        let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
        terminals, log, (ptySpawned, typed), linesOf, (fun () -> present <- Set.empty)
    /// Where each shell this fixture spawned was told to start: the profile's directory
    /// is the shell's own first line, `cd -- '<path>' || exit 97`, and the spawn itself
    /// names none (`openShell`). Read off what was typed, per spawn.
    let shellStarts (ptySpawned: ResizeArray<SandboxExec>, typed: ResizeArray<string>) =
        let spawnedIn = ptySpawned |> Seq.map (fun e -> e.WorkingDirectory) |> List.ofSeq
        let cdLines =
            typed
            |> Seq.filter (fun line -> line.StartsWith " cd -- ")
            |> Seq.map (fun line -> line.Substring(" cd -- ".Length).Split(" || ").[0].Trim '\'')
            |> List.ofSeq
        spawnedIn, cdLines
    /// The directory that a line enters first, where it starts with the profile's `cd`.
    let entersFirst (line: string) : string option =
        let first = line.Split('\n').[0]
        if first.StartsWith " cd -- " then Some (first.Substring(" cd -- ".Length).Split(" || ").[0].Trim '\'')
        else None
    /// The process that a terminal with no shell started for one block. The profile of its
    /// sandbox is the checkout. This sandbox has no pty, so the block is its own process.
    let blockWithoutAShell () : Async<SandboxExec> =
        async {
            let log = newLog ()
            // The profile probe asks the sandbox to `cd` there and say where it landed.
            // Everything else that this fixture runs says nothing. The probe's argument is
            // the checkout as a `PathOperand`.
            let environment, spawned =
                scriptedEnvironment (fun arg -> (if arg = PathOperand.value (PathOperand.ofPath checkout) then [ Stdout, probeAnswer checkoutAt ] else []), 0)
            let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
            let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
            let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
            Expect.isOk set "this fixture answers the probe with the directory it landed in"
            let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
            let id = opened |> expect
            do! terminals.RunBlock id (entry "a1" id byAda 1.0) "pwd" ignore
            return spawned |> Seq.filter (fun e -> validatedPath e |> Option.isNone) |> Seq.exactlyOne
        }
    testList "The shell profile" [

        // A terminal whose shell would not start says so in its own transcript, naming the
        // reason, and its write refusal points at that. Silence here is how a whole host ran
        // per-block for weeks with nobody told — the reason was one line nobody could read.
        testCaseAsync "a terminal whose shell would not start says why, and its refusal points there" <|
            async {
                let log = newLog ()
                let environment, _, release = blockingEnvironment ()
                let openTranscript, linesOf, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let said =
                    linesOf id
                    |> List.choose (function TranscriptRecordLine r when r.Kind = TranscriptStderr -> Some r.Data | _ -> None)
                    |> String.concat ""
                Expect.stringContains said "no shell" "the transcript says the terminal has none"
                Expect.stringContains said "no pty in this fixture" "and names the reason the sandbox gave"
                // The author of a running block may type into it — and here there is no
                // shell to carry the keystrokes, which is the refusal that has to say so.
                let started, awaitStarted = latch ()
                Async.StartImmediate (terminals.RunBlock id (entry "a1" id byAda 1.0) "read x" started)
                do! awaitStarted
                match! terminals.Write id (PeerRef ada) "yes\r" with
                | Ok () -> failwith "there is nothing to type into"
                | Error reason -> Expect.stringContains reason "no shell" "and the refusal says why, not merely that"
                release ()
            }

        // A shell that runs but has not printed the mark is WAITED for, not given up on: a
        // devshell takes minutes cold and is not broken. What the terminal does at the
        // window is say so, with what the shell DID print, escaped — so a prompt without
        // marks and no prompt at all read as different situations, which on a deployed
        // host they were. The window is the clock's, so passing it is a turn.
        testCaseAsync "a shell that has not marked its prompt is waited for, and the notice quotes it" <|
            async {
                let log = newLog ()
                let environment, _, _ = profileEnvironment (fun () -> Set.empty)
                let mute : SessionEnvironment.SessionEnvironment =
                    { environment with
                        SpawnPty =
                            fun _ _ _ onOutput ->
                                async {
                                    let _, never = latch ()
                                    return
                                        Ok
                                            { Write = fun _ -> onOutput "\u001b[?1034hsh-3.2$ "
                                              Resize = fun _ _ -> ()
                                              Kill = ignore
                                              Exited =
                                                async {
                                                    do! never
                                                    return SandboxExited 0
                                                } }
                                } }
                let clock = virtualClock (fixedClock ())
                let openTranscript, linesOf, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ =
                    makeTerminalsOn ignore clock.Clock Principal.Peer SessionTerminals.BlockLoans.none AttachTerminal.unavailable Classifier.approveAll log mute openTranscript readTranscript [] ShellProfileProjection.empty
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let said () =
                    linesOf id
                    |> List.choose (function TranscriptRecordLine r when r.Kind = TranscriptStderr -> Some r.Data | _ -> None)
                    |> String.concat ""
                Expect.equal (said ()) "" "nothing is said before the window"
                clock.Advance (TimeSpan.FromSeconds 5.0)
                Expect.stringContains (said ()) "still waits" "the terminal says it is waiting, not that it gave up"
                Expect.stringContains (said ()) "sh-3.2$" "and quotes what the shell printed so far"
                Expect.stringContains (said ()) "\\x1b" "with its control bytes escaped, not carried"
            }

        // The one thing that DOES give a shell up: it ended. Evidence, not a timer — and the
        // notice says how it ended and what it said.
        testCaseAsync "a shell that exits before it marks its prompt is given up on, and the notice says so" <|
            async {
                let log = newLog ()
                let environment, _, _ = profileEnvironment (fun () -> Set.empty)
                let dying : SessionEnvironment.SessionEnvironment =
                    { environment with
                        SpawnPty =
                            fun _ _ _ onOutput ->
                                async {
                                    return
                                        Ok
                                            { Write = fun _ -> onOutput "sh: not found\r\n"
                                              Resize = fun _ _ -> ()
                                              Kill = ignore
                                              Exited = async { return SandboxExited 127 } }
                                } }
                let openTranscript, linesOf, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log dying openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                let said =
                    linesOf id
                    |> List.choose (function TranscriptRecordLine r when r.Kind = TranscriptStderr -> Some r.Data | _ -> None)
                    |> String.concat ""
                Expect.stringContains said "exited with code 127" "the terminal says how the shell ended"
                Expect.stringContains said "own process instead" "and that blocks run without it"
                Expect.stringContains said "sh: not found" "quoting what it said"
            }

        testCaseAsync "a terminal opened afterwards starts its shell there" <|
            async {
                // The invariant the whole plan exists for. It is the shell's own FIRST line —
                // `cd -- '<path>' || exit 97` — and the spawn names no directory: a sandbox
                // whose work runs behind an entrypoint needs the process to start where the
                // entrypoint is valid, and a line typed before the first prompt mark reaches
                // no transcript (Plan 25's objection to a typed `cd`, answered by #580).
                let terminals, _, shells, _, _ = fixture ()
                let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                Expect.isOk set "the directory is there, so the profile takes"
                let! _ = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                Expect.equal (shellStarts shells) ([ None ], [ checkout ]) "the shell is spawned where the sandbox puts one, and told to cd to the profile's directory"
                Expect.isTrue ((snd shells).[0].StartsWith " cd -- ") "as the first thing it is told, before any instrumentation"
            }

        testCaseAsync "a terminal opened BEFORE it keeps the directory it is in" <|
            async {
                // A shell's cwd is state its user is relying on. The one terminal that does
                // move is the one nobody named, and it moves by being reopened.
                let terminals, _, shells, _, _ = fixture ()
                let! _ = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                Expect.equal (shellStarts shells) ([ None ], []) "nothing is re-spawned or re-directed under a terminal already open"
            }

        testCaseAsync "the degraded per-block path runs its blocks there too" <|
            async {
                // A terminal with no pty gets a fresh process per block and carries nothing
                // between them, so the profile is applied per block — the same promise, kept
                // by the only means that path has. Wiring only the pty would make a degraded
                // terminal silently ignore the profile.
                let! block = blockWithoutAShell ()
                Expect.equal
                    (entersFirst (block.Arguments |> List.last))
                    (Some checkout)
                    "the block's own process is told to cd to the profile's directory before its command"
            }

        testCaseAsync "a block that is its own process starts where the sandbox puts one" <|
            async {
                // The entrypoint of a sandbox finds its project from the directory where it
                // starts (`nix develop`, `devenv shell`). A process that the sandbox started
                // in the profile's directory would start that entrypoint in the wrong place.
                // A terminal's shell has the same rule, in "a terminal opened afterwards
                // starts its shell there".
                let! block = blockWithoutAShell ()
                Expect.equal block.WorkingDirectory None "the spawn names no directory, and the line's own `cd` enters the profile"
            }

        testCaseAsync "a directory the sandbox does not have is refused" <|
            async {
                // Asked of the SANDBOX, not of this process: under docker the path is inside a
                // container we cannot see, and under srt the sandbox's read scope is not ours.
                let terminals, _, _, _, _ = fixture ()
                let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some "/repos/gone")
                match set with
                | Ok _ -> failwith "a directory that is not there must not become the profile"
                | Error reason -> Expect.isTrue (reason.Contains "/repos/gone") "the refusal names the path"
            }

        testCaseAsync "a refused directory leaves the profile as it was" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some "/repos/gone")
                Expect.equal
                    (terminals.Profiles () |> ShellProfileProjection.workingDirectory SandboxRef.defaultRef)
                    (Some (RootPath.stored checkout))
                    "a refusal changes nothing"
            }

        // A path from `add_repo` is relative to where a terminal starts, and that is exactly
        // the root the sandbox resolves against — so what the repo tools answer with can be
        // passed straight here, and comes back out of the projection unchanged.
        testCaseAsync "a path from the repo verbs goes in as given, and is stored as it came" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                Expect.isOk set "the path the repo tools answer with is a path this takes"
                Expect.equal
                    (terminals.Profiles () |> ShellProfileProjection.workingDirectory SandboxRef.defaultRef)
                    (Some (RootPath.stored checkout))
                    "one vocabulary, in and out"
            }

        // The operator's home directory is not a fact about this session, and every reader of
        // the projection — the timeline note, the query, the tool's own answer — would carry
        // it. So what the sandbox resolves is said back the way a terminal here reaches it.
        testCaseAsync "an absolute path is stored the way a terminal reaches it" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkoutAt)
                Expect.isOk set "an absolute directory the sandbox has is still a directory it has"
                Expect.equal
                    (terminals.Profiles () |> ShellProfileProjection.workingDirectory SandboxRef.defaultRef)
                    (Some (RootPath.stored checkout))
                    "the sandbox's own root never leaves the sandbox"
            }

        testCaseAsync "and the answer says that same path back" <|
            async {
                // An agent told it set the profile to a path in a vocabulary nothing else uses
                // is an agent that will hand that path back to the next tool.
                let terminals, _, _, _, _ = fixture ()
                let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkoutAt)
                let said = set |> expect
                Expect.isTrue (said.Contains (sprintf "start in %s." checkout)) "the answer names the reachable path"
                Expect.isFalse (said.Contains checkoutAt) "and not the one only the sandbox can use"
            }

        testCaseAsync "a relative path that is nowhere in the sandbox is still refused" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some "repos/octo/absent")
                Expect.isError set "resolving is not the same as accepting"
            }

        testCaseAsync "a clear returns new terminals to wherever the sandbox puts them" <|
            async {
                let terminals, _, shells, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef None
                let! _ = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                Expect.equal (shellStarts shells) ([ None ], []) "back to what every terminal did before there were profiles"
            }

        testCaseAsync "a profile set in one sandbox does not move another's terminals" <|
            async {
                let terminals, _, shells, _, _ = fixture ()
                let other = SandboxRef.parse "test" |> expect
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! _ = terminals.Open (PeerRef ada) (SandboxShell other) (TerminalTitle.fromProse "build")
                Expect.equal (shellStarts shells) ([ None ], []) "a path is only a path inside the filesystem that has it"
            }

        testCaseAsync "a session that restarts still opens terminals where it left off" <|
            async {
                // The restart promise: the profile is folded from the durable log, exactly as
                // the terminals left open are.
                let log = newLog ()
                let environment, ptySpawned, typed = profileEnvironment (fun () -> Set.singleton checkoutAt)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let replayed =
                    [ SessionEvent.ShellProfileSet
                        { MessageId = MessageId.create "m-old" |> expect
                          Sandbox = SandboxRef.defaultRef
                          WorkingDirectory = Some (RootPath.stored checkout)
                          Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None } ]
                    |> List.fold ShellProfileProjection.applyEvent ShellProfileProjection.empty
                let terminals, _, _ =
                    makeTerminalsFrom
                        AttachTerminal.unavailable
                        Classifier.approveAll
                        log
                        environment
                        openTranscript
                        readTranscript
                        []
                        replayed
                let! _ = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                Expect.equal
                    (shellStarts (ptySpawned, typed))
                    ([ None ], [ checkout ])
                    "a restarted session opens its next terminal where the last one started"
            }

        testCaseAsync "the agent's idle command terminal is retired, so its next command lands there" <|
            async {
                // Left alone, the change would be invisible in exactly the flow that motivates
                // it: set the profile, run `pwd`, get the old directory, conclude the tool did
                // nothing. It is the manager's own, so nothing is lost but a shell's history.
                let terminals, _, _, _, _ = fixture ()
                let! first = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                let before = first |> expect
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! next = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                Expect.notEqual (next |> expect) before "the next command runs in a shell opened under the new profile"
            }

        // What a repo's file declares (`session.shell-profile`): no event, the same effect.
        testCaseAsync "a declared profile is where the next terminal starts" <|
            async {
                let terminals, _, shells, _, _ = fixture ()
                do! terminals.Declare SandboxRef.defaultRef (Some (RootPath.stored checkout))
                let! _ = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                Expect.equal (shellStarts shells) ([ None ], [ checkout ]) "told to cd to the declared directory"
            }

        testCaseAsync "a declaration that moves where terminals start retires the agent's idle command terminal" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let! first = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                let before = first |> expect
                do! terminals.Declare SandboxRef.defaultRef (Some (RootPath.stored checkout))
                let! next = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                Expect.notEqual (next |> expect) before "the next command runs in a shell opened there"
            }

        testCaseAsync "a declaration behind a set profile leaves the agent's command terminal alone" <|
            async {
                // It moves nothing: the set one is in effect, before and after.
                let terminals, _, _, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! first = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                let before = first |> expect
                do! terminals.Declare SandboxRef.defaultRef (Some (RootPath.stored "repos/octo/other"))
                let! next = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                Expect.equal (next |> expect) before "the same shell"
            }

        testCaseAsync "a terminal the agent NAMED is left alone" <|
            async {
                // It was asked for. Taking somebody's shell away because a default changed is
                // not a default's business.
                let terminals, _, _, _, _ = fixture ()
                let! opened = terminals.OpenAgentTerminal SandboxRef.defaultRef "tests"
                let id = opened |> expect
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                Expect.isTrue (terminals.IsOpen id) "a named terminal keeps its shell"
            }

        testCaseAsync "a terminal a person opened is left alone" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "mine")
                let id = opened |> expect
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                Expect.isTrue (terminals.IsOpen id) "a human's shell is not a default's to end"
            }

        testCaseAsync "a BUSY command terminal is left alone" <|
            async {
                // Killing a running command to change a default is the wrong trade in the one
                // direction that cannot be undone.
                let log = newLog ()
                let environment, _, release = blockingEnvironment ()
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.AgentTerminal SandboxRef.defaultRef "npm test"
                let id = opened |> expect
                let started, awaitStarted = latch ()
                Async.StartImmediate (terminals.RunBlock id (entry "a1" id agentForAda 1.0) "npm test" started)
                do! awaitStarted
                Expect.isTrue (terminals.Busy () |> Set.contains (TerminalId.value id)) "the block is running"
                let! set = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                Expect.isOk set "the profile still changes"
                Expect.isTrue (terminals.IsOpen id) "but the running command is not killed for it"
                release ()
            }

        testCaseAsync "a shell that cannot start there opens anyway, and says why" <|
            async {
                // The directory can go away between being set and being opened in. A terminal
                // that refuses to open because of a DEFAULT is a worse failure than the default
                // being wrong, so it falls back once and records the reason where people read.
                let terminals, _, shells, linesOf, vanish = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                vanish ()
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                Expect.isTrue (terminals.IsOpen id) "the terminal opens"
                let printed =
                    linesOf id
                    |> List.choose (function TranscriptRecordLine r -> Some r.Data | _ -> None)
                    |> String.concat ""
                Expect.isTrue (printed.Contains checkout) "and the transcript names the directory it could not use"
                // The `cd` ended the first shell with the code nothing else uses; a second
                // was started without it, and is the one in front of the terminal.
                Expect.equal (shellStarts shells) ([ None; None ], [ checkout ]) "one shell told to cd there, then one told nothing"
            }

        testCaseAsync "a tree that goes away takes the profiles pointing into it" <|
            async {
                // Plan 25's upstream half (Plan 26): a profile pointing inside a checkout that
                // has been deleted would send every future terminal somewhere that no longer
                // exists.
                let terminals, _, _, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! _ = terminals.ClearProfilesUnder agentForAda (RootPath.stored "repos/octo")
                Expect.equal
                    (terminals.Profiles () |> ShellProfileProjection.workingDirectory SandboxRef.defaultRef)
                    None
                    "the profile goes with the tree"
            }

        testCaseAsync "a profile set with an absolute path goes with the tree too" <|
            async {
                // The cross-seam half, and the one that was broken: `remove_repo` names the
                // tree as a TERMINAL reaches it, because that is the only path it has that
                // anything else in the session can act on. A profile stored in any other
                // vocabulary is a profile that comparison cannot see — it matched nothing,
                // cleared nothing, and left every future terminal opening into a checkout
                // that had been deleted.
                let terminals, _, _, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkoutAt)
                let! cleared = terminals.ClearProfilesUnder agentForAda (RootPath.stored checkout)
                Expect.equal (cleared |> List.map SandboxRef.render) [ "default" ] "the tree the repo verb named finds it"
            }

        testCaseAsync "it answers with the sandboxes it cleared" <|
            async {
                // The caller says so in its own answer, so the model learns its next terminal
                // moved without having to ask.
                let terminals, _, _, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! cleared = terminals.ClearProfilesUnder agentForAda (RootPath.stored checkout)
                Expect.equal (cleared |> List.map SandboxRef.render) [ "default" ] "the one it cleared, named"
            }

        testCaseAsync "a profile in a sibling that shares a prefix is left alone" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! cleared = terminals.ClearProfilesUnder agentForAda (RootPath.stored "repos/octo/hell")
                Expect.isEmpty cleared "a prefix is not a parent"
                Expect.equal
                    (terminals.Profiles () |> ShellProfileProjection.workingDirectory SandboxRef.defaultRef)
                    (Some (RootPath.stored checkout))
                    "and the profile still points where it did"
            }

        testCaseAsync "the next terminal after a cleared profile opens where the sandbox puts it" <|
            async {
                let terminals, _, shells, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let! _ = terminals.ClearProfilesUnder agentForAda (RootPath.stored checkout)
                let! _ = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                Expect.equal (shellStarts shells) ([ None ], []) "nothing is asked for a directory that has gone"
            }

        testCaseAsync "the query reports where each sandbox's terminals start" <|
            async {
                // One registration reaches the agent as a read-only tool and the people as a
                // settings section. Nobody writes a panel; what is pinned is that the rows say
                // what the manager holds.
                let terminals, _, _, _, _ = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                let registration = Yession.Host.ShellProfile.query (fun () -> terminals)
                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fst >> (=) "cwd") |> Option.map snd)
                        (Some (CellText checkout))
                        "the row names the directory"
                | Ok other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "the query answers in the shape it declares" <|
            async {
                let terminals, _, _, _, _ = fixture ()
                let registration = Yession.Host.ShellProfile.query (fun () -> terminals)
                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok value -> Expect.isTrue (QueryValue.fits registration.Def.Shape value) "the registry would accept it"
            }

        testCaseAsync "the profile survives a shell that could not start there" <|
            async {
                // Left alone for a person to fix: a manager that cleared it on one failed spawn
                // would silently undo a decision nobody revisited.
                let terminals, _, _, _, vanish = fixture ()
                let! _ = terminals.SetProfile agentForAda SandboxRef.defaultRef (Some checkout)
                vanish ()
                let! _ = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                Expect.equal
                    (terminals.Profiles () |> ShellProfileProjection.workingDirectory SandboxRef.defaultRef)
                    (Some (RootPath.stored checkout))
                    "a failed spawn is not a decision"
            }
    ]

// The agent's own terminal verbs (Plan 20, stage 3): the same ones a person has, over the
// same terminals. The cap is a refusal rather than a hold, because only the agent knows which
// of its terminals it has finished with.
let private agentVerbTests =
    let fixture () =
        let log = newLog ()
        let environment, _ = scriptedEnvironment (fun _ -> [], 0)
        let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
        let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
        terminals, log
    let openFour (terminals: SessionTerminals.SessionTerminals) =
        async {
            let mutable last = Unchecked.defaultof<Result<TerminalId, string>>
            for n in 1 .. 4 do
                let! opened = terminals.OpenAgentTerminal SandboxRef.defaultRef (sprintf "job-%d" n)
                last <- opened
            return last
        }
    testList "The agent's terminal verbs" [

        testCaseAsync "a terminal it opens is named for the job, and is its own" <|
            async {
                let terminals, log = fixture ()
                let! opened = terminals.OpenAgentTerminal SandboxRef.defaultRef "tests"
                let id = opened |> expect
                Expect.isTrue (terminals.OpenedByAgent id) "the agent may close what it opened"
                let! events = eventsOf log
                let titles = events |> List.choose (function SessionEvent.TerminalOpened o -> Some o.Title | _ -> None)
                Expect.equal titles [ (TerminalTitle.fromProse "tests") ] "and everyone reads the name it gave"
            }

        testCaseAsync "at the limit it is refused, and told the number" <|
            async {
                // Named, so the agent can act on it: "no" with a number is a decision it can
                // make, "no" on its own is a wall it can only retry.
                let terminals, _ = fixture ()
                let! _ = openFour terminals
                let! fifth = terminals.OpenAgentTerminal SandboxRef.defaultRef "one more"
                match fifth with
                | Ok _ -> failwith "a fifth terminal must not open"
                | Error reason ->
                    Expect.isTrue (reason.Contains "4") "the limit is stated"
                    Expect.isTrue (reason.Contains "Close") "and so is what to do about it"
            }

        testCaseAsync "closing one makes room" <|
            async {
                let terminals, _ = fixture ()
                let! fourth = openFour terminals
                let! _ = terminals.Close (fourth |> expect) ActorRef.System "done"
                let! next = terminals.OpenAgentTerminal SandboxRef.defaultRef "one more"
                Expect.isTrue (Result.isOk next) "the limit counts what is OPEN, not what ever was"
            }

        testCaseAsync "a plain command still gets a shell at the limit" <|
            async {
                // The general-purpose terminal is not counted. An agent that has filled its
                // allowance can still run one command, which is the shell it should never have
                // to ask for.
                let terminals, _ = fixture ()
                let! _ = openFour terminals
                let! general = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                Expect.isTrue (Result.isOk general) "the one door is never closed by the cap"
            }

        testCaseAsync "the terminal a plain command opened is the agent's to close" <|
            async {
                // The one `execute_command` opens on first use is opened BY the agent, and for
                // a while was the only terminal of its own it could not close: "that terminal
                // is not yours" over a shell nobody else had touched, with a command stuck
                // reading stdin in it and no other verb that would end it.
                let terminals, _ = fixture ()
                let! general = terminals.AgentTerminal SandboxRef.defaultRef "perl -pi -e 1"
                let id = general |> expect
                Expect.isTrue (terminals.OpenedByAgent id) "it opened it, so it may close it"
                let! closed = terminals.Close id ActorRef.System "stuck"
                Expect.isTrue (Result.isOk closed) "and closing it is how a stuck command ends"
            }

        testCaseAsync "the general-purpose terminal does not count against the cap" <|
            async {
                // Owned, and still not counted: the cap is about named terminals asked for, not
                // the shell a plain command gets without asking.
                let terminals, _ = fixture ()
                let! _ = terminals.AgentTerminal SandboxRef.defaultRef "git status"
                let! fourth = openFour terminals
                Expect.isTrue (Result.isOk fourth) "four named ones still open beside it"
            }

        testCaseAsync "closing a terminal ends the block running in it, on the record" <|
            async {
                // The one verb that ends a stuck command. Killing the pty killed the process,
                // but the `D` mark that closes a block died with the shell, so the block stayed
                // `BlockRunning` for ever — and whoever was waiting on it waited for ever.
                let log = newLog ()
                let environment, _, _ = profileEnvironment (fun () -> Set.empty)
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.AgentTerminal SandboxRef.defaultRef "perl -pi -e 1"
                let id = opened |> expect
                let started, awaitStarted = latch ()
                Async.StartImmediate (terminals.RunBlock id (entry "a1" id agentForAda 1.0) "perl -pi -e 1" started)
                do! awaitStarted
                Expect.isTrue (terminals.Busy () |> Set.contains (TerminalId.value id)) "the block is running, and nothing will end it"
                let! closed = terminals.Close id ActorRef.System "stuck"
                Expect.isOk closed "it closes"
                let! events = eventsOf log
                let results = events |> List.choose (function SessionEvent.TerminalBlockCompleted c -> Some c.Result | _ -> None)
                Expect.equal results [ CommandExecutionFailed "the terminal was closed: stuck" ] "the block ended with it, and the log says why"
                Expect.isFalse (terminals.Busy () |> Set.contains (TerminalId.value id)) "and nothing is busy"
            }

        testCaseAsync "a terminal a person opened is not the agent's" <|
            async {
                let terminals, _ = fixture ()
                let! theirs = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "mine")
                Expect.isFalse
                    (terminals.OpenedByAgent (theirs |> expect))
                    "a human typing in their own shell is not the agent's to end"
            }
    ]

let private feedSliceTests =
    // What a client holds of a terminal's recording, read back one block at a time. The feed
    // is keyed by sequence number and a block owns a RANGE of it, so every case here is about
    // which records fall in a range — including the ranges a real feed is full of, where the
    // numbers a block spans are not all present.
    let record (kind: TranscriptKind) (data: string) : TranscriptRecord =
        { At = 0.0; Kind = kind; Data = data }

    let feedOf (records: (int * TranscriptRecord) list) : TerminalFeed =
        records |> List.fold (fun feed (seq, r) -> TerminalFeed.withRecord seq r feed) TerminalFeed.empty

    let out (n: int) = n, record TranscriptOutput (sprintf "line-%d\n" n)

    testList "A block's slice of the transcript feed" [
        testCase "a range reads back in sequence order, however the records arrived" <| fun () ->
            // The feed folds records in as they come, and they do not come in order: a
            // catch-up fetch and the live leg race, and the map key is what settles it. Order
            // is the whole contract here — this text is concatenated into a block's output.
            let feed = feedOf [ out 3; out 1; out 0; out 2 ]
            Expect.equal
                (TerminalFeed.slice 0 4 feed |> List.map (fun r -> r.Data))
                [ "line-0\n"; "line-1\n"; "line-2\n"; "line-3\n" ]
                "sorted by sequence number, not by arrival"

        testCase "the range takes its start and excludes its end" <| fun () ->
            // A block's range is `[FromSeq, ToSeq)` and the next block's starts where this one
            // ends. An inclusive end would print the first line of the next command under the
            // previous one.
            let feed = feedOf [ out 0; out 1; out 2; out 3 ]
            Expect.equal
                (TerminalFeed.slice 1 3 feed |> List.map (fun r -> r.Data))
                [ "line-1\n"; "line-2\n" ]
                "one and two, not three"

        testCase "sequence numbers the device does not hold are skipped, not treated as the end" <| fun () ->
            // The case that makes a range walk legal rather than merely faster. A reopened
            // session fetches its transcript in chunks while the live leg delivers the tail,
            // so the feed is a range with HOLES in it for as long as catch-up is behind —
            // and a block spanning a hole must still show the records on the far side of it.
            let feed = feedOf [ out 0; out 3 ]
            Expect.equal
                (TerminalFeed.slice 0 4 feed |> List.map (fun r -> r.Data))
                [ "line-0\n"; "line-3\n" ]
                "the gap is a gap, and what follows it is still this block's output"

        testCase "a range running past what has been fetched yields what is there" <| fun () ->
            // A RUNNING block has no end, so the view reads it to `KnownLength` — which comes
            // from availability hints and is routinely ahead of what this device has actually
            // got. Asking for records that do not exist yet is the normal case, not an error.
            let feed = feedOf [ out 0; out 1 ]
            Expect.equal
                (TerminalFeed.slice 0 500 feed |> List.map (fun r -> r.Data))
                [ "line-0\n"; "line-1\n" ]
                "two records held, two records returned"

        testCase "an empty or inverted range reads nothing" <| fun () ->
            let feed = feedOf [ out 0; out 1; out 2 ]
            Expect.equal (TerminalFeed.slice 2 2 feed) [] "a zero-width range holds no records"
            Expect.equal (TerminalFeed.slice 3 1 feed) [] "and neither does one that runs backwards"

        testCase "output text keeps only what the terminal printed" <| fun () ->
            // The other half of the same read: `slice` says WHICH records, this says which of
            // them are output. What was typed is in the recording and is not the block's
            // output — a replay shows the keystrokes, a scrollback shows the answer.
            let feed =
                feedOf
                    [ 0, record TranscriptOutput "hello "
                      1, record TranscriptInput "ls\r"
                      2, record TranscriptStderr "world" ]
            Expect.equal
                (TerminalFeed.outputText 0 3 feed)
                "hello world"
                "stdout and stderr concatenated in order, input dropped"
    ]

let private shownOutputTests =
    // What the PAGE draws of a block's output: its last lines, never all of them, because a
    // running block is redrawn per record and a hundred thousand lines redrawn per record held
    // a browser's main thread for minutes (`seq 100000`). The recording keeps every line;
    // these are about the window, and about it saying what it left out.
    let numbered (count: int) = String.concat "" [ for n in 1 .. count -> sprintf "line-%06d\r\n" n ]

    testList "What a block shows of what it printed" [
        testCase "output longer than the window shows its last lines" <| fun () ->
            let _, shown = TerminalFeed.lastLines 3 (numbered 10)
            Expect.equal shown "line-000008\r\nline-000009\r\nline-000010\r\n" "the three lines that end it"

        testCase "the lines before the window are counted" <| fun () ->
            let elided, _ = TerminalFeed.lastLines 3 (numbered 10)
            Expect.equal elided 7 "ten printed, three shown"

        testCase "output within the window is shown whole, with nothing counted out" <| fun () ->
            Expect.equal (TerminalFeed.lastLines 3 (numbered 3)) (0, numbered 3) "all of it, as it was"

        testCase "a last line still being printed is one of the lines shown" <| fun () ->
            // Live output is cut wherever the pty's read ended, which is mid-line as often as
            // not — and the line being written is the one a reader is watching.
            let elided, shown = TerminalFeed.lastLines 2 "one\ntwo\nthr"
            Expect.equal (elided, shown) (1, "two\nthr") "the partial line counts, and is kept"

        testCase "however much a block printed, the page draws at most the window" <| fun () ->
            // The bound itself, at the size that broke it: what reaches a render is
            // `shownLines` lines whatever was printed, and the rest is a number.
            let feed = TerminalFeed.withRecord 0 { At = 0.0; Kind = TranscriptOutput; Data = numbered 100000 } TerminalFeed.empty
            let elided, shown = TerminalFeed.shownOutput TerminalFeed.shownLines 0 1 feed
            Expect.equal
                (elided, shown.Split('\n').Length - 1)
                (100000 - TerminalFeed.shownLines, TerminalFeed.shownLines)
                "the window's worth of lines drawn, the rest counted"
    ]

/// A spawn whose one process ends as `run`.
let private endingAs (run: SandboxRun) : SandboxSpawn =
    fun _ _ ->
        async {
            return
                Ok
                    { WriteStdin = ignore
                      CloseStdin = ignore
                      Kill = ignore
                      Exited = async { return run } }
        }

/// A clock whose deadlines never come: every read below answers at once, so none is late.
let private neverLate : Clock =
    { Now = fun () -> DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
      After = fun _ -> Async.FromContinuations (fun _ -> ()) }

let private make : SandboxExec = { Executable = "make"; Arguments = []; Env = Map.empty; WorkingDirectory = None; Via = Direct }

/// How one process ended under `MemoryWatch`, in a sandbox whose counters answer
/// `readings` in turn, one per read, and stay at the last one. With how many reads were
/// made, and what the watch said it could not tell.
let private endingUnder (run: SandboxRun) (readings: Result<MemoryEvents, string> list) =
    async {
        let mutable reads = 0
        let read () =
            async {
                let index = min reads (List.length readings - 1)
                reads <- reads + 1
                return readings.[index]
            }
        let unread = ResizeArray<string> ()
        let spawn = MemoryWatch.watched neverLate read unread.Add (endingAs run)
        match! spawn make ignore with
        | Error reason -> return failwith reason
        | Ok handle ->
            let! ended = handle.Exited
            let! _ = handle.Exited
            return ended, reads, List.ofSeq unread
    }

let private counters (oom: int64) (oomKill: int64) : MemoryEvents = { Oom = oom; OomKill = oomKill }

/// A command the kernel killed for memory (proposal 4.6). The counters are the sandbox's
/// cgroup `memory.events`; a kill that its own `oom` does not explain came from above it.
let private memoryKillTests =
    testList "A command killed for memory" [
        testCase "the counters are read from memory.events as the kernel writes it" <| fun () ->
            let text = "low 0\nhigh 0\nmax 12\noom 3\noom_kill 4\noom_group_kill 0\n"
            Expect.equal (MemoryEvents.parse text) (Some (counters 3L 4L)) "oom and oom_kill, nothing else"

        testCase "a file without the counters reads as no reading, not as zero" <| fun () ->
            Expect.isNone (MemoryEvents.parse "cat: can't open '/sys/fs/cgroup/memory.events'") "cannot tell is not nothing happened"

        testCase "a kill with the sandbox's own oom is its own limit" <| fun () ->
            Expect.equal (MemoryEvents.killed (counters 0L 0L) (counters 1L 1L)) (Some SandboxLimit) "case (a)"

        testCase "a kill without the sandbox's own oom came from above it" <| fun () ->
            // XJKR dev's `oom 0, oom_kill 4` on 2026-10-14: killed by a sibling's allocation.
            Expect.equal (MemoryEvents.killed (counters 0L 3L) (counters 0L 4L)) (Some MachineOutOfMemory) "case (b)"

        testCase "no kill in the window is no memory kill" <| fun () ->
            Expect.isNone (MemoryEvents.killed (counters 2L 4L) (counters 3L 4L)) "an oom that killed nothing killed nothing"

        testCase "only a SIGKILL exit becomes a memory kill" <| fun () ->
            let ended = MemoryWatch.ended (Ok (counters 0L 0L)) (Ok (counters 0L 1L)) (SandboxExited 1)
            Expect.equal ended (Ok (SandboxExited 1)) "exit 1 is the command's own answer, whatever died beside it"

        testCase "a SIGKILL with a missing reading says no cause, and which reading went missing" <| fun () ->
            let ended = MemoryWatch.ended (Error "cat ended SandboxExited 126") (Ok (counters 0L 1L)) (SandboxExited 137)
            Expect.equal
                ended
                (Error "exit 137. The counters before it could not be read: cat ended SandboxExited 126")
                "no cause is said without both readings, and why not is"

        testCase "a memory kill crosses the wire" <| fun () ->
            let event =
                SessionEvent.TerminalBlockCompleted
                    { TerminalId = terminalA; BlockId = block "1"; Result = CommandKilledForMemory MachineOutOfMemory; ToSeq = 4 }
            Expect.equal (roundTrip event) (Ok event) "the cause survives"

        // An older reader, and an older log, both meet the plain failure. The cause is one
        // optional key beside it.
        testCase "a memory kill is written as exit 137 with one more key" <| fun () ->
            let encoded =
                Codec.toString Events.sessionEvent (
                    SessionEvent.TerminalBlockCompleted
                        { TerminalId = terminalA; BlockId = block "1"; Result = CommandKilledForMemory SandboxLimit; ToSeq = 4 })
            Expect.stringContains encoded "\"kind\":\"failed\",\"exitCode\":137" (sprintf "a reader that knows no cause reads exit 137: %s" encoded)

        testCase "a failure written before the cause existed reads as the failure it was" <| fun () ->
            let old =
                """{"type":"terminalBlockCompleted","payload":{"terminalId":"term-a","blockId":"blk-1","""
                + """"result":{"kind":"failed","exitCode":137},"toSeq":4}}"""
            match Codec.fromString Events.sessionEvent old with
            | Ok (SessionEvent.TerminalBlockCompleted decoded) -> Expect.equal decoded.Result (CommandFailed 137) "exit 137, no cause"
            | other -> failwithf "an old completion must still read back, got %A" other

        testCaseAsync "a process the sandbox's limit killed ends as killed for memory" <|
            async {
                let! ended, _, _ = endingUnder (SandboxExited 137) [ Ok (counters 0L 0L); Ok (counters 1L 1L) ]
                Expect.equal ended (SandboxKilledForMemory SandboxLimit) "the process says why it died"
            }

        testCaseAsync "a process the machine's OOM killed ends as killed for memory" <|
            async {
                let! ended, _, _ = endingUnder (SandboxExited 137) [ Ok (counters 0L 4L); Ok (counters 0L 5L) ]
                Expect.equal ended (SandboxKilledForMemory MachineOutOfMemory) "the process says the machine ran out"
            }

        testCaseAsync "a process killed with no OOM kill in the sandbox stays exit 137" <|
            async {
                let! ended, _, _ = endingUnder (SandboxExited 137) [ Ok (counters 0L 4L); Ok (counters 0L 4L) ]
                Expect.equal ended (SandboxExited 137) "a kill -9 is not a memory kill"
            }

        testCaseAsync "a process that did not die from SIGKILL reads the counters once" <|
            async {
                let! _, reads, _ = endingUnder (SandboxExited 0) [ Ok (counters 0L 0L); Ok (counters 0L 1L) ]
                Expect.equal reads 1 "only a SIGKILL exit pays for the second read"
            }

        // An ending is a value its holder may ask for more than once. `endingUnder` asks
        // twice, so a second pair of reads would show here.
        testCaseAsync "an ending asked for twice reads the counters only around the one process" <|
            async {
                let! _, reads, _ = endingUnder (SandboxExited 137) [ Ok (counters 0L 0L); Ok (counters 0L 0L) ]
                Expect.equal reads 2 "one reading before and one after"
            }

        // The fault this is here for: the read right after an OOM kill is the one that can
        // fail, and it used to fail as a bare exit 137 with nothing anywhere saying why.
        testCaseAsync "an exit 137 whose second reading failed says why" <|
            async {
                let! ended, _, unread = endingUnder (SandboxExited 137) [ Ok (counters 0L 0L); Error "the exec did not start: busy" ]
                Expect.equal
                    (ended, unread)
                    (SandboxExited 137, [ "exit 137. The counters after it could not be read: the exec did not start: busy" ])
                    "the exit as it was, and the reason heard"
            }

        testCaseAsync "a block whose process the kernel killed for memory completes as killed for memory" <|
            async {
                let log = newLog ()
                let scripted, _ = scriptedEnvironment (fun _ -> [], 137)
                let environment =
                    { scripted with
                        Spawn =
                            fun exec onChunk ->
                                async {
                                    match! scripted.Spawn exec onChunk with
                                    | Ok handle -> return Ok { handle with Exited = async { return SandboxKilledForMemory SandboxLimit } }
                                    | Error reason -> return Error reason
                                } }
                let openTranscript, _, _, _, readTranscript = recordingTranscripts ()
                let terminals, _, _ = makeTerminals log environment openTranscript readTranscript []
                let! opened = terminals.Open (PeerRef ada) (SandboxShell SandboxRef.defaultRef) (TerminalTitle.fromProse "build")
                let id = opened |> expect
                do! terminals.RunBlock id (entry "a1" id byAda 1.0) "dotnet build" ignore
                let! events = eventsOf log
                let result = events |> List.pick (function SessionEvent.TerminalBlockCompleted e -> Some e.Result | _ -> None)
                Expect.equal result (CommandKilledForMemory SandboxLimit) "the block says why it died"
            }
    ]

let tests =
    testList "Terminals (Plan 13)" [
        feedSliceTests
        shownOutputTests
        affordanceTests
        sourceTests
        drainTests
        projectionTests
        terminalNameTests
        blockLabelTests
        blockDescriptionTests
        blockStdinTests
        typingTests
        markTests
        promptAnswerTests
        emulatorTests
        rejectionTests
        leaseTests
        flipTests
        idleLeaseTests
        integrationTests
        retentionTests
        leaseGateTests
        leaseCommandTests
        peerOpenTests
        waitTests
        digestTests
        ansiTests
        onlcrTests
        transcriptTests
        agentTerminalTests
        agentVerbTests
        shellStartTests
        shellProfileTests
        shellExitTests
        interruptTests
        lostEvidenceTests
        comingBackTests
        cannotRunTests
        refusedLineTests
        codecTests
        orderTests
        managerTests
        memoryKillTests
        attributionTests
        schedulerTests
        syncTests
        commandLineCaretTests
        viewportTests
        leaseRequestTests
        transcriptCursorTests
        terminalTitleTests
    ]
