module Yession.Tests.Phase4

// Phase 4 verification, step by step.
//
// - Step 22: Manager state behind an explicit codec — the registry survives a Manager
//   restart via an atomically-written JSON file; unknown fields decode tolerantly
//   (the SQLite-migration posture); corruption fails loudly, never a silent reset.

open System
open Fable.Core
open Fable.NodeExtras
open Fable.Pyxpecto
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Link
open Yession.Domain.Terminals
open Yession.Domain.Tools
open Yession.Domain.Access
open Yession.Domain.Chat
open Yession.Domain.Hooks
open Yession.Manager
open Yession.Oidc
open Yession.App
open Yession.Host
open Yession.Tests.Support
open Yession.Peer
open Yession.Session

/// What a browser makes of a link on a page: the href resolved against the page's own URL —
/// the WHATWG `URL` constructor, which Node ships as the browser does.
let private resolveUrl (pageUrl: string) (href: string) : string = Fable.BrowserExtras.Urls.resolve href pageUrl

let private statePath (name: string) =
    sprintf "tests/Yession.Tests/out/.data/%s-%d.manager.json" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)

let private record (id: string) (name: string) : SessionRecord =
    { SessionId = SessionId.create id |> expect
      DisplayName = name
      CreatedAt = DateTimeOffset (2026, 7, 15, 12, 0, 0, TimeSpan.Zero)
      DataDir = sprintf "sessions/%s" id
      ArchivedAt = None
      Members = Set.empty
      Wakes = [] }

/// The moment an operator archived something, where a test needs one to be a value rather
/// than a fact about now.
let private archivedAt = DateTimeOffset (2026, 8, 1, 9, 30, 0, TimeSpan.Zero)

let private sessionA = SessionId.create "alpha" |> expect
let private sessionB = SessionId.create "beta" |> expect

let private serverRef (name: string) (url: string) (description: string) : McpServerRef =
    { Name = McpServerName.create name |> expect
      Transport = McpHttp url
      Description = (if description = "" then None else Some description) }

let private serialServer = serverRef "serial" "http://127.0.0.1:7333" "USB serial ports on this host"
let private printerServer = serverRef "printer" "http://127.0.0.1:7401" ""

/// A state file as a build before the profile held MCP servers wrote it.
let private legacyMcp =
    """{"version":1,"sessions":[{"sessionId":"alpha","displayName":"Alpha work","createdAt":"2026-07-15T12:00:00.0000000+00:00","dataDir":"sessions/alpha"}],"mcpServers":[{"server":{"name":"printer","transport":{"type":"http","url":"http://127.0.0.1:7401"}},"audience":{"type":"any"}},{"server":{"name":"serial","transport":{"type":"http","url":"http://127.0.0.1:7333"},"description":"rig"},"audience":{"type":"session","sessionId":"alpha"}}]}"""

let private twoSessions : ManagerState =
    { Version = ManagerState.currentVersion
      Sessions = [ record "alpha" "Alpha work"; record "beta" "Beta work" ] }

let private stateTests =
    testList "Manager state & codec (Step 22)" [
        testCase "the state round-trips through the codec" <| fun () ->
            let decoded = ManagerCodec.toString twoSessions |> ManagerCodec.fromString |> expect
            Expect.equal decoded twoSessions "decode∘encode is the identity"

        testCase "unknown fields decode tolerantly (a newer schema's file still loads)" <| fun () ->
            // `token` here is a REMOVED field (the pre-OIDC shared session token): the
            // same tolerance that accepts future fields also lets an old file load.
            let withExtras =
                """{"version":1,"futureField":true,"sessions":[{"sessionId":"alpha","displayName":"Alpha work","token":"alpha-token","createdAt":"2026-07-15T12:00:00.0000000+00:00","dataDir":"sessions/alpha","colour":"teal"}]}"""
            let decoded = ManagerCodec.fromString withExtras |> expect
            Expect.equal
                decoded
                { Version = 1; Sessions = [ record "alpha" "Alpha work" ] }
                "known fields decode; unknown fields are ignored"

        testCase "a session recorded under the older parent directory is still found there" <| fun () ->
            // New sessions go under another parent (`SessionRecord.newDataDir`). One that
            // exists is where its record says, or its history is lost.
            let decoded = ManagerCodec.fromString legacyMcp |> expect
            let launched = ManagerState.launchable sessionA decoded |> expect
            Expect.equal launched.DataDir "sessions/alpha" "its own directory, not where a new one would go"

        testCase "a new session's directory is a short one, named by its id" <| fun () ->
            Expect.equal (SessionRecord.newDataDir sessionA) "data/alpha" "every byte here comes off a socket's path"

        testCase "adding a duplicate session id is rejected" <| fun () ->
            match ManagerState.addSession (record "alpha" "Again") twoSessions with
            | Error reason -> Expect.isTrue (reason.Contains "alpha") "named in the rejection"
            | Ok _ -> failwith "duplicate session ids must be rejected"

        testCase "setDisplayName renames the reported title in place, leaving others untouched" <| fun () ->
            let alpha = SessionId.create "alpha" |> expect
            let renamed = ManagerState.setDisplayName alpha "Launch plan" twoSessions
            Expect.equal
                (ManagerState.tryFind alpha renamed |> Option.map (fun s -> s.DisplayName))
                (Some "Launch plan")
                "alpha's display name is the reported title"
            Expect.equal
                (ManagerState.tryFind (SessionId.create "beta" |> expect) renamed |> Option.map (fun s -> s.DisplayName))
                (Some "Beta work")
                "beta is untouched"

        testCase "setDisplayName on an unknown session is a no-op" <| fun () ->
            let unchanged = ManagerState.setDisplayName (SessionId.create "ghost" |> expect) "Nope" twoSessions
            Expect.equal unchanged twoSessions "an unregistered session leaves the state unchanged"

        // MCP servers moved to the host's profile. A file that still lists them loads, and
        // the operator is told the lines to move (`ManagerStore.load`).
        testCase "a state file's legacy MCP declarations load as no state" <| fun () ->
            let decoded = ManagerCodec.fromString legacyMcp |> expect
            Expect.equal decoded { Version = 1; Sessions = [ record "alpha" "Alpha work" ] } "the sessions, and nothing else"

        testCase "a state file's legacy MCP declarations become the profile lines to paste" <| fun () ->
            Expect.equal
                (ManagerCodec.legacyMcpLines legacyMcp)
                [ "  printer: { url: http://127.0.0.1:7401 }"
                  "  serial: { url: http://127.0.0.1:7333, description: \"rig\" }   # was for session alpha only" ]
                "one line per declaration, a session's said so"

        testCase "a state file's legacy MCP lines paste into a profile that reads" <| fun () ->
            let text =
                "version: 1\nresources:\n  x:\n    endpoint: example.com\nmcp:\n"
                + String.concat "\n" (ManagerCodec.legacyMcpLines legacyMcp)
            let read =
                YamlSource.parse text
                |> Result.bind (fun parsed -> Yession.Session.OperatorProfile.parse parsed.Json)
                |> expect
            Expect.equal
                (read.Mcp |> List.map (fun s -> McpServerName.value s.Name, s.Transport, s.Description))
                [ "printer", McpHttp "http://127.0.0.1:7401", None
                  "serial", McpHttp "http://127.0.0.1:7333", Some "rig" ]
                "what the operator pastes is what they declared"

        testCase "a state file with no legacy MCP declarations owes no lines" <| fun () ->
            Expect.isEmpty (ManagerCodec.legacyMcpLines (ManagerCodec.toString twoSessions)) "nothing to move"

        testCase "a missing state file is the empty state; the registry survives a restart" <| fun () ->
            let path = statePath "restart"
            Expect.equal (ManagerStore.load path) ManagerState.empty "first life starts empty"
            ManagerStore.save path twoSessions
            // Second life: a fresh load sees exactly what was saved.
            Expect.equal (ManagerStore.load path) twoSessions "the registry survives the restart"
            Expect.isFalse (TestFiles.exists (path + ".tmp")) "the atomic-write temp file never lingers"
            // Saves replace the whole state — no accumulation, no merge surprises.
            let shrunk = { twoSessions with Sessions = [ record "alpha" "Alpha work" ] }
            ManagerStore.save path shrunk
            Expect.equal (ManagerStore.load path) shrunk "a save fully replaces the persisted state"

        testCase "a corrupt state file fails loudly, never a silent reset" <| fun () ->
            let path = statePath "corrupt"
            TestFiles.write path """{"version": 1, "sessions": [{"broken": tru"""
            let mutable failedLoudly = false
            try
                ManagerStore.load path |> ignore
            with _ -> failedLoudly <- true
            Expect.isTrue failedLoudly "corruption must not load as empty state"
    ]

// -----------------------------------------------------------------------------
// Archiving. A durable, reversible operator decision that retires a session from the
// working list AND from the set of things that can run. Manager-only: nothing here
// crosses the control channel, and nothing is deleted.
// -----------------------------------------------------------------------------

let private archiveTests =
    testList "Archiving a session" [
        testCase "archiving records when it happened" <| fun () ->
            let archived = ManagerState.archive sessionA archivedAt twoSessions |> expect
            Expect.equal
                (ManagerState.tryFind sessionA archived |> Option.bind (fun r -> r.ArchivedAt))
                (Some archivedAt)
                "the record carries the moment it was archived"

        testCase "archiving leaves every other session alone" <| fun () ->
            let archived = ManagerState.archive sessionA archivedAt twoSessions |> expect
            Expect.equal
                (ManagerState.tryFind sessionB archived)
                (ManagerState.tryFind sessionB twoSessions)
                "beta is untouched"

        // "When was this archived" has one answer, so a second click is not a new one.
        testCase "archiving twice keeps the first moment" <| fun () ->
            let again =
                twoSessions
                |> ManagerState.archive sessionA archivedAt
                |> expect
                |> ManagerState.archive sessionA (archivedAt.AddHours 5.0)
                |> expect
            Expect.equal
                (ManagerState.tryFind sessionA again |> Option.bind (fun r -> r.ArchivedAt))
                (Some archivedAt)
                "the first archival stands"

        testCase "archiving a session that is not registered is refused" <| fun () ->
            let ghost = SessionId.create "ghost" |> expect
            match ManagerState.archive ghost archivedAt twoSessions with
            | Ok _ -> failwith "nothing was archived, so this must not report success"
            | Error e -> Expect.stringContains e "ghost" "the refusal names the session"

        testCase "unarchiving clears it" <| fun () ->
            let back =
                twoSessions
                |> ManagerState.archive sessionA archivedAt
                |> expect
                |> ManagerState.unarchive sessionA
                |> expect
            Expect.equal back twoSessions "the registry is exactly as it was"

        testCase "unarchiving a session that was never archived is not an error" <| fun () ->
            let back = ManagerState.unarchive sessionA twoSessions |> expect
            Expect.equal back twoSessions "it is already in the asked-for state"

        // THE invariant the whole feature rests on. The lookup and this refusal are one
        // verb, so no caller can hold a record without having been told.
        testCase "an archived session cannot be launched" <| fun () ->
            let archived = ManagerState.archive sessionA archivedAt twoSessions |> expect
            match ManagerState.launchable sessionA archived with
            | Ok _ -> failwith "an archived session was handed out as launchable"
            | Error e -> Expect.stringContains e "archived" "the refusal says why, in words a human can act on"

        testCase "an active session is launchable" <| fun () ->
            let record = ManagerState.launchable sessionA twoSessions |> expect
            Expect.equal record.SessionId sessionA "the record a launch may use"

        testCase "an unregistered session is not launchable" <| fun () ->
            let ghost = SessionId.create "ghost" |> expect
            match ManagerState.launchable ghost twoSessions with
            | Ok _ -> failwith "a session that does not exist was handed out as launchable"
            | Error e -> Expect.stringContains e "ghost" "the refusal names the session"

        testCase "an archived session round-trips through the codec" <| fun () ->
            let archived = ManagerState.archive sessionA archivedAt twoSessions |> expect
            let decoded = ManagerCodec.toString archived |> ManagerCodec.fromString |> expect
            Expect.equal decoded archived "decode∘encode is the identity, archival and all"

        // The same reading `mcpServers` gets, and for the same reason: the absence of the
        // field is a true statement about that file, not a migration.
        testCase "a state file written before archiving loads with every session active" <| fun () ->
            let old =
                """{"version":1,"sessions":[{"sessionId":"alpha","displayName":"Alpha work","createdAt":"2026-07-15T12:00:00.0000000+00:00","dataDir":"sessions/alpha"}]}"""
            let decoded = ManagerCodec.fromString old |> expect
            Expect.equal
                (decoded.Sessions |> List.map (fun r -> r.ArchivedAt))
                [ None ]
                "a session nobody could have archived is active"

        testCase "a session's members round-trip through the codec" <| fun () ->
            let alice = UserId.create "alice" |> expect
            let joined = ManagerState.addMember sessionA alice twoSessions |> Option.get
            let decoded = ManagerCodec.toString joined |> ManagerCodec.fromString |> expect
            Expect.equal decoded joined "decode∘encode is the identity, members and all"

        // Within version 1, like `archivedAt`: nobody had been recorded signing in.
        testCase "a state file written before membership loads every session with no members" <| fun () ->
            let old =
                """{"version":1,"sessions":[{"sessionId":"alpha","displayName":"Alpha work","createdAt":"2026-07-15T12:00:00.0000000+00:00","dataDir":"sessions/alpha"}]}"""
            let decoded = ManagerCodec.fromString old |> expect
            Expect.equal (decoded.Sessions |> List.map (fun r -> r.Members)) [ Set.empty ] "no members"

        testCase "adding a user who is already a member changes nothing" <| fun () ->
            let alice = UserId.create "alice" |> expect
            let joined = ManagerState.addMember sessionA alice twoSessions |> Option.get
            Expect.isNone (ManagerState.addMember sessionA alice joined) "no write for a repeat sign-in"

        // Without this, a downgrade decodes a newer file, drops every field it does not
        // recognise, and saves the loss back over the original.
        testCase "a state file from a newer schema version is refused, not read as this one" <| fun () ->
            let future =
                """{"version":99,"sessions":[],"mcpServers":[]}"""
            match ManagerCodec.fromString future with
            | Ok _ -> failwith "a schema this build has never seen was decoded anyway"
            | Error e -> Expect.stringContains e "99" "the refusal names the version it could not read"
    ]

// -----------------------------------------------------------------------------
// Reading the registry: which archive states to show, and which way to order. Pure
// rules over the durable registry, so they live with it and run in the cheap tier.
// -----------------------------------------------------------------------------

let private mixed : SessionRecord list =
    [ { record "alpha" "Alpha work" with CreatedAt = DateTimeOffset (2026, 7, 1, 12, 0, 0, TimeSpan.Zero) }
      { record "beta" "Beta work" with
          CreatedAt = DateTimeOffset (2026, 7, 2, 12, 0, 0, TimeSpan.Zero)
          ArchivedAt = Some archivedAt }
      { record "gamma" "Gamma work" with CreatedAt = DateTimeOffset (2026, 7, 3, 12, 0, 0, TimeSpan.Zero) } ]

let private named (query: SessionQuery) =
    SessionQuery.apply query id mixed |> List.map (fun r -> SessionId.value r.SessionId)

let private queryTests =
    testList "Reading the session registry" [
        testCase "by default only active sessions are shown" <| fun () ->
            Expect.equal (named SessionQuery.defaults) [ "gamma"; "alpha" ] "beta is archived"

        testCase "the archived filter shows the archived ones" <| fun () ->
            Expect.equal (named { SessionQuery.defaults with Show = ArchivedOnly }) [ "beta" ] "only beta"

        testCase "both states shown is the whole registry" <| fun () ->
            Expect.equal
                (named { SessionQuery.defaults with Show = Both })
                [ "gamma"; "beta"; "alpha" ]
                "everything, newest first"

        // A list is never asked to show nothing: `Shown` has no case for it. (This replaced a
        // case asserting that two cleared filters showed an empty list — the set that made
        // that representable was the bug, and the surface rendered it as an empty state whose
        // only content was an instruction to pick a filter.)
        testCase "the last lit state cannot be put out" <| fun () ->
            Expect.equal (Shown.toggling Active ActiveOnly) None "active alone stays"
            Expect.equal (Shown.toggling Archived ArchivedOnly) None "archived alone stays"

        testCase "newest first orders by when the session was created" <| fun () ->
            Expect.equal
                (named { Show = Both; Order = NewestFirst })
                [ "gamma"; "beta"; "alpha" ]
                "the most recently created leads"

        testCase "oldest first is the other way round" <| fun () ->
            Expect.equal
                (named { Show = Both; Order = OldestFirst })
                [ "alpha"; "beta"; "gamma" ]
                "the earliest leads"

        // A query string is what somebody bookmarked. Refusing one shows them no list at all,
        // so every axis falls back rather than failing.
        testCase "an absent query is the default one" <| fun () ->
            Expect.equal (SessionQuery.ofQueryString "") SessionQuery.defaults "nothing asked for is the default view"

        testCase "an unrecognised sort falls back to the default order" <| fun () ->
            Expect.equal (SessionQuery.ofQueryString "?sort=banana").Order NewestFirst "not a refusal"

        testCase "a query reads back the states it names" <| fun () ->
            Expect.equal
                (SessionQuery.ofQueryString "/?show=active&show=archived&sort=created-asc")
                { Show = Both; Order = OldestFirst }
                "both chips lit, oldest first"

        // The retired spelling of "nothing shown". A bookmark of it lands on the default
        // view, like any `show` that names no state — not on an empty list.
        testCase "a query that names no state shows the default one" <| fun () ->
            Expect.equal (SessionQuery.ofQueryString "?show=none").Show ActiveOnly "the old empty-set token"
            Expect.equal (SessionQuery.ofQueryString "?show=banana").Show ActiveOnly "and a word nobody knows"

        testCase "a query round-trips through its own query string" <| fun () ->
            for query in
                [ SessionQuery.defaults
                  { Show = Both; Order = OldestFirst }
                  { Show = ArchivedOnly; Order = NewestFirst } ] do
                Expect.equal
                    (SessionQuery.ofQueryString (SessionQuery.toQueryString query))
                    query
                    "what the surface links to is what it reads back"

        testCase "toggling a state flips that one and leaves the other alone" <| fun () ->
            Expect.equal
                (SessionQuery.toggling Archived SessionQuery.defaults)
                (Some { SessionQuery.defaults with Show = Both })
                "archived joins active rather than replacing it"
            Expect.equal
                (SessionQuery.toggling Active { SessionQuery.defaults with Show = Both })
                (Some { SessionQuery.defaults with Show = ArchivedOnly })
                "and active leaves archived standing"

        testCase "reversing an order changes nothing else" <| fun () ->
            let query = { Show = ArchivedOnly; Order = NewestFirst }
            Expect.equal (SessionQuery.reversed query) { query with Order = OldestFirst } "only the direction moves"
    ]

// -----------------------------------------------------------------------------
// Step 23 — the Session as an OS process. Verify tier: these spawn REAL
// child processes over the Fable output (`app/SessionMain.js` — built
// by `verify` before the suite runs) and connect real WebRTC clients.
// -----------------------------------------------------------------------------

let private nodePath : string = Node.Api.``process``.execPath

let private sigkill (pid: int) : unit = Fable.NodeExtras.Processes.kill pid "SIGKILL"

let private processTests =
    testList "Session as an OS process (Step 23)" [
        // The session removes the socket of its door when it stops. A stop ends the process
        // with a signal, and a process that a signal ends runs no `exit` listener, so only a
        // real session process can show this.
        testCaseAsync "a session that the Manager stops removes the socket of its door" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/door-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let doors = TestFiles.tempDir "yd-"
                let socket = doors + "/door-stop.sock"
                let record = pm.CreateSession "door-stop" "Door" |> expect
                let! launched =
                    Support.withEnv [ "YESSION_SESSION_DOORS", Some doors ] (fun () -> pm.Launch record.SessionId)
                launched |> expect |> ignore
                let whileItRan = TestFiles.exists socket
                let! stopped = pm.Stop record.SessionId
                stopped |> expect
                do! pm.StopAll ()
                Expect.equal (whileItRan, TestFiles.exists socket) (true, false) "a socket while it ran, and none after the stop"
            }
        testCaseAsync "spawn contract: launch, serve, message, stop, resume with history, crash observation, manager restart" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/pm-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let options =
                    { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                        Strategy = Some Strategy.localhost }
                let! pm = ProcessManager.create options

                // Create: durable registration, not running.
                let record = pm.CreateSession "proc-1" "Process One" |> expect
                Expect.equal (pm.Sessions () |> List.map (fun v -> v.Status)) [ ProcessManager.NotRunning ] "registered, not running"
                match pm.CreateSession "proc-1" "Again" with
                | Error _ -> ()
                | Ok _ -> failwith "duplicate session ids must be rejected"

                // Launch: the child prints its readiness line; the port is real.
                let! launched = pm.Launch record.SessionId
                let port = launched |> expect
                let pid =
                    match (pm.TryFind record.SessionId).Value.Status with
                    | ProcessManager.Running (p, pid, _) ->
                        Expect.equal p port "the view reports the readiness port"
                        pid
                    | other -> failwithf "expected Running, got %A" other
                match! pm.Launch record.SessionId with
                | Error reason -> Expect.isTrue (reason.Contains "already running") "double launch rejected"
                | Ok _ -> failwith "a session launches at most once concurrently"

                // The child serves the real bootstrap (session id embedded) and a real
                // WebRTC client can message it.
                let! html = Interop.getText (sprintf "http://127.0.0.1:%d/" port) |> Interop.awaitPromise
                Expect.isTrue (html.Contains (Dom.sessionMetaName + "\" " + Dom.attr "content" "proc-1")) "the child serves ITS session's page"
                let signalUrl = sprintf "http://127.0.0.1:%d/signal" port
                // Access rides the OIDC bounce: login against the child, which round-trips
                // through this Manager's authorize endpoint and back.
                let! opened = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" port)
                let! a = connectClient signalUrl opened.PeerToken "ada" "Ada"
                do! compose a a.Hello.PeerId "hello from another process"
                a.Connection.SendDraft a.Hello.PeerId
                do! a.Runner.WaitFor (fun m ->
                        m.Conversation.Items |> List.exists (fun i -> (ConversationItem.said i) = "hello from another process"))
                do! a.Channel.Close ()

                // Stop is graceful and reflected; resume is just launch — over the same
                // data directory, so history replays into the fresh process.
                do! pm.Stop record.SessionId |> Async.Ignore
                Expect.equal (pm.TryFind record.SessionId).Value.Status ProcessManager.NotRunning "stopped"
                let! resumed = pm.Launch record.SessionId
                let resumedPort = resumed |> expect
                let! reopened = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" resumedPort)
                let! b = connectClient (sprintf "http://127.0.0.1:%d/signal" resumedPort) reopened.PeerToken "grace" "Grace"
                do! b.Runner.WaitFor (fun m ->
                        not (fetching m)
                        && (m.Conversation.Items |> List.exists (fun i -> (ConversationItem.said i) = "hello from another process")))
                do! b.Channel.Close ()

                // A crash (killed outside the Manager) is observed, isolates to the
                // child, and the session relaunches cleanly.
                let crashPid =
                    match (pm.TryFind record.SessionId).Value.Status with
                    | ProcessManager.Running (_, pid, _) -> pid
                    | other -> failwithf "expected Running before the crash, got %A" other
                Expect.notEqual crashPid pid "resume spawned a fresh process"
                let exited = pm.WaitForExit record.SessionId
                sigkill crashPid
                do! exited
                match (pm.TryFind record.SessionId).Value.Status with
                | ProcessManager.Exited _ -> ()
                | other -> failwithf "expected Exited after the crash, got %A" other
                let! relaunched = pm.Launch record.SessionId
                relaunched |> expect |> ignore
                do! pm.StopAll ()

                // A restarted Manager keeps the registry (state file), reconciles
                // runtime state to stopped, and an unknown session cannot launch.
                let! pm2 = ProcessManager.create options
                Expect.equal
                    (pm2.Sessions () |> List.map (fun v -> v.Record.SessionId, v.Status))
                    [ record.SessionId, ProcessManager.NotRunning ]
                    "the registry survives a Manager restart; everything reconciles to stopped"
                match! pm2.Launch (SessionId.create "never-created" |> expect) with
                | Error reason -> Expect.isTrue (reason.Contains "unknown") "unknown sessions cannot launch"
                | Ok _ -> failwith "an unregistered session must not launch"
                do! pm2.StopAll ()
            }
    ]

// -----------------------------------------------------------------------------
// Step 24 — authority over the control RPC. The Step 11 rejection guarantees,
// re-verified ACROSS the process boundary: the capability calls travel over HTTP
// with a per-launch secret, and the Manager's registry still decides everything.
// -----------------------------------------------------------------------------

/// Start a bare control server over the given secret→session table, plus the real
/// notification and MCP hubs wired to their SSE routes, and the real hook relay over
/// whatever endpoints the test declares. Returns the hubs and the relay so a test can push
/// down the same wires the Manager uses.
let private startControlServerOver
    (endpoints: WebhookRelay.HookEndpoint list)
    (secrets: (string * SessionId) list)
    : Async<HttpServer * string * NotificationHub.NotificationHub<SessionNotification> * WebhookRelay.Relay> =
    async {
        let table =
            secrets
            |> List.map (fun (secret, sessionId) ->
                let caller : Control.ControlCaller = { SessionId = sessionId; Users = Set.empty; Local = false; Members = Set.empty; Offline = Set.empty }
                secret, caller)
            |> Map.ofList
        let hub = NotificationHub.create ()
        // This bare control server has no OIDC provider; the DCR route is not under test.
        let registerClient _ (sessionId: SessionId) _ : Yession.Oidc.RegisterClientResponse =
            { ClientId = SessionId.value sessionId; ClientSecret = "unused"; Issuer = "http://unused" }
        // Ids are sequential rather than random so a test can name the subscription it
        // just made; nothing in the relay depends on them being unguessable.
        let mutable minted = 0
        let relay =
            WebhookRelay.create endpoints hub.NotifySecret ignore (fun () ->
                minted <- minted + 1
                sprintf "sub-%d" minted)
        let subscribe secret (request: ControlWire.SubscribeHookRequest) = Ok (relay.Subscribe secret request.Filter)
        let handler (req: IncomingMessage) (res: ServerResponse) =
            if not (
                WebhookRelay.tryHandle relay req res
                || Control.tryHandle (fun secret -> Map.tryFind secret table) (fun _ _ -> async { return Ok () }) (fun _ _ -> async { return Ok () }) (fun _ _ -> async { return Ok () }) (fun _ _ -> async { return Ok () }) hub.Register registerClient (fun _ _ -> async { return Error "unused" }) None None None (fun _ _ -> Subscription.none) subscribe relay.Unsubscribe ignore req res) then
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "not found"
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return listening, sprintf "http://127.0.0.1:%d" (serverPort listening), hub, relay
    }

/// The common case: no hook endpoints declared.
let private startControlServer (secrets: (string * SessionId) list) =
    async {
        let! server, url, hub, _ = startControlServerOver [] secrets
        return server, url, hub
    }

let private controlRpcTests =
    testList "Session-owned environment across real processes (Step 24, reworked)" [
        testCaseAsync "a child Session runs its own WorkSandbox end to end (diagnostic agent across real processes)" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/rpc-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let record = pm.CreateSession "rpc-child" "RPC child" |> expect

                // The child inherits our environment: run its built-in diagnostic agent.
                let! launched =
                    Support.withEnv [ "YESSION_SESSION_AGENT", Some "diagnostic" ] (fun () -> pm.Launch record.SessionId)
                let port = launched |> expect

                let! opened = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" port)
                let! a = connectClient (sprintf "http://127.0.0.1:%d/signal" port) opened.PeerToken "ada" "Ada"
                do! compose a a.Hello.PeerId "run the diagnostic"
                a.Connection.SendDraft a.Hello.PeerId

                // Everything below happened ACROSS process boundaries: the child created
                // its own sandbox (no Manager grant exists any more), ran the command in
                // it, and streamed the events back to a client.
                //
                // The running environment's ref is `srt`, which is the DEFAULT asserted
                // rather than the configuration: nothing here sets YESSION_SESSION_WORK_BACKEND,
                // so this is what a session gets when nobody chose — and a revert to an
                // unconfined default would fail here instead of passing quietly.
                do! a.Runner.WaitFor (fun m ->
                        (m.Conversation.Items
                         |> List.exists (fun i -> i.Author = ActorRef.Agent && i.Status = Complete && (ConversationItem.said i).Contains "diagnostic-ok"))
                        && (match m.Environment with EnvironmentRunning ref -> ref = "srt" | _ -> false)
                        // The diagnostic agent's command is a terminal BLOCK now (Plan 13,
                        // stage 3b): the read-only command log retired with the merged tool.
                        && (m.Terminals.Terminals
                            |> List.exists (fun t ->
                                t.Blocks
                                |> List.exists (fun b ->
                                    b.Command.Contains "diagnostic-ok"
                                    && b.Status = BlockFinished (CommandSucceeded 0)))))

                do! a.Channel.Close ()
                do! pm.StopAll ()
            }
    ]

// A session's containers and its docker network are the session's own. Before the stop
// took them down, each stopped session left its network on the daemon, and the daemon ran
// out of subnets after about 30 sessions. Only a real session process can show this: the
// in-process Manager of the other suites stops a Host directly, and that path always took
// the sandboxes down.
let private stopLeavesNothingTests =
    testList "A stopped session's docker objects" [
        testCaseAsync "a session that the Manager stops leaves no container and no network on the daemon" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/stop-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                // The session's `default` sandbox takes the bare session id as its
                // container name and label (`SandboxRef.objectName`).
                let id = DockerFixture.name ()
                let network = DockerFixture.sessionNetwork id
                let record = pm.CreateSession id "Stop leaves nothing" |> expect
                let! launched =
                    Support.withEnv
                        [ "YESSION_SESSION_AGENT", Some "diagnostic"
                          "YESSION_SESSION_WORK_BACKEND", Some "docker" ]
                        (fun () -> pm.Launch record.SessionId)
                let port = launched |> expect

                let! opened = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" port)
                let! a = connectClient (sprintf "http://127.0.0.1:%d/signal" port) opened.PeerToken "ada" "Ada"
                do! compose a a.Hello.PeerId "run the diagnostic"
                a.Connection.SendDraft a.Hello.PeerId
                // The diagnostic agent's command starts the sandbox. What the command
                // answers does not matter here.
                do! a.Runner.WaitFor (fun m -> match m.Environment with EnvironmentRunning _ -> true | _ -> false)
                let label = sprintf "yession-session=%s" id
                let! before = Sandboxes.DockerSandbox.countByLabel label

                do! a.Channel.Close ()
                let! stopped = pm.Stop record.SessionId
                stopped |> expect
                do! pm.StopAll ()

                let! after = Sandboxes.DockerSandbox.countByLabel label
                let! networkLeft = Sandboxes.DockerSandbox.networkExists network
                Expect.equal (before, after, networkLeft) (1, 0, false) "one container while it ran, and nothing after the stop"
            }
    ]
    |> DockerFixture.owned

// -----------------------------------------------------------------------------
// Step 25 — the management UI (server-side rendered Lit, swapped by a tiny inline
// script — no htmx). Fragment rendering is pure (cheap tier); the flow over real HTTP +
// real child processes is verify tier.
// -----------------------------------------------------------------------------

let private outputOf facet word underWay : Yession.Domain.Standings.Output =
    { Yession.Domain.Standings.Output.Facet = facet
      Yession.Domain.Standings.Output.Word = word
      Yession.Domain.Standings.Output.UnderWay = underWay }

let private stalled = outputOf "prs" "3 PRs · 1 stalled" false
let private opened = outputOf "prs2" "#12 open" false
let private queued = outputOf "prs" "#7 queued" true
let private working : Yession.Domain.Standings.Standing = { Facet = "agent"; Word = "working"; Attention = Yession.Domain.Standings.Working }

let private uiRecord : SessionRecord =
    { SessionId = SessionId.create "ui-render" |> expect
      DisplayName = "UI <Render>"
      CreatedAt = DateTimeOffset (2026, 7, 15, 12, 0, 0, TimeSpan.Zero)
      DataDir = "sessions/ui-render"
      ArchivedAt = None
      Members = Set.empty
      Wakes = [] }

/// One active session and one archived, for the filter cases: a table with one of each is
/// what lets a chip's count and a chip's link be told apart from a chip that has nothing.
let private oneOfEach =
    [ { ProcessManager.Record = uiRecord; ProcessManager.Status = ProcessManager.NotRunning; ProcessManager.Activity = None; ProcessManager.Outputs = []; ProcessManager.Tasks = None; ProcessManager.Announcements = [] }
      { ProcessManager.Record = { uiRecord with ArchivedAt = Some archivedAt }
        ProcessManager.Status = ProcessManager.NotRunning
        ProcessManager.Activity = None; ProcessManager.Outputs = []; ProcessManager.Tasks = None; ProcessManager.Announcements = [] } ]

/// A display name is the session's to choose and its peers' to edit, so it is hostile input to
/// the Manager page. Every verb names the session in its accessible name, after text in the
/// value (`aria-label="Stop {name}"`), which is the hole the renderer once read as text: a `"`
/// closed the attribute and the rest of the name was markup. One case per verb that names it.
/// (Withdraw names an MCP server, whose name cannot hold a quote: `McpServerName.create`.)
/// Whether markup paints anything in red at rest. The verbs' `hover:text-err` is a press
/// affordance, not a state, so only the bare class counts.
let private inRed (markup: string) =
    System.Text.RegularExpressions.Regex.IsMatch (markup, sprintf "(?<![\\w:-])%s(?![\\w-])" Style.toneBad)

let private hostileName = "x\" onanimationstart=\"a<b>&c"

let private hostileNameEscaped = "x&quot; onanimationstart=&quot;a&lt;b&gt;&amp;c"

let private hostileRow (archived: bool) (status: ProcessManager.SessionStatus) =
    ManagerUi.sessionRow
        { Record =
            { uiRecord with
                DisplayName = hostileName
                ArchivedAt = (if archived then Some archivedAt else None)
                Members = Set.empty }
          Status = status
          Activity = None; Outputs = []; Tasks = None; Announcements = [] }

let private displayNameValueTests =
    testList "A display name in an attribute value" [
        for verb, archived, status in
            [ "Unarchive", true, ProcessManager.NotRunning
              "Stop", false, ProcessManager.Running (8199, 42, None)
              "Start", false, ProcessManager.NotRunning
              "Archive", false, ProcessManager.NotRunning ] ->
            testCase (sprintf "the %s control's name is the display name, escaped as a value" verb) <| fun () ->
                Expect.stringContains
                    (hostileRow archived status)
                    (sprintf "aria-label=\"%s %s\"" verb hostileNameEscaped)
                    "the name stays inside the value it was put in"
    ]

let private uiRenderTests =
    testList "Management UI rendering (Step 25)" [
        // Opening is launching: the name is the way in from every state a session can be
        // opened from, and it points at the STABLE route rather than a port, so the link
        // does not change when the session is relaunched under it.
        testCase "a session's name links to its stable open route whether it is stopped, running or exited" <| fun () ->
            let openRoute = ManagerRoute.path (ManagerRoute.OpenSession uiRecord.SessionId)
            let stopped = ManagerUi.sessionRow { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isTrue (stopped.Contains Dom.Manager.openLink) "a stopped session is opened by its name"
            Expect.isTrue (stopped.Contains (sprintf "href=\"%s\"" openRoute)) "at the route that launches it on the way in"
            Expect.isTrue (stopped.Contains "UI &lt;Render&gt;") "display names are escaped"
            let running = ManagerUi.sessionRow { Record = uiRecord; Status = ProcessManager.Running (8199, 42, Some "1.2.3-beta.4"); Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isTrue (running.Contains (sprintf "href=\"%s\"" openRoute)) "a running one at the same route"
            Expect.isFalse (running.Contains "127.0.0.1:8199") "and never at the port it happens to answer on"
            Expect.isTrue (running.Contains (Dom.attr Dom.Manager.session "ui-render")) "the row is a poll unit keyed by session id"
            let crashed = ManagerUi.sessionRow { Record = uiRecord; Status = ProcessManager.Exited (Some 1); Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isTrue (crashed.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusExited)) "a crash is visible"
            Expect.isTrue (crashed.Contains (sprintf "href=\"%s\"" openRoute)) "and a crashed session is relaunched by its name"

        // A session is named from inside itself, so until it is, its name IS its id — and a
        // row that printed the id again in the id column beside it said one thing twice. What
        // is counted is the row's TEXT (every tag cut out), so the id in the row's hooks and
        // the address it posts to, which nobody reads, do not count.
        testCase "an unnamed session's row states its id once" <| fun () ->
            let id = SessionId.value uiRecord.SessionId
            let unnamed =
                ManagerUi.sessionRow
                    { Record = { uiRecord with DisplayName = id }; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            let text = System.Text.RegularExpressions.Regex.Replace (unnamed, "<[^>]*>", " ")
            let stated = System.Text.RegularExpressions.Regex.Matches (text, System.Text.RegularExpressions.Regex.Escape id)
            Expect.equal stated.Count 1 "the id is on the row once, not once per column"

        // The discriminating half: once the session has a name, the name and the id are two
        // facts, and the row carries both — so the case above cannot pass by dropping the id.
        testCase "a named session's row states its name and its id" <| fun () ->
            let named = ManagerUi.sessionRow { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            let text = System.Text.RegularExpressions.Regex.Replace (named, "<[^>]*>", " ")
            Expect.isTrue (text.Contains "UI &lt;Render&gt;") "the name"
            Expect.isTrue (text.Contains (SessionId.value uiRecord.SessionId)) "and the id beside it"

        // The unfolded row carries the one lifecycle verb a state admits, in one place: Stop
        // while there is a child, Start where there is none and one can be started — which is
        // launching WITHOUT opening, so it posts to Launch and not to the open route the name
        // links to. A launch in flight admits neither.
        testCase "a running row offers Stop; a stopped or exited row offers Start; a starting row neither" <| fun () ->
            let row status = ManagerUi.sessionRow { Record = uiRecord; Status = status; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            let launch = ManagerRoute.path (ManagerRoute.Session (uiRecord.SessionId, SessionVerb.Launch))
            let running = row (ProcessManager.Running (8199, 42, None))
            Expect.isTrue (running.Contains (Dom.attr Dom.Manager.stop "ui-render")) "running rows can stop"
            Expect.isFalse (running.Contains Dom.Manager.start) "and have nothing to start"
            for name, status in [ "stopped", ProcessManager.NotRunning; "exited", ProcessManager.Exited (Some 1); "failed", ProcessManager.LaunchFailed "no sandbox" ] do
                let shown = row status
                Expect.isTrue (shown.Contains (Dom.attr Dom.Manager.start "ui-render")) (sprintf "a %s row can start" name)
                Expect.isTrue (shown.Contains (sprintf "data-post=\"%s\"" launch)) (sprintf "a %s row's Start posts to Launch" name)
                Expect.isFalse (shown.Contains Dom.Manager.stop) (sprintf "a %s row has nothing to stop" name)
            let starting = row ProcessManager.Launching
            Expect.isFalse (starting.Contains Dom.Manager.stop || starting.Contains Dom.Manager.start) "a launch in flight is let finish"

        // The row leads with ONE mark, ranked by what the row asks of a reader, and the mark
        // is the first line the row unfolds to — so a phone, which shows the mark and the
        // name and nothing else, still ranks every row, and what the mark ranks first is what
        // the reader finds first when it opens.
        testCase "a row's mark ranks it, and names what it ranked first" <| fun () ->
            // The attention mark is the row's own, and leads the row's markup (`Col.mark`),
            // ahead of the unfolded detail's own marks for every standing after the first — so
            // its rank is the FIRST `data-attention` the row's markup carries.
            let markOf (row: string) =
                let at = row.IndexOf "data-attention=\""
                let start = at + "data-attention=\"".Length
                let shut = row.IndexOf ("\"", start)
                row.Substring (start, shut - start)
            // The chevron is the press, named for a screen reader to meet on a folded row.
            let chevronOf (row: string) =
                let at = row.IndexOf Dom.Manager.rowMark
                let shut = row.IndexOf ("</button>", at)
                row.Substring (at, shut - at)
            let row status activity outputs =
                ManagerUi.sessionRow { Record = uiRecord; Status = status; Activity = activity; Outputs = outputs; Tasks = None; Announcements = [] }
            let ranked =
                [ "stopped", row ProcessManager.NotRunning None [], Yession.Domain.Standings.Rest
                  "starting", row ProcessManager.Launching None [], Yession.Domain.Standings.Pending
                  "failed", row (ProcessManager.LaunchFailed "no sandbox") None [], Yession.Domain.Standings.Wrong
                  "exited", row (ProcessManager.Exited (Some 1)) None [], Yession.Domain.Standings.Wrong
                  "running and quiet", row (ProcessManager.Running (8199, 42, None)) None [], Yession.Domain.Standings.Rest
                  "running with outputs and no activity", row (ProcessManager.Running (8199, 42, None)) None [ queued ], Yession.Domain.Standings.Rest
                  "working with a stalled output", row (ProcessManager.Running (8199, 42, None)) (Some working) [ stalled ], Yession.Domain.Standings.Working ]
            for name, shown, attention in ranked do
                Expect.equal (markOf shown) (Yession.Domain.Standings.Attention.name attention) (sprintf "a %s row is marked %A" name attention)
            let stalledChevron = chevronOf (row (ProcessManager.Running (8199, 42, None)) (Some working) [ stalled ])
            Expect.isTrue (stalledChevron.Contains "aria-label=\"UI &lt;Render&gt;: working\"") "the chevron says the session and what it is doing"
            Expect.isFalse (stalledChevron.Contains "stalled") "and never an output"

        // What the row unfolds to is in the markup, folded, and the mark is the control that
        // says so: an `aria-expanded` press pointing at the region it opens. Folded is the
        // server's only answer — which row is open is the page's — so the verbs are never
        // on screen until a reader asked for them.
        testCase "a row unfolds, under its mark, to what it says and its verbs" <| fun () ->
            let running =
                ManagerUi.sessionRow
                    { Record = uiRecord; Status = ProcessManager.Running (8199, 42, None); Activity = Some working; Outputs = [ stalled ]; Tasks = None; Announcements = [] }
            Expect.isTrue (running.Contains "aria-expanded=\"false\"") "the mark is a press that says the row is folded"
            Expect.isTrue (running.Contains "aria-controls=\"row-detail-ui-render\"") "and which region it unfolds"
            let detailAt = running.IndexOf "id=\"row-detail-ui-render\""
            let detail = running.Substring (detailAt, running.IndexOf Dom.Manager.rowMark - detailAt)
            Expect.isTrue (detail.Contains Dom.Manager.rowDetail) "the region is the row's detail"
            // The activity is said above the name, on the mark's own line, so the name steps
            // down; the outputs are under it.
            let workingAt = running.IndexOf "working"
            let nameAt = running.IndexOf "data-open"
            Expect.isTrue (workingAt >= 0 && workingAt < nameAt) "the activity is said above the name"
            Expect.isFalse (detail.Contains ">working<") "and not again below it"
            let stalledAt = detail.IndexOf "3 PRs · 1 stalled"
            Expect.isTrue (stalledAt >= 0) "the outputs are under the name"
            Expect.isTrue (detail.IndexOf (Dom.attr Dom.Manager.stop "ui-render") > stalledAt) "then the verbs"
            Expect.isFalse (running.Contains (Dom.Manager.expanded + "=")) "and no row is rendered open"
            // An output's mark spells its level, so anchor on the mark, not the word.
            Expect.isTrue (detail.IndexOf "data-attention=\"rest\"" >= 0) "an output draws its own mark"

        // An output says only whether a machine is still on it, and its own line is the one
        // place that shows: the spin mark there, while the row's mark stays the activity's.
        testCase "an output under way spins on its own line and leaves the row's mark alone" <| fun () ->
            let waiting : Yession.Domain.Standings.Standing =
                { Facet = "agent"; Word = "waiting"; Attention = Yession.Domain.Standings.Rest }
            let running =
                ManagerUi.sessionRow
                    { Record = uiRecord; Status = ProcessManager.Running (8199, 42, None); Activity = Some waiting; Outputs = [ queued ]; Tasks = None; Announcements = [] }
            let markAt = running.IndexOf "data-attention="
            Expect.isTrue (running.Substring(markAt).StartsWith "data-attention=\"rest\"") "the row's mark is the activity's"
            let queuedAt = running.IndexOf "#7 queued"
            let spinAt = running.IndexOf "data-attention=\"pending\""
            Expect.isTrue (spinAt > markAt) "the spin mark is the output's own"
            Expect.isTrue (queuedAt > spinAt) "leading the output's words"
            Expect.isFalse (inRed running) "and never in red"

        // The FLOOR. A row says its state in words, in every arm. Drop a word and four of the
        // six states are one solid dot — stopped, archived, failed to start and exited — and
        // the last two draw that dot in one colour, so two states become one picture and the
        // rest differ by colour alone (WCAG 2.0 SC 1.4.1).
        //
        // A phone PAINTS only four of them (`ManagerUi.PhoneVoice`): the two resting states
        // are said by the name's ink and by a live mark present or absent, so their words go
        // to `sr-only`. That is why this asks the markup and not the screen — the word must
        // exist and be announced in every arm, whatever a given width chooses to paint. Which
        // widths paint which is the design, and it is pictured rather than pinned.
        //
        // What is pinned is that the state is SAID, not which words say it. The copy is the
        // design and will move; that a reader who cannot tell the dots apart still learns the
        // state is what this holds.
        testCase "every state says itself in words, not in its dot alone" <| fun () ->
            let saidInWords (row: string) =
                let opened = row.IndexOf "data-status=\""
                if opened < 0 then "" else
                let bodyAt = row.IndexOf (">", opened) + 1
                // The leading mark is a plain dot (one <span>...</span> pair) in some states
                // and the spin mark (an <svg>...</svg>, no span inside) in others, so the
                // status span's own close is not always the first `</span>` seen — it is the
                // first one that does not belong to a `<span` the mark itself opened.
                let rec outerClose (i: int) (depth: int) =
                    let close = row.IndexOf ("</span>", i)
                    let openNested = row.IndexOf ("<span", i)
                    if openNested >= 0 && openNested < close then
                        outerClose (openNested + 1) (depth + 1)
                    elif depth > 0 then
                        outerClose (close + "</span>".Length) (depth - 1)
                    else
                        close
                let shut = outerClose bodyAt 0
                let inner = row.Substring (bodyAt, shut - bodyAt)
                System.Text.RegularExpressions.Regex.Replace(inner, "<[^>]*>", "").Trim ()
            let row status record =
                ManagerUi.sessionRow { Record = record; Status = status; Activity = None; Outputs = []; Tasks = None; Announcements = [] } |> saidInWords
            let archivedAt = System.DateTimeOffset (2026, 2, 3, 4, 5, 6, System.TimeSpan.Zero)
            let states =
                [ "stopped", row ProcessManager.NotRunning uiRecord
                  "running", row (ProcessManager.Running (8199, 42, None)) uiRecord
                  "starting", row ProcessManager.Launching uiRecord
                  "failed to start", row (ProcessManager.LaunchFailed "no sandbox") uiRecord
                  "exited", row (ProcessManager.Exited (Some 1)) uiRecord
                  "archived", row ProcessManager.NotRunning { uiRecord with ArchivedAt = Some archivedAt } ]
            let silent = states |> List.filter (fun (_, said) -> said = "") |> List.map fst
            Expect.equal
                silent
                []
                (sprintf "a state drawn by its dot alone rests on colour — these say nothing: %s"
                    (String.concat ", " silent))

        // Which of six sessions wants me is the roster's whole job, and until a session could
        // say something about itself the answer was always "open them and see".
        testCase "a running session's row shows what it said about itself" <| fun () ->
            let running =
                ManagerUi.sessionRow
                    { Record = uiRecord
                      Status = ProcessManager.Running (8199, 42, None)
                      Activity = None; Outputs = [ stalled ]; Tasks = None; Announcements = [] }
            Expect.isTrue (running.Contains (sprintf "%s=\"prs\"" Dom.Manager.standing)) "the row carries the hook that marks it"
            Expect.isTrue (running.Contains "3 PRs · 1 stalled") "wearing the word the session reported"
            Expect.isFalse (inRed running) "in plain ink, because an output has no colour to give"

        // A line's place is its role: an output still cannot push the activity out from
        // above the name, and the mark is the activity's.
        testCase "a running session's activity stays above its name, whatever its outputs say" <| fun () ->
            let running =
                ManagerUi.sessionRow
                    { Record = uiRecord
                      Status = ProcessManager.Running (8199, 42, None)
                      Activity = Some working; Outputs = [ stalled ]; Tasks = None; Announcements = [] }
            let nameAt = running.IndexOf "data-open"
            let busy = running.IndexOf "working"
            let bad = running.IndexOf "3 PRs · 1 stalled"
            Expect.isTrue (busy >= 0 && busy < nameAt) "the activity above the name"
            Expect.isTrue (bad > nameAt) "the output after it"
            let markAt = running.IndexOf "data-attention="
            Expect.isTrue (running.Substring(markAt).StartsWith "data-attention=\"working\"") "and the row's mark is the activity's"

        testCase "a session's standings cross the control channel as they were said" <| fun () ->
            let said : Yession.Domain.Standings.StatusReport =
                { Activity = Some working
                  Outputs = [ stalled; opened; queued ]
                  Tasks = Some { Yession.Domain.Standings.TaskGauge.Done = 3; Total = 7; Current = Some "Running the tests" } }
            let roundTrip report =
                ControlWire.toString ControlWire.sessionStatusReport report
                |> ControlWire.fromString ControlWire.sessionStatusReport
            Expect.equal (roundTrip said) (Ok said) "every facet, word and attention, in its role and order, and the task gauge"
            Expect.equal
                (roundTrip Yession.Domain.Standings.StatusReport.empty)
                (Ok Yession.Domain.Standings.StatusReport.empty)
                "nothing to say crosses as nothing"
            Expect.equal
                (ControlWire.fromString
                    ControlWire.sessionStatusReport
                    """{"standings":[{"facet":"agent","word":"working","attention":"working"},{"facet":"prs","word":"3 PRs · 1 stalled","attention":"wrong"}]}""")
                (Ok { Yession.Domain.Standings.StatusReport.empty with Activity = Some working; Outputs = [ stalled ] })
                "a session from before roles said its agent first, so its first line is the activity"
            Expect.equal
                (ControlWire.fromString ControlWire.sessionStatusReport """{"standings":[]}""")
                (Ok Yession.Domain.Standings.StatusReport.empty)
                "and one from before the gauge reads as having none"
            Expect.equal
                (ControlWire.fromString
                    ControlWire.sessionStatusReport
                    """{"outputs":[{"facet":"prs","word":"#7 queued","attention":"pending"},{"facet":"prs2","word":"#12 open","attention":"rest"}]}""")
                (Ok { Yession.Domain.Standings.StatusReport.empty with Outputs = [ queued; opened ] })
                "a session from before outputs had their own shape said under way as pending"
            Expect.stringContains
                (ControlWire.toString ControlWire.sessionStatusReport { Yession.Domain.Standings.StatusReport.empty with Outputs = [ queued ] })
                "\"attention\":\"pending\""
                "and a Manager from before reads an output's attention, so it is still said"
            Expect.isError
                (ControlWire.fromString
                    ControlWire.sessionStatusReport
                    """{"outputs":[{"facet":"prs","word":"#1 open","attention":"loud"}]}""")
                "an attention the Manager cannot draw is refused, not guessed"
            Expect.isError
                (ControlWire.fromString
                    ControlWire.sessionStatusReport
                    """{"outputs":[{"facet":"prs","word":"#1 open","tone":"bad"}]}""")
                "a tone is the old shape, and is not read as one"

        // A gauge describes work in flight, as a standing does: a stopped session's row draws
        // none, whatever it last said.
        testCase "a running session's row shows how far its task list has got, and a stopped one's does not" <| fun () ->
            let gauge : Yession.Domain.Standings.TaskGauge = { Yession.Domain.Standings.TaskGauge.Done = 3; Total = 7; Current = Some "Running the tests" }
            let row status =
                ManagerUi.sessionRow { Record = uiRecord; Status = status; Activity = None; Outputs = []; Tasks = Some gauge; Announcements = [] }
            let running = row (ProcessManager.Running (8199, 42, None))
            Expect.stringContains running "data-session-tasks=\"3/7\"" "the gauge, on the row"
            Expect.stringContains running "Running the tests" "and the task in hand, when the row unfolds"
            Expect.isFalse ((row ProcessManager.NotRunning).Contains "data-session-tasks") "a stopped session claims no work"

        // A wide screen reads progress in a column of its own: the count, and what the session
        // said beyond its headline, folded to the first line and how many more.
        testCase "a running session's progress column counts its tasks and folds its other lines" <| fun () ->
            let running =
                ManagerUi.sessionRow
                    { Record = uiRecord
                      Status = ProcessManager.Running (8199, 42, None)
                      Activity = Some working
                      Outputs = [ stalled; opened ]
                      Tasks = Some { Yession.Domain.Standings.TaskGauge.Done = 3; Total = 7; Current = Some "Running the tests" }
                      Announcements = [] }
            Expect.stringContains running ">3/7<" "the count beside the bar"
            Expect.stringContains running ">+1<" "the first other line, and one more"
            Expect.isTrue (running.IndexOf "#12 open" > running.IndexOf "3 PRs · 1 stalled") "in the order said, in the column as in the row"
            let quiet =
                ManagerUi.sessionRow
                    { Record = uiRecord; Status = ProcessManager.Running (8199, 42, None); Activity = Some working; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isFalse (quiet.Contains Style.recordProgressLine) "a headline alone leaves the column empty"

        // A standing describes work in FLIGHT. A row that went on showing one after its
        // session stopped would be claiming something no process is doing.
        testCase "a session with nothing to say carries no standing at all" <| fun () ->
            let quiet =
                ManagerUi.sessionRow
                    { Record = uiRecord; Status = ProcessManager.Running (8199, 42, None); Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isFalse (quiet.Contains Dom.Manager.standing) "no standing, no element standing in for one"
            let stopped =
                ManagerUi.sessionRow
                    { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = [ stalled ]; Tasks = None; Announcements = [] }
            Expect.isFalse (stopped.Contains Dom.Manager.standing) "and a stopped session claims nothing"

        // The status cell holds the word and the standings, and nothing else. `port · pid ·
        // build` was here and was cut so the summary could have the column; this is what
        // says it stayed cut, because a diagnostic creeping back beside the answer is
        // exactly how the cell overflowed the first time.
        testCase "a running row says its state and what the session said, and no plumbing" <| fun () ->
            let running =
                ManagerUi.sessionRow
                    { Record = uiRecord
                      Status = ProcessManager.Running (8199, 42, Some "0.0.0-gf1ce52b")
                      Activity = None; Outputs = [ stalled ]; Tasks = None; Announcements = [] }
            Expect.isTrue (running.Contains "3 PRs · 1 stalled") "the line the session said"
            Expect.isFalse (running.Contains "port 8199") "and not which port it answers on"
            Expect.isFalse (running.Contains "pid 42") "nor which process it is"
            Expect.isFalse (running.Contains "0.0.0-gf1ce52b") "nor which build it runs"

        // The Manager is the process that CANNOT roll forward on its own — it keeps the image
        // it exec'd until a restart, so it is routinely the oldest build on the page, and the
        // page that shows every session's build and not its own answers the question wrong.
        testCase "the page says the Manager's own build" <| fun () ->
            let html =
                ManagerUi.page
                    "app.css"
                    "manager-page.js"
                    PublicAccess.Loopback
                    SessionQuery.defaults
                    [ { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
                    []
            Expect.isTrue (html.Contains Dom.Manager.managerBuild) "the footer carries its own hook, distinct from a row's"
            Expect.isTrue (html.Contains Yession.Host.Version.current) "and its own version, from the same place --version reads"

        testCase "a declared hook endpoint puts its secret on the page" <| fun () ->
            // The Manager GENERATES this secret rather than being told one, so the page is
            // the only place an operator can read it before pasting it into a provider. If
            // it is not here, the endpoint cannot be configured at all.
            let endpoints =
                WebhookRelay.endpointsFor
                    "ui-kek:CCCC"
                    [ { Name = "github"; Rotation = 0; Signature = WebhookRelay.SignatureSpec.webSub } ]
            let secret = (List.head endpoints).Secrets |> List.head
            let html =
                ManagerUi.page
                    "app.css"
                    "manager-page.js"
                    (PublicAccess.create "https://yession.example.com" "https://{id}.example.com" |> expect)
                    SessionQuery.defaults
                    [ { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
                    endpoints
            Expect.isTrue (html.Contains secret) "the secret is readable, not hidden behind a reveal"
            Expect.isTrue
                (html.Contains "https://yession.example.com/hooks/github")
                "and so is the address to point the provider at"

        testCase "a deployment that declared no hook endpoints renders no hook section" <| fun () ->
            let html =
                ManagerUi.page
                    "app.css"
                    "manager-page.js"
                    PublicAccess.Loopback
                    SessionQuery.defaults
                    [ { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
                    []
            Expect.isFalse (html.Contains "data-hooks") "an empty table would imply there is something to fill in"

        // The page's program is the one it was handed an address for, and nothing else: not a
        // program in a string (which nothing type-checks), and not one fetched from off this
        // Manager (local-first). Every `<script>` on the page is counted, so an inline body
        // coming back fails here as surely as a CDN link would.
        testCase "the page runs the program it was given the address of, and no other" <| fun () ->
            let html =
                ManagerUi.page
                    "app.css"
                    "manager-page.js"
                    PublicAccess.Loopback
                    SessionQuery.defaults
                    [ { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
                    []
            let scripts =
                System.Text.RegularExpressions.Regex.Matches (html, "<script[^>]*>")
                |> Seq.map (fun m -> m.Value)
                |> List.ofSeq
            Expect.equal scripts [ "<script type=\"module\" src=\"manager-page.js\">" ] "one script, a module, at the address the page was given"

        // The page and the server are one declaration (`ManagerRoute`): every address the
        // page carries — on a control, a form, the section the rows stream fills — is a
        // route the server claims, by the method the control uses. The script that presses
        // a control reads its address off it and spells none of its own, so this is the
        // whole set the page can ask for; a control whose address the server would 404 is
        // caught here, on the cheap tier, rather than by pressing it.
        testCase "every address the page emits is a route the server claims" <| fun () ->
            let views =
                [ { ProcessManager.Record = uiRecord; ProcessManager.Status = ProcessManager.NotRunning; ProcessManager.Activity = None; ProcessManager.Outputs = []; ProcessManager.Tasks = None; ProcessManager.Announcements = [] }
                  { ProcessManager.Record = uiRecord
                    ProcessManager.Status = ProcessManager.Running (8199, 42, Some "1.2.3-beta.4")
                    ProcessManager.Activity = None; ProcessManager.Outputs = []; ProcessManager.Tasks = None; ProcessManager.Announcements = [] }
                  { ProcessManager.Record = { uiRecord with ArchivedAt = Some archivedAt }
                    ProcessManager.Status = ProcessManager.NotRunning
                    ProcessManager.Activity = None; ProcessManager.Outputs = []; ProcessManager.Tasks = None; ProcessManager.Announcements = [] } ]
            let html =
                ManagerUi.page
                    "app.css"
                    "manager-page.js"
                    PublicAccess.Loopback
                    { SessionQuery.defaults with Show = Both }
                    views
                    []
            let emitted (attribute: string) =
                System.Text.RegularExpressions.Regex.Matches (html, attribute + "=\"([^\"]+)\"")
                |> Seq.map (fun m -> m.Groups.[1].Value)
                |> List.ofSeq
            let posted = emitted Dom.Manager.post @ emitted "action"
            let opened = emitted Dom.Manager.stream
            Expect.isTrue (posted.Length >= 4) "stop, archive, unarchive, and the create form all carry one"
            let opens = emitted "href" |> List.filter (fun href -> href.EndsWith "/open")
            Expect.equal opens.Length 2 "the two openable sessions link to their open route, and the archived one does not"
            for address in opens do
                Expect.isOk (ManagerRoute.parse "GET" address) (sprintf "%s is a route the server claims for a GET" address)
            Expect.equal opened.Length 1 "the section the stream fills carries its address"
            for address in posted do
                Expect.isOk (ManagerRoute.parse "POST" address) (sprintf "%s is a route the server claims for a POST" address)
            for address in opened do
                Expect.isOk (ManagerRoute.parse "GET" address) (sprintf "%s is a route the server claims for a GET" address)

        // Archiving. What must hold however this table is redrawn: a session that cannot be
        // started is not offered a control that starts it, and the one act it CAN take is
        // reachable and named.
        testCase "an archived session's row offers Unarchive and no way to open it" <| fun () ->
            let archived =
                ManagerUi.sessionRow
                    { Record = { uiRecord with ArchivedAt = Some archivedAt }; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isTrue (archived.Contains (Dom.attr Dom.Manager.unarchive "ui-render")) "the way back is offered"
            Expect.isFalse
                (archived.Contains Dom.Manager.openLink)
                "a link whose only outcome is a refusal is not offered"

        testCase "an archived session says archived rather than stopped" <| fun () ->
            let archived =
                ManagerUi.sessionRow
                    { Record = { uiRecord with ArchivedAt = Some archivedAt }; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isTrue
                (archived.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusArchived))
                "the cell answers the question a reader is actually asking"

        // The downstream half of archiving-stops-it (AGENTS.md "Fixing bugs"): `Archive` stops
        // the child BEFORE marking the record, so this pairing should not arise. If some later
        // fault produces it anyway, the row must not hand somebody a live link into a session
        // its operator retired — a plausible wrong answer is worse than a missing one.
        testCase "an archived session is never offered as a link to open" <| fun () ->
            let both =
                ManagerUi.sessionRow
                    { Record = { uiRecord with ArchivedAt = Some archivedAt }
                      Status = ProcessManager.Running (8199, 42, Some "1.2.3-beta.4"); Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            // The address is the discriminating assertion: the case above pins that a RUNNING
            // row carries exactly this href, so its absence here cannot pass vacuously.
            Expect.isFalse
                (both.Contains (ManagerRoute.path (ManagerRoute.OpenSession uiRecord.SessionId)))
                "no address to reach it at"
            Expect.isFalse (both.Contains Dom.Manager.openLink) "and nothing marked as the way in"

        testCase "an active session can be archived, by a control with a name" <| fun () ->
            let active =
                ManagerUi.sessionRow
                    { Record = { uiRecord with DisplayName = "UI \"<Render>\"" }; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
            Expect.isTrue (active.Contains (Dom.attr Dom.Manager.archive "ui-render")) "the row can be archived"
            // WCAG: the control's accessible name names WHICH session — a column of
            // "Archive" says nothing about which row you are on.
            Expect.isTrue (active.Contains "aria-label=\"Archive UI &quot;&lt;Render&gt;&quot;\"") "named, and escaped"

        testCase "the unlit filter links to the query that adds it, computed server-side" <| fun () ->
            let table = ManagerUi.sessionsTable SessionQuery.defaults oneOfEach
            Expect.isTrue (table.Contains (Dom.attr Dom.Manager.filter "show-archived")) "the archived filter is there"
            Expect.isTrue (table.Contains "show=active&amp;show=archived") "and links to the query that adds it"

        // A control that leads to an empty list saying "pick a filter" is not a control. The
        // discriminating half is the lit chip when BOTH are lit, which does link — so the
        // absence here is the rule and not a chip that never links.
        testCase "the last lit filter is not offered as a link" <| fun () ->
            let alone = ManagerUi.sessionsTable SessionQuery.defaults oneOfEach
            Expect.isFalse
                (alone.Contains ("<a class=\"" + Style.filterChipOn))
                "the only lit chip is not a link"
            Expect.isTrue (alone.Contains (Dom.attr Dom.Manager.filter "show-active")) "but it is still named as the filter it is"
            let both = ManagerUi.sessionsTable { SessionQuery.defaults with Show = Both } oneOfEach
            Expect.isTrue (both.Contains ("<a class=\"" + Style.filterChipOn)) "a lit chip with a companion links"
            Expect.isTrue (both.Contains "href=\"?show=archived&amp;sort=created-desc\"") "to the query without it"

        // What tells a reader there is anything behind an unlit chip — and it counts the
        // registry, not the rows on screen, or a chip would say 0 about the state it hides.
        testCase "each filter wears the count of what it filters, whether or not it is shown" <| fun () ->
            let table = ManagerUi.sessionsTable SessionQuery.defaults oneOfEach
            // The chip's text up to its first closing tag: the word, then the count's span.
            let chip (key: string) =
                let at = table.IndexOf (Dom.attr Dom.Manager.filter key)
                table.Substring (at, table.IndexOf ("</span>", at) - at)
            Expect.isTrue ((chip "show-active").EndsWith ">1") "one active"
            Expect.isTrue ((chip "show-archived").EndsWith ">1") "one archived, though none is on screen"

        // A lit chip differs from an unlit one by a ground step. The state has to be in the
        // link's text too, for anything that cannot see the ground.
        testCase "each filter says in words whether its state is shown" <| fun () ->
            let table = ManagerUi.sessionsTable SessionQuery.defaults oneOfEach
            Expect.isTrue (table.Contains "active<span") "the word leads"
            Expect.isTrue (table.Contains ", shown</span>") "the lit one says shown"
            Expect.isTrue (table.Contains ", hidden</span>") "the unlit one says hidden"
            Expect.isFalse (table.Contains "aria-current") "and neither claims to be the current item of a set"

        testCase "the created column declares which way it is sorted, and links to the reverse" <| fun () ->
            let newest =
                ManagerUi.sessionsTable
                    SessionQuery.defaults
                    [ { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
            Expect.isTrue (newest.Contains "aria-sort=\"descending\"") "the header states the sort"
            Expect.isTrue (newest.Contains "sort=created-asc") "and links to the other direction"
            let oldest =
                ManagerUi.sessionsTable
                    { SessionQuery.defaults with Order = OldestFirst }
                    [ { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
            Expect.isTrue (oldest.Contains "aria-sort=\"ascending\"") "and the other way round"

        // Saying "no sessions yet" over a registry that has three would send somebody
        // looking for a bug in the Manager.
        testCase "a filter that hides everything says so, rather than that there is nothing" <| fun () ->
            let hidden =
                ManagerUi.sessionsTable
                    { SessionQuery.defaults with Show = ArchivedOnly }
                    [ { Record = uiRecord; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
            Expect.isFalse (hidden.Contains "no sessions yet") "the registry is not empty"
            Expect.isTrue (hidden.Contains "1 hidden") "it says what it is hiding"
            let empty = ManagerUi.sessionsTable SessionQuery.defaults []
            Expect.isTrue (empty.Contains "no sessions yet") "an empty registry still says the plain thing"
    ]

// --- WCAG 2.0 AA floor (AGENTS.md "UI baseline"): theme contrast, pinned by test ---------
// The tokens live in app/tokens.css (@theme); every text colour must keep >= 4.5:1
// against every surface it can sit on. Computed here exactly as WCAG 2.0 defines it.

let private parseHex (s: string) : float = Fable.Core.JS.parseInt s 16

/// A colour's red, green and blue as 0..1. Tokens use both #rgb and #rrggbb — expand the
/// short form before slicing channels.
let private channels (hex: string) : float * float * float =
    let h =
        if hex.Length = 4 then
            sprintf "#%c%c%c%c%c%c" hex.[1] hex.[1] hex.[2] hex.[2] hex.[3] hex.[3]
        else hex
    let channel (i: int) = parseHex (h.Substring (i, 2)) / 255.0
    channel 1, channel 3, channel 5

/// A declaration's value as the stylesheet writes it: `--name: value;`. Over whatever css the
/// case read — the tokens alone for a theme question, the tokens and the sheet for a
/// utility's own variable.
let private declared (css: string) (name: string) : string =
    let marker = sprintf "--%s:" name
    match css.IndexOf marker with
    | -1 -> failwithf "--%s is not declared in the css this case read" name
    | start ->
        let from = start + marker.Length
        css.Substring(from, css.IndexOf (';', from) - from).Trim ()

let private linearOf (c: float) = if c <= 0.04045 then c / 12.92 else ((c + 0.055) / 1.055) ** 2.4
let private gammaOf (c: float) = if c <= 0.0031308 then 12.92 * c else 1.055 * (c ** (1.0 / 2.4)) - 0.055

/// sRGB (0..1) to OKLab and back — the space the theme's variants are mixed in, with the
/// matrices CSS Color 4 specifies, so a mix computed here is the mix a browser paints.
let private toOklab (r: float, g: float, b: float) =
    let r, g, b = linearOf r, linearOf g, linearOf b
    let cbrt (x: float) = if x < 0.0 then -((-x) ** (1.0 / 3.0)) else x ** (1.0 / 3.0)
    let l = cbrt (0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b)
    let m = cbrt (0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b)
    let s = cbrt (0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b)
    0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
    1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
    0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s

let private ofOklab (lightness: float, a: float, b: float) =
    let l = (lightness + 0.3963377774 * a + 0.2158037573 * b) ** 3.0
    let m = (lightness - 0.1055613458 * a - 0.0638541728 * b) ** 3.0
    let s = (lightness - 0.0894841775 * a - 1.2914855480 * b) ** 3.0
    let channel (x: float) = gammaOf (max 0.0 (min 1.0 x))
    channel (4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s),
    channel (-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s),
    channel (-0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s)

let private hexOf (r: float, g: float, b: float) : string =
    let digits = "0123456789abcdef"
    let two (c: float) =
        let n = int (System.Math.Round (c * 255.0))
        sprintf "%c%c" digits.[n / 16] digits.[n % 16]
    "#" + two r + two g + two b

/// `a, b` at the top level of a function's arguments, leaving commas inside a nested call alone.
let private topLevelArguments (inner: string) : string list =
    let parts = ResizeArray<string> ()
    let mutable depth, from = 0, 0
    for i in 0 .. inner.Length - 1 do
        match inner.[i] with
        | '(' -> depth <- depth + 1
        | ')' -> depth <- depth - 1
        | ',' when depth = 0 ->
            parts.Add (inner.Substring(from, i - from).Trim ())
            from <- i + 1
        | _ -> ()
    parts.Add (inner.Substring(from).Trim ())
    List.ofSeq parts

/// A colour token, resolved the way the stylesheet resolves it: a hex is itself, a role is
/// whatever it points at, and a variant is its `color-mix(in oklab, …)` computed through the
/// step it names. So the contrast floor below is held by the RULE, not by a hex somebody
/// derived from it once — retune a step and every role on it is re-checked.
let rec private resolve (css: string) (value: string) : string =
    let value = value.Trim ()
    if value.StartsWith "#" then
        value
    elif value.StartsWith "var(--" && value.EndsWith ")" then
        resolve css (declared css (value.Substring (6, value.Length - 7)))
    elif value.StartsWith "color-mix(in oklab," && value.EndsWith ")" then
        let inner = value.Substring (19, value.Length - 20)
        // One side of the mix: its colour, and the share it names, if it names one — a
        // `calc(var(--step-*) * n)` or a plain `n%`.
        let side (arg: string) : string * float option =
            match arg.IndexOf " calc(" with
            | -1 ->
                match arg.LastIndexOf ' ' with
                | at when at > 0 && arg.EndsWith "%" ->
                    arg.Substring(0, at), Some (System.Double.Parse (arg.Substring(at + 1).TrimEnd '%') / 100.0)
                | _ -> arg, None
            | at ->
                let calc = arg.Substring (at + 6)
                let step = calc.Substring (calc.IndexOf "var(--" + 6, calc.IndexOf ")" - calc.IndexOf "var(--" - 6)
                let times = System.Double.Parse (calc.Substring(calc.IndexOf "*" + 1).TrimEnd(')').Trim ())
                let stepShare = System.Double.Parse ((declared css step).TrimEnd '%') / 100.0
                arg.Substring(0, at), Some (stepShare * times)
        match topLevelArguments inner with
        | [ first; second ] ->
            let c1, p1 = side first
            let c2, p2 = side second
            let share2 =
                match p1, p2 with
                | _, Some p -> p
                | Some p, None -> 1.0 - p
                | None, None -> 0.5
            let l1, a1, b1 = toOklab (channels (resolve css c1))
            let l2, a2, b2 = toOklab (channels (resolve css c2))
            let at (x: float) (y: float) = x * (1.0 - share2) + y * share2
            hexOf (ofOklab (at l1 l2, at a1 a2, at b1 b2))
        | _ -> failwithf "a color-mix of two colours was expected: %s" value
    else
        failwithf "the test cannot resolve %s" value

let private themeColour (css: string) (name: string) : string =
    resolve css (declared css ("color-" + name))

let private luminance (hex: string) : float =
    let linear c = if c <= 0.03928 then c / 12.92 else ((c + 0.055) / 1.055) ** 2.4
    let r, g, b = channels hex
    0.2126 * linear r + 0.7152 * linear g + 0.0722 * linear b

/// A colour's HSL hue in degrees, or None for a grey, which has none.
let private hue (hex: string) : float option =
    let r, g, b = channels hex
    let hi, lo = max r (max g b), min r (min g b)
    let d = hi - lo
    if d = 0.0 then None
    elif hi = r then Some ((60.0 * ((g - b) / d) + 360.0) % 360.0)
    elif hi = g then Some (60.0 * ((b - r) / d) + 120.0)
    else Some (60.0 * ((r - g) / d) + 240.0)

let private contrast (a: string) (b: string) : float =
    let la, lb = luminance a, luminance b
    (max la lb + 0.05) / (min la lb + 0.05)

/// `Brand.fs` is generated from `assets/logo` by `tasks.fsx brand`, and this is what makes
/// that a rule rather than a memory: regenerate the assets without the verb and the cheap
/// tier says so, on every run, before a session serves a stale mark.
let private brandTests =
    testList "Brand constants are the reference set" [
        testCase "the app icon is assets/logo/icon-512.png" <| fun () ->
            Expect.equal Brand.iconPngBase64 (TestFiles.readBase64 "assets/logo/icon-512.png") "run `dotnet fsi tasks.fsx brand`"
        testCase "the tab's mark is assets/logo/logo-16.svg" <| fun () ->
            Expect.equal Brand.faviconSvg ((TestFiles.read "assets/logo/logo-16.svg").Trim ()) "run `dotnet fsi tasks.fsx brand`"
        testCase "the mark is assets/logo/logo.svg" <| fun () ->
            Expect.equal (Support.renderTemplate Brand.mark) ((TestFiles.read "assets/logo/logo.svg").Trim ()) "run `dotnet fsi tasks.fsx brand`"
        testCase "the intro is assets/logo/intro.svg" <| fun () ->
            Expect.equal (Support.renderTemplate Brand.intro) ((TestFiles.read "assets/logo/intro.svg").Trim ()) "run `dotnet fsi tasks.fsx brand`"
    ]

let private themeContrastTests =
    testList "Theme contrast (WCAG 2.0 AA floor)" [
        testCase "every text colour keeps >= 4.5:1 on every surface" <| fun () ->
            let colour = themeColour (TestFiles.read "app/tokens.css")
            // The terminal palette (Plan 13) is text like any other: output sits on the
            // same surfaces, so it answers to the same floor. Listing all sixteen is the
            // point — raw ANSI would fail here, which is why the theme names its own.
            let terminalPalette =
                [ for name in [ "black"; "red"; "green"; "yellow"; "blue"; "magenta"; "cyan"; "white" ] do
                    yield "term-" + name
                    yield "term-" + name + "-bright" ]
            // The variants that carry text: the hover lift. The agent's ground is paint, and
            // never set text on, so it is not here.
            let anchors = [ "blue-up-1" ]
            for fg in [ "ink"; "ink-dim"; "ink-faint"; "blue"; "green"; "err" ] @ anchors @ terminalPalette do
                for bg in [ "bg"; "panel"; "surface"; "surface-2" ] do
                    let ratio = contrast (colour fg) (colour bg)
                    Expect.isTrue (ratio >= 4.5) (sprintf "--color-%s on --color-%s is %.2f:1 — the AA floor is 4.5:1" fg bg ratio)

        // "blue-deep is paint" pinned a hand-picked deep blue BELOW the floor, so that lifting
        // it would force a decision about whether it was text. The token is gone: a hue's
        // shades are now its `down-n` variants, and the only one declared is the agent's
        // ground, which no text is set in.

        testCase "a person's checker keeps >= 3:1 on every surface" <| fun () ->
            // A mark, not text: WCAG 2.1's non-text floor is 3:1, and it is the checker's light
            // tone that draws its shape — the dark one is the shadow between its squares.
            let colour = themeColour (TestFiles.read "app/tokens.css")
            let css = TestFiles.read "app/tokens.css"
            for seat in 0 .. Style.seats - 1 do
                let light = resolve css (Style.humanColour seat)
                for bg in [ "bg"; "panel"; "surface"; "surface-2" ] do
                    let ratio = contrast light (colour bg)
                    Expect.isTrue (ratio >= 3.0) (sprintf "seat %d's checker on --color-%s is %.2f:1 — a mark needs 3:1" seat bg ratio)

        // "every dot that beats keeps >= 3:1 ..." pinned the floor for a mark that moved its
        // own colour through a beat. None does any more: the running/pending dot that used to
        // (`statusDotLive`, `statusDotBeat`) now turns instead (`Icon.spin`, `status-spin-cw`),
        // always at `ink-dim`, and Working's attention mark is the agent's own cube
        // (`Icon.cube`), which never moves a colour the mark's meaning rests on either — both
        // move geometry, never colour. No `beat-*` keyframe is left in app/tailwind.css to
        // check, so there is nothing left to pin here.

        // The theme's colours are written once: a hex is a constant, and everything else is
        // made from one. A variant picked by hand — a "bright" that was its own hex — is how
        // the palette drifted from its hues before, so a new one has to arrive as a mix.
        testCase "the only colours written as hex are the constants and the terminal's palette" <| fun () ->
            let css = TestFiles.read "app/tokens.css"
            let constants = set [ "black"; "white"; "blue"; "green"; "red" ]
            let isPerson (name: string) = name.StartsWith "person-"
            let written =
                System.Text.RegularExpressions.Regex.Matches (css, @"--color-([a-z0-9-]+):\s*#")
                |> Seq.map (fun m -> m.Groups.[1].Value)
            for name in written do
                Expect.isTrue
                    (constants.Contains name || isPerson name || name.StartsWith "term-")
                    (sprintf "--color-%s is a hex; make it a variant of a constant, or a role pointing at one" name)

        // The agent's marks are a shade under the pressable blue (docs/visual-design.md, Colour):
        // a mark, so 3:1, on every surface and on the agent's own ground, and never the same hex
        // as the blue a control wears, or the two blues are one again.
        testCase "the agent's blue is a mark apart from the interactive blue" <| fun () ->
            let colour = themeColour (TestFiles.read "app/tokens.css")
            Expect.notEqual (colour "agent") (colour "blue") "the agent's marks and a control share one blue"
            for bg in [ "bg"; "panel"; "surface"; "surface-2"; "agent-ground" ] do
                let ratio = contrast (colour "agent") (colour bg)
                Expect.isTrue (ratio >= 3.0) (sprintf "--color-agent on --color-%s is %.2f:1 — a mark needs 3:1" bg ratio)

        testCase "inverse text on filled (active) buttons keeps >= 4.5:1" <| fun () ->
            let colour = themeColour (TestFiles.read "app/tokens.css")
            for fill in [ "blue"; "green"; "err"; "ink" ] do
                let ratio = contrast (colour "bg") (colour fill)
                Expect.isTrue (ratio >= 4.5) (sprintf "text-bg on bg-%s is %.2f:1 — the AA floor is 4.5:1" fill ratio)
    ]

// --- People's marks: blue is the agent -----------------------------------------------------
// A person's checker (`Style.humanAvatar`) must never be mistaken for the agent's diamond,
// which is drawn in the mark's blue. What reads as blue is a hue band, not one hex: a
// checker in a lighter blue beside the diamond says "agent" just as loudly as the exact one.

/// Cyan through blue to violet, in HSL degrees.
let private blueBand = 180.0, 270.0

let private inBlueBand (hex: string) =
    let lo, hi = blueBand
    match hue hex with
    | Some h -> h >= lo && h < hi
    | None -> false

/// A seat's two tones as hex: its colour, and the shade the `checker` utility paints the
/// other two quarters in — read from the utility's own rule, with the seat's colour put
/// where it says `currentColor`, so this checks the shade that is actually drawn.
let private seatTones (css: string) (seat: int) : string * string =
    let colour = Style.humanColour seat
    resolve css colour, resolve css ((declared css "checker-down").Replace ("currentColor", colour))

let private peopleMarkTests =
    testList "People's marks" [
        testCase "the blue band holds every blue the agent is drawn in" <| fun () ->
            // The band is only a rule about the agent while the agent is inside it: retune the
            // blue out of it and this says so, rather than the case below going vacuous.
            let colour = themeColour (TestFiles.read "app/tokens.css")
            for token in [ "blue"; "blue-up-1"; "blue-down-1"; "blue-down-5" ] do
                Expect.isTrue (inBlueBand (colour token)) (sprintf "--color-%s (%s) is outside the blue band %A" token (colour token) blueBand)

        testCase "no person's checker is drawn in the agent's blue" <| fun () ->
            // The shade is the `checker` utility's own variable, declared beside the utility in
            // the sheet and mixed from the tokens — so this reads both, which is what a browser
            // resolving it does.
            let css = TestFiles.read "app/tokens.css" + "\n" + TestFiles.read "app/tailwind.css"
            for seat in 0 .. Style.seats - 1 do
                let light, dark = seatTones css seat
                for tone in [ light; dark ] do
                    Expect.isFalse (inBlueBand tone) (sprintf "%s reads as the agent's blue (hue %A); a person's checker may not wear it" tone (hue tone))

        // A caret is the other place a person's colour is drawn, and it was drawn from a hue
        // of its own, hashed over the whole wheel — so a person with an amber checker could
        // type in the agent's blue. Many seeds, because which one lands where is the hash's
        // business; that none of them can is the rule.
        testCase "no person's caret is drawn in the agent's blue" <| fun () ->
            let css = TestFiles.read "app/tokens.css"
            let model = ClientModel.init { PeerId = PeerId.create "peer-caret" |> expect; DisplayName = "Grace" }
            for i in 0 .. 199 do
                let who = PeerRef (PeerId.create (sprintf "peer-%d" i) |> expect)
                let colour = resolve css (Entity.presenceColour (ClientModel.people model) who)
                Expect.isFalse (inBlueBand colour) (sprintf "peer-%d's caret is %s, the agent's blue (hue %A)" i colour (hue colour))

        // The session, the system and a repo's file are not people, and once wore a person's
        // checker anyway — seeded by a constant or a repo's name, so a repo could arrive in
        // exactly the colour of the person who configured it.
        testCase "nothing that is not a person wears a person's colour" <| fun () ->
            let model = ClientModel.init { PeerId = PeerId.create "peer-thing" |> expect; DisplayName = "Grace" }
            let things = [ ActorRef.Session; ActorRef.System; ActorRef.Configured (RepoRef.create "octo/hello" |> expect) ]
            for thing in things do
                let caret = Entity.presenceColour (ClientModel.people model) thing
                let mark = Entity.actorMark (ClientModel.people model) thing
                for seat in 0 .. Style.seats - 1 do
                    Expect.notEqual caret (Style.humanColour seat) (sprintf "%A's caret is seat %d's colour" thing seat)
                    Expect.isFalse (mark.Contains (Style.humanAvatar seat)) (sprintf "%A's mark is seat %d's checker" thing seat)

        // A colour is how a person is told apart at a glance, so a room must not hand two of
        // them the same one. It did, routinely, while the colour was an id's hash.
        testCase "six people in a room wear six colours" <| fun () ->
            // Two of these ids hash to the same colour, which is the room seats exist for.
            let peers = [ for n in [ "ada"; "bob"; "cy"; "dee"; "eve"; "gus" ] -> PeerId.create n |> expect ]
            let model =
                { ClientModel.init { PeerId = List.head peers; DisplayName = "ada" } with
                    Attribution =
                        Attribution.ofEvents
                            [ for p in peers -> PeerJoined { PeerJoined.PeerId = p; PeerJoined.DisplayName = "peer"; PeerJoined.User = None } ] }
            let colours = [ for p in peers -> Entity.presenceColour (ClientModel.people model) (PeerRef p) ]
            Expect.equal (List.length (List.distinct colours)) 6 (sprintf "six people wore %A" colours)

        // Distinct, not merely unequal: two colours a step apart in lightness are two values
        // and one person at 14px. The floor is a distance in OKLab, the space whose distances
        // are what an eye reads as difference.
        testCase "no two people's colours can be mistaken for each other" <| fun () ->
            let css = TestFiles.read "app/tokens.css"
            let lab seat = toOklab (channels (resolve css (Style.humanColour seat)))
            for a in 0 .. Style.seats - 1 do
                for b in a + 1 .. Style.seats - 1 do
                    let l1, a1, b1 = lab a
                    let l2, a2, b2 = lab b
                    let distance = sqrt ((l1 - l2) ** 2.0 + (a1 - a2) ** 2.0 + (b1 - b2) ** 2.0)
                    Expect.isTrue (distance >= 0.1) (sprintf "seats %d and %d are %.3f apart in OKLab; a person needs 0.1" a b distance)

        // "every person's checker is declared to Tailwind" pinned a hand-kept `@source inline`
        // copy of each checker's hexes. There is no copy now: a checker is the `checker`
        // utility over a theme colour Tailwind generates `text-person-n` from, and a seat with
        // no colour declared fails every case above that resolves it.
    ]

/// A form POST that does NOT follow its redirect. Where the create route points is the
/// contract; an auto-following fetch would swallow it and assert the destination instead.
let private postFormHere (url: string) (body: string) : Async<TestHttp.Reply> =
    TestHttp.postUnredirected "application/x-www-form-urlencoded" body url

/// A Manager with its management endpoint up, over real child processes. Hoisted because
/// the archiving cases below each pin ONE invariant and each needs one of these; the setup
/// is what repeats, not the assertion.
let private managerWithUi (name: string) =
    let dataDir =
        sprintf "tests/Yession.Tests/out/.data/%s-%d" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
    ProcessManager.createWithUi
        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
            Strategy = Some Strategy.localhost }
        (Some ManagerUi.tryHandle)

/// A deployment's front door that has not mapped anything yet — and can be told it has.
///
/// It answers `404 not found`, because that is what a reverse proxy with no route for an
/// address says, and that is the whole hazard: an address that ANSWERS and a session that
/// answers are different facts. A reconciler driven by `/sessions/stream` reaches a
/// just-created session a few hundred milliseconds after the Manager has launched it, and
/// everything that arrives in that window meets this.
///
/// Or it can be told to stall: take every request and never answer, as a proxy does whose
/// upstream accepted the connection and went quiet.
let private startFrontDoor () : Async<HttpServer * string * (unit -> unit) * (unit -> unit)> =
    async {
        let mutable mapped = false
        let mutable stalls = false
        let handler (_: IncomingMessage) (res: ServerResponse) =
            if stalls then ()
            elif mapped then
                res.writeHead (200, [ ResponseHeader.ContentType "text/html; charset=utf-8" ])
                res.``end`` "<!doctype html><title>a session</title>"
            else
                res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                res.``end`` "not found"
        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) -> server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        return listening, sprintf "http://127.0.0.1:%d" (serverPort listening), (fun () -> mapped <- true), (fun () -> stalls <- true)
    }

/// A Manager publishing its sessions at a front door this test owns, with one session created
/// and running. Hoisted because the two cases below need exactly this arrangement and differ
/// only in what the door is doing when they ask.
let private managerBehindFrontDoor (name: string) =
    async {
        let! door, doorOrigin, mapIt, stallIt = startFrontDoor ()
        let dataDir =
            sprintf "tests/Yession.Tests/out/.data/%s-%d" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
        // Bound before the Manager is, because the Manager is told it: it is the OIDC issuer
        // a launched session fetches discovery against (`frontOrigin`).
        let! front = frontOrigin ()
        let! pm =
            ProcessManager.createWithUi
                { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                    Strategy = Some Strategy.localhost
                    // Two origins deliberately. The Manager's answers, because it is the OIDC
                    // issuer a launched session fetches discovery against; the SESSIONS are
                    // published at the door, which is the half `/open` has to wait for.
                    Public = PublicAccess.create front.Origin (doorOrigin + "/s/{id}") |> expect }
                (Some ManagerUi.tryHandle)
        front.PointAt pm.EndpointPort.Value
        let origin = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
        pm.CreateSession name "" |> expect |> ignore
        let sessionId = SessionId.create name |> expect
        let! launched = pm.Launch sessionId
        Expect.isTrue (Result.isOk launched) "the session launches"
        let close () =
            door.close ignore
            front.Close ()
        return pm, origin, mapIt, stallIt, close
    }

/// The one module script a Manager page names, resolved from the page's own address, answers
/// as JavaScript.
let private expectServedProgram (pageUrl: string) (page: string) : Async<unit> =
    async {
        let named = System.Text.RegularExpressions.Regex.Match (page, "<script type=\"module\" src=\"([^\"]+)\">")
        Expect.isTrue named.Success "the page names its program"
        let! program = TestHttp.get (resolveUrl pageUrl named.Groups.[1].Value)
        Expect.equal program.Status 200 "the Manager serves it at that address"
        Expect.stringContains (TestHttp.requiredHeader "content-type" program) "text/javascript" "as a program a browser will run"
    }

/// `/sessions/{id}/ready`: whether this deployment's front door reaches the session yet.
///
/// The question `/open`'s landing page asks before it hands the browser over, and the one it
/// used to answer by GUESSING — a `no-cors` fetch of the address, which settles for the front
/// door's 404 exactly as it settles for the session, so whoever pressed Create was redirected
/// into that 404 a beat before the mapping appeared. On a phone a `text/plain` body is not
/// even a message: it is a file called `document.txt`.
let private readinessTests =
    testList "Is the session reachable yet (Plan 11)" [
        testCaseAsync "a session the front door has not mapped yet is not ready" <|
            async {
                let! pm, baseUrl, _, _, close = managerBehindFrontDoor "ready-miss"
                let! answer = TestHttp.get (baseUrl + "/sessions/ready-miss/ready")
                Expect.equal answer.Status 503 "the session is running and its published address is not"
                do! pm.StopAll ()
                close ()
            }

        testCaseAsync "a session whose published address answers is ready" <|
            async {
                let! pm, baseUrl, mapIt, _, close = managerBehindFrontDoor "ready-hit"
                mapIt ()
                let! answer = TestHttp.get (baseUrl + "/sessions/ready-hit/ready")
                Expect.equal answer.Status 200 "the door routes to it now, so it is reachable"
                do! pm.StopAll ()
                close ()
            }

        // An address that takes the request and never answers is not ready either, and the
        // route says so inside its bound. Unbounded, it held the opening screen's poll for
        // ever, and the screen's own give-up never fired.
        testCaseAsync "a session whose published address never answers is not ready, and is told so in time" <|
            async {
                let! pm, baseUrl, _, stallIt, close = managerBehindFrontDoor "ready-stall"
                stallIt ()
                let! answer = TestHttp.get (baseUrl + "/sessions/ready-stall/ready")
                Expect.equal answer.Status 503 "the address did not answer within the bound"
                do! pm.StopAll ()
                close ()
            }

        // The downstream half of the same fault. Whatever goes wrong upstream, a browser is
        // the only thing that ever lands on `/open` — so what it lands on has to be readable
        // by one. `text/plain` reads as a download on a phone, which is how a refusal with
        // words in it reached its operator as a file called `document.txt`.
        testCaseAsync "an /open that cannot hand the browser over answers a page, not a download" <|
            async {
                let! pm = managerWithUi "open-page"
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let! missing = TestHttp.get (baseUrl + "/sessions/no-such-session/open")
                Expect.equal missing.Status 404 "an unknown session is still a 404"
                Expect.stringContains (TestHttp.requiredHeader "content-type" missing) "text/html" "and it is a page a browser can show"
                do! pm.StopAll ()
            }

        // The page a browser is looking at WHILE a session launches sits between two surfaces
        // that paint one ground, and it used to paint the browser's default instead: an inline
        // sheet that said nothing about the document, so every launch was a white page between
        // two black ones. The invariant is not a colour — it is that these pages link the SAME
        // stylesheet the Manager page does, since the ground is declared there, on `<html>`,
        // once for every surface. Asserted on the refusal page, because it is the one a test
        // can land on without a proxy in front, and both pages come from one template.
        //
        // RESOLVED from each page's own address, then fetched — not compared as text. The
        // first version of this case compared the two `href`s and passed while the page was
        // still white: the Manager page links the sheet relatively, which is right at `/` and
        // a 404 from `/sessions/{id}/open`. Equal text, different files. The link a page
        // carries is only a promise once the browser can follow it from where the page is.
        testCaseAsync "a standalone page links the stylesheet the Manager page links, and it resolves from there" <|
            async {
                let! pm = managerWithUi "open-sheet"
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let managerUrl = baseUrl + "/"
                let standaloneUrl = baseUrl + "/sessions/no-such-session/open"
                let stylesheetOf (page: string) =
                    let m = System.Text.RegularExpressions.Regex.Match (page, "<link rel=\"stylesheet\" href=\"([^\"]+)\">")
                    if m.Success then Some m.Groups.[1].Value else None
                let resolvedFrom (pageUrl: string) (page: string) =
                    stylesheetOf page |> Option.map (fun href -> resolveUrl pageUrl href)
                let! manager = TestHttp.get managerUrl
                let! standalone = TestHttp.get standaloneUrl
                let expected = resolvedFrom managerUrl manager.Body
                Expect.isSome expected "the Manager page links its stylesheet"
                let linked = resolvedFrom standaloneUrl standalone.Body
                Expect.equal linked expected "from where each page lives, both links name the same file"
                let! sheet = TestHttp.get linked.Value
                Expect.equal sheet.Status 200 "and the browser can follow it from the standalone page"
                do! pm.StopAll ()
            }

        // What a phone paints where no page is: a site added to the home screen launches as
        // a standalone app, and that app's WINDOW carries the manifest's `background_color` —
        // seen between two documents and beside the outgoing page during a back swipe. With
        // no manifest it is white, which is what a black product flashed on every navigation
        // (photographed on an iPhone, pressing Create). The invariant is that the Manager
        // DECLARES an app at all and that its ground is the product's; the colour is read
        // from the same constant the shell's manifest uses, so the two cannot drift.
        testCaseAsync "the app the Manager declares is painted in the product's ground" <|
            async {
                let! pm = managerWithUi "manager-manifest"
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let! page = TestHttp.get (baseUrl + "/")
                let linked =
                    System.Text.RegularExpressions.Regex.Match (page.Body, "<link rel=\"manifest\" href=\"([^\"]+)\">")
                Expect.isTrue linked.Success "the Manager page declares an app to install"
                let! manifest = TestHttp.get (resolveUrl (baseUrl + "/") linked.Groups.[1].Value)
                Expect.equal manifest.Status 200 "and the browser can fetch it from where the page is"
                let declared (field: string) =
                    System.Text.RegularExpressions.Regex.Match (manifest.Body, sprintf "\"%s\":\"([^\"]+)\"" field)
                    |> fun m -> if m.Success then Some m.Groups.[1].Value else None
                Expect.equal (declared "background_color") (Some "#000000") "the window it launches is the product's ground, never the default white"
                Expect.equal (declared "display") (Some "standalone") "and it launches as an app rather than a tab"
                do! pm.StopAll ()
            }

        // The screen a browser looks at while a session launches: the mark (both the intro
        // and, for a reader who declined motion, the still one), a status line a screen
        // reader is told about, and the way back — availability and the floor, not the
        // design. What the screen looks like is the browser suite's to see.
        testCaseAsync "the opening page carries the mark, an announced status, and the way back" <|
            async {
                let! pm = managerWithUi "open-screen"
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                pm.CreateSession "open-screen" "" |> expect |> ignore
                let! page = TestHttp.get (baseUrl + "/sessions/open-screen/open")
                Expect.equal page.Status 200 "a session that exists opens"
                Expect.stringContains page.Body "role=\"status\"" "the status line is announced"
                Expect.stringContains page.Body "data-mark-intro" "the intro is on the screen"
                Expect.stringContains page.Body "data-mark-static" "and the still mark, for a reader who declined motion"
                Expect.stringContains page.Body (sprintf "href=\"%s\"" (ManagerRoute.path ManagerRoute.Home)) "the way back is a link to the manager"
                do! pm.StopAll ()
            }

        // A page's program is a file of the Manager's asset set, and a module script at an
        // address that 404s — or answers at a type that is not JavaScript — is refused without
        // a word: the page paints and nothing on it moves. RESOLVED from the page's own address
        // and fetched, for the reason the stylesheet case above gives: a Manager page under
        // `/sessions/{id}/` would 404 on a link that is right at `/`.
        testCaseAsync "the Manager page's program is served from where the page is" <|
            async {
                let! pm = managerWithUi "manager-program"
                let pageUrl = sprintf "http://127.0.0.1:%d/" pm.EndpointPort.Value
                let! page = TestHttp.get pageUrl
                do! expectServedProgram pageUrl page.Body
                do! pm.StopAll ()
            }

        // The opening screen's dwell is timed from when its program runs, so the program runs
        // as the page is PARSED — inline, at the end of the body — and never as a script the
        // browser must fetch or defer first, which starts the dwell late and holds the screen
        // past the intro it waits for (`ManagerUi.openingProgram`). Every `<script>` is counted.
        testCaseAsync "the opening page's program runs as the page is parsed, not after it" <|
            async {
                let! pm = managerWithUi "opening-program"
                pm.CreateSession "opening-program" "" |> expect |> ignore
                let! page = TestHttp.get (sprintf "http://127.0.0.1:%d/sessions/opening-program/open" pm.EndpointPort.Value)
                let scripts =
                    System.Text.RegularExpressions.Regex.Matches (page.Body, "<script[^>]*>")
                    |> Seq.map (fun m -> System.Text.RegularExpressions.Regex.Replace (m.Value, " nonce=\"[^\"]+\"", " nonce"))
                    |> List.ofSeq
                Expect.equal scripts [ "<script nonce>" ] "one script, a classic inline one: no src, no module, no defer"
                do! pm.StopAll ()
            }

    ]

/// What a Manager answers one request carrying `headers`: the request-origin rule
/// (`ManagerUi.requestOrigin`) over the wire. The POST unarchives a session that is not
/// archived, a route that changes state whose acceptance (`200`) changes nothing, so the
/// only refusal it can meet is the rule's `403`. `own` is told the Manager's own origin.
let private originAnswer (method: string) (headers: string -> (string * string) list) : Async<int> =
    async {
        let! pm = managerWithUi "origin-rule"
        let record = pm.CreateSession "origin-rule" "" |> expect
        let origin = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
        let! answer =
            if method = "GET" then TestHttp.getNoStore (headers origin) (origin + "/")
            else
                TestHttp.post
                    (headers origin)
                    "application/x-www-form-urlencoded"
                    ""
                    (origin + ManagerRoute.path (ManagerRoute.Session (record.SessionId, SessionVerb.Unarchive)))
        do! pm.StopAll ()
        return answer.Status
    }

// A tailnet member's browser carries their identity on a request ANOTHER website causes, so a
// route that changes state asks where the request came from. One case per branch of the rule.
let private requestOriginTests =
    testList "The Manager's request-origin rule" [
        testCaseAsync "a POST from another site is refused" <|
            async {
                let! status = originAnswer "POST" (fun _ -> [ "sec-fetch-site", "cross-site" ])
                Expect.equal status 403 "cross-site"
            }

        testCaseAsync "a POST from a sibling origin on the same site is refused" <|
            async {
                let! status = originAnswer "POST" (fun _ -> [ "sec-fetch-site", "same-site" ])
                Expect.equal status 403 "same-site is another origin, on a tailnet another machine's"
            }

        testCaseAsync "a POST from the Manager's own page is accepted" <|
            async {
                let! status = originAnswer "POST" (fun _ -> [ "sec-fetch-site", "same-origin" ])
                Expect.equal status 200 "same-origin"
            }

        testCaseAsync "a POST the person started themselves is accepted" <|
            async {
                let! status = originAnswer "POST" (fun _ -> [ "sec-fetch-site", "none" ])
                Expect.equal status 200 "none: typed, or a bookmark"
            }

        testCaseAsync "a POST that names another origin, and no fetch site, is refused" <|
            async {
                let! status = originAnswer "POST" (fun _ -> [ "origin", "https://evil.example" ])
                Expect.equal status 403 "a foreign Origin"
            }

        testCaseAsync "a POST that names the Manager's own origin, and no fetch site, is accepted" <|
            async {
                let! status = originAnswer "POST" (fun own -> [ "origin", own ])
                Expect.equal status 200 "Origin's host and port are the request's Host"
            }

        testCaseAsync "a POST that names neither is accepted" <|
            async {
                let! status = originAnswer "POST" (fun _ -> [])
                Expect.equal status 200 "no browser sends neither; the identity header names the sender"
            }

        testCaseAsync "a POST from an opaque origin is refused" <|
            async {
                let! status = originAnswer "POST" (fun _ -> [ "origin", "null" ])
                Expect.equal status 403 "Origin: null names nobody"
            }

        testCaseAsync "a GET from another site passes the rule" <|
            async {
                let! status = originAnswer "GET" (fun _ -> [ "sec-fetch-site", "cross-site" ])
                Expect.equal status 200 "a read changes nothing"
            }
    ]

/// The half of archiving that cannot be decided purely: it stops a real child, and the
/// refusal has to hold over the wire and not just over a value.
let private archiveFlowTests =
    testList "Archiving over the process boundary" [
        testCaseAsync "archiving a running session stops its child" <|
            async {
                let! pm = managerWithUi "arch-stop"
                let id = SessionId.create "arch-stop" |> expect
                pm.CreateSession "arch-stop" "Archive me" |> expect |> ignore
                let! _ = pm.Launch id
                Expect.isTrue
                    (match (pm.TryFind id).Value.Status with ProcessManager.Running _ -> true | _ -> false)
                    "it is running before we archive it"
                let! archived = pm.Archive id
                Expect.isTrue (Result.isOk archived) "archiving succeeded"
                Expect.equal (pm.TryFind id).Value.Status ProcessManager.NotRunning "the child is gone"
                do! pm.StopAll ()
            }

        testCaseAsync "an archived session refuses to launch, and says so as a conflict" <|
            async {
                let! pm = managerWithUi "arch-refuse"
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let id = SessionId.create "arch-refuse" |> expect
                pm.CreateSession "arch-refuse" "Archive me" |> expect |> ignore
                let! archived = pm.Archive id
                Expect.isTrue (Result.isOk archived) "archived"
                // Over the wire, because the opening screen a session client's reconnect card
                // leads to sends this launch: a bookmark landing there must read as a conflict
                // it can resolve, not as the Manager having broken.
                let! refused = TestHttp.postForm "" (baseUrl + "/sessions/arch-refuse/launch")
                Expect.equal refused.Status 409 "a durable-state conflict, not a server fault"
                Expect.stringContains refused.Body "archived" "and it says why"
                do! pm.StopAll ()
            }

        testCaseAsync "unarchiving lets a session launch again" <|
            async {
                let! pm = managerWithUi "arch-back"
                let id = SessionId.create "arch-back" |> expect
                pm.CreateSession "arch-back" "Archive me" |> expect |> ignore
                let! _ = pm.Archive id
                pm.Unarchive id |> expect
                let! launched = pm.Launch id
                Expect.isTrue (Result.isOk launched) "the way back is a real way back"
                do! pm.StopAll ()
            }
    ]

// -----------------------------------------------------------------------------
// Every registry write announces itself. `createSession` used to save the record and
// tell only the MCP hub, so the session hub retained a PRE-CREATE list until the next
// launch, exit or rename — SSR rendered the new session, then the rows stream handed
// any page connecting in that window a list without it and the row vanished in front
// of whoever had just made it. Invisible to the person creating it (their page swaps
// from the POST answer, and nothing published over it) and invisible to every test
// that launched straight afterwards, because the launch published a correct list.
//
// So both halves are asserted against the HUB — what a subscriber is actually handed —
// and neither launches anything: the gap only exists before the first lifecycle event.
// -----------------------------------------------------------------------------

let private managerAlone (name: string) =
    let dataDir =
        sprintf "tests/Yession.Tests/out/.data/%s-%d" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
    ProcessManager.create
        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
            Strategy = Some Strategy.localhost }

let private registryPublishTests =
    testList "Registry writes announce themselves (UX review P0)" [
        testCaseAsync "creating a session pushes it to a subscriber already listening" <|
            async {
                let! pm = managerAlone "pub-live"
                let frames = ResizeArray<ProcessManager.SessionView list> ()
                let cancel = pm.SubscribeSessions frames.Add
                let seen = frames.Count
                pm.CreateSession "pub-live" "Published live" |> expect |> ignore
                Expect.isTrue
                    (frames
                     |> Seq.skip seen
                     |> Seq.exists (fun f -> f |> List.exists (fun v -> SessionId.value v.Record.SessionId = "pub-live")))
                    "the create itself pushed a frame carrying the new session"
                cancel.Stop ()
                do! pm.StopAll ()
            }

        testCaseAsync "a subscriber connecting after a create is handed it" <|
            async {
                let! pm = managerAlone "pub-retained"
                pm.CreateSession "pub-retained" "Published retained" |> expect |> ignore
                let mutable first : ProcessManager.SessionView list option = None
                let cancel = pm.SubscribeSessions (fun f -> if first.IsNone then first <- Some f)
                Expect.equal
                    (first |> Option.map (List.map (fun v -> SessionId.value v.Record.SessionId)))
                    (Some [ "pub-retained" ])
                    "the retained snapshot is current, not the list from before the create"
                cancel.Stop ()
                do! pm.StopAll ()
            }

        // The registry outlives the Manager; the hub does not. A restart loads the file and
        // then, until something launches, exits or writes, hands every subscriber whatever the
        // hub was CREATED with — and created empty, that was "no sessions yet" over a full
        // registry, swapped in over the page's correct server-rendered list, every morning
        // after an overnight promotion. So this boots a SECOND Manager over the first one's
        // data dir and asks nothing of it but the first frame.
        testCaseAsync "a subscriber connecting to a Manager restarted over a registry is handed it" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/pub-restart-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let boot () =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let! before = boot ()
                before.CreateSession "pub-restart" "Survives the restart" |> expect |> ignore
                do! before.StopAll ()
                let! after = boot ()
                let mutable first : ProcessManager.SessionView list option = None
                let cancel = after.SubscribeSessions (fun f -> if first.IsNone then first <- Some f)
                Expect.equal
                    (first |> Option.map (List.map (fun v -> SessionId.value v.Record.SessionId)))
                    (Some [ "pub-restart" ])
                    "the first frame after a restart is the registry the Manager loaded, not the empty hub it was born with"
                cancel.Stop ()
                do! after.StopAll ()
            }
    ]

// A session that is nothing but its readiness line (`StandIn.Session`): writes its pid to
// `ledger`, prints the line after a beat, then waits to be stopped. Enough of the spawn
// contract for the Manager's launch bookkeeping to run against, and the beat is the point —
// it is the window in which a second launch used to slip through, and a real session's window
// is seconds wide. The ledger is the only witness that can count: the Manager's own view
// holds ONE child per session by construction, which is exactly why it could not see the
// other.
let private stubSession (ledger: string) (readiness: StandIn.Readiness) =
    StandIn.command (StandIn.Session (ledger, readiness))

let private exitBeforeReady = StandIn.ExitAfter (200, 3)

/// The pids the ledger saw — and, whatever the assertion says next, none of them left
/// running: an orphan holds the suite's stdout open and turns a red case into a hang.
let private spawnedChildren (ledger: string) : int list =
    let pids =
        if Fs.exists ledger then
            (Fs.readText ledger).Split '\n'
            |> Array.filter (fun l -> l.Trim().Length > 0)
            |> Array.map int
            |> List.ofArray
        else []
    for pid in pids do
        try sigkill pid with _ -> ()
    pids

let private managerOfStubsWith
    (name: string)
    (readiness: StandIn.Readiness)
    (configure: ProcessManager.Options -> ProcessManager.Options)
    =
    let dataDir =
        sprintf "tests/Yession.Tests/out/.data/%s-%d" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
    Fs.ensureDir dataDir
    let ledger = dataDir + "/spawned"
    async {
        let! pm =
            ProcessManager.create
                (configure
                    { ProcessManager.Options.defaults dataDir nodePath (stubSession ledger readiness) with
                        Strategy = Some Strategy.localhost })
        return pm, ledger
    }

let private managerOfStubs (name: string) (readiness: StandIn.Readiness) =
    managerOfStubsWith name readiness id

let private launchOnceTests =
    testList "One session, one child (the launch in flight)" [
        // The guard used to read `children`, which is written only when the spawn RESOLVES,
        // so two launches that both read it empty both spawned: two children for one
        // session, one of them forgotten by the Manager and running on with its own port
        // and its own OIDC registration. The second asker is not refused for it — it wanted
        // the session up, and it is coming up — it is handed the same outcome.
        testCaseAsync "two launches in flight at once spawn one child, and both askers get its port" <|
            async {
                let! pm, ledger = managerOfStubs "launch-once" (StandIn.ReadyAfter 300)
                let record = pm.CreateSession "launch-once" "Launch once" |> expect
                let! first = pm.Launch record.SessionId |> Async.StartChild
                let! second = pm.Launch record.SessionId |> Async.StartChild
                let! a = first
                let! b = second
                do! pm.StopAll ()
                let spawned = spawnedChildren ledger
                Expect.isTrue (Result.isOk a) (sprintf "the launch succeeded: %A" a)
                Expect.equal b a "one outcome, told to both"
                Expect.equal (List.length spawned) 1 (sprintf "one child spawned, not %A" spawned)
            }

        // The launch is what is timed, not the asking: a joiner waits on the same spawn, so
        // counting it again would report two launches where one process started.
        testCaseAsync "a launch two askers joined is timed once, as ready, for at least as long as the child took" <|
            async {
                let timings = ResizeArray<Telemetry.Timing * TimeSpan> ()
                let! pm, ledger =
                    managerOfStubsWith "launch-timed" (StandIn.ReadyAfter 300) (fun options ->
                        { options with OnTiming = fun timing took -> timings.Add (timing, took) })
                let record = pm.CreateSession "launch-timed" "Launch timed" |> expect
                let! first = pm.Launch record.SessionId |> Async.StartChild
                let! second = pm.Launch record.SessionId |> Async.StartChild
                let! a = first
                let! _ = second
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.isTrue (Result.isOk a) (sprintf "the launch succeeded: %A" a)
                match List.ofSeq timings with
                | [ timing, took ] ->
                    Expect.equal timing (Telemetry.Timing.SessionLaunch true) "one launch, and it came up"
                    // The child holds its readiness line for 300ms, so the wait cannot be
                    // shorter. No upper bound: how long a process takes to start is the box's.
                    Expect.isTrue (took >= TimeSpan.FromMilliseconds 300.0) (sprintf "the wait for the readiness line, not %A" took)
                | other -> failwithf "one launch is one timing, not %A" other
            }

        testCaseAsync "a launch that fails is timed as failed" <|
            async {
                let timings = ResizeArray<Telemetry.Timing> ()
                let! pm, ledger =
                    managerOfStubsWith "launch-fail-timed" exitBeforeReady (fun options ->
                        { options with OnTiming = fun timing _ -> timings.Add timing })
                let record = pm.CreateSession "launch-fail-timed" "Launch fail timed" |> expect
                let! launched = pm.Launch record.SessionId
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.isTrue (Result.isError launched) "the launch failed"
                Expect.equal (List.ofSeq timings) [ Telemetry.Timing.SessionLaunch false ] "and its wait is recorded as a failed launch"
            }

        testCaseAsync "a launch that fails fails everyone who joined it, and spawned once" <|
            async {
                // A child that exits before its readiness line: the launch settles as an
                // error, and the joiner must hear the same rather than wait for ever.
                let! pm, ledger = managerOfStubs "launch-fail" exitBeforeReady
                let record = pm.CreateSession "launch-fail" "Launch fail" |> expect
                let! first = pm.Launch record.SessionId |> Async.StartChild
                let! second = pm.Launch record.SessionId |> Async.StartChild
                let! a = first
                let! b = second
                Expect.isTrue (Result.isError a) "the launcher was told it failed"
                Expect.equal b a "and so was the joiner, in the same words"
                Expect.equal (List.length (spawnedChildren ledger)) 1 "one child spawned for the two of them"
                // And the slot is free again: a later launch is a launch, not a join of
                // something that is over.
                match! pm.Launch record.SessionId with
                | Error _ -> Expect.equal (List.length (spawnedChildren ledger)) 2 "the next launch spawned again"
                | Ok _ -> failwith "this child never becomes ready"
                do! pm.StopAll ()
            }
    ]

// --- A launch of a session that goes wrong -----------------------------------------------------

/// How the launch rehearsal (`LaunchRehearsalMain.fs`) ended, and what it wrote: the failure
/// of the launch. The rehearsal makes `launch` in a process of its own, over a data directory
/// of this case.
let private rehearsedLaunch (launch: LaunchRehearsal.Launch) : Async<Rehearsal.Ending> =
    let dataDir =
        sprintf
            "tests/Yession.Tests/out/.data/launch-%s-%d"
            (LaunchRehearsal.Launch.argument launch)
            (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
    Fs.ensureDir dataDir
    Rehearsal.run
        "LaunchRehearsalMain.js"
        [ LaunchRehearsal.Launch.argument launch; Node.Api.path.resolve dataDir ]

/// The Manager of the rehearsal answered the launch with a failure, and is still there to
/// leave with its own code (`LaunchRehearsal.Answered`). Code 0 is not that code: Node gives
/// it to a program that had nothing left to do.
let private answered (ending: Rehearsal.Ending) : unit =
    Expect.equal
        (ending.Code, ending.Signal)
        (Some LaunchRehearsal.Answered, None)
        "the launch answered with a failure, and its process is still there to leave with its own code"

/// The two cases for one program that the system does not run. `named` is that program in
/// the name of a case, and `cause` is the code that the system gives.
let private noRunOf (program: LaunchRehearsal.Program) (named: string) (cause: string) =
    [ testCaseAsync (sprintf "a launch of %s fails, and its Manager is still there" named) <| async {
          let! ending = rehearsedLaunch (LaunchRehearsal.Of program)
          answered ending
      }

      testCaseAsync (sprintf "the failure of a launch of %s names the program and the cause" named) <| async {
          let! ending = rehearsedLaunch (LaunchRehearsal.Of program)
          let path = LaunchRehearsal.Program.path program
          Expect.isTrue
              (ending.Said.Contains path && ending.Said.Contains cause)
              (sprintf "the failure holds '%s' and '%s'. The rehearsal wrote: '%s'" path cause (ending.Said.Trim ()))
      } ]

/// What Node says when it refuses the name of a program. Node throws that from the spawn and
/// makes no child, so the suite can ask in its own process.
let private refusalOfNode (program: string) : string =
    let refusal =
        try
            let child =
                ChildProcesses.spawn
                    program
                    []
                    { Cwd = None
                      Env = ChildEnv.Replacing Map.empty
                      Streams = { Stdin = Stdio.Ignore; Stdout = Stdio.Ignore; Stderr = Stdio.Ignore }
                      Detached = false }
            // Node made a child after all. An `error` of that child that nobody hears would
            // end the suite.
            ChildProcessStreams.onError child ignore
            None
        with thrown ->
            Some thrown.Message
    match refusal with
    | Some said -> said
    | None -> failwithf "Node did not refuse the name of the program, so this case has no sentence of Node to look for"

/// A session whose program does not run is a launch that failed, and nothing more. Node
/// says such a spawn in one of two ways (`LaunchRehearsal.Program`), and each took more than
/// the launch with it. An `error` that nobody heard ended the Manager, and each session of
/// that Manager with it. A throw from the spawn went to the first asker, and the launch
/// stayed in flight: each later asker joined a launch that never ended.
let private launchOfNoRunTests =
    testList "A launch of a session whose program does not run" [
        yield! noRunOf LaunchRehearsal.NotThere "a program that is not there" "ENOENT"
        yield! noRunOf LaunchRehearsal.ThroughAFile "a program whose path goes through a file" "ENOTDIR"

        // Node refuses this name with a sentence of its own and a code that says little
        // (`ERR_INVALID_ARG_VALUE`). The failure of the launch keeps the sentence.
        testCaseAsync "the failure of a launch of a program whose name Node refuses holds what Node said" <| async {
            let said = refusalOfNode (LaunchRehearsal.Program.path LaunchRehearsal.NotAName)
            let! ending = rehearsedLaunch (LaunchRehearsal.Of LaunchRehearsal.NotAName)
            Expect.isTrue
                (ending.Said.Contains said)
                (sprintf "the failure holds the sentence of Node, '%s'. The rehearsal wrote: '%s'" said (ending.Said.Trim ()))
        }
    ]

/// The deadline of a launch is for a session that is still there. A session that ended
/// before it was ready has its failure, and once its deadline stayed all the same. It held
/// the process of the launch until its time. Then it sent the signal for a report to a pid
/// that was gone, which the system can give to a different process.
///
/// The rehearsal makes that launch alone, with a deadline that is far away, and does not ask
/// for its own end. With no deadline left it ends by itself, with its own code. With the
/// deadline left it is still there at its cap, and leaves with the code of the cap
/// (`Rehearsal.Capped`), long before the deadline.
let private launchThatEndedEarlyTests =
    testList "A launch of a session that ended before it was ready" [
        testCaseAsync "the launch keeps no deadline, so a process that made only that launch ends by itself" <| async {
            let! ending = rehearsedLaunch LaunchRehearsal.EndsBeforeReady
            Expect.equal
                (ending.Code, ending.Signal)
                (Some LaunchRehearsal.Answered, None)
                "the rehearsal got the failure of the launch and ended by itself: nothing of the launch held it"
        }
    ]

/// A Manager with its management endpoint up over stub sessions, and a session in it already
/// running. The stub reports port 1, so the address `/open` names is known in advance.
let private runningBehindUi (name: string) =
    let dataDir =
        sprintf "tests/Yession.Tests/out/.data/%s-%d" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
    Fs.ensureDir dataDir
    let ledger = dataDir + "/spawned"
    async {
        let! pm =
            ProcessManager.createWithUi
                { ProcessManager.Options.defaults dataDir nodePath (stubSession ledger (StandIn.ReadyAfter 0)) with
                    Strategy = Some Strategy.localhost }
                (Some ManagerUi.tryHandle)
        let record = pm.CreateSession name "" |> expect
        let! launched = pm.Launch record.SessionId
        Expect.isTrue (Result.isOk launched) (sprintf "the stub launched: %A" launched)
        let openUrl =
            sprintf "http://127.0.0.1:%d%s" pm.EndpointPort.Value (ManagerRoute.path (ManagerRoute.OpenSession record.SessionId))
        return pm, ledger, openUrl
    }

// `/open` on a session that is already up. The opening screen covers a launch and a front
// door's mapping appearing; a running session has both, so the screen would only be a
// delay — the answer is where the screen would have sent the browser, at once.
let private openRunningTests =
    testList "Opening a session that is already running" [
        // The shell, not `/login` in front of it: the shell signs itself in, so a sign-in
        // entry would only be one more hop before anything paints (`ManagerUi.openingPage`).
        testCaseAsync "/open on a running session answers 303 straight to its shell, not its sign-in" <|
            async {
                let! pm, ledger, openUrl = runningBehindUi "open-running"
                let! answer = TestHttp.getUnredirected [] openUrl
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.equal
                    (answer.Status, TestHttp.header "location" answer)
                    (303, Some "http://127.0.0.1:1/")
                    "a redirect to the session's shell, with no screen and no sign-in in front of it"
            }

        // What makes the URL safe to keep clicking: asking for a session that is up is not
        // asking for it to be started again.
        testCaseAsync "/open on a running session does not relaunch it" <|
            async {
                let! pm, ledger, openUrl = runningBehindUi "open-again"
                let! _ = TestHttp.getUnredirected [] openUrl
                do! pm.StopAll ()
                Expect.equal (List.length (spawnedChildren ledger)) 1 "one child, spawned by the launch before /open"
            }
    ]

/// A Manager with its management endpoint up over stub sessions, and a session in it that has
/// never run: what `/open` meets when it has a launch to start.
///
/// The launch timeout is the case's to set: a launch that never comes up is joined by
/// `StopAll`, so it is also how long that case's teardown takes.
let private stoppedBehindUi (name: string) (launchTimeoutMs: int) (readiness: StandIn.Readiness) =
    let dataDir =
        sprintf "tests/Yession.Tests/out/.data/%s-%d" name (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
    Fs.ensureDir dataDir
    let ledger = dataDir + "/spawned"
    async {
        let! pm =
            ProcessManager.createWithUi
                { ProcessManager.Options.defaults dataDir nodePath (stubSession ledger readiness) with
                    Strategy = Some Strategy.localhost
                    LaunchTimeoutMs = launchTimeoutMs }
                (Some ManagerUi.tryHandle)
        let record = pm.CreateSession name "" |> expect
        let at (route: ManagerRoute) = sprintf "http://127.0.0.1:%d%s" pm.EndpointPort.Value (ManagerRoute.path route)
        return pm, ledger, record.SessionId, at
    }

/// A child that never prints its readiness line: a launch that stays in flight for as long as
/// a case needs it to, which is what a slow boot looks like from the Manager.
let private neverReady = StandIn.NeverReady

// `/open` on a session that is not running. It changes nothing: a GET is what an `<img>` on
// any website can cause, so it answers the opening screen, and the screen's program asks for
// the launch by POST. The launch's progress is read afterwards, from the readiness route; the
// cases below start one the way the launch route does, without waiting for it (`pm.Start`).
let private openStoppedTests =
    testList "Opening a session that is not running yet" [
        testCaseAsync "/open on a stopped session answers its screen and leaves the session stopped" <|
            async {
                let! pm, ledger, sessionId, at = stoppedBehindUi "open-early" 3000 neverReady
                let! answer = TestHttp.get (at (ManagerRoute.OpenSession sessionId))
                let status = (pm.TryFind sessionId).Value.Status
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.equal (answer.Status, status) (200, ProcessManager.NotRunning) "the screen, and no launch behind it"
            }

        testCaseAsync "while the launch is in flight, readiness says to keep waiting without spending the wait" <|
            async {
                let! pm, ledger, sessionId, at = stoppedBehindUi "ready-launching" 3000 neverReady
                pm.Start sessionId |> expect
                let! ready = TestHttp.get (at (ManagerRoute.SessionReady sessionId))
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.equal ready.Status 202 "accepted: the launch is under way, and bounded by the Manager"
            }

        // The answer used to be the `/open` response itself — a problem page. That response
        // has gone out before the launch fails now, so the failure has to be somewhere the
        // screen can still read it, or it reaches nobody and the screen waits out its bound
        // to report the wrong reason.
        testCaseAsync "a launch that fails is the readiness route's answer, with its reason" <|
            async {
                let! pm, ledger, sessionId, at = stoppedBehindUi "ready-failed" 15_000 exitBeforeReady
                pm.Start sessionId |> expect
                do! waitUntil "the launch to have failed" (fun () ->
                        match (pm.TryFind sessionId).Value.Status with
                        | ProcessManager.LaunchFailed _ -> true
                        | _ -> false)
                let! ready = TestHttp.get (at (ManagerRoute.SessionReady sessionId))
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.equal
                    (ready.Status, ready.Body.Contains "exited before ready")
                    (500, true)
                    (sprintf "a refusal that says why: %d %s" ready.Status ready.Body)
            }

        testCaseAsync "a failed launch is forgotten when the next one starts" <|
            async {
                let! pm, ledger, sessionId, at = stoppedBehindUi "failed-then-again" 15_000 exitBeforeReady
                let! _ = pm.Launch sessionId
                pm.Start sessionId |> expect
                let status = (pm.TryFind sessionId).Value.Status
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.equal status ProcessManager.Launching "the new attempt, not the old failure"
            }

        // A launch that missed its deadline used to be SIGKILLed with nothing recorded: the
        // session had printed nothing, the Manager logged nothing, and the one process that
        // knew what it was waiting on was the one just killed. The reason now names a
        // directory, and the child's Node report is in it.
        testCaseAsync "a launch that misses its deadline leaves a report of what it was waiting on" <|
            async {
                let! pm, ledger, sessionId, _ = stoppedBehindUi "timeout-report" 1_000 neverReady
                pm.Start sessionId |> expect
                let reason = ref ""
                do! waitUntil "the launch to have timed out" (fun () ->
                        match (pm.TryFind sessionId).Value.Status with
                        | ProcessManager.LaunchFailed why ->
                            reason.Value <- why
                            true
                        | _ -> false)
                let marker = "diagnostics in "
                let at = reason.Value.IndexOf marker
                let directory = if at < 0 then "" else reason.Value.Substring (at + marker.Length)
                let reported () =
                    directory.Length > 0
                    && Fs.exists directory
                    && TestFiles.entries directory |> List.exists (fun name -> name.StartsWith "report.")
                // The report needs a turn of the child's loop before the kill; give it that.
                do! waitUntilWithin 10_000 "the report to land" reported |> Async.Catch |> Async.Ignore
                let found = reported ()
                do! pm.StopAll ()
                spawnedChildren ledger |> ignore
                Expect.isTrue found (sprintf "a Node report in the directory the reason names: %s" reason.Value)
            }
    ]

/// The floor under every address the Manager does not claim.
///
/// A browser that follows a stale bookmark or mistypes a path is holding a DOCUMENT, and the
/// bare `text/plain` this used to fall through to is one with no viewport meta, no rail and no
/// way back — a phone renders it at 980px, zoomed out, with nothing to press. What decides is
/// what the request ASKED FOR rather than what its path looks like, so both halves are pinned:
/// the reader that accepts HTML gets a page, and the one that does not still gets the line it
/// reads. Neither launches anything — an unclaimed path is answered before any session exists.
let private unroutedTests =
    testList "An address the Manager does not claim" [
        testCaseAsync "a browser navigating to one is answered with a page, and a way back" <|
            async {
                let! pm = managerWithUi "unrouted-page"
                let at = sprintf "http://127.0.0.1:%d/not-a-route" pm.EndpointPort.Value
                let! answer = TestHttp.getNoStore [ "accept", "text/html" ] at
                do! pm.StopAll ()
                Expect.equal answer.Status 404 "the status the address deserves"
                Expect.stringContains
                    (TestHttp.requiredHeader "content-type" answer)
                    "text/html"
                    "a document, because a browser handed text/plain may not show it at all"
                Expect.stringContains
                    answer.Body
                    (sprintf "href=\"%s\"" (ManagerRoute.path ManagerRoute.Home))
                    "and the way back to the page that can do something about it"
            }

        testCaseAsync "anything else is answered with the line its reader reads" <|
            async {
                let! pm = managerWithUi "unrouted-line"
                let at = sprintf "http://127.0.0.1:%d/not-a-route" pm.EndpointPort.Value
                let! answer = TestHttp.getNoStore [ "accept", "application/json" ] at
                do! pm.StopAll ()
                Expect.equal answer.Status 404 "the same status"
                Expect.stringContains
                    (TestHttp.requiredHeader "content-type" answer)
                    "text/plain"
                    "no page for a reader that never asked for one"
            }
    ]

let private uiFlowTests =
    testList "Management UI flow (Step 25)" [
        testCaseAsync "create -> launch -> open -> stop -> resume -> crash, all over the management endpoint, with live status pushed on the rows stream" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/ui-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.createWithUi
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                        (Some ManagerUi.tryHandle)
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value

                // The page serves, self-contained.
                let! page = Interop.getText (baseUrl + "/") |> Interop.awaitPromise
                Expect.isTrue (page.Contains Dom.Manager.createSession) "the create form is served"
                // Fetch the stylesheet the PAGE names rather than a path spelled here: it is
                // addressed by a digest of its own bytes, so a hardcoded URL would be a second
                // spelling of it, wrong the moment the stylesheet changes. Following the link
                // is also the stronger assertion — it proves the page and the route agree.
                // Resolved from the page's own address, as a browser would, rather than
                // re-anchored here: how the page spells the link is the page's business.
                let styleSheetLink =
                    System.Text.RegularExpressions.Regex.Match(page, "href=\"([^\"]+/app\\.css)\"")
                Expect.isTrue styleSheetLink.Success "the page names a stylesheet"
                let! css = Interop.getText (resolveUrl (baseUrl + "/") styleSheetLink.Groups.[1].Value) |> Interop.awaitPromise
                Expect.isTrue (css.Length > 500) "the shared local stylesheet serves from the endpoint (no CDN)"

                // Create over the form endpoint. The answer is where the session now IS —
                // creating one is asking to work in it, and `/open` is the stable route that
                // launches it and lands you there. Not followed here: this case still wants
                // it stopped, and what /open does with it is /open's own case below.
                let! created = postFormHere (baseUrl + "/sessions") "id=ui-1&name=UI+One"
                Expect.equal created.Status 303 "creating hands the browser onward, rather than a table to look at"
                Expect.equal (TestHttp.requiredHeader "location" created) "/sessions/ui-1/open" "onward is the session's stable open route"
                let! duplicate = postFormHere (baseUrl + "/sessions") "id=ui-1&name=Again"
                Expect.equal duplicate.Status 400 "duplicates are rejected"

                // Launch from the UI; the fragment reflects it and the child REALLY serves.
                let! launched = TestHttp.postForm "" (baseUrl + "/sessions/ui-1/launch")
                let row = launched.Body
                Expect.isTrue (row.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusRunning)) "the row shows running"
                let sessionPort =
                    match (pm.TryFind (SessionId.create "ui-1" |> expect)).Value.Status with
                    | ProcessManager.Running (port, _, _) -> port
                    | other -> failwithf "expected Running, got %A" other
                Expect.isTrue (row.Contains "href=\"/sessions/ui-1/open\"") "the row's way in is the stable open route, not the port"
                let! shell = Interop.getText (sprintf "http://127.0.0.1:%d/" sessionPort) |> Interop.awaitPromise
                Expect.isTrue (shell.Contains (Dom.sessionMetaName + "\" " + Dom.attr "content" "ui-1")) "the opened session serves its shell"

                // Live status, pushed: the rows stream's first frame is the current table (the
                // hub's retained snapshot), so a page that just loaded agrees without polling.
                let tables = ResizeArray<string> ()
                let cancelRows = Sse.subscribe (baseUrl + "/sessions/rows") [] tables.Add
                do! waitUntil "the rows snapshot" (fun () -> tables.Count > 0)
                Expect.isTrue
                    (tables.[0].Contains (Dom.attr Dom.Manager.status Dom.Manager.statusRunning))
                    "the snapshot table shows the running session"

                // Stop, resume — each transition pushes a fresh table on the open stream.
                let beforeStop = tables.Count
                let! stopped = TestHttp.postForm "" (baseUrl + "/sessions/ui-1/stop")
                Expect.isTrue (stopped.Body.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusStopped)) "stopped from the UI"
                do! waitUntil "the stop frame" (fun () ->
                        tables
                        |> Seq.skip beforeStop
                        |> Seq.exists (fun t -> t.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusStopped)))
                let beforeResume = tables.Count
                let! resumed = TestHttp.postForm "" (baseUrl + "/sessions/ui-1/launch")
                Expect.isTrue (resumed.Body.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusRunning)) "resume is just launch"
                do! waitUntil "the resume frame" (fun () ->
                        tables
                        |> Seq.skip beforeResume
                        |> Seq.exists (fun t -> t.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusRunning)))

                // A crash reaches the page as EXITED, in the frame the exit itself pushes: the
                // Manager records the exit code before announcing it, so a subscriber that
                // renders on the frame never shows a crash as a plain stop.
                let crashPid =
                    match (pm.TryFind (SessionId.create "ui-1" |> expect)).Value.Status with
                    | ProcessManager.Running (_, pid, _) -> pid
                    | other -> failwithf "expected Running before the crash, got %A" other
                let beforeCrash = tables.Count
                let exited = pm.WaitForExit (SessionId.create "ui-1" |> expect)
                sigkill crashPid
                do! exited
                do! waitUntil "the crash frame" (fun () ->
                        tables
                        |> Seq.skip beforeCrash
                        |> Seq.exists (fun t -> t.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusExited)))
                cancelRows.Stop ()

                do! pm.StopAll ()
            }

        // Plan 11's stable way back in. A session's own address changes on every relaunch,
        // and under idle reaping that is routine — so this route, on the Manager's fixed
        // port, is what a bookmark and the client's reconnect offer point at.
        testCaseAsync "the launch the opening screen sends starts a stopped session, and readiness names its address" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/open-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.createWithUi
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                        (Some ManagerUi.tryHandle)
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let sessionId = SessionId.create "open-1" |> expect

                // Registered in-process: creating over the form endpoint now LANDS you in the
                // session, and what this case is about is `/open` finding one stopped.
                pm.CreateSession "open-1" "Open One" |> expect |> ignore

                // Stopped: the screen `/open` answers has to launch it before there is any
                // address to give, and it launches by POST (`openingProgram`).
                Expect.equal (pm.TryFind sessionId).Value.Status ProcessManager.NotRunning "created, not launched"
                let! _ = TestHttp.postForm "" (baseUrl + "/sessions/open-1/launch")
                let launchedPort () =
                    match (pm.TryFind sessionId).Value.Status with
                    | ProcessManager.Running (port, _, _) -> Some port
                    | _ -> None
                do! waitUntilWithin 20_000 "the launch to have started it" (fun () -> (launchedPort ()).IsSome)
                // Its shell, the one way into a session: the shell signs itself in. The
                // landing page is sent before the launch has a port, so the address arrives
                // as the readiness route's answer.
                let! ready = TestHttp.get (baseUrl + "/sessions/open-1/ready")
                Expect.equal
                    ready.Body
                    (sprintf "http://127.0.0.1:%d/" (launchedPort ()).Value)
                    "the landing page is told the session's shell"

                // What /open does with a session that is ALREADY running is its own pair of
                // cases (`openRunningTests`): a redirect, and not a relaunch.

                // An unknown session is a 404, not a launch attempt.
                let! missing = TestHttp.get (baseUrl + "/sessions/nope-nope/open")
                Expect.equal missing.Status 404 "unknown sessions are not created by asking to open them"

                // An id that could not BE a session's is a 400 that says what one is — not a
                // 404, which reads as "no such session" to someone who mistyped one.
                let! malformed = TestHttp.get (baseUrl + "/sessions/-nope/open")
                Expect.equal malformed.Status 400 "a malformed id is refused, not looked up"
                Expect.stringContains malformed.Body "-nope is not a session id" "and the answer names the id and the rule"

                do! pm.StopAll ()
            }
    ]

// -----------------------------------------------------------------------------
// Plan 11 — reaping across the process boundary.
//
// `Reaper.plan` is unit-tested over virtual time and `POST /control/activity` has a codec
// test, but neither can see the thing that actually broke: a session reports from inside
// its own boot, so its first report reaches the Manager BEFORE `Spawn.launch` resolves.
// The Manager recorded the launch after that, dropped the early report, and reaped a
// session that had reported as `never-reported` — the reap was right and its reason was a
// lie. Only a real child process shows that, so this is the one E2E the feature needs.
// -----------------------------------------------------------------------------

let private reapingTests =
    testList "Idle reaping over the process boundary (Plan 11)" [
        testCaseAsync "an idle session is reaped for the RIGHT reason, and comes back at the same address" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/reap-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                // Every lifecycle event the Manager emits, so the reap's REASON is read from
                // the telemetry that operators read, not inferred from the session being gone.
                let events = ResizeArray<string * (string * Telemetry.AttributeValue) list> ()
                // The Manager must actually ANSWER on the origin it declares, because a
                // launched session fetches OIDC discovery against it (Plan 10). Declaring one
                // it does not answer on fails the launch, not the assertion. So the origin is
                // one bound before the Manager is, standing in front of it (`frontOrigin`).
                let! front = frontOrigin ()
                let origin = front.Origin
                // The idle window passes when the case turns this, not three real seconds and
                // a sweep later.
                let clock = virtualClock (DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
                let! pm =
                    ProcessManager.createWithUi
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Clock = clock.Clock
                            Strategy = Some Strategy.localhost
                            // Path-mounted: a session's address is derived from its ID, so it
                            // is the same string before and after a reap however the OS
                            // reassigns ports. That is the guarantee that replaced pinning.
                            Public = PublicAccess.create origin (origin + "/s/{id}") |> expect
                            IdleTimeout = Some (TimeSpan.FromSeconds 3.0)
                            OnEvent = fun name attrs -> lock events (fun () -> events.Add (name, attrs)) }
                        (Some ManagerUi.tryHandle)
                front.PointAt pm.EndpointPort.Value
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value
                let sessionId = SessionId.create "reap-1" |> expect
                pm.CreateSession "reap-1" "Reap One" |> expect |> ignore

                // The address this deployment publishes for the session, before it has ever
                // run: derived from the id alone, which is why it needs no port to compute.
                let address () = (PublicAccess.sessionAddress sessionId 0 pm.Public).Url
                Expect.equal (address ()) (origin + "/s/reap-1") "addressed by id, not by port"

                let! launched = pm.Launch sessionId
                Expect.isTrue (Result.isOk launched) "the session launches"

                // Nobody connects, so it is idle from the moment it boots, and says so from
                // inside that boot. The clock turns only once the Manager has heard it: the
                // report is not awaited before the readiness line, so it can land after
                // `Launch` returns, and a sweep ahead of it would reap for the wrong reason
                // because the case raced, not because the Manager did.
                do! waitUntil "the session's first activity report" (fun () ->
                        lock events (fun () -> events |> Seq.exists (fun (name, _) -> name = "session reporting activity")))
                clock.Advance (TimeSpan.FromMinutes 1.0)
                do! waitUntil "the idle session to be reaped" (fun () ->
                        match (pm.TryFind sessionId).Value.Status with
                        | ProcessManager.NotRunning -> true
                        | _ -> false)

                // THE assertion. `idle` means the session's report crossed the control
                // channel and was recorded against this launch; `never-reported` would mean
                // it was dropped — which is exactly what used to happen, and which no unit
                // test can see because it is an ordering fact about two processes.
                let reason =
                    lock events (fun () ->
                        events
                        |> Seq.filter (fun (name, _) -> name = "session exited")
                        |> Seq.tryLast
                        |> Option.bind (fun (_, attrs) ->
                            attrs
                            |> List.tryPick (function
                                | "yession.session.stop_reason", Telemetry.AttributeValue.String reason -> Some reason
                                | _ -> None)))
                Expect.equal reason (Some "idle") "a session that reports must be reaped as idle, never as never-reported"

                // And the way back returns it to the SAME address. This is the property that
                // replaced port pinning: the browser partitions storage by origin, so an
                // address that survives a reap is what lets a client keep what it wrote.
                // Under a `{id}` template that holds by construction rather than by
                // bookkeeping — the address never mentioned the port to begin with.
                let! _ = TestHttp.postForm "" (baseUrl + "/sessions/reap-1/launch")
                do! waitUntilWithin 20_000 "the launch to have relaunched it" (fun () ->
                        match (pm.TryFind sessionId).Value.Status with
                        | ProcessManager.Running _ -> true
                        | _ -> false)
                // Running again, so `/open` now answers with where it is.
                let! reopened = TestHttp.getUnredirected [] (baseUrl + "/sessions/reap-1/open")
                Expect.isTrue
                    ((TestHttp.requiredHeader "location" reopened).StartsWith (origin + "/s/reap-1/"))
                    "reopening lands on the address the reaped session had"
                Expect.equal (address ()) (origin + "/s/reap-1") "and it is unchanged by the reap"

                do! pm.StopAll ()
                front.Close ()
            }
    ]

// -----------------------------------------------------------------------------
// Step 27/28 — the composition E2E: the SHIPPED npm bundles (`dist/npm/manager.js`
// + `session.js`, produced by `dotnet fsi tasks.fsx` inside `verify`), composed for
// real — the packaged manager spawns the packaged session,
// the management UI drives them, a real WebRTC client talks to the child, the
// control RPC exercises authority, and crash-resume + a manager restart preserve
// everything. This is what gates a release.
// -----------------------------------------------------------------------------

// Run the packaged manager bundle on this Node, pointing it at the packaged session
// bundle (what the `yession` bin shim does in an install). `--auth localhost` mirrors a
// single-machine operator's choice — the shipped default (`none`) denies everything.
//
// `args` and `env` are both here because the shipped bin reads both: what this Manager
// decides is argv, what its children inherit is the environment. `YESSION_SPAWN_MAIN` is
// on the env side for the same reason it is in the real shim — packaging tells the Manager
// where the packaged session bundle is; an operator does not. It goes first, so an `env`
// that names it too is the one that wins.
let private spawnBundle (managerJs: string) (args: string list) (env: (string * string) list) (sessionJs: string) : Node.ChildProcess.ChildProcess =
    ChildProcesses.spawn
        Node.Api.``process``.execPath
        (managerJs :: "--auth" :: "localhost" :: args)
        { Cwd = None
          Env = ChildEnv.Adding (Map.ofList (("YESSION_SPAWN_MAIN", sessionJs) :: env))
          Streams = { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Inherit }
          Detached = false }

/// A running packaged manager: its two announced URLs and a kill that resolves once
/// the process is gone.
type private PackagedManager =
    { SessionUrl : string
      UiUrl : string
      Shutdown : unit -> Async<unit> }

let private startPackagedManager (args: string list) (env: (string * string) list) : Async<PackagedManager> =
    Async.FromContinuations (fun (cont, econt, _) ->
        let child = spawnBundle "dist/npm/manager.js" args env "dist/npm/session.js"
        let mutable sessionUrl = None
        let mutable uiUrl = None
        let mutable settled = false
        let urlIn (line: string) =
            let m = System.Text.RegularExpressions.Regex.Match (line, "http://[0-9.:]+/")
            if m.Success then Some m.Value else None
        ChildProcessStreams.onExit child (fun _ ->
            if not settled then
                settled <- true
                econt (Exception "packaged manager exited before announcing its endpoints"))
        // A missing/unrunnable binary is a loud test failure, not a crashed runner.
        ChildProcessStreams.onError child (fun e ->
            if not settled then
                settled <- true
                econt (Exception (sprintf "packaged manager failed to start: %s" (StreamError.describe e))))
        let mutable buffer = ""
        Readables.text (ChildProcessStreams.stdout child) (fun chunk ->
            buffer <- buffer + chunk
            let parts = buffer.Split '\n'
            buffer <- parts.[parts.Length - 1]
            for line in parts.[0 .. parts.Length - 2] do
                if line.Contains "launched at" then sessionUrl <- urlIn line
                if line.Contains "management UI at" then uiUrl <- urlIn line
                match sessionUrl, uiUrl, settled with
                | Some s, Some u, false ->
                    settled <- true
                    cont
                        { SessionUrl = s
                          UiUrl = u
                          Shutdown =
                            fun () ->
                                Async.FromContinuations (fun (kcont, _, _) ->
                                    ChildProcessStreams.onExit child (fun _ -> kcont ())
                                    ChildProcesses.signal child "SIGKILL" |> ignore) }
                | _ -> ()))

/// Which port the launched child answers on, read off the row's OPEN LINK.
///
/// It used to be scraped from `port 8199 · pid 42`, which was a diagnostic line and is gone
/// (the summary has that column now). The link is the better source and always was: it is
/// the row's actual promise — press it and you reach this session — so a row whose href
/// named the wrong port would be broken for a person, not just for this test.
/// Which port a RUNNING session answers on, read off where `/open` redirects — the one place
/// the Manager spells a session's address to a browser. A row never does: its name links to
/// `/open` itself, so that a relaunch cannot break the link.
let private portOfOpen (openUrl: string) : Async<int> =
    async {
        let! reply = TestHttp.getUnredirected [] openUrl
        let location = TestHttp.requiredHeader "location" reply
        let m = System.Text.RegularExpressions.Regex.Match (location, "^http://127\\.0\\.0\\.1:(\\d+)/")
        if m.Success then return int m.Groups.[1].Value else return failwithf "/open named no session address: %d %s" reply.Status location
    }

let private compositionTests =
    testList "Executable composition (Step 27/28)" [
        testCaseAsync "the shipped npm bundles compose: manage, message, authority, crash-resume, manager restart" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/composed-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let args = [ "--data-dir"; dataDir; "--port"; "0" ]
                let env =
                    // Children inherit this: the built-in diagnostic agent exercises
                    // the control RPC on the shipped binaries, credential-free.
                    [ "YESSION_SESSION_AGENT", "diagnostic" ]

                let! manager = startPackagedManager args env

                // Create and launch a session over the Manager's HTTP API. The redirect is
                // not followed: creating now launches and opens, and this case wants the
                // launch to be its own act; the port is then read off where `/open` sends a
                // browser, the one answer that spells it.
                let! created = postFormHere (manager.UiUrl + "sessions") "id=composed&name=Composed"
                Expect.equal created.Status 303 "created via the UI"
                let! launched = TestHttp.postForm "" (manager.UiUrl + "sessions/composed/launch")
                let row = launched.Body
                Expect.isTrue (row.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusRunning)) "launched via the UI"
                let! sessionPort = portOfOpen (manager.UiUrl + "sessions/composed/open")

                // A real client messages the packaged child; access rides the OIDC bounce
                // through the packaged manager; the diagnostic agent runs a real command
                // through the packaged manager's control RPC.
                let! openedA = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" sessionPort)
                let! a = connectClient (sprintf "http://127.0.0.1:%d/signal" sessionPort) openedA.PeerToken "ada" "Ada"
                do! compose a a.Hello.PeerId "built binaries talking"
                a.Connection.SendDraft a.Hello.PeerId
                do!
                    Harness.waitForAll
                        a.Runner
                        [ "the message is on the timeline",
                          fun m -> m.Conversation.Items |> List.exists (fun i -> (ConversationItem.said i) = "built binaries talking")
                          "the agent's turn completed",
                          fun m -> m.Conversation.Items |> List.exists (fun i -> i.Author = ActorRef.Agent && i.Status = Complete)
                          "its answer says diagnostic-ok",
                          fun m ->
                              m.Conversation.Items
                              |> List.exists (fun i -> i.Author = ActorRef.Agent && (ConversationItem.said i).Contains "diagnostic-ok")
                          "the environment is running",
                          fun m -> (match m.Environment with EnvironmentRunning _ -> true | _ -> false)
                          "a block finished with 0",
                          fun m ->
                              m.Terminals.Terminals
                              |> List.exists (fun t -> t.Blocks |> List.exists (fun b -> b.Status = BlockFinished (CommandSucceeded 0))) ]
                        // What the agent said and how its turn stands, and every block's status:
                        // the difference between a command whose output read back empty and one
                        // that did not succeed, which is the question this wait has timed out on.
                        (fun m ->
                            let agent =
                                m.Conversation.Items
                                |> List.filter (fun i -> i.Author = ActorRef.Agent)
                                |> List.map (fun i -> sprintf "%A %A" i.Status (ConversationItem.said i))
                            let blocks =
                                m.Terminals.Terminals |> List.collect (fun t -> t.Blocks |> List.map (fun b -> sprintf "%A" b.Status))
                            sprintf "agent items: %s; blocks: %s" (String.concat " | " agent) (String.concat " | " blocks))
                do! a.Channel.Close ()

                // Stop and resume from the UI; history replays into the fresh child.
                let! stopped = TestHttp.postForm "" (manager.UiUrl + "sessions/composed/stop")
                Expect.isTrue (stopped.Body.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusStopped)) "stopped via the UI"
                let! resumed = TestHttp.postForm "" (manager.UiUrl + "sessions/composed/launch")
                let! resumedPort = portOfOpen (manager.UiUrl + "sessions/composed/open")
                let! openedB = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" resumedPort)
                let! b = connectClient (sprintf "http://127.0.0.1:%d/signal" resumedPort) openedB.PeerToken "grace" "Grace"
                do! b.Runner.WaitFor (fun m ->
                        not (fetching m)
                        && (m.Conversation.Items |> List.exists (fun i -> (ConversationItem.said i) = "built binaries talking")))
                do! b.Channel.Close ()

                // Kill the manager (its children die with it), restart over the same
                // data directory: the registry survives, and resume still works.
                do! manager.Shutdown ()
                let! manager2 = startPackagedManager args env
                let! page = Interop.getText manager2.UiUrl |> Interop.awaitPromise
                Expect.isTrue (page.Contains (Dom.attr Dom.Manager.session "composed")) "the registry survived the manager restart"
                let! relaunched = TestHttp.postForm "" (manager2.UiUrl + "sessions/composed/launch")
                Expect.isTrue (relaunched.Body.Contains (Dom.attr Dom.Manager.status Dom.Manager.statusRunning)) "relaunched via the UI"
                let! relaunchedPort = portOfOpen (manager2.UiUrl + "sessions/composed/open")
                let! openedC = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" relaunchedPort)
                let! c = connectClient (sprintf "http://127.0.0.1:%d/signal" relaunchedPort) openedC.PeerToken "carol" "Carol"
                do! c.Runner.WaitFor (fun m ->
                        not (fetching m)
                        && (m.Conversation.Items |> List.exists (fun i -> (ConversationItem.said i) = "built binaries talking")))
                do! c.Channel.Close ()
                do! manager2.Shutdown ()
            }
    ]

// -----------------------------------------------------------------------------
// Telemetry over the process boundary. Every process is a DIRECT OTel emitter — the
// Manager does not collect. The Manager passes the standard OTEL_* env through to the
// child (Spawn merges over process.env) and adapts its identity; the child (the
// credential-free `usage-probe` agent) exports its token/cache counts straight to a stub
// OTLP collector (the stand-in for a real OTel Collector), over real OTLP HTTP — the
// Manager is not in the telemetry path. The Manager emits its own lifecycle signals via
// OnEvent. Verify tier: a real child process + a real WebRTC client trigger the turn.
// -----------------------------------------------------------------------------

let private telemetryTests =
    testList "Telemetry over the process boundary" [
        testCaseAsync "a real child session's turn usage reaches a collector directly over OTLP" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/tel-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)

                // A stub OTLP collector with an arrival signal so the test awaits the record
                // instead of polling the async batch export.
                let mutable fired = false
                let mutable waiter : (unit -> unit) option = None
                let! stub =
                    OtlpStub.startWith (fun _ ->
                        fired <- true
                        match waiter with
                        | Some resume -> waiter <- None; resume ()
                        | None -> ())

                // The Manager is itself a direct emitter: capture its lifecycle signals.
                let managerEvents = ResizeArray<string> ()
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost
                            OnEvent = fun body _ -> managerEvents.Add body }
                let record = pm.CreateSession "tel-child" "Tel child" |> expect

                // The child inherits our environment: run its usage-probe agent and export OTLP
                // straight to the stub collector (no Manager receiver).
                let! launched =
                    Support.withEnv
                        [ "YESSION_SESSION_AGENT", Some "usage-probe"
                          "OTEL_LOGS_EXPORTER", Some "otlp"
                          "OTEL_METRICS_EXPORTER", Some "otlp"
                          "OTEL_EXPORTER_OTLP_ENDPOINT", Some stub.Url ]
                        (fun () -> pm.Launch record.SessionId)
                let port = launched |> expect

                // A real client messages the child; access rides the OIDC bounce; the probe
                // turn runs and emits usage directly to the collector.
                let! openedTel = OidcHttp.openSession (sprintf "http://127.0.0.1:%d" port)
                let! a = connectClient (sprintf "http://127.0.0.1:%d/signal" port) openedTel.PeerToken "ada" "Ada"
                do! compose a a.Hello.PeerId "probe a turn"
                a.Connection.SendDraft a.Hello.PeerId

                do! Async.FromContinuations (fun (cont, _, _) -> if fired then cont () else waiter <- Some cont)

                match stub.Received () |> List.choose OtlpStub.turnUsage with
                | u :: _ ->
                    Expect.equal u.SessionId "tel-child" "the record is tagged with the child's session id"
                    Expect.equal (u.InputTokens, u.OutputTokens, u.CacheReadTokens, u.CacheCreationTokens) (111, 22, 3, 4) "the probe's counts crossed the process boundary"
                    Expect.equal u.Model (Some "probe-model") "the model crossed the boundary"
                | [] -> failwith "no usage record reached the collector"

                // The emitting build survives the real spawn + OTLP path, on the child's own
                // resource. It cannot discriminate parent from child here — the suite spawns the
                // unbundled `app/SessionMain.js`, so both processes are the same build (`dev`).
                // That each process reports ITS OWN build rests on `service.version` living in
                // the code default and never in the OTEL_RESOURCE_ATTRIBUTES the Manager injects.
                match stub.Received () with
                | r :: _ ->
                    Expect.equal (OtlpStub.resourceAttr "service.version" r) (Some Version.current)
                        "the child's record names the build it came from"
                    Expect.equal (OtlpStub.resourceAttr "service.name" r) (Some "yession-session")
                        "under the identity the Manager adapted for it"
                | [] -> failwith "no record reached the collector"

                Expect.isTrue (managerEvents.Contains "session launched") "the Manager emitted its own launch lifecycle signal"

                do! a.Channel.Close ()
                // The turn's durations, read off the child's own log, leave with it when it
                // is stopped. The usage record above arrives when the turn ends, which is
                // the event that times the turn, so both durations are recorded by now.
                do! pm.StopAll ()
                let metrics =
                    stub.Posted ()
                    |> List.filter (fun (path, _) -> path.EndsWith "/v1/metrics")
                    |> List.map snd
                    |> String.concat ""
                Expect.isTrue (metrics.Contains "yession.agent.turn.duration") "how long the turn took reached the collector"
                Expect.isTrue (metrics.Contains "yession.agent.turn.first_output.duration") "and how long until it first did something"
                stub.Close ()
            }

        // A session records its boot once, at its readiness line, and a reader exports once a
        // minute. This session is stopped seconds after it booted, the way the Manager stops
        // any session, so only the stop can have shipped what the collector then holds.
        testCaseAsync "a session the Manager stops ships the boot it timed, in both its parts" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/tel-boot-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! stub = OtlpStub.start ()
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let record = pm.CreateSession "tel-boot" "Tel boot" |> expect
                let! launched =
                    Support.withEnv
                        [ "OTEL_METRICS_EXPORTER", Some "otlp"
                          "OTEL_EXPORTER_OTLP_ENDPOINT", Some stub.Url ]
                        (fun () -> pm.Launch record.SessionId)
                launched |> expect |> ignore
                let! stopped = pm.Stop record.SessionId
                stopped |> expect
                do! pm.StopAll ()
                stub.Close ()

                let boots =
                    stub.Posted ()
                    |> List.filter (fun (path, body) ->
                        path.EndsWith "/v1/metrics"
                        && body.Contains "yession.session.boot.duration"
                        && body.Contains "yession-session")
                    |> List.map snd
                Expect.isFalse (List.isEmpty boots) (sprintf "the boot's duration reached the collector: %A" (stub.Posted () |> List.map fst))
                let body = String.concat "" boots
                Expect.isTrue (body.Contains "\"load\"" && body.Contains "\"start\"") "as the load and the start"
            }

        // Three sessions, never more than two alive at once: the third takes the slot the
        // first gave up. Every metric they sent is under one of two slots, whichever
        // session sent it, and none names a session.
        testCaseAsync "sessions' metrics are told apart by as many slots as were alive at once, and name no session" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/tel-slot-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! stub = OtlpStub.start ()
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let launch (id: string) =
                    async {
                        let record = pm.CreateSession id id |> expect
                        let! launched =
                            Support.withEnv
                                [ "OTEL_METRICS_EXPORTER", Some "otlp"
                                  "OTEL_EXPORTER_OTLP_ENDPOINT", Some stub.Url ]
                                (fun () -> pm.Launch record.SessionId)
                        launched |> expect |> ignore
                        return record.SessionId
                    }
                let! first = launch "tel-slot-a"
                let! _ = launch "tel-slot-b"
                let! stopped = pm.Stop first
                stopped |> expect
                let! _ = launch "tel-slot-c"
                do! pm.StopAll ()
                stub.Close ()

                let metrics =
                    stub.Posted ()
                    |> List.filter (fun (path, body) -> path.EndsWith "/v1/metrics" && body.Contains "yession-session")
                    |> List.map snd
                let slots =
                    [ for slot in 0 .. 3 do
                        if metrics |> List.exists (fun body -> body.Contains (sprintf "\"slot-%d\"" slot)) then slot ]
                let named = metrics |> List.exists (fun body -> body.Contains "tel-slot-")
                Expect.equal (List.length metrics, slots, named) (3, [ 0; 1 ], false) "one export from each session's stop"
            }

        // The spans themselves are pinned over an in-memory exporter (`TelemetryE2E`). What
        // only a real session process can show is that its server is the one being heard.
        testCaseAsync "a request a real session answers reaches the collector as a span" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/tel-req-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! stub = OtlpStub.start ()
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost }
                let record = pm.CreateSession "tel-req" "Tel req" |> expect
                let! launched =
                    Support.withEnv
                        [ "OTEL_TRACES_EXPORTER", Some "otlp"
                          "OTEL_EXPORTER_OTLP_ENDPOINT", Some stub.Url ]
                        (fun () -> pm.Launch record.SessionId)
                let port = launched |> expect
                let! _ = TestHttp.get (sprintf "http://127.0.0.1:%d/me" port)
                let! stopped = pm.Stop record.SessionId
                stopped |> expect
                do! pm.StopAll ()
                stub.Close ()

                let traces =
                    stub.Posted ()
                    |> List.filter (fun (path, _) -> path.EndsWith "/v1/traces")
                    |> List.map snd
                    |> String.concat ""
                Expect.isTrue (traces.Contains "GET /me") (sprintf "the request's span reached the collector: %A" (stub.Posted () |> List.map fst))
            }

        // The Manager exports its metrics once a minute, so a launch it timed in its last
        // minute reaches a collector only if the stop itself ships it. This case stops a
        // real Manager seconds after its first launch: nothing but the stop can have sent
        // what the collector then holds.
        testCaseAsync "a Manager that SIGTERM stops ships the launch it timed, and still ends by the signal" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/tel-stop-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! stub = OtlpStub.start ()
                let child =
                    spawnBundle
                        "app/out/Main.js"
                        // No credential manager: this case is about a stop, and must run
                        // on a box that has none.
                        [ "--secrets"; "ephemeral"; "--data-dir"; dataDir; "--port"; "0" ]
                        [ "OTEL_METRICS_EXPORTER", "otlp"
                          "OTEL_EXPORTER_OTLP_ENDPOINT", stub.Url ]
                        "app/SessionMain.js"
                let mutable output = ""
                let mutable ended : int option option = None
                Readables.text (ChildProcessStreams.stdout child) (fun chunk -> output <- output + chunk)
                ChildProcessStreams.onExit child (fun code -> ended <- Some code)
                // Its boot ends with the default session launched: the launch is timed by now.
                do! waitUntilWithin 30_000 "the Manager to finish its boot" (fun () ->
                        output.Contains "management UI at" || ended.IsSome)
                Expect.isNone ended (sprintf "the Manager is up, not gone: %s" output)

                ChildProcesses.signal child "SIGTERM" |> ignore
                do! waitUntilWithin 15_000 "the Manager to end" (fun () -> ended.IsSome)
                stub.Close ()

                Expect.equal ended (Some None) "a signal ended it, as a supervisor that sent one expects, and no exit code"
                let launches =
                    stub.Posted ()
                    |> List.filter (fun (path, body) ->
                        path.EndsWith "/v1/metrics"
                        && body.Contains "yession.session.launch.duration"
                        && body.Contains "yession-manager")
                Expect.isFalse (List.isEmpty launches) (sprintf "the launch's duration reached the collector: %A" (stub.Posted () |> List.map fst))
            }
    ]

// -----------------------------------------------------------------------------
// SSE framing — the wire format every push stream in the Manager shares. Pure
// string functions, so the cheap tier pins them; the routes that use them are
// exercised over real sockets in the tiers below.
// -----------------------------------------------------------------------------

let private sseTests =
    testList "SSE framing" [
        testCase "a single-line payload is one data line, terminated by a blank line" <| fun () ->
            Expect.equal (Sse.frame """{"sessions":[]}""") "data: {\"sessions\":[]}\n\n" "the control legs' JSON shape"

        testCase "a multi-line payload becomes one data line per line, and parses back whole" <| fun () ->
            // Rendered markup (the management page's table) is multi-line, and blank lines inside
            // it must NOT end the event — that is the bug a naive `data: %s\n\n` would ship.
            let markup = "<table>\n  <tr>\n\n    <td>ada</td>\n  </tr>\n</table>"
            let framed = Sse.frame markup
            Expect.equal (framed.Split '\n' |> Array.filter (fun l -> l.StartsWith "data:") |> Array.length) 6
                "every line of the payload carries its own data prefix"
            Expect.isTrue (framed.EndsWith "\n\n") "the event ends with the blank line that dispatches it"
            Expect.equal (Sse.dataOf (framed.TrimEnd '\n')) (Some markup) "and it parses back to exactly the payload"

        testCase "a comment-only event carries no data" <| fun () ->
            Expect.equal (Sse.dataOf ": ping") None "a keep-alive is not a message"
            Expect.equal (Sse.dataOf ": subscribed") None "neither is the stream's opening comment"

        // The reading half of the same wire format. A read off the socket is not an event: it can
        // carry three of them, or the first half of one, and only the blank line says which. These
        // pin the decision `Sse.events` makes about what has arrived; the case below them, over a
        // real socket, pins that the read loop CARRIES what it kept back.
        testCase "two whole events in one read are both dispatched, in order" <| fun () ->
            let whole, _ = Sse.events "data: one\n\ndata: two\n\n"
            Expect.equal whole [ "data: one"; "data: two" ] "both events, in the order they arrived"

        testCase "a read that ends on a boundary keeps nothing back" <| fun () ->
            let _, held = Sse.events "data: one\n\ndata: two\n\n"
            Expect.equal held "" "there is no half-event to wait on"

        testCase "half an event is not dispatched" <| fun () ->
            let whole, _ = Sse.events "data: one\n\ndata: tw"
            Expect.equal whole [ "data: one" ] "only what the blank line finished"

        testCase "half an event is held for the read that finishes it" <| fun () ->
            let _, held = Sse.events "data: one\n\ndata: tw"
            Expect.equal held "data: tw" "kept verbatim, prefix included"

        testCase "what was held joins what arrives next" <| fun () ->
            let _, held = Sse.events "data: tw"
            let whole, _ = Sse.events (held + "o\n\n")
            Expect.equal whole [ "data: two" ] "the event the two reads spell between them"

        // What a `Retry` is asked, and the one answer this product ships. `Refusal` is a pair of
        // pure values, so a caller's verdict is settled here, with no socket anywhere near it;
        // the tier below only pins that the loop actually ASKS.
        testCase "the control legs retry a refusal the server answered" <| fun () ->
            Expect.isTrue
                (Sse.Retry.always (Sse.Refusal.Answered 503))
                "the Manager refusing us for a moment is the Manager restarting"

        testCase "the control legs retry a connect nothing answered" <| fun () ->
            Expect.isTrue
                (Sse.Retry.always Sse.Refusal.Unanswered)
                "a Manager not up yet is the ordinary case: the stream is the only way it reaches us"
    ]

// -----------------------------------------------------------------------------
// SSE consumption over a real socket. `Sse.events` decides what has arrived;
// only a server that writes one event in two pieces can say whether the read
// loop keeps the piece it could not dispatch.
// -----------------------------------------------------------------------------

let private sseStreamTests =
    testList "SSE consumption across read boundaries" [
        testCaseAsync "an event written in two pieces arrives once, whole" <|
            async {
                // Split mid-payload AND before the blank line that ends the event, so NEITHER
                // piece is an event on its own: a loop that dropped what it held back would
                // deliver nothing at all, and one that dispatched the half would deliver it twice.
                let handler (_req: IncomingMessage) (res: ServerResponse) =
                    res.writeHead (200, [ ResponseHeader.ContentType "text/event-stream" ])
                    res.write "data: half a lo" |> ignore
                    // The gap is what makes this two reads rather than one: written back to back,
                    // the two pieces would reach the client in a single chunk and the case would
                    // pin nothing. The client's read of the first piece is not observable from
                    // here (it dispatches nothing — that is the point), so the stub stays quiet
                    // for long enough that it has happened.
                    Async.StartImmediate (async {
                        do! quietFor 100
                        res.write "af\n\n" |> ignore
                    })

                let server = createServer handler
                let! listening =
                    Async.FromContinuations (fun (cont, _, _) ->
                        server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
                let url = sprintf "http://127.0.0.1:%d/stream" (serverPort listening)

                let payloads = ResizeArray<string> ()
                let subscription = Sse.subscribe url [] payloads.Add
                do! waitUntil "the event both writes spell" (fun () -> payloads.Count > 0)
                Expect.equal (List.ofSeq payloads) [ "half a loaf" ] "one event, carrying both pieces"
                subscription.Stop ()
                listening.close ignore
            }
    ]

// -----------------------------------------------------------------------------
// A subscriber that throws. Its exception used to arrive at the same catch a
// dropped socket does, so our own bug became a flaky network: the rest of the
// chunk was discarded and the connection re-dialled a second later, with
// nothing said anywhere. These pin the two halves of that — what the stream
// still delivers, and what it does NOT conclude — so they need a server that
// offers more than one event and says when it was asked for a second
// connection.
// -----------------------------------------------------------------------------

/// One server writing two events in a SINGLE write, counting the connections it is asked for,
/// and a subscriber that throws on the first event it is ever handed. The two cases below vary
/// nothing about this arrangement — they ask different questions of it — so it is one helper.
///
/// The single write is load-bearing: both events reach the client in one chunk, so what the
/// first one's exception did to the second is a question about the dispatch loop rather than
/// about what happened to arrive together. So is throwing only ONCE: a sink that threw every
/// time would make every reconnect look exactly like the first attempt.
let private aThrowingSubscriber () =
    async {
        let connections = ResizeArray<int> ()

        let handler (_req: IncomingMessage) (res: ServerResponse) =
            connections.Add 1
            res.writeHead (200, [ ResponseHeader.ContentType "text/event-stream" ])
            res.write "data: one\n\ndata: two\n\n" |> ignore

        let server = createServer handler
        let! listening =
            Async.FromContinuations (fun (cont, _, _) ->
                server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        let url = sprintf "http://127.0.0.1:%d/stream" (serverPort listening)

        let received = ResizeArray<string> ()
        let mutable thrown = false
        let subscription =
            Sse.subscribe url [] (fun payload ->
                received.Add payload
                if not thrown then
                    thrown <- true
                    failwith "this subscriber is broken")

        return connections, received, subscription, listening
    }

let private sseThrowingSinkTests =
    testList "SSE delivery to a subscriber that throws" [
        testCaseAsync "the events after the one that threw are still delivered" <|
            async {
                let! _, received, subscription, listening = aThrowingSubscriber ()
                do! waitUntil "the second event of the chunk the first one threw on" (fun () -> received.Count >= 2)
                // Exactly these two, in this order. A dispatch loop that abandoned the chunk
                // reconnects and reads the SAME first event again, so a looser assertion —
                // "two arrived eventually" — is satisfied by the very fault this is about.
                Expect.equal (List.ofSeq received) [ "one"; "two" ] "the chunk finished being dispatched"
                subscription.Stop ()
                listening.close ignore
            }

        testCaseAsync "a subscriber that threw is not a dropped connection" <|
            async {
                let! connections, received, subscription, listening = aThrowingSubscriber ()
                do! waitUntil "the stream to have delivered past the event that threw" (fun () -> received.Count >= 2)
                Expect.equal connections.Count 1 "our own bug did not re-dial the server"
                subscription.Stop ()
                listening.close ignore
            }
    ]

// -----------------------------------------------------------------------------
// A subscription that gives up for good. What the client does with a refusal its
// `Retry` called permanent is invisible from the client — the socket is the whole
// question — so the SERVER watches the connection the request arrived on.
// -----------------------------------------------------------------------------

/// Watch the socket a request arrived on, from the server's end: this fires when the far
/// side lets go of the connection. The honest observation of "the client is no longer
/// holding this open", where a client-side handle would only say what the client thinks.
let private onRequestSocketClosed (req: IncomingMessage) (closed: unit -> unit) : unit =
    match req.socket with
    | Some socket -> socket.onClose closed
    | None -> failwith "the request arrived with no socket to watch"

/// A URL nothing is listening on: a port this box held for a moment and let go, so a connect
/// to it is REFUSED rather than merely slow — which is what makes the outcome under test a
/// connect nobody answered, and not a deadline the case would have to wait out.
let private aDeadUrl () : Async<string> =
    async {
        let server = createServer (fun _ res -> res.``end`` "")
        let! listening =
            Async.FromContinuations (fun (cont, _, _) ->
                server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
        let port = serverPort listening
        do! Async.FromContinuations (fun (cont, _, _) -> listening.close (fun _ -> cont ()))
        return sprintf "http://127.0.0.1:%d/stream" port
    }

let private sseGiveUpTests =
    testList "SSE subscription that gives up for good" [
        // The other way an attempt leaves no stream open, and the one a status cannot describe:
        // nothing answered at all. These two are a pair — the first says the caller's verdict
        // REACHES an unanswered connect, the second that the verdict is still the caller's, so a
        // change that made every silence permanent could not pass both.
        testCaseAsync "a caller that refuses an unanswered connect is asked once, and believed" <|
            async {
                let! url = aDeadUrl ()
                let asked = ResizeArray<Sse.Refusal> ()
                let refuseSilence : Sse.Retry = fun refusal -> asked.Add refusal; false
                let clock = virtualClock (DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
                let subscription = Sse.subscribeWhile clock.Clock url [] refuseSilence ignore
                do! waitUntil "the caller to be asked about the dead connect" (fun () -> asked.Count > 0)
                // The verdict is acted on in the tick that asked for it, so a subscription that
                // had not believed it would already be parked on the clock, waiting to re-dial.
                Expect.equal (clock.Pending ()) 0 "no reconnect was armed"
                Expect.equal
                    (List.ofSeq asked)
                    [ Sse.Refusal.Unanswered ]
                    "asked once, about a connect nobody answered, and believed the answer"
                subscription.Stop ()
            }

        testCaseAsync "a caller that accepts an unanswered connect keeps dialling" <|
            async {
                let! url = aDeadUrl ()
                let asked = ResizeArray<Sse.Refusal> ()
                let acceptSilence : Sse.Retry = fun refusal -> asked.Add refusal; true
                let clock = virtualClock (DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
                let subscription = Sse.subscribeWhile clock.Clock url [] acceptSilence ignore
                do! clock.Armed ()
                clock.Advance (TimeSpan.FromMinutes 1.0)
                // A peer that is not up YET is what every leg in this product waits for.
                do! waitUntil "the caller to be asked again after the retry window" (fun () -> asked.Count > 1)
                subscription.Stop ()
            }

        // The teardown's own abort lands in the same catch a transport fault does, so the one
        // thing that tells them apart is `cancelled`. An unsubscribe is not a refusal and the
        // caller gets no vote on it — which is invisible unless the verdict has a SIDE EFFECT,
        // so this one records what it was asked and the assertion is that it was asked nothing.
        testCaseAsync "an unsubscribe is not a refusal, and is never put to the caller" <|
            async {
                // A stream that is open and stays open: the only way this connection can end is
                // the teardown, so anything reaching `retry` came from the unsubscribe.
                let mutable connected = false
                let mutable socketClosed = false
                let handler (req: IncomingMessage) (res: ServerResponse) =
                    onRequestSocketClosed req (fun () -> socketClosed <- true)
                    connected <- true
                    res.writeHead (200, [ ResponseHeader.ContentType "text/event-stream" ])
                    res.write ": subscribed\n\n" |> ignore

                let server = createServer handler
                let! listening =
                    Async.FromContinuations (fun (cont, _, _) ->
                        server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
                let url = sprintf "http://127.0.0.1:%d/stream" (serverPort listening)

                let asked = ResizeArray<Sse.Refusal> ()
                let recording : Sse.Retry = fun refusal -> asked.Add refusal; true
                let clock = virtualClock (DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
                let subscription = Sse.subscribeWhile clock.Clock url [] recording ignore
                do! waitUntil "the stream to be open" (fun () -> connected)
                subscription.Stop ()
                // The abort settles the client's read before the server can see the socket go,
                // so by then the teardown has already landed wherever it was going to.
                do! waitUntil "the server to see the connection let go" (fun () -> socketClosed)
                Expect.equal (List.ofSeq asked) [] "the caller was asked about no refusal, because there was none"
                listening.close ignore
            }

        testCaseAsync "a refusal the caller calls permanent releases the connection" <|
            async {
                // A refusal still in flight: the head has gone out, so the client has its
                // status and its verdict, and the body has not ended, so the connection is
                // held by whoever is attached to it. That is the only state in which letting
                // go is observable — an ENDED refusal returns to the keep-alive pool either
                // way, where nothing the subscription does can be seen from here.
                let mutable socketClosed = false

                let handler (req: IncomingMessage) (res: ServerResponse) =
                    onRequestSocketClosed req (fun () -> socketClosed <- true)
                    res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
                    // Node holds a head until something is written, so this is what puts the
                    // status on the wire — and it deliberately does not end the response.
                    res.write "no stream here" |> ignore

                let server = createServer handler
                let! listening =
                    Async.FromContinuations (fun (cont, _, _) ->
                        server.listen (0, "127.0.0.1", fun () -> cont server) |> ignore)
                let url = sprintf "http://127.0.0.1:%d/stream" (serverPort listening)

                // What a caller that knows its peer says about a 404: this endpoint is not
                // here, and asking again every second is a hot loop against a server that is
                // behaving correctly. A server that did not answer at all said nothing about
                // whether the endpoint exists, so that one is still worth another attempt.
                let permanentOn404 : Sse.Retry =
                    function
                    | Sse.Refusal.Answered status -> status <> 404
                    | Sse.Refusal.Unanswered -> true
                let subscription = Sse.subscribeWhile Clock.system url [] permanentOn404 ignore
                do!
                    waitUntilWithin
                        2000
                        "the connection a permanently-refused subscription gave up on to be released"
                        (fun () -> socketClosed)
                subscription.Stop ()
                listening.close ignore
            }
    ]

// -----------------------------------------------------------------------------
// Manager→Session notifications — the reverse leg of the control RPC. The wire
// codec and the subscriber hub's fan-out are cheap-tier; the SSE stream end to
// end (real sockets, real client parser) is verify-tier.
// -----------------------------------------------------------------------------

/// One delivery, standing in for whatever the relay forwards. These suites are about the
/// transport, not the payload — what matters is that it crosses intact and reaches only the
/// secret it was pushed to.
let private aDelivery =
    WebhookDelivered ("sub-1", "github", [ "x-github-event", "pull_request" ], """{"repository":{"full_name":"trinketworks/yession"}}""")

let private notificationTests =
    testList "Manager→Session notifications: codec & hub" [
        testCase "a notification round-trips through the control wire codec" <| fun () ->
            let original = WebhookDelivered ("sub-1", "github", [ "x-github-event", "pull_request" ], """{"repository":{"full_name":"trinketworks/yession"}}""")
            let roundTripped =
                ControlWire.toString ControlWire.sessionNotification original
                |> ControlWire.fromString ControlWire.sessionNotification
                |> expect
            Expect.equal roundTripped original "notification round-trip is identity"

        testCase "an unknown notification kind decodes to an error, never a crash" <| fun () ->
            Expect.isError
                (ControlWire.fromString ControlWire.sessionNotification """{"kind":"someFutureThing"}""")
                "unknown kinds are a decode error (older decoders reject a newer case)"

        testCase "the hub fans a notification out to a secret's sinks, and only that secret's" <| fun () ->
            let hub = NotificationHub.create ()
            let mutable a1 = 0
            let mutable a2 = 0
            let mutable b = 0
            let _ = hub.Register "secret-a" (fun _ -> a1 <- a1 + 1)
            let unsubA2 = hub.Register "secret-a" (fun _ -> a2 <- a2 + 1)
            let _ = hub.Register "secret-b" (fun _ -> b <- b + 1)

            hub.NotifySecret "secret-a" aDelivery
            Expect.equal (a1, a2, b) (1, 1, 0) "both A sinks fired; B's did not (per-secret scoping)"

            // Unsubscribe removes exactly one sink; the sibling keeps receiving.
            unsubA2.Stop ()
            hub.NotifySecret "secret-a" aDelivery
            Expect.equal (a1, a2, b) (2, 1, 0) "the unsubscribed sink stopped; the other continued"

            // Dropping the secret (its launch ended) silences everything under it.
            hub.Drop "secret-a"
            hub.NotifySecret "secret-a" aDelivery
            Expect.equal (a1, a2, b) (2, 1, 0) "a dropped secret receives nothing"

            // Notifying an unknown secret is a no-op, never a throw.
            hub.NotifySecret "secret-unknown" aDelivery
    ]

let private hookRelayTests =
    let path raw = FieldPath.create raw |> expect
    let kek = "test-kek:AAAA"
    let spec name rotation : WebhookRelay.EndpointSpec =
        { Name = name; Rotation = rotation; Signature = WebhookRelay.SignatureSpec.webSub }
    /// A relay over one endpoint, plus what it pushed and to whom, and what it rang.
    let relayRinging (endpoints: WebhookRelay.HookEndpoint list) =
        let pushed = ResizeArray<string * SessionNotification> ()
        let rang = ResizeArray<FieldPath -> string option> ()
        let mutable minted = 0
        let relay =
            WebhookRelay.create endpoints (fun secret n -> pushed.Add (secret, n)) rang.Add (fun () ->
                minted <- minted + 1
                sprintf "sub-%d" minted)
        relay, pushed, rang
    let relayOver (endpoints: WebhookRelay.HookEndpoint list) =
        let relay, pushed, _ = relayRinging endpoints
        relay, pushed
    let signedWith (secret: string) (body: string) =
        [ "x-hub-signature-256", "sha256=" + Interop.hmacSha256 secret body BinaryToTextEncoding.Hex ]
    let aBody = """{"repository":{"full_name":"trinketworks/yession"},"number":7}"""

    testList "The hook relay" [
        testCase "one option declares an endpoint, its rotation and its signature" <| fun () ->
            let parsed =
                WebhookRelay.EndpointSpec.decodeAll [ "github"; "ci@2"; "shop@1=x-shop-hmac:base64:v1=" ]
                |> expect
            Expect.equal
                (parsed |> List.map (fun e -> e.Name, e.Rotation))
                [ "github", 0; "ci", 2; "shop", 1 ]
                "each endpoint, with the rotation it named or none"
            Expect.equal
                (parsed |> List.map (fun e -> e.Signature.Header))
                [ "x-hub-signature-256"; "x-hub-signature-256"; "x-shop-hmac" ]
                "and the signature it named, or WebSub's"

        testCase "a prefix may hold the = that separates the signature off" <| fun () ->
            // `sha256=` is the DEFAULT prefix, so a grammar that split on the last `=`
            // would be unable to write down its own default.
            match WebhookRelay.EndpointSpec.decode "github=x-hub-signature-256:hex:sha256=" with
            | Ok spec -> Expect.equal spec.Signature.Prefix "sha256=" "the whole prefix, = included"
            | Error e -> failwithf "expected a decode, got: %s" e

        testCase "a declaration round-trips through the codec" <| fun () ->
            // The property no parser test can state: a decoder that drops a field, or an
            // encoder that cannot express one the decoder accepts, is red here.
            let specs : WebhookRelay.EndpointSpec list =
                [ { Name = "github"; Rotation = 0; Signature = WebhookRelay.SignatureSpec.webSub }
                  { Name = "ci-2"; Rotation = 7
                    Signature = { Header = "x-sig"; Encoding = WebhookRelay.SignatureEncoding.Base64; Prefix = "" } }
                  { Name = "shop_a"; Rotation = 1
                    Signature = { Header = "x-shop-hmac"; Encoding = WebhookRelay.SignatureEncoding.Hex; Prefix = "v1=" } } ]
            for spec in specs do
                let text = WebhookRelay.EndpointSpec.encode spec
                match WebhookRelay.EndpointSpec.decode text with
                | Ok back -> Expect.equal back spec (sprintf "%s round-trips" text)
                | Error e -> failwithf "%s did not decode: %s" text e

        testCase "encoding canonicalises, so the page shows a line worth copying" <| fun () ->
            // The other direction deliberately does NOT hold: what absence already means is
            // not written back out.
            let encodeOf raw = WebhookRelay.EndpointSpec.decode raw |> expect |> WebhookRelay.EndpointSpec.encode
            Expect.equal (encodeOf "github@0") "github" "rotation 0 is what absence means"
            Expect.equal (encodeOf "github=x-hub-signature-256:hex:sha256=") "github" "and so is the default signature"
            Expect.equal (encodeOf "shop=x-shop-hmac:base64:") "shop=x-shop-hmac:base64" "an empty prefix loses its colon"

        testCase "an endpoint name that could not be a path segment is refused" <| fun () ->
            // It is a URL path segment and a field of this grammar at once.
            Expect.isError (WebhookRelay.EndpointSpec.decode "git hub") "a space is neither"

        testCase "one endpoint declared twice is refused, never resolved" <| fun () ->
            // Two declarations of one name disagree about its rotation or its signature, and
            // picking either silently serves a secret nobody asked for.
            Expect.isError
                (WebhookRelay.EndpointSpec.decodeAll [ "github"; "github@1" ])
                "the same name twice"

        testCase "a signature spec that is not header:encoding is refused" <| fun () ->
            Expect.isError (WebhookRelay.SignatureSpec.decode "x-sig") "one field is not a spec"

        testCase "a digest encoding the relay cannot produce is refused at boot" <| fun () ->
            // Rather than at the first delivery, which is when nobody is looking.
            Expect.isError (WebhookRelay.SignatureSpec.decode "x-sig:base32") "hex and base64 are what Node digests"

        testCase "a rotation accepts the secret before it, so no delivery is refused mid-rotation" <| fun () ->
            match WebhookRelay.endpointsFor kek [ spec "github" 2 ] with
            | [ endpoint ] ->
                Expect.equal endpoint.Secrets.Length 2 "the current one and its predecessor"
                Expect.equal
                    (List.item 1 endpoint.Secrets)
                    (WebhookRelay.secretAt kek "github" 1)
                    "and the predecessor is the previous rotation's"
            | other -> failwithf "expected one endpoint, got %d" other.Length

        testCase "the first rotation has no predecessor to accept" <| fun () ->
            match WebhookRelay.endpointsFor kek [ spec "github" 0 ] with
            | [ endpoint ] -> Expect.equal endpoint.Secrets.Length 1 "one secret, because there was never another"
            | other -> failwithf "expected one endpoint, got %d" other.Length

        testCase "two endpoints never share a secret" <| fun () ->
            Expect.notEqual
                (WebhookRelay.secretAt kek "github" 0)
                (WebhookRelay.secretAt kek "linear" 0)
                "otherwise one provider's secret would verify another's deliveries"

        testCase "a signed delivery reaches the subscriptions whose filter matches" <| fun () ->
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 0 ]
            let relay, pushed = relayOver endpoints
            let mine = relay.Subscribe "secret-a" { Where = [ path "body.repository.full_name", "trinketworks/yession" ] }
            relay.Subscribe "secret-b" { Where = [ path "body.repository.full_name", "someone/else" ] } |> ignore
            let secret = (List.head endpoints).Secrets |> List.head
            Expect.equal (relay.Deliver "github" (signedWith secret aBody) aBody) 204 "the delivery was accepted"
            Expect.equal
                (pushed |> Seq.map fst |> List.ofSeq)
                [ "secret-a" ]
                "only the launch whose filter matched was pushed to"
            match List.ofSeq pushed with
            | [ _, WebhookDelivered (subscription, endpoint, _, body) ] ->
                Expect.equal subscription mine "it names the subscription that matched"
                Expect.equal endpoint "github" "and the endpoint it arrived on"
                Expect.equal body aBody "and carries the delivery unchanged"
            | other -> failwithf "expected one push, got %A" other

        testCase "a filter may name a header" <| fun () ->
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 0 ]
            let relay, pushed = relayOver endpoints
            relay.Subscribe "secret-a" { Where = [ path "headers.x-github-event", "pull_request" ] } |> ignore
            let secret = (List.head endpoints).Secrets |> List.head
            let headers = signedWith secret aBody @ [ "X-GitHub-Event", "pull_request" ]
            Expect.equal (relay.Deliver "github" headers aBody) 204 "accepted"
            Expect.equal (Seq.length pushed) 1 "a header is addressed the same way a body field is"

        testCase "a delivery signed with the previous secret still arrives during a rotation" <| fun () ->
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 1 ]
            let relay, pushed = relayOver endpoints
            relay.Subscribe "secret-a" DeliveryFilter.everything |> ignore
            let previous = WebhookRelay.secretAt kek "github" 0
            Expect.equal (relay.Deliver "github" (signedWith previous aBody) aBody) 204 "accepted"
            Expect.equal (Seq.length pushed) 1 "which is what makes a rotation seamless"

        testCase "an unsigned delivery is refused" <| fun () ->
            let relay, pushed = relayOver (WebhookRelay.endpointsFor kek [ spec "github" 0 ])
            relay.Subscribe "secret-a" DeliveryFilter.everything |> ignore
            Expect.equal (relay.Deliver "github" [] aBody) 401 "no signature, no delivery"
            Expect.isEmpty pushed "and nothing was forwarded"

        testCase "a delivery signed with the wrong secret is refused" <| fun () ->
            let relay, pushed = relayOver (WebhookRelay.endpointsFor kek [ spec "github" 0 ])
            relay.Subscribe "secret-a" DeliveryFilter.everything |> ignore
            Expect.equal (relay.Deliver "github" (signedWith "not-the-secret" aBody) aBody) 401 "refused"
            Expect.isEmpty pushed "and nothing was forwarded"

        testCase "a signature over different bytes is refused" <| fun () ->
            // The whole point of signing the body: a delivery cannot be edited in flight.
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 0 ]
            let relay, _ = relayOver endpoints
            let secret = (List.head endpoints).Secrets |> List.head
            let headers = signedWith secret aBody
            Expect.equal (relay.Deliver "github" headers """{"repository":{"full_name":"attacker/repo"}}""") 401 "refused"

        testCase "a body that is not a json object is refused, after its signature checks out" <| fun () ->
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 0 ]
            let relay, _ = relayOver endpoints
            let secret = (List.head endpoints).Secrets |> List.head
            Expect.equal (relay.Deliver "github" (signedWith secret "not json") "not json") 400 "there is nothing to address"

        testCase "an endpoint nobody declared does not exist" <| fun () ->
            let relay, _ = relayOver (WebhookRelay.endpointsFor kek [ spec "github" 0 ])
            Expect.equal (relay.Deliver "linear" [] aBody) 404 "and says so without checking a signature"

        testCase "unsubscribing stops that subscription and leaves its siblings" <| fun () ->
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 0 ]
            let relay, pushed = relayOver endpoints
            let first = relay.Subscribe "secret-a" DeliveryFilter.everything
            relay.Subscribe "secret-a" DeliveryFilter.everything |> ignore
            let secret = (List.head endpoints).Secrets |> List.head
            Expect.isTrue (relay.Unsubscribe "secret-a" first) "it was there"
            Expect.isFalse (relay.Unsubscribe "secret-a" first) "and is not any more"
            relay.Deliver "github" (signedWith secret aBody) aBody |> ignore
            Expect.equal (Seq.length pushed) 1 "the sibling still receives"

        testCase "a launch that ended takes its subscriptions with it" <| fun () ->
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 0 ]
            let relay, pushed = relayOver endpoints
            relay.Subscribe "secret-a" DeliveryFilter.everything |> ignore
            relay.Subscribe "secret-b" DeliveryFilter.everything |> ignore
            relay.Drop "secret-a"
            let secret = (List.head endpoints).Secrets |> List.head
            relay.Deliver "github" (signedWith secret aBody) aBody |> ignore
            Expect.equal (pushed |> Seq.map fst |> List.ofSeq) [ "secret-b" ] "only the launch that is still alive"

        testCase "one launch cannot unsubscribe another's" <| fun () ->
            let relay, _ = relayOver (WebhookRelay.endpointsFor kek [ spec "github" 0 ])
            let mine = relay.Subscribe "secret-a" DeliveryFilter.everything
            Expect.isFalse (relay.Unsubscribe "secret-b" mine) "a subscription belongs to the launch that made it"

        testCase "a Manager declaring no endpoints serves none" <| fun () ->
            Expect.equal (WebhookRelay.Relay.none.Deliver "github" [] aBody) 404 "there is nowhere to deliver to"

        testCase "a verified delivery rings the doorbells, as a lookup over the delivery" <| fun () ->
            let endpoints = WebhookRelay.endpointsFor kek [ spec "github" 0 ]
            let relay, _, rang = relayRinging endpoints
            let secret = (List.head endpoints).Secrets |> List.head
            relay.Deliver "github" (signedWith secret aBody) aBody |> ignore
            Expect.equal
                (rang |> Seq.map (fun lookup -> lookup (path "body.repository.full_name")) |> List.ofSeq)
                [ Some "trinketworks/yession" ]
                "rung once, reading the delivery that arrived"

        testCase "an unsigned delivery rings nothing" <| fun () ->
            let relay, _, rang = relayRinging (WebhookRelay.endpointsFor kek [ spec "github" 0 ])
            relay.Deliver "github" [] aBody |> ignore
            Expect.isEmpty rang "only a delivery the relay verified can start a session"
    ]

// -----------------------------------------------------------------------------
// Doorbells (`HookWake`): what starts a stopped session when a delivery matches. The rules
// are pure and over the registry, so they live in Yession.Manager and run here.
// -----------------------------------------------------------------------------

let private hookWakeTests =
    let path raw = FieldPath.create raw |> expect
    let alice = UserId.create "alice" |> expect
    let bob = UserId.create "bob" |> expect
    let repoFilter : DeliveryFilter = { Where = [ path "body.repository.full_name", "trinketworks/yession" ] }
    let delivery (repo: string) (p: FieldPath) =
        if FieldPath.render p = "body.repository.full_name" then Some repo else None
    let wake (id: string) (person: UserId) : HookWake = { Id = id; Filter = repoFilter; As = person }
    let candidate (id: string) (person: UserId) : WakeCandidate =
        { Session = SessionId.create id |> expect
          Wakes = [ wake "w1" person ]
          Members = Set.singleton alice
          GrantedOffline = Set.singleton alice }
    let rung (candidates: WakeCandidate list) =
        HookWake.ringing (delivery "trinketworks/yession") candidates |> List.map SessionId.value

    testList "Doorbells (HookWake)" [
        testCase "a matching delivery starts a stopped session for a member with an offline grant" <| fun () ->
            Expect.equal (rung [ candidate "alpha" alice ]) [ "alpha" ] "the bell rings"

        testCase "a wake for somebody who is not a member rings nothing" <| fun () ->
            Expect.isEmpty
                (rung [ { candidate "alpha" bob with GrantedOffline = Set.ofList [ alice; bob ] } ])
                "a session cannot name a stranger to run for"

        testCase "a wake for a member without an offline grant here rings nothing" <| fun () ->
            Expect.isEmpty
                (rung [ { candidate "alpha" alice with GrantedOffline = Set.empty } ])
                "a grant withdrawn stops the bell at once"

        testCase "a delivery the wake filter does not match rings nothing" <| fun () ->
            Expect.isEmpty
                (HookWake.ringing (delivery "someone/else") [ candidate "alpha" alice ])
                "another repo"

        testCase "a matched wake that cannot ring is reported lapsed, with why" <| fun () ->
            let lapsed c = HookWake.lapsed (delivery "trinketworks/yession") c |> List.map (fun (w, why) -> w.As, why)
            Expect.equal
                (lapsed { candidate "alpha" bob with GrantedOffline = Set.ofList [ alice; bob ] })
                [ bob, "is not a member of the session" ]
                "a stranger"
            Expect.equal
                (lapsed { candidate "alpha" alice with GrantedOffline = Set.empty })
                [ alice, "has no offline grant that covers the session" ]
                "a withdrawn grant"
            Expect.isEmpty (lapsed (candidate "alpha" alice)) "a wake that rings is not lapsed"
            Expect.isEmpty
                (HookWake.lapsed (delivery "someone/else") { candidate "alpha" alice with GrantedOffline = Set.empty })
                "a delivery the wake does not match says nothing"

        testCase "one delivery starts at most launchesPerDelivery sessions" <| fun () ->
            let many = [ for i in 1 .. HookWake.launchesPerDelivery + 3 -> candidate (sprintf "s%d" i) alice ]
            Expect.equal (List.length (rung many)) HookWake.launchesPerDelivery "the rest wait for a later ring"

        testCase "an empty wake filter is refused" <| fun () ->
            Expect.isError (HookWake.admits DeliveryFilter.everything) "it would start the session on every delivery"

        testCase "a wake filter that names a field is admitted" <| fun () ->
            Expect.isOk (HookWake.admits repoFilter) "a filter with a constraint"

        testCase "a launch that is up keeps only the wakes it declared" <| fun () ->
            let withTwo =
                twoSessions
                |> ManagerState.addWake sessionA (wake "old" alice) |> Option.get
                |> ManagerState.addWake sessionA (wake "new" alice) |> Option.get
            let kept = ManagerState.keepWakes sessionA (Set.singleton "new") withTwo |> Option.get
            Expect.equal
                (ManagerState.tryFind sessionA kept |> Option.map (fun r -> r.Wakes |> List.map (fun w -> w.Id)))
                (Some [ "new" ])
                "the predecessor's wake is gone"

        testCase "clearing a session's wakes leaves the others' alone" <| fun () ->
            let both =
                twoSessions
                |> ManagerState.addWake sessionA (wake "a" alice) |> Option.get
                |> ManagerState.addWake sessionB (wake "b" alice) |> Option.get
            let cleared = ManagerState.clearWakes sessionA both |> Option.get
            Expect.equal
                (cleared.Sessions |> List.map (fun r -> r.Wakes |> List.map (fun w -> w.Id)))
                [ []; [ "b" ] ]
                "only alpha's went"

        testCase "dropping a wake that is not there changes nothing" <| fun () ->
            Expect.isNone (ManagerState.dropWake sessionA "ghost" twoSessions) "no write"

        testCase "a session's wakes round-trip through the state codec" <| fun () ->
            let woken = ManagerState.addWake sessionA (wake "w1" alice) twoSessions |> Option.get
            let decoded = ManagerCodec.toString woken |> ManagerCodec.fromString |> expect
            Expect.equal decoded woken "decode∘encode is the identity, wakes and all"

        testCase "a state file written before doorbells loads every session with none" <| fun () ->
            let old =
                """{"version":1,"sessions":[{"sessionId":"alpha","displayName":"Alpha work","createdAt":"2026-07-15T12:00:00.0000000+00:00","dataDir":"sessions/alpha"}]}"""
            let decoded = ManagerCodec.fromString old |> expect
            Expect.equal (decoded.Sessions |> List.map (fun r -> r.Wakes)) [ [] ] "no wakes"

        testCase "a subscribe request with a wake round-trips on the control wire" <| fun () ->
            let request : ControlWire.SubscribeHookRequest = { Filter = repoFilter; Wake = Some alice }
            Expect.equal
                (ControlWire.toString ControlWire.subscribeHookRequest request
                 |> ControlWire.fromString ControlWire.subscribeHookRequest)
                (Ok request)
                "the person comes through"

        testCase "a subscribe request from a session before doorbells reads as no wake" <| fun () ->
            Expect.equal
                (ControlWire.fromString
                    ControlWire.subscribeHookRequest
                    """{"filter":[{"path":"body.repository.full_name","equals":"trinketworks/yession"}]}"""
                 |> Result.map (fun r -> r.Wake))
                (Ok None)
                "an ordinary subscription"
    ]

let private notificationStreamTests =
    testList "Manager→Session notifications over SSE (reverse control leg)" [
        testCaseAsync "a pushed notification reaches the subscribed session, is scoped to it, and stops on cancel" <|
            async {
                let! server, url, hub =
                    startControlServer
                        [ "secret-a", (SessionId.create "sse-a" |> expect)
                          "secret-b", (SessionId.create "sse-b" |> expect) ]

                let mutable receivedA : SessionNotification list = []
                let mutable receivedB : SessionNotification list = []
                let cancelA = ControlClient.subscribeNotifications (ControlEndpoint.Address url) "secret-a" (fun n -> receivedA <- receivedA @ [ n ])
                let cancelB = ControlClient.subscribeNotifications (ControlEndpoint.Address url) "secret-b" (fun n -> receivedB <- receivedB @ [ n ])

                // The subscription connects asynchronously and notifications are not
                // buffered, so push until the first arrives (or a generous timeout).
                let! _ =
                    settledWithin 3000 (fun () ->
                        if List.isEmpty receivedA then hub.NotifySecret "secret-a" aDelivery
                        not (List.isEmpty receivedA))

                Expect.isTrue (not (List.isEmpty receivedA)) "A received the notification pushed to its secret"
                Expect.equal (List.head receivedA) aDelivery "the notification decoded correctly across the wire"
                Expect.isTrue (List.isEmpty receivedB) "B never received a notification pushed to A's secret (per-session scoping)"

                // Cancel closes the stream; the server unsubscribes the sink, so further
                // pushes never arrive. Both windows are absences: what was in flight has
                // landed, and then nothing more does.
                cancelA.Stop ()
                do! quietFor 200
                let settled = List.length receivedA
                hub.NotifySecret "secret-a" aDelivery
                do! quietFor 200
                Expect.equal (List.length receivedA) settled "after cancel, no further notifications arrive"

                cancelB.Stop ()
                server.close ignore
            }
    ]

/// POST a delivery the way a provider would: our own headers, our own body, no control
/// secret. Local to the suite because the product has no reason to make this request.
let private postDelivery (url: string) (headers: (string * string) list) (body: string) : Async<TestHttp.Reply> =
    TestHttp.post headers "application/json" body url

let private hookDeliveryStreamTests =
    testList "A hook delivery across the control channel (the relay end to end)" [
        testCaseAsync "a session subscribes, a signed delivery arrives on its notification stream, and unsubscribing stops it" <|
            async {
                let kek = "e2e-kek:BBBB"
                let endpoints =
                    WebhookRelay.endpointsFor
                        kek
                        [ { Name = "github"; Rotation = 0; Signature = WebhookRelay.SignatureSpec.webSub } ]
                let! server, url, _, _ =
                    startControlServerOver endpoints [ "secret-a", (SessionId.create "hook-a" |> expect) ]

                let mutable received : SessionNotification list = []
                let cancel = ControlClient.subscribeNotifications (ControlEndpoint.Address url) "secret-a" (fun n -> received <- received @ [ n ])

                let filter =
                    { Where = [ FieldPath.create "body.repository.full_name" |> expect, "trinketworks/yession" ] }
                let! subscription = ControlClient.subscribeHook (ControlEndpoint.Address url) "secret-a" { Filter = filter; Wake = None }
                let subscriptionId = expect subscription

                let body = """{"repository":{"full_name":"trinketworks/yession"}}"""
                let secret = (List.head endpoints).Secrets |> List.head
                let deliver () =
                    postDelivery
                        (sprintf "%s/hooks/github" url)
                        [ "x-hub-signature-256", "sha256=" + Interop.hmacSha256 secret body BinaryToTextEncoding.Hex ]
                        body

                // The relay's answer is checked BEFORE the wait: a delivery that never
                // arrives could be a refused signature, an undeclared endpoint, or a stream
                // that has not connected yet, and a bare timeout cannot tell those apart.
                let! accepted = deliver ()
                Expect.equal accepted.Status 204 "the relay accepted the signed delivery"

                // The stream connects asynchronously and nothing is buffered, so deliver
                // until the first arrives (or a generous timeout) — the sibling suite's rule.
                let! _ =
                    settledWithinAsync 3000 (fun () ->
                        async {
                            if List.isEmpty received then
                                let! _ = deliver ()
                                ()
                            return not (List.isEmpty received)
                        })

                match received with
                | WebhookDelivered (id, endpoint, _, delivered) :: _ ->
                    Expect.equal id subscriptionId "the delivery names the subscription that asked for it"
                    Expect.equal endpoint "github" "and the endpoint it arrived on"
                    Expect.equal delivered body "and carries the bytes the provider signed"
                | other -> failwithf "expected a delivery, got %A" other

                match! ControlClient.unsubscribeHook (ControlEndpoint.Address url) "secret-a" subscriptionId with
                | Ok dropped -> Expect.isTrue dropped "the subscription was there to drop"
                | Error e -> failwith e
                let settled = List.length received
                let! _ = deliver ()
                do! quietFor 200
                Expect.equal (List.length received) settled "after unsubscribing, deliveries stop"

                cancel.Stop ()
                server.close ignore
            }

        // The doorbell end to end, through the real Manager: what a stopped session left on
        // its record, a delivery signed as a provider signs it, and a real session process
        // that comes up for it.
        testCaseAsync "a signed delivery that matches a stopped session's doorbell starts the session" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/wake-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                Fs.ensureDir dataDir
                let keyStore = KeyStore.random ()
                let alice = UserId.create "alice" |> expect
                let woken = SessionId.create "woken" |> expect
                // Alice's connection with her grant for all her sessions, sealed before the
                // Manager opens the same store.
                let github : ConnectionId = { Scope = UserScope alice; Name = SecretName.create "github" |> expect }
                match! SecretStore.openStore (Some (SecretStore.StoreFiles.inDirectory dataDir)) keyStore with
                | Error e -> failwith (SecretStore.OpenError.describe e)
                | Ok store ->
                    let! stored = store.Connections.Set github "ghu_token"
                    stored |> expect |> ignore
                    let! granted = store.Offline.Set github (Some OfflineGrant.AllMySessions)
                    Expect.isTrue (expect granted) "the grant is on the connection"
                let filter : DeliveryFilter =
                    { Where = [ FieldPath.create "body.repository.full_name" |> expect, "trinketworks/yession" ] }
                ManagerStore.save
                    (dataDir + "/manager.json")
                    { ManagerState.empty with
                        Sessions =
                            [ { record "woken" "Woken" with
                                  Members = Set.singleton alice
                                  Wakes = [ { Id = "w1"; Filter = filter; As = alice } ] } ] }
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost
                            Secrets = Some (ProcessManager.DurableSecrets keyStore)
                            Webhooks = [ { Name = "github"; Rotation = 0; Signature = WebhookRelay.SignatureSpec.webSub } ] }
                let secret = (List.head pm.HookEndpoints).Secrets |> List.head
                let body = """{"repository":{"full_name":"trinketworks/yession"}}"""
                let! accepted =
                    postDelivery
                        (sprintf "http://127.0.0.1:%d/hooks/github" pm.EndpointPort.Value)
                        [ "x-hub-signature-256", "sha256=" + Interop.hmacSha256 secret body BinaryToTextEncoding.Hex ]
                        body
                Expect.equal accepted.Status 204 "the relay accepted the signed delivery"
                let! up =
                    settledWithin 20_000 (fun () ->
                        match (pm.TryFind woken).Value.Status with
                        | ProcessManager.Running _ -> true
                        | _ -> false)
                do! pm.StopAll ()
                Expect.isTrue up "the delivery started the stopped session"
            }
    ]

// -----------------------------------------------------------------------------
// MCP's own tool list (standard ListToolsResult, incl. raw-JSON inputSchema
// passthrough), as the session decodes a provider's `tools/list`.
// -----------------------------------------------------------------------------

// A tool with a real JSON-Schema input. The schema is written compact so the codec's
// re-serialisation round-trips it byte-for-byte (Thoth renders with no spaces at indent 0).
let private searchTool : McpTool =
    { McpTool.Name = "search"
      Title = Some "Search"
      Description = Some "Full-text search"
      InputSchema = """{"type":"object","properties":{"q":{"type":"string"}},"required":["q"]}""" }

let private mcpTests =
    testList "MCP tool list codec" [
        testCase "a tool list round-trips, inputSchema intact" <| fun () ->
            // MCP's own `Tool`, which the SESSION decodes a provider's `tools/list` into
            // (Plan 17). It no longer crosses the control leg, but the schema must survive
            // a round trip wherever it is carried.
            let original =
                { Tools =
                    [ searchTool
                      { McpTool.Name = "noop"; Title = None; Description = None; InputSchema = "{}" } ] }
            let roundTripped =
                ControlWire.toString McpRpc.toolList original
                |> ControlWire.fromString McpRpc.toolList
                |> expect
            Expect.equal roundTripped original "round-trip is identity (schema stays an object, optionals preserved)"

        testCase "inputSchema is a real JSON object on the wire, not a quoted string" <| fun () ->
            let json = ControlWire.toString McpRpc.toolList { Tools = [ searchTool ] }
            Expect.isTrue (json.Contains "\"inputSchema\":{") "the schema serialises as an embedded object"
    ]

// -----------------------------------------------------------------------------
// Session registry stream (Plan 09) — the Running set as full-snapshot
// frames, published to whoever serves sessions (an operator's serving binding).
// Codec, hub, and public-origin assembly are cheap tier; the SSE stream over a
// real Manager + real children is verify tier.
// -----------------------------------------------------------------------------

let private registryEntry (id: string) (name: string) (port: int) (pid: int) : ControlWire.SessionRegistryEntry =
    { Id = SessionId.create id |> expect
      Name = name
      Port = port
      Pid = pid
      Build = Some "1.2.3-beta.4"
      Announcements = [] }

let private registryTests =
    testList "Session registry: codec, projection & public origin (Plan 09)" [
        testCase "a registry frame round-trips through the control wire codec" <| fun () ->
            let original : ControlWire.SessionRegistryFrame =
                { Sessions = [ registryEntry "alpha" "Alpha work" 54321 4242; registryEntry "beta" "" 54322 1 ] }
            let roundTripped =
                ControlWire.toString ControlWire.sessionRegistryFrame original
                |> ControlWire.fromString ControlWire.sessionRegistryFrame
                |> expect
            Expect.equal roundTripped original "frame round-trip is identity"

        // The Manager publishes session VIEWS once; each consumer projects them. The registry's
        // projection is what a serving binding reconciles against, so it is pinned here — the
        // retained-hub mechanics it rides on are pinned once, with the MCP list.
        testCase "the registry frame is the Running sessions only, with the port and pid to reach them" <| fun () ->
            let views : ProcessManager.SessionView list =
                [ { Record = record "alpha" "Alpha work"; Status = ProcessManager.Running (54321, 4242, Some "1.2.3-beta.4"); Activity = None; Outputs = []; Tasks = None; Announcements = [] }
                  { Record = record "beta" "Beta work"; Status = ProcessManager.NotRunning; Activity = None; Outputs = []; Tasks = None; Announcements = [] }
                  { Record = record "gamma" "Gamma work"; Status = ProcessManager.Exited (Some 1); Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
            Expect.equal
                (ProcessManager.registryFrameOf views)
                { Sessions = [ registryEntry "alpha" "Alpha work" 54321 4242 ] }
                "only what is running is reachable, so only that is announced"
            Expect.equal
                (ProcessManager.registryFrameOf [])
                { Sessions = [] }
                "no sessions is the empty frame, which is the boot state a subscriber starts from"

        // The registry is what a serving binding and the deployment's own tracker read, so the
        // build belongs on the wire and not only on the page: "which build is this session
        // running" is a question asked by scripts as much as by people.
        testCase "the registry announces each running session's build" <| fun () ->
            let views : ProcessManager.SessionView list =
                [ { Record = record "alpha" "Alpha work"; Status = ProcessManager.Running (54321, 4242, Some "0.0.0-gf1ce52b"); Activity = None; Outputs = []; Tasks = None; Announcements = [] }
                  { Record = record "beta" "Beta work"; Status = ProcessManager.Running (54322, 4243, None); Activity = None; Outputs = []; Tasks = None; Announcements = [] } ]
            Expect.equal
                (ProcessManager.registryFrameOf views |> fun f -> f.Sessions |> List.map (fun e -> e.Build))
                [ Some "0.0.0-gf1ce52b"; None ]
                "what each launch reported, and nothing where it reported nothing"

        // Back-compat both ways: a frame written before the field decodes rather than failing,
        // and an absent build is absent on the wire rather than encoded as null.
        testCase "a frame without the build field decodes, and an absent build is not written" <| fun () ->
            let older =
                """{"sessions":[{"id":"alpha","name":"Alpha work","port":54321,"pid":4242}]}"""
                |> ControlWire.fromString ControlWire.sessionRegistryFrame
                |> expect
            Expect.equal (older.Sessions |> List.map (fun e -> e.Build)) [ None ] "an older peer is readable"
            let written =
                ControlWire.toString
                    ControlWire.sessionRegistryFrame
                    { Sessions = [ { registryEntry "alpha" "Alpha work" 54321 4242 with Build = None } ] }
            Expect.isFalse (written.Contains "build") "nothing known, nothing said"

        // The Manager relays what a session announces and does not read the data. A kind
        // that this build does not know must thus cross both codecs with its data whole.
        testCase "the registry frame relays the announcements of a session, with data that the Manager does not read" <| fun () ->
            let said : Announcement list =
                [ { Kind = "sandbox"; Name = "octo/hello:dev"; Data = """{"state":"running","backend":"docker","resources":["remote-ssh"]}""" }
                  { Kind = "a-kind-from-a-newer-build"; Name = "one"; Data = """{"nested":{"list":[1,2,3]},"flag":true}""" } ]
            let views : ProcessManager.SessionView list =
                [ { Record = record "alpha" "Alpha work"
                    Status = ProcessManager.Running (54321, 4242, None)
                    Activity = None
                    Outputs = []
                    Tasks = None
                    Announcements = said } ]
            let written = ProcessManager.registryFrameOf views |> ControlWire.toString ControlWire.sessionRegistryFrame
            Expect.stringContains written """"data":{"nested":{"list":[1,2,3]},"flag":true}""" "the data is an object on the wire, not a string"
            Expect.equal
                (written |> ControlWire.fromString ControlWire.sessionRegistryFrame |> expect |> fun f -> f.Sessions |> List.map (fun e -> e.Announcements))
                [ said ]
                "each kind, name and data, in order"

        testCase "a frame without the announcements field decodes to a session that announced nothing" <| fun () ->
            let older =
                """{"sessions":[{"id":"alpha","name":"Alpha work","port":54321,"pid":4242}]}"""
                |> ControlWire.fromString ControlWire.sessionRegistryFrame
                |> expect
            Expect.equal (older.Sessions |> List.map (fun e -> e.Announcements)) [ [] ] "an older Manager is readable"

        testCase "a session's announcements cross the control channel, and data that is not an object is refused" <| fun () ->
            let said : Announcement list = [ { Kind = "sandbox"; Name = "default"; Data = """{"state":"not-running"}""" } ]
            Expect.equal
                (ControlWire.toString ControlWire.sessionAnnounceReport said
                 |> ControlWire.fromString ControlWire.sessionAnnounceReport)
                (Ok said)
                "the whole set"
            for data in [ "[1]"; "\"text\""; "null"; "7" ] do
                Expect.isError
                    (ControlWire.fromString
                        ControlWire.sessionAnnounceReport
                        (sprintf """{"announcements":[{"kind":"sandbox","name":"default","data":%s}]}""" data))
                    (sprintf "the data %s is not an object" data)

        testCase "the Manager refuses a set of announcements past its limits, in words" <| fun () ->
            let one kind name : Announcement = { Kind = kind; Name = name; Data = "{}" }
            let refused (set: Announcement list) (fragment: string) =
                match Announcement.check set with
                | Ok _ -> failwithf "expected a refusal that names '%s'" fragment
                | Error reason -> Expect.stringContains reason fragment "the refusal says which limit"
            Expect.equal (Announcement.check [ one "sandbox" "default"; one "sandbox" "dev" ]) (Ok [ one "sandbox" "default"; one "sandbox" "dev" ]) "a small set passes"
            Expect.equal (Announcement.check []) (Ok []) "the empty set clears"
            refused [ one "" "default" ] "empty kind"
            refused [ one "Sandbox" "default" ] "a to z"
            refused [ one "sandbox" "" ] "empty name"
            refused [ one "sandbox" (String.replicate (Announcement.maxLabel + 1) "n") ] "limit is 128"
            refused [ one "sandbox" "dev"; one "sandbox" "dev" ] "more than one time"
            refused [ for n in 0 .. Announcement.maxCount -> one "sandbox" (string n) ] "limit is 64"
            refused [ { one "sandbox" "dev" with Data = sprintf """{"pad":"%s"}""" (String.replicate Announcement.maxData "x") } ] "limit is 65536"

        testCase "the sandbox kind reads back what it announced, and ignores a different kind" <| fun () ->
            let sandbox : ControlWire.SandboxAnnouncement =
                { Sandbox = "octo/hello:dev"; Running = true; Backend = "docker"; Resources = [ "ca"; "remote-ssh" ]; Door = None }
            let announcement = ControlWire.SandboxAnnouncement.announce sandbox
            Expect.equal announcement.Kind "sandbox" "the kind"
            Expect.equal announcement.Name "octo/hello:dev" "the name of the announcement is the sandbox"
            Expect.equal
                announcement.Data
                """{"state":"running","backend":"docker","resources":["ca","remote-ssh"]}"""
                "the data that a follower reads"
            Expect.equal (ControlWire.SandboxAnnouncement.read announcement) (Some (Ok sandbox)) "a round trip"
            Expect.equal
                (ControlWire.SandboxAnnouncement.read { announcement with Data = """{"state":"running","backend":"docker","resources":[],"port":8080}""" })
                (Some (Ok { sandbox with Resources = [] }))
                "a field from a newer build is ignored"

        testCase "the sandbox kind carries the door of a session that has one" <| fun () ->
            let sandbox : ControlWire.SandboxAnnouncement =
                { Sandbox = "octo/hello:dev"; Running = true; Backend = "docker"; Resources = []; Door = Some "/run/yession/doors/S1.sock" }
            let announcement = ControlWire.SandboxAnnouncement.announce sandbox
            Expect.equal
                announcement.Data
                """{"state":"running","backend":"docker","resources":[],"door":"/run/yession/doors/S1.sock"}"""
                "the data that a follower reads"
            Expect.equal (ControlWire.SandboxAnnouncement.read announcement) (Some (Ok sandbox)) "a round trip"
            Expect.equal (ControlWire.SandboxAnnouncement.read { announcement with Kind = "port" }) None "not a sandbox"
    ]

// --- Public access: the deployment's two addresses as one value (Plan 09) ----------------

let private publicAccessTests =
    let sessionId = SessionId.create "ui-render" |> expect
    let addressOf managerUrl sessionUrl =
        PublicAccess.create managerUrl sessionUrl
        |> Result.map (PublicAccess.sessionAddress sessionId 54321)
    let errorOf managerUrl sessionUrl =
        match PublicAccess.create managerUrl sessionUrl with
        | Error e -> e
        | Ok _ -> "expected an error, got Ok"
    testList "Public access (Plan 09)" [
        testCase "a published issuer is an https origin, and nothing else" <| fun () ->
            Expect.equal
                (IssuerOrigin.create "https://home.example.ts.net/" |> Result.map IssuerOrigin.value)
                (Ok "https://home.example.ts.net")
                "a trailing slash is dropped"
            for refused, why in
                [ "http://home.example.ts.net", "plain http: a relying party fetches keys only over TLS"
                  "https://home.example.ts.net/oidc", "a path: the documents are served at an origin root"
                  "https://", "no host"
                  "https://home example", "whitespace" ] do
                Expect.isError (IssuerOrigin.create refused) why

        testCase "unset means loopback: the Manager is its own endpoint, sessions their own ports" <| fun () ->
            let access = PublicAccess.create "" "" |> expect
            Expect.equal access Loopback "neither variable set"
            Expect.equal (PublicAccess.managerUrl access) None "the caller substitutes its own endpoint URL"
            Expect.equal
                (PublicAccess.sessionAddress sessionId 54321 access)
                { Url = "http://127.0.0.1:54321"; Mount = "" }
                "the pre-Plan-09 loopback address, at an origin root"

        // Plan 11. One statement of the precedence, reused by the Manager's OIDC issuer and
        // by the origin a session publishes to its clients — so the two provably agree, and
        // a client's offer to reopen a stopped session cannot point somewhere the login
        // bounce does not.
        testCase "managerUrlOr: a configured public origin always beats the caller's endpoint" <| fun () ->
            let fronted = PublicAccess.create "https://yession.example.com" "https://{id}.example.com" |> expect
            Expect.equal
                (PublicAccess.managerUrlOr (Some "http://127.0.0.1:8321") fronted)
                (Some "https://yession.example.com")
                "a loopback endpoint is unreachable from a browser that is not on this machine"

        testCase "managerUrlOr: loopback falls back to the endpoint the caller knows" <| fun () ->
            let loopback = PublicAccess.create "" "" |> expect
            Expect.equal
                (PublicAccess.managerUrlOr (Some "http://127.0.0.1:8321") loopback)
                (Some "http://127.0.0.1:8321")
                "on a single machine the Manager's own endpoint IS its public origin"

        testCase "managerUrlOr: with neither there is nothing to offer" <| fun () ->
            let loopback = PublicAccess.create "" "" |> expect
            Expect.equal (PublicAccess.managerUrlOr None loopback) None "a session with no Manager has nowhere to send anyone"

        testCase "a fronted Manager without fronted sessions is refused, not half-deployed" <| fun () ->
            // The mirror of the case below: a public issuer would register loopback
            // session addresses and OAuth callbacks nobody remote can reach.
            let message = errorOf "https://yession.example.com/" ""
            Expect.isTrue (message.Contains "YESSION_SESSION_URL") "the message names the missing variable"
            Expect.isTrue (message.Contains "127.0.0.1") "and why it cannot work"

        testCase "sessions fronted without the Manager is refused, not warned about" <| fun () ->
            // Always broken: the session bounces its users to the Manager to log in, so a
            // remote browser would be sent to 127.0.0.1. A half-set pair has no
            // constructor in either direction.
            let message = errorOf "" "https://home.example.ts.net:{port}"
            Expect.isTrue (message.Contains "YESSION_MANAGER_URL") "the message names the missing variable"
            Expect.isTrue (message.Contains "127.0.0.1") "and why it cannot work"

        testCase "a template describes whichever topology the operator's proxy implements" <| fun () ->
            let manager = "https://example.com"
            Expect.equal
                (addressOf manager "https://home.example.ts.net:{port}")
                (Ok { Url = "https://home.example.ts.net:54321"; Mount = "" })
                "port mirroring: a shared host, a port per session, at an origin root"
            Expect.equal
                (addressOf manager "https://{id}.sessions.example.com")
                (Ok { Url = "https://ui-render.sessions.example.com"; Mount = "" })
                "a subdomain per session: still an origin root, so no prefix"
            Expect.equal
                (addressOf manager "https://example.com/s/{id}")
                (Ok { Url = "https://example.com/s/ui-render"; Mount = "/s/ui-render" })
                "a path per session: the mount is the path component, derived from the same string"
            Expect.equal
                (addressOf manager "https://example.com/s/{id}/")
                (Ok { Url = "https://example.com/s/ui-render"; Mount = "/s/ui-render" })
                "a trailing slash is normalised away, so callers append their own path"

        testCase "a session knows its mount before it has a port" <| fun () ->
            // Everything a session fixes at boot depends on the mount — the shell's
            // `<base href>`, the cookie's `Path`, the prefix stripped off requests — and
            // its port is only assigned when it binds. So the mount derives from the id
            // alone, and a template that puts {port} in its PATH is refused.
            let mountOf sessionUrl =
                PublicAccess.create "https://example.com" sessionUrl
                |> Result.map (PublicAccess.sessionMount sessionId)
            Expect.equal (mountOf "https://example.com/s/{id}") (Ok "/s/ui-render") "path-mounted"
            Expect.equal (mountOf "https://{id}.example.com") (Ok "") "a subdomain is an origin root"
            Expect.equal (mountOf "https://example.com:{port}") (Ok "") "so is a port mirror"
            Expect.equal (PublicAccess.sessionMount sessionId Loopback) "" "and so is loopback"
            Expect.isTrue
                ((errorOf "https://example.com" "https://example.com/p/{port}").Contains "{port} in its path")
                "a mount that needed the port would not be knowable at boot"

        // Plan 13. This one predicate decides whether the client may promise that local
        // work survives a restart, so it has to answer for every template shape rather than
        // for the two anyone had in mind.
        testCase "a session keeps its address exactly when the template never names a port" <| fun () ->
            let stableOf sessionUrl =
                PublicAccess.create "https://example.com" sessionUrl
                |> Result.map PublicAccess.sessionAddressIsStable
            Expect.equal (stableOf "https://example.com/s/{id}") (Ok true) "path-mounted: derived from the id"
            Expect.equal (stableOf "https://{id}.example.com") (Ok true) "a subdomain per session is stable too"
            Expect.equal (stableOf "https://example.com:{port}") (Ok false) "port mirroring moves every launch"
            Expect.equal (stableOf "https://example.com:{port}/s/{id}") (Ok false) "and naming both is still a moving port"
            // The zero-config default is the one that most needs to say so, because it is
            // what someone gets without having thought about addressing at all.
            Expect.isFalse (PublicAccess.sessionAddressIsStable Loopback) "loopback is 127.0.0.1:{port}"

        // The opening screen sends a browser that keeps a session's shell straight to it, so it
        // must know that address before the launch. Only a stable template gives one.
        testCase "a session's address is known before its launch exactly when it is stable" <| fun () ->
            let sessionId = SessionId.create "early" |> expect
            let earlyOf sessionUrl =
                PublicAccess.create "https://example.com" sessionUrl
                |> Result.map (PublicAccess.stableSessionAddress sessionId >> Option.map (fun address -> address.Url))
            Expect.equal (earlyOf "https://example.com/s/{id}") (Ok (Some "https://example.com/s/early")) "path-mounted"
            Expect.equal (earlyOf "https://{id}.example.com") (Ok (Some "https://early.example.com")) "a subdomain per session"
            Expect.equal (earlyOf "https://example.com:{port}") (Ok None) "a port mirror waits for the port"
            Expect.equal (PublicAccess.stableSessionAddress sessionId Loopback) None "and so does loopback"

        testCase "the auth cookie is scoped to the path the session is served under" <| fun () ->
            // A real narrowing where sessions share a host: a path-mounted session's
            // cookie is no longer sent to its siblings. At an origin root, unchanged.
            Expect.isTrue ((Cookies.set CookieScheme.AnyScheme "yession_auth_x" "/s/ui-render" "v").Contains "Path=/s/ui-render/") "scoped to the mount"
            Expect.isTrue ((Cookies.set CookieScheme.AnyScheme "yession_auth_x" "" "v").Contains "Path=/") "root-mounted is unchanged"

        // A session served over https keeps its cookie off plain HTTP. One served over http
        // cannot: a browser drops a `Secure` cookie that an http response set.
        testCase "the auth cookie is Secure where the sessions are served over https" <| fun () ->
            let scheme = PublicAccess.create "https://example.com" "https://example.com/s/{id}" |> Result.map Cookies.schemeFor
            let cookie = scheme |> Result.map (fun s -> Cookies.set s "yession_auth_x" "/s/x" "v")
            Expect.equal cookie (Ok "yession_auth_x=v; Path=/s/x/; HttpOnly; SameSite=Lax; Secure") "https carries Secure"

        testCase "the auth cookie is not Secure on loopback" <| fun () ->
            let cookie = Cookies.set (Cookies.schemeFor Loopback) "yession_auth_x" "" "v"
            Expect.equal cookie "yession_auth_x=v; Path=/; HttpOnly; SameSite=Lax" "loopback http carries no Secure"

        testCase "the auth cookie is not Secure where the sessions are fronted over http" <| fun () ->
            let scheme = PublicAccess.create "https://example.com" "http://example.com:{port}" |> Result.map Cookies.schemeFor
            Expect.equal scheme (Ok CookieScheme.AnyScheme) "the session's own scheme decides, not the Manager's"

        testCase "a session template without a placeholder is refused" <| fun () ->
            // Before this type the port was appended implicitly, so a bare origin was the
            // documented spelling and `http://host:8443` silently produced
            // `http://host:8443:54321`. Now the template says where the port goes.
            let message = errorOf "https://example.com" "http://home.example.ts.net:8443"
            Expect.isTrue (message.Contains "{id} or {port}") "the message names the placeholders"

        testCase "an unknown placeholder is refused rather than passed through literally" <| fun () ->
            let message = errorOf "https://example.com" "https://example.com/s/{name}"
            Expect.isTrue (message.Contains "{name}") "the message quotes the offending token"

        testCase "a Manager origin is scheme + host, never a path or a placeholder" <| fun () ->
            // Its routes are origin-anchored and its issuer is a concatenation base, so a
            // path would work only if the proxy stripped it again — refused rather than
            // shipped as an unverified maybe.
            // A session URL rides along so the ORIGIN error is the one under test, not
            // the half-set refusal.
            let sessions = "https://{id}.example.com"
            Expect.isTrue
                ((errorOf "https://example.com/yession" sessions).Contains "origin root")
                "a path prefix on the Manager is refused"
            Expect.isTrue
                ((errorOf "https://{id}.example.com" sessions).Contains "placeholder")
                "the Manager is one address, so a placeholder means nothing"
            Expect.isTrue
                ((errorOf "example.com" sessions).Contains "http://")
                "a scheme is required"
    ]

let private registryStreamTests =
    testList "Session registry stream over SSE (Plan 09)" [
        testCaseAsync "the stream snapshots on subscribe, follows launch/stop, and the public origin reaches link + redirect URI" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/reg-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                // The two mechanisms a real deployment uses, both driven by the same
                // declaration: the Manager holds the parsed value (its open links), and a
                // spawned session parses the same variables from the env it inherits (its
                // redirect URI).
                //
                // The Manager's public origin is a loopback one HERE because it is also the
                // OIDC issuer the launched session fetches discovery against — the standing
                // requirement that a fronted Manager's URL resolve from its own host, which
                // a made-up hostname would not. Bound before the Manager is, because the
                // Manager is told it (`frontOrigin`).
                let! front = frontOrigin ()
                let managerUrl = front.Origin
                let sessionUrl = "http://home.example.ts.net:{port}"
                let access = PublicAccess.create managerUrl sessionUrl |> expect
                let! pm =
                    ProcessManager.createWithUi
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.localhost
                            Public = access }
                        (Some ManagerUi.tryHandle)
                front.PointAt pm.EndpointPort.Value
                let baseUrl = sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value

                let frames = ResizeArray<ControlWire.SessionRegistryFrame> ()
                let cancel = ControlClient.subscribeSessions baseUrl (fun f -> frames.Add f)

                // The retained snapshot arrives on connect: nothing runs yet.
                do! waitUntil "the empty snapshot" (fun () -> frames |> Seq.exists (fun f -> List.isEmpty f.Sessions))

                let record = pm.CreateSession "reg-1" "Registry One" |> expect
                do! Support.withEnv
                        [ "YESSION_MANAGER_URL", Some managerUrl
                          "YESSION_SESSION_URL", Some sessionUrl ]
                        (fun () -> async {
                            let! launched = pm.Launch record.SessionId
                            let port = expect launched
                            do! waitUntil "the launch frame" (fun () ->
                                    frames
                                    |> Seq.exists (fun f ->
                                        f.Sessions
                                        |> List.exists (fun e -> SessionId.value e.Id = "reg-1" && e.Port = port && e.Name = "Registry One")))

                            // A reconnect's FIRST frame is the current snapshot — reconnecting IS
                            // the recovery protocol, and one connect-read-disconnect is a poll.
                            let mutable second : ControlWire.SessionRegistryFrame option = None
                            let cancelSecond = ControlClient.subscribeSessions baseUrl (fun f -> if second.IsNone then second <- Some f)
                            do! waitUntil "the second subscription's snapshot" (fun () -> second.IsSome)
                            cancelSecond.Stop ()
                            Expect.isTrue
                                (second.Value.Sessions |> List.exists (fun e -> e.Port = port))
                                "a fresh subscriber's first frame is the current snapshot"

                            // The public address reaches both browser-facing URLs: the address
                            // `/open` hands the browser to (the row itself links to `/open`, a
                            // path on the Manager's own origin, so it never spells a host) and
                            // the session's registered OAuth redirect URI (via the env the child
                            // inherited at spawn).
                            let! rendered = Interop.getText (baseUrl + "/") |> Interop.awaitPromise
                            Expect.isTrue
                                (rendered.Contains "href=\"/sessions/reg-1/open\"")
                                "the row links to the open route on the Manager's own origin"
                            let! opening = TestHttp.getUnredirected [] (baseUrl + "/sessions/reg-1/open")
                            Expect.isTrue
                                ((TestHttp.requiredHeader "location" opening).StartsWith (sprintf "http://home.example.ts.net:%d/" port))
                                "and /open hands the browser to the public origin"
                            let! login = OidcHttp.getWithJar (OidcHttp.newJar ()) (sprintf "http://127.0.0.1:%d/login" port)
                            Expect.equal login.Status 302 "/login redirects into the authorize chain"
                            Expect.isTrue
                                (login.Location.Contains (sprintf "home.example.ts.net%%3A%d%%2Fcallback" port))
                                "the registered redirect URI carries the public origin"

                            // A stop pushes a fresh frame without the session.
                            let seen = frames.Count
                            let! stopped = pm.Stop record.SessionId
                            expect stopped
                            do! waitUntil "the stop frame" (fun () ->
                                    frames |> Seq.skip seen |> Seq.exists (fun f -> List.isEmpty f.Sessions))
                        })

                cancel.Stop ()
                do! pm.StopAll ()
                front.Close ()
            }

        testCaseAsync "the stream is gated by the Manager's strategy: the deny-everything default refuses it" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/reg-deny-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.createWithUi
                        (ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ])
                        (Some ManagerUi.tryHandle)
                let! reply = OidcHttp.getWithJar (OidcHttp.newJar ()) (sprintf "http://127.0.0.1:%d/sessions/stream" pm.EndpointPort.Value)
                Expect.equal reply.Status 401 "no strategy, no registry — same gate as every management route"
                do! pm.StopAll ()
            }

        testCaseAsync "under trusted-headers, only a request asserting an identity reaches the stream" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/reg-th-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.createWithUi
                        { ProcessManager.Options.defaults dataDir nodePath [ "app/SessionMain.js" ] with
                            Strategy = Some Strategy.trustedHeaders }
                        (Some ManagerUi.tryHandle)
                let url = sprintf "http://127.0.0.1:%d/sessions/stream" pm.EndpointPort.Value
                let! bare = OidcHttp.getWithJar (OidcHttp.newJar ()) url
                Expect.equal bare.Status 401 "a header-less request is refused (a serving binding must assert itself)"
                // The SSE response never ends, so probe the status only: register a
                // subscriber through the client and expect its snapshot to arrive.
                let mutable snapshot : ControlWire.SessionRegistryFrame option = None
                let cancel =
                    ControlClient.subscribeSessionsAs
                        [ Strategy.SubjectHeader, "serving-binding" ]
                        (sprintf "http://127.0.0.1:%d" pm.EndpointPort.Value)
                        (fun f -> if snapshot.IsNone then snapshot <- Some f)
                let! _ = settledWithin 5000 (fun () -> snapshot.IsSome)
                cancel.Stop ()
                Expect.equal snapshot (Some { ControlWire.SessionRegistryFrame.Sessions = [] }) "an asserted identity gets the snapshot"
                do! pm.StopAll ()
            }
    ]

let tests =
    testList "Phase4" [
        stateTests
        archiveTests
        queryTests
        uiRenderTests
        displayNameValueTests
        publicAccessTests
        themeContrastTests
        peopleMarkTests
        brandTests
        sseTests
        notificationTests
        hookRelayTests
        hookWakeTests
        mcpTests
        registryTests
        Tag.needs "Session as an OS process (Step 23)" [ Tag.Ports; Tag.Native ] (fun () -> processTests)
        // `Sandbox` because this is the one suite that lets a real child session pick its own
        // sandbox DEFAULT, and that default has been srt since "confine by default" (#83).
        // Untagged, on a box that cannot build the nested sandbox, the child's environment
        // fails to start and the suite's `WaitFor` fails at once, quoting the sandbox's own
        // reason (`Peer.environmentRefusal`) — a red where the tag makes it a skip.
        Tag.needs "Session-owned environment across real processes" [ Tag.Ports; Tag.Native; Tag.Sandbox ] (fun () -> controlRpcTests)
        Tag.needs "A stopped session's docker objects" [ Tag.Ports; Tag.Native; Tag.Docker ] (fun () -> stopLeavesNothingTests)
        // `Ports` only: one bare `node:http` server writing two strings, and the SSE client
        // reading them. Nothing spawns, so nothing here needs `Native`.
        Tag.needs "SSE consumption across read boundaries" [ Tag.Ports ] (fun () -> sseStreamTests)
        // `Ports` for the same reason: one `node:http` server refusing one connection, and
        // the only observer of what the client did with it is that server's own socket.
        Tag.needs "SSE subscription that gives up for good" [ Tag.Ports ] (fun () -> sseGiveUpTests)
        // `Ports` for the same reason again: one `node:http` server, two events in one write,
        // and the only observer of what the client concluded is that server's connection count.
        Tag.needs "SSE delivery to a subscriber that throws" [ Tag.Ports ] (fun () -> sseThrowingSinkTests)
        Tag.needs "Manager→Session notifications over SSE (reverse control leg)" [ Tag.Ports ] (fun () -> notificationStreamTests)
        Tag.needs "A hook delivery across the control channel (the relay end to end)" [ Tag.Ports ] (fun () -> hookDeliveryStreamTests)
        Tag.needs "Session registry stream over SSE (Plan 09)" [ Tag.Ports; Tag.Native ] (fun () -> registryStreamTests)
        // `Ports` only: an unclaimed address is answered before anything is launched.
        Tag.needs "An address the Manager does not claim" [ Tag.Ports ] (fun () -> unroutedTests)
        Tag.needs "Management UI flow (Step 25)" [ Tag.Ports; Tag.Native ] (fun () -> uiFlowTests)
        Tag.needs "Archiving over the process boundary" [ Tag.Ports; Tag.Native ] (fun () -> archiveFlowTests)
        // `Ports` only: the rule answers before anything is launched.
        Tag.needs "The Manager's request-origin rule" [ Tag.Ports ] (fun () -> requestOriginTests)
        Tag.needs "Is the session reachable yet (Plan 11)" [ Tag.Ports; Tag.Native ] (fun () -> readinessTests)
        // `Ports` only: a ProcessManager binds its control endpoint on creation, but nothing
        // here launches a child — the invariant is about the moment BEFORE the first launch.
        Tag.needs "Registry writes announce themselves (UX review P0)" [ Tag.Ports ] (fun () -> registryPublishTests)
        Tag.needs "One session, one child (the launch in flight)" [ Tag.Ports ] (fun () -> launchOnceTests)
        // `Ports` only: each case runs one process, a Manager of its own. That Manager makes
        // the launch, and a launch that ends its Manager ends only that process.
        Tag.needs "A launch of a session whose program does not run" [ Tag.Ports ] (fun () -> launchOfNoRunTests)
        // `Ports` only: the case runs one process, which makes one launch of a stand-in.
        Tag.needs "A launch of a session that ended before it was ready" [ Tag.Ports ] (fun () -> launchThatEndedEarlyTests)
        Tag.needs "Opening a session that is already running" [ Tag.Ports ] (fun () -> openRunningTests)
        Tag.needs "Opening a session that is not running yet" [ Tag.Ports ] (fun () -> openStoppedTests)
        Tag.needs "Idle reaping over the process boundary (Plan 11)" [ Tag.Ports; Tag.Native ] (fun () -> reapingTests)
        // `Sandbox` for the same reason: the packaged child picks the sandbox DEFAULT, and this
        // suite waits on an environment that reached Running and a command that exited 0 —
        // neither of which happens on a box that cannot build the nested sandbox, where the
        // wait fails at once with the sandbox's own reason instead of skipping.
        Tag.needs "Executable composition (Step 27/28)" [ Tag.Ports; Tag.Native; Tag.Sandbox ] (fun () -> compositionTests)
        Tag.needs "Telemetry over the process boundary (Plan 04)" [ Tag.Ports; Tag.Native ] (fun () -> telemetryTests)
    ]
