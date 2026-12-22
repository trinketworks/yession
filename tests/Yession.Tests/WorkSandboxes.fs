module Yession.Tests.WorkSandboxes

// The session's named WorkSandboxes (Plan 15, stage 2). What is worth pinning is the
// ENSURE contract and the credential-handling rules, because those are what the
// declarative form and the shared trust boundary respectively rest on:
//
//   * the same ask twice is the same sandbox, and records nothing — otherwise folding a
//     file into these commands at every boot accumulates instead of converging;
//   * a DIFFERENT ask is refused rather than silently recreated, because recreating kills
//     whatever is running inside;
//   * what a forwarded credential provisions reaches the sandbox's environment and NOTHING
//     else — the event carries the names and whose, and cannot carry a value — and it is
//     taken back when the sandbox stops.

open System
open Fable.Pyxpecto
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Repos
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Tools
open Yession.Domain.Chat
open Yession.Domain.Terminals
open Yession.Host
open Yession.Session
open Yession.App.Codecs

let private expect result =
    match result with
    | Ok v -> v
    | Error e -> failwithf "invariant: %A" e

let private sessionId = SessionId.create "sess-sandboxes" |> expect
let private ada = UserRef (UserId.create "ada" |> expect)
/// Ada as a credential is lent on: the same person, where the type asks for a principal.
let private fixedClock () = DateTimeOffset (2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
let private newLog () : EventLog<SessionEvent> = InMemoryEventLog.create sessionId fixedClock

let private sandbox (raw: string) = SandboxRef.parse raw |> expect

/// What an act note said beyond its headline. A reader rather than a match at every call
/// site: the split is the thing under test in several cases here, and a case that has to
/// destructure a union to ask its question reads as being about the union.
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

/// The ask most of these cases make: nothing in particular about the sandbox, some
/// connections forwarded into it — selected under `uses`, as a repo selects them, on a host
/// where each resource name is the connection of that name (`everyResourceAConnection`). The
/// spec half has its own cases below.
let private forwarding (names: string list) : SandboxRequest =
    { Spec = { EnvironmentSpec.defaults with Uses = names |> List.map (ResourceName.create >> expect) } }

/// The host these cases run on: every resource a spec selects is the connection of the same
/// name by both its routes, needed under `uses` and wanted under `wants` — what an operator
/// offering `github: { connection: { github: [git, api] } }` comes to, without a profile to
/// load.
let private everyResourceAConnection (spec: EnvironmentSpec) : Result<SelectionGrant, string> =
    let byEveryRoute (names: ResourceName list) =
        names |> List.collect (fun name -> ConnectionRoute.all |> List.map (fun route -> ResourceName.value name, route))
    Ok
        { SelectionGrant.none with
            Connections = { Needed = byEveryRoute spec.Uses; Wanted = byEveryRoute spec.Wants } }

/// Both routes of github, which is what `everyResourceAConnection` forwards it by.
let private byEveryRoute (connection: ConnectionName) : Map<ConnectionName, ConnectionRoute list> =
    Map.ofList [ connection, ConnectionRoute.all ]

/// The one connection these cases forward, as a name.
let private github : ConnectionName = ConnectionName.create "github" |> expect

/// An ask that differs from the default in the SPEC rather than the forwarding — the half
/// only a declared sandbox has ever been able to name.
let private workingIn (dir: string) : SandboxRequest =
    { SandboxRequest.defaults with
        Spec = { EnvironmentSpec.defaults with WorkingDirectory = Some dir } }

/// A stand-in environment that records nothing but whether it is up. The registry's
/// contract is about WHICH environments exist and what they were built with, so a real
/// sandbox would only add a process to the test.
let private fakeEnvironmentHolding (realisation: string list) =
    let mutable running = false
    ({ Ensure = fun _ _ -> async { running <- true; return EnvironmentAvailable }
       Spawn = fun _ _ -> async { return Error "not under test" }
       SpawnBytes = fun _ _ -> async { return Error "no byte spawn in this fixture" }
       SpawnPty = fun _ _ _ _ -> async { return Error "not under test" }
       Stop = fun () -> async { running <- false }
       CurrentRef = fun () -> if running then Some "fake" else None
       Shell = fun () -> None
       // Gated on `running` like `CurrentRef` beside it, because the real one is: what a
       // sandbox holds is a fact about a sandbox that exists. A fake that answered either way
       // would let the listing test pass while the panel spoke for a sandbox that had gone.
       Realisation = fun () -> if running then realisation else []
       WriteScope = fun () -> None }
     : SessionEnvironment.SessionEnvironment)

let private fakeEnvironment () = fakeEnvironmentHolding []

/// An environment that refuses to come up — the container failed, or failed its own checks.
let private fakeEnvironmentFailing (reason: string) : SessionEnvironment.SessionEnvironment =
    { Ensure = fun _ _ -> async { return EnvironmentUnavailable reason }
      Spawn = fun _ _ -> async { return Error reason }
      SpawnBytes = fun _ _ -> async { return Error reason }
      SpawnPty = fun _ _ _ _ -> async { return Error reason }
      Stop = fun () -> async { return () }
      CurrentRef = fun () -> None
      Shell = fun () -> None
      Realisation = fun () -> []
      WriteScope = fun () -> None }

/// A registry whose one environment stays coming up until the case releases it, so that a
/// case can ask again while a start is in flight. `Entered` resumes when the start is in the
/// slow part, and `Creates` counts the environments the registry made.
type private SlowStart =
    { Sandboxes : WorkSandboxes.WorkSandboxes
      Release : unit -> unit
      Entered : Async<unit>
      Creates : unit -> int }

let private slowName = sandbox "octo/hello:dev"

let private slowStart (ends: EnsureEnvironmentResult) : Async<SlowStart> =
    let release, released = Support.latch ()
    let enter, entered = Support.latch ()
    let mutable creates = 0
    let environment : SessionEnvironment.SessionEnvironment =
        { fakeEnvironment () with
            Ensure =
                fun _ _ ->
                    async {
                        enter ()
                        do! released
                        return ends
                    } }
    async {
        let! sandboxes =
            WorkSandboxes.create
                { Backend = fun _ -> "fake"
                  Describe = fun _ -> None
                  CommitOf = fun _ -> None
                  Checkout = fun _ -> None
                  Credentials = []
                  Selection = everyResourceAConnection
                  Proxy = WorkSandboxes.ProxyProvider.none
                  Identity = WorkSandboxes.IdentityProvider.none
                  Standing = []
                  Create =
                      fun _ _ _ ->
                          creates <- creates + 1
                          Ok environment
                  Log = newLog ()
                  Clock = fixedClock
                  Session = sessionId }
        return
            { Sandboxes = sandboxes
              Release = release
              Entered = entered
              Creates = fun () -> creates }
    }

/// A `default` as an operator declares one: nothing in particular about it.
let private declaredDefault : (SandboxName * SandboxRequest) list =
    [ SandboxRef.name SandboxRef.defaultRef, SandboxRequest.defaults ]

/// A registry over fake environments, plus the record of what each was BUILT with — which
/// is where a forwarded credential would have to appear, and the only place it may.
let private registryDeclaringWithSpecs
    (log: EventLog<SessionEvent>)
    (credentials: WorkSandboxes.CredentialSource list)
    (standing: (SandboxName * SandboxRequest) list)
    =
    let built = ResizeArray<string * WorkSandboxes.Provision> ()
    let specs = ResizeArray<string * string option> ()
    async {
        let! created =
            WorkSandboxes.create
                { Backend = fun _ -> "fake"
                  Describe = fun _ -> None
                  CommitOf = fun _ -> None
                  Checkout = fun _ -> None
                  Credentials = credentials
                  Selection = everyResourceAConnection
                  Proxy = WorkSandboxes.ProxyProvider.none
                  Identity = WorkSandboxes.IdentityProvider.none
                  Standing = standing
                  Create =
                    fun name spec provision ->
                        built.Add (SandboxRef.render name, provision)
                        specs.Add (SandboxRef.render name, spec.WorkingDirectory)
                        Ok (fakeEnvironment ())
                  Log = log
                  Clock = fixedClock
                  Session = sessionId }
        return created, built, specs
    }

/// The same over a session whose operator declared a `default` and nothing else — the
/// profile every session these cases stand for would have: nothing makes a `default` up.
let private registryWithSpecs (log: EventLog<SessionEvent>) (credentials: WorkSandboxes.CredentialSource list) =
    registryDeclaringWithSpecs log credentials declaredDefault

/// A registry whose sandboxes all come up holding something wider than they asked for —
/// what a host that could not scope a grant hands back.
let private registryHolding (log: EventLog<SessionEvent>) (realisation: string list) =
    async {
        let! created =
            WorkSandboxes.create
                { Backend = fun _ -> "fake"
                  Describe = fun _ -> None
                  CommitOf = fun _ -> None
                  Checkout = fun _ -> None
                  Credentials = []
                  Selection = everyResourceAConnection
                  Proxy = WorkSandboxes.ProxyProvider.none
                  Identity = WorkSandboxes.IdentityProvider.none
                  Standing = declaredDefault
                  Create = fun _ _ _ -> Ok (fakeEnvironmentHolding realisation)
                  Log = log
                  Clock = fixedClock
                  Session = sessionId }
        return created
    }

/// The same, for the cases that only care about the environment a sandbox was built with.
let private registry (log: EventLog<SessionEvent>) (credentials: WorkSandboxes.CredentialSource list) =
    async {
        let! sandboxes, built, _ = registryWithSpecs log credentials
        return sandboxes, built
    }

let private caller : ActorRef = ActorRef.Agent

/// What a start runs on: the agent, for a person.
let private starter : Authority = Authority.agentFor (Principal.User (UserId.create "ada" |> expect))

/// A source that provisions the given route into any sandbox. Records what it gave and what
/// it was asked to take back, which is the pair the revoke cases compare.
let private githubSource (route: string) : WorkSandboxes.CredentialSource * ResizeArray<string> =
    let revoked = ResizeArray<string> ()
    { Name = github
      Routes = ConnectionRoute.all
      Provision =
        fun _ _ ->
            async {
                return
                    WorkSandboxes.CredentialForwarding.Forwarded
                        { WorkSandboxes.Provision.empty with Env = Map.ofList [ "GITHUB_ROUTE", route ] }
            }
      Revoke = fun ref -> revoked.Add (SandboxRef.render ref)
      // Lends by NAME: what a block gets says whose credential it was asked for, which
      // is the whole of what the loan cases compare.
      Lend =
        fun authority _ _ _ _ lentInto ->
            async {
                return
                    { BlockEnv.GitConfig = None
                      BlockEnv.Vars =
                        [ "LENT_TO", Some (CredentialFor.token (Authority.credential authority)) ]
                        // And, where the declaration lends the token in variables of its own,
                        // which — so a case can see the registry asked for them.
                        @ (if List.isEmpty lentInto then [] else [ "LENT_INTO", Some (String.concat "," lentInto) ]) }
            }
      Retire = ignore },
    revoked

let private githubCredential (route: string) : WorkSandboxes.CredentialSource = fst (githubSource route)

let private eventsOf (log: EventLog<SessionEvent>) =
    async {
        let! page = log.Read None 1000
        return page.Events |> List.map (fun e -> e.Event)
    }

let private startedEvents (events: SessionEvent list) =
    events |> List.choose (function SessionEvent.WorkSandboxStarted s -> Some s | _ -> None)

/// The sandbox-lifecycle events in the order the log holds them, each with its MessageId — so
/// a test can assert the running act opens BEFORE the slow work and that the start or failure
/// resolves that same id.
let private lifecycleOf (events: SessionEvent list) =
    events
    |> List.choose (function
        | SessionEvent.WorkSandboxStarting s -> Some ("starting", s.MessageId)
        | SessionEvent.WorkSandboxStarted s -> Some ("started", s.MessageId)
        | SessionEvent.WorkSandboxStartFailed s -> Some ("failed", s.MessageId)
        | _ -> None)

// --- names --------------------------------------------------------------------------------

let private nameTests =
    testList "a sandbox name" [
        testCase "accepts what a container name, a directory and a label all survive" <| fun () ->
            for raw in [ "default"; "test"; "build-2"; "a_b"; "9" ] do
                Expect.isTrue (Result.isOk (SandboxName.create raw)) (sprintf "'%s' is a name" raw)
            // Leading punctuation, uppercase, spaces and separators are refused because a
            // name reaches a docker object name and a filesystem path, and escaping at
            // three call sites is three chances to forget.
            for raw in [ ""; "-test"; "_test"; "Test"; "my sandbox"; "a/b"; "a.b"; "../x" ] do
                Expect.isTrue (Result.isError (SandboxName.create raw)) (sprintf "'%s' is not a name" raw)

        testCase "the default is the one every session has always had" <| fun () ->
            Expect.equal (SandboxRef.render SandboxRef.defaultRef) "default" "named, not implicit"
    ]

let private normaliseTests =
    testList "forwarding lists" [
        // Two asks that MEAN the same thing must compare equal, or the second is refused
        // as a configuration change for a difference nobody made.
        testCase "normalise so an equivalent ask is an equal ask" <| fun () ->
            Expect.equal
                (ConnectionName.normalise [ " GitHub "; "github"; ""; "aws" ] |> List.map ConnectionName.value)
                [ "aws"; "github" ]
                "trimmed, lowercased, deduped, sorted"
            Expect.equal (ConnectionName.normalise []) [] "nothing stays nothing"
    ]

// --- the ensure contract --------------------------------------------------------------------

let private ensureTests =
    testList "ensure semantics" [

        // The whole point of the running act: it opens BEFORE the slow work — creating,
        // starting and verifying the container — not after, so the timeline shows the sandbox
        // coming up rather than dead air until it is already up. The start resolves that same
        // item, which is why the two carry ONE MessageId.
        testCaseAsync "a sandbox coming up records starting before started, under one id" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                let! events = eventsOf log
                match lifecycleOf events with
                | [ ("starting", opened); ("started", resolved) ] ->
                    Expect.equal opened resolved "the start resolves the very item the running act opened"
                | other -> failwithf "expected starting then started under one id, got %A" other
            }

        // A start that fails resolves the running act to a failure — never leaves it spinning
        // — and records no start.
        testCaseAsync "a sandbox that cannot come up records starting then failed, and no start" <|
            async {
                let log = newLog ()
                let! created =
                    WorkSandboxes.create
                        { Backend = fun _ -> "fake"
                          Describe = fun _ -> None
                          CommitOf = fun _ -> None
                          Checkout = fun _ -> None
                          Credentials = []
                          Selection = everyResourceAConnection
                          Proxy = WorkSandboxes.ProxyProvider.none
                          Identity = WorkSandboxes.IdentityProvider.none
                          Standing = []
                          Create = fun _ _ _ -> Ok (fakeEnvironmentFailing "the docker daemon is not reachable")
                          Log = log
                          Clock = fixedClock
                          Session = sessionId }
                let sandboxes = created
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding []) with
                | Error reason -> Expect.equal reason "the docker daemon is not reachable" "the ask fails with why"
                | Ok _ -> failwith "a sandbox whose environment cannot come up must not report success"
                let! events = eventsOf log
                match lifecycleOf events with
                | [ ("starting", opened); ("failed", resolved) ] ->
                    Expect.equal opened resolved "the failure resolves the very item the running act opened"
                | other -> failwithf "expected starting then failed under one id, got %A" other
            }

        // A start can take minutes, and the sandbox joins the registry only when it is up. A
        // second ask in that time started the same sandbox again: one session ran the prepare
        // command of one sandbox three times at once, in the same directories.
        testCaseAsync "a second ask for a sandbox that is starting makes no second environment" <|
            async {
                let! slow = slowStart EnvironmentAvailable
                let! first = Async.StartChild (slow.Sandboxes.Ensure starter None None slowName (forwarding []), 10000)
                do! slow.Entered
                let! second = Async.StartChild (slow.Sandboxes.Ensure starter None None slowName (forwarding []), 10000)
                slow.Release ()
                let! _ = first
                let! _ = second
                Expect.equal (slow.Creates ()) 1 "one environment, for one start"
            }

        testCaseAsync "a second ask for a sandbox that is starting gets the sandbox that start made" <|
            async {
                let! slow = slowStart EnvironmentAvailable
                let! first = Async.StartChild (slow.Sandboxes.Ensure starter None None slowName (forwarding []), 10000)
                do! slow.Entered
                let! second = Async.StartChild (slow.Sandboxes.Ensure starter None None slowName (forwarding []), 10000)
                slow.Release ()
                let! _ = first
                match! second with
                | Ok (WorkSandboxes.SandboxAlreadyRunning entry) -> Expect.equal entry.Ref slowName "the sandbox it asked for"
                | other -> failwithf "expected the sandbox the first start made, got %A" other
            }

        // An agent that read "there is no sandbox named dev" while its start ran concluded
        // that the toolchain was not installed. The refusal has to say that it is starting.
        testCaseAsync "a command for a sandbox that is starting is told how to wait for it" <|
            async {
                let! slow = slowStart EnvironmentAvailable
                let! first = Async.StartChild (slow.Sandboxes.Ensure starter None None slowName (forwarding []), 10000)
                do! slow.Entered
                let! answer = (slow.Sandboxes.EnvironmentFor (sandbox "dev")).Ensure None "a terminal was opened"
                slow.Release ()
                let! _ = first
                match answer with
                | EnvironmentAvailable -> failwith "a sandbox that is starting takes no command yet"
                | EnvironmentUnavailable reason ->
                    Expect.stringContains reason "start_work_sandbox octo/hello:dev waits" "it names the start and how to wait for it"
            }

        // A start that failed once fails the same way again, so an ask that joined it does not
        // run it again. It gets the reason of the start it joined.
        testCaseAsync "an ask that joined a start that failed gets its reason" <|
            async {
                let! slow = slowStart (EnvironmentUnavailable "prepare failed")
                let! first = Async.StartChild (slow.Sandboxes.Ensure starter None None slowName (forwarding []), 10000)
                do! slow.Entered
                let! second = Async.StartChild (slow.Sandboxes.Ensure starter None None slowName (forwarding []), 10000)
                slow.Release ()
                let! _ = first
                match! second with
                | Error reason -> Expect.equal reason "prepare failed" "the reason of the start it joined"
                | Ok _ -> failwith "an ask that joined a start that failed must not report success"
            }

        // What a sandbox is FOR reaches the record, so a reader choosing between two of them
        // chooses on the reason rather than the spelling.
        testCaseAsync "a sandbox that was described says so where it started" <|
            async {
                let log = newLog ()
                let! created =
                    WorkSandboxes.create
                        { Backend = fun _ -> "fake"
                          Describe = fun _ -> Some "day-to-day work"
                          CommitOf = fun _ -> None
                          Checkout = fun _ -> None
                          Credentials = []
                          Selection = everyResourceAConnection
                          Proxy = WorkSandboxes.ProxyProvider.none
                          Identity = WorkSandboxes.IdentityProvider.none
                          Standing = []
                          Create = fun _ _ _ -> Ok (fakeEnvironment ())
                          Log = log
                          Clock = fixedClock
                          Session = sessionId }
                let sandboxes = created
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                let! events = eventsOf log
                match startedEvents events with
                | [ started ] -> Expect.equal started.Description (Some "day-to-day work") "the reason travels with the start"
                | other -> failwithf "expected one start, got %d" (List.length other)
            }

        // The fault this exists for: one checkout has two addresses and only a sandbox
        // settles which. Told the host's by `add_repo`, an agent pointed a shell profile at
        // it INSIDE the container, watched it silently not take, and spent six calls working
        // out why. The start is where both halves are known at once.
        testCaseAsync "a repo's sandbox says where it sees the checkout" <|
            async {
                let log = newLog ()
                let! created =
                    WorkSandboxes.create
                        { Backend = fun _ -> "fake"
                          Describe = fun _ -> None
                          CommitOf = fun _ -> None
                          Checkout = fun _ -> Some "/repos/owner/name"
                          Credentials = []
                          Selection = everyResourceAConnection
                          Proxy = WorkSandboxes.ProxyProvider.none
                          Identity = WorkSandboxes.IdentityProvider.none
                          Standing = []
                          Create = fun _ _ _ -> Ok (fakeEnvironment ())
                          Log = log
                          Clock = fixedClock
                          Session = sessionId }
                let sandboxes = created
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                let! events = eventsOf log
                match startedEvents events with
                | [ started ] -> Expect.equal started.Checkout (Some "/repos/owner/name") "the address travels with the start"
                | other -> failwithf "expected one start, got %d" (List.length other)
            }

        // The other half, and a different layer: the address has to REACH a reader. A field on
        // an event nothing renders is a field nobody has.
        testCase "the note a start writes says where the checkout is" <| fun () ->
            let started =
                SessionEvent.WorkSandboxStarted
                    { MessageId = MessageId.create "m-1" |> expect
                      Sandbox = SandboxRef.parse "owner/name:dev" |> expect
                      Backend = "docker"
                      Description = Some "day-to-day work"
                      Checkout = Some "/repos/owner/name"
                      Forwarded = []
                      Realisation = []
                      Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None }
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = SessionId.create "notes" |> expect
                  Offset = EventOffset.create 0L |> expect
                  Actor = ActorRef.Agent
                  Timestamp = System.DateTimeOffset.UtcNow
                  Event = started }
            let projection, _ =
                ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match projection.Items with
            | [ item ] -> Expect.stringContains (ConversationItem.said item) "/repos/owner/name" "a reader is told where the work is"
            | other -> failwithf "expected one note, got %d" (List.length other)

        // The hazard this shape exists to avoid. A description is metadata, never part of what
        // makes two asks the same sandbox — so editing prose in a repo's file must not read as
        // a configuration change and refuse every session until somebody stops the container.
        // It would, if the description rode inside `SandboxRequest`, which `Ensure` compares.
        testCaseAsync "a sandbox re-described is the same sandbox, not a changed one" <|
            async {
                let log = newLog ()
                let described = ref (Some "as first written")
                let! created =
                    WorkSandboxes.create
                        { Backend = fun _ -> "fake"
                          Describe = fun _ -> described.Value
                          CommitOf = fun _ -> None
                          Checkout = fun _ -> None
                          Credentials = []
                          Selection = everyResourceAConnection
                          Proxy = WorkSandboxes.ProxyProvider.none
                          Identity = WorkSandboxes.IdentityProvider.none
                          Standing = []
                          Create = fun _ _ _ -> Ok (fakeEnvironment ())
                          Log = log
                          Clock = fixedClock
                          Session = sessionId }
                let sandboxes = created
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                described.Value <- Some "as somebody later put it"
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding []) with
                | Error reason -> failwithf "re-describing is not a configuration change: %s" reason
                | Ok outcome ->
                    match outcome with
                    | WorkSandboxes.SandboxAlreadyRunning _ -> ()
                    | other -> failwithf "expected the same sandbox, got %A" other
            }

        // THE property the declarative form rests on. Ask twice, get the same sandbox, and
        // the timeline does not claim anything happened the second time.
        testCaseAsync "the same ask twice is the same sandbox, recorded once" <|
            async {
                let log = newLog ()
                let! sandboxes, built = registry log []
                let! first = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                let! second = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                let one = expect first
                let two = expect second
                Expect.equal
                    (WorkSandboxes.SandboxOutcome.sandbox one).Ref
                    (WorkSandboxes.SandboxOutcome.sandbox two).Ref
                    "the same sandbox comes back"
                // And the answer says which ask put it there. A consequence that belongs
                // only to the start — a repo's `setup:` — reads this rather than firing
                // again on every re-ask, and the fold re-asks after every repo verb.
                match one, two with
                | WorkSandboxes.SandboxStarted _, WorkSandboxes.SandboxAlreadyRunning _ -> ()
                | _ -> failwith "the first ask started it and the second found it running"
                Expect.equal
                    (built |> Seq.filter (fun (name, _) -> name = "octo/hello:test") |> Seq.length)
                    1
                    "it was built once"
                let! events = eventsOf log
                Expect.equal (List.length (startedEvents events)) 1 "the second ask recorded nothing"
            }

        // A forwarding list was once free text, normalised here so ` GitHub ` and `github`
        // compared equal. What a sandbox forwards is its selection now, and a selection is
        // resource names, which refuse a second spelling where they are decoded — so there
        // is no equivalent-but-different ask left to reach the registry.

        // The refusal, and why it is a refusal: a sandbox has processes in it. Converging
        // by killing somebody's build is not convergence.
        testCaseAsync "a different forwarding is refused, naming both sides" <|
            async {
                let log = newLog ()
                let! sandboxes, built = registry log [ githubCredential "tok" ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ]) with
                | Ok _ -> failwith "expected a refusal"
                | Error e ->
                    Expect.isTrue (e.Contains "github") "it names what was asked for"
                    Expect.isTrue (e.Contains "nothing") "and what is running"
                    Expect.isTrue (e.Contains "stop_work_sandbox") "and how to actually change it"
                Expect.equal
                    (built |> Seq.filter (fun (name, _) -> name = "octo/hello:test") |> Seq.length)
                    1
                    "nothing was recreated behind the refusal"
            }

        // A wait for a start already put an item in the timeline under the id it hands over. A
        // start that ends before it opens its running act has to close that item itself, or it
        // stands there waiting forever.
        testCaseAsync "a refused start closes the wait it was handed, under that wait's id" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log [ githubCredential "tok" ]
                let waited = MessageId.create "waited" |> expect
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                let! _ = sandboxes.Ensure starter None (Some waited) (sandbox "octo/hello:test") (forwarding [ "github" ])
                let! events = eventsOf log
                Expect.equal
                    (events
                     |> List.choose (fun event ->
                         match event with
                         | SessionEvent.WorkSandboxStartFailed f -> Some f.MessageId
                         | _ -> None))
                    [ waited ]
                    "it failed, as the item the wait opened"
            }

        // The forwarding was only ever the FIRST field of an ask. Once a repo can declare
        // what a sandbox is, "the same ask" has to mean the same everywhere, or a file that
        // changed its workdir would be silently answered with the old sandbox.
        testCaseAsync "a different spec is refused too, naming which part differs" <|
            async {
                let log = newLog ()
                let! sandboxes, built = registry log []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (workingIn "/a")
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (workingIn "/b") with
                | Ok _ -> failwith "expected a refusal"
                | Error e ->
                    Expect.isTrue (e.Contains "/a") "it names what is running"
                    Expect.isTrue (e.Contains "/b") "and what was asked for"
                    Expect.isTrue (e.Contains "stop_work_sandbox") "and how to actually change it"
                Expect.equal
                    (built |> Seq.filter (fun (name, _) -> name = "octo/hello:test") |> Seq.length)
                    1
                    "nothing was recreated behind the refusal"
            }

        // The seam a declared sandbox rides: what was asked for has to reach the thing that
        // BUILDS it, or the file would be read, recorded, refused against — and ignored.
        testCaseAsync "the spec that was asked for is what the sandbox is built from" <|
            async {
                let log = newLog ()
                let! sandboxes, _, specs = registryWithSpecs log []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (workingIn "/somewhere")
                Expect.equal
                    (specs |> Seq.filter (fun (name, _) -> name = "octo/hello:test") |> Seq.map snd |> List.ofSeq)
                    [ Some "/somewhere" ]
                    "the working directory reached the factory"
            }

        // Stop-then-start is the documented way to change forwarding, so it has to work.
        testCaseAsync "stopping releases the name, and the next start may differ" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log [ githubCredential "tok" ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [])
                let! stopped = sandboxes.Stop caller (sandbox "octo/hello:test")
                Expect.isTrue (Result.isOk stopped) "it stops"
                let! restarted = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ])
                Expect.equal
                    (WorkSandboxes.SandboxOutcome.sandbox (expect restarted)).Forwarded
                    (byEveryRoute github)
                    "the new configuration takes"
                let! events = eventsOf log
                Expect.equal (List.length (startedEvents events)) 2 "both starts are recorded"
            }

        // `default` is the sandbox a terminal that names nothing lands in, so it must
        // survive being stopped as a NAME even though its environment goes down.
        testCaseAsync "stopping default keeps the name reachable" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let! _ = sandboxes.Ensure starter None None SandboxRef.defaultRef (forwarding [])
                let! _ = sandboxes.Stop caller SandboxRef.defaultRef
                match! (sandboxes.EnvironmentFor SandboxRef.defaultRef).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> ()
                | EnvironmentUnavailable reason -> failwithf "default should still be reachable: %s" reason
            }

        testCaseAsync "stopping a sandbox the session does not have is an error, not a no-op" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                match! sandboxes.Stop caller (sandbox "nope") with
                | Ok () -> failwith "expected an error"
                | Error e -> Expect.isTrue (e.Contains "nope") "it names what was asked for"
            }

        // A terminal has to be told no in the same shape it is told anything else, so an
        // unknown name resolves to an environment that refuses with the reason rather than
        // to a null the caller has to handle differently.
        testCaseAsync "an unknown name resolves to an environment that refuses with the reason" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                match! (sandboxes.EnvironmentFor (sandbox "ghost")).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> failwith "expected a refusal"
                | EnvironmentUnavailable reason ->
                    Expect.isTrue (reason.Contains "ghost") "it names the sandbox"
                    Expect.isTrue (reason.Contains "operator declares") "and who would declare one"
            }

        // What an agent writes after reading "started sandbox octo/hello:dev" is `dev`, and
        // there is nothing else it could mean. Three sessions were told to start one instead.
        testCaseAsync "a bare name finds the one repo sandbox that carries it" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") SandboxRequest.defaults
                match! (sandboxes.EnvironmentFor (sandbox "dev")).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> ()
                | EnvironmentUnavailable reason -> failwithf "expected octo/hello:dev to answer for 'dev': %s" reason
            }

        testCaseAsync "a bare name two repos both carry is refused, naming both" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") SandboxRequest.defaults
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/world:dev") SandboxRequest.defaults
                match! (sandboxes.EnvironmentFor (sandbox "dev")).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> failwith "expected a refusal"
                | EnvironmentUnavailable reason ->
                    Expect.isTrue (reason.Contains "'octo/hello:dev'") "names the one"
                    Expect.isTrue (reason.Contains "'octo/world:dev'") "and the other"
            }

        // The refusal says what there IS. "start_work_sandbox creates one" to somebody
        // whose sandbox is running under a name they mis-spelt sends them to create a
        // second, which the repo's file then refuses.
        testCaseAsync "an unknown name is refused naming the sandboxes that exist" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:gate") SandboxRequest.defaults
                match! (sandboxes.EnvironmentFor (sandbox "dev")).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> failwith "expected a refusal"
                | EnvironmentUnavailable reason ->
                    Expect.isTrue (reason.Contains "'default'") "the session's own"
                    Expect.isTrue (reason.Contains "'octo/hello:gate'") "and the repo's"
                match! sandboxes.Stop caller (sandbox "dev") with
                | Ok () -> failwith "expected a refusal"
                | Error reason -> Expect.isTrue (reason.Contains "'octo/hello:gate'") "a stop says the same"
            }

        testCaseAsync "a bare name stops the one repo sandbox that carries it" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") SandboxRequest.defaults
                let! stopped = sandboxes.Stop caller (sandbox "dev")
                expect stopped
                Expect.isFalse
                    (sandboxes.Listed () |> List.exists (fun entry -> entry.Ref = sandbox "octo/hello:dev"))
                    "octo/hello:dev is gone"
            }

        // What the sandbox HOLDS is asked of the sandbox. This manager never sees a policy —
        // it hands a spec to a backend and is told an environment came up — so the one thing
        // it could have done wrong here is compute an answer of its own, and the one thing
        // that makes the log worth reading is that it did not.
        testCaseAsync "a start records where this host could not give what the sandbox asked for" <|
            async {
                let log = newLog ()
                let! sandboxes = registryHolding log [ "the socket at /run/docker.sock — this host cannot scope that, so the sandbox gets any unix socket on this host" ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") SandboxRequest.defaults
                let! events = eventsOf log
                match startedEvents events with
                | [ started ] ->
                    Expect.equal
                        started.Realisation
                        [ "the socket at /run/docker.sock — this host cannot scope that, so the sandbox gets any unix socket on this host" ]
                        "the environment's own answer, unedited"
                | other -> failwithf "expected one start, got %A" other
            }
    ]

// --- credentials ----------------------------------------------------------------------------

let private credentialTests =
    testList "named credential forwarding" [

        // The rule the shared trust boundary rests on: what a source provisions goes into
        // the sandbox's environment and nowhere else; the EVENT carries the names — and
        // nobody's, because a route is nobody's until a block spends its own act's on it.
        testCaseAsync "the provision reaches the sandbox env, and the event carries names only" <|
            async {
                let log = newLog ()
                let! sandboxes, built = registry log [ githubCredential "ghp_secret" ]
                let! started = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ])
                Expect.equal
                    (WorkSandboxes.SandboxOutcome.sandbox (expect started)).Forwarded
                    (byEveryRoute github)
                    "it forwards what was asked"

                let _, provision = built |> Seq.find (fun (name, _) -> name = "octo/hello:test")
                Expect.equal (Map.tryFind "GITHUB_ROUTE" provision.Env) (Some "ghp_secret") "the provision is in the sandbox env"

                let! events = eventsOf log
                match startedEvents events with
                | [ e ] ->
                    Expect.equal e.Forwarded [ github ] "the event names the credential"
                    Expect.equal e.Actor ActorRef.Agent "and the acting party"
                | other -> failwithf "expected one start, got %A" other

                // The load-bearing negative: nothing anywhere in the log is the token.
                // The event TYPE cannot carry one, and this is what keeps it that way.
                let rendered = events |> List.map (sprintf "%A") |> String.concat "\n"
                Expect.isFalse (rendered.Contains "ghp_secret") "no rendering of the log contains the value"
            }

        // A declared default forwards what it selects, so its git reaches
        // the gateway rather than github.com unauthenticated. Provisioned at CONSTRUCTION —
        // a terminal opened without naming a sandbox lands in the default through
        // `EnvironmentFor`, which never runs the provisioning `ensure`, so the route has to
        // be baked into the default's environment before any of that. Three sessions ran
        // `git pull` in the default and got a bare exit 1 because it was not.
        testCaseAsync "a declared default is built with the connections it selects, from boot" <|
            async {
                let log = newLog ()
                let! _, built, _ =
                    registryDeclaringWithSpecs
                        log
                        [ githubCredential "ghp_secret" ]
                        [ SandboxRef.name SandboxRef.defaultRef, forwarding [ "github" ] ]
                let _, provision = built |> Seq.find (fun (name, _) -> name = "default")
                Expect.equal (Map.tryFind "GITHUB_ROUTE" provision.Env) (Some "ghp_secret") "the default carries the route"
            }

        // The negative that regresses it: a default that selects nothing forwards nothing,
        // however much the session could — what it holds is what it was declared with,
        // where the sandbox the session once made up held every credential it knew.
        testCaseAsync "a declared default that selects nothing forwards nothing, though the session could" <|
            async {
                let log = newLog ()
                let! _, built, _ = registryWithSpecs log [ githubCredential "ghp_secret" ]
                let _, provision = built |> Seq.find (fun (name, _) -> name = "default")
                Expect.equal provision.Env Map.empty "nothing selected, nothing baked"
            }

        // A repo's file asking at boot asks for nobody, and the agent asking on a turn
        // asks for somebody who may have nothing connected. Neither is a reason not to
        // come up: the route is the sandbox's, and whose credential goes down it is each
        // block's — a person with nothing connected is refused at their push, in words.
        testCaseAsync "a sandbox that forwards github starts with nobody's credential named" <|
            async {
                let log = newLog ()
                let! sandboxes, built = registry log [ githubCredential "route" ]
                let repo = RepoRef.create "octo/hello" |> expect
                let! started = sandboxes.Ensure (Authority.configuredBy repo CredentialFor.Deployment) None None (sandbox "octo/hello:dev") (forwarding [ "github" ])
                match started with
                | Error e -> failwithf "expected the start, got: %s" e
                | Ok _ -> ()
                Expect.isTrue (built |> Seq.exists (fun (name, _) -> name = "octo/hello:dev")) "it was built"
                let! events = eventsOf log
                match startedEvents events with
                | [ e ] ->
                    Expect.equal e.Forwarded [ github ] "with the route"
                    Expect.equal e.Actor (ActorRef.Configured repo) "by the file"
                | other -> failwithf "expected one start, got %A" other
            }

        // The file is the author, but somebody asked for the fold that started it. The
        // start records who, so a note can say it was for them.
        testCaseAsync "a repo's sandbox started for a person records that person" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let repo = RepoRef.create "octo/hello" |> expect
                let ada = Principal.User (UserId.create "ada" |> expect)
                let! _ = sandboxes.Ensure (Authority.configuredBy repo (CredentialFor.Person ada)) None None (sandbox "octo/hello:dev") (forwarding [])
                let! events = eventsOf log
                match startedEvents events with
                | [ e ] -> Expect.equal e.OnBehalfOf (Some ada) "for Ada"
                | other -> failwithf "expected one start, got %A" other
            }

        // At boot nobody asked: the deployment folds on its own, so nobody is named.
        testCaseAsync "a repo's sandbox started at boot records nobody behind it" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let repo = RepoRef.create "octo/hello" |> expect
                let! _ = sandboxes.Ensure (Authority.configuredBy repo CredentialFor.Deployment) None None (sandbox "octo/hello:dev") (forwarding [])
                let! events = eventsOf log
                match startedEvents events with
                | [ e ] -> Expect.isNone e.OnBehalfOf "for nobody"
                | other -> failwithf "expected one start, got %A" other
            }

        // What brought it up is on the start, so the note can point back to it.
        testCaseAsync "a start records what caused it" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let repo = RepoRef.create "octo/hello" |> expect
                let! _ =
                    sandboxes.Ensure (Authority.configuredBy repo CredentialFor.Deployment) (Some Cause.Booted) None (sandbox "octo/hello:dev") (forwarding [])
                let! events = eventsOf log
                match startedEvents events with
                | [ e ] -> Expect.equal e.CausedBy (Some Cause.Booted) "the session starting"
                | other -> failwithf "expected one start, got %A" other
            }

        // The other half of forwarding: a provision is a thing the session OPENED (a gateway
        // route), and a route that outlives its sandbox is a route somebody else can use.
        testCaseAsync "stopping a sandbox takes back what was forwarded into it" <|
            async {
                let log = newLog ()
                let source, revoked = githubSource "tok"
                let! sandboxes, _ = registry log [ source ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ])
                Expect.equal (List.ofSeq revoked) [] "nothing taken back while it runs"
                let! stopped = sandboxes.Stop caller (sandbox "octo/hello:test")
                expect stopped
                Expect.equal (List.ofSeq revoked) [ "octo/hello:test" ] "the source was told to take it back, for that sandbox"
            }

        testCaseAsync "a sandbox that could not be built keeps nothing forwarded" <|
            async {
                let log = newLog ()
                let source, revoked = githubSource "tok"
                let! created =
                    WorkSandboxes.create
                        { Backend = fun _ -> "fake"
                          Describe = fun _ -> None
                          CommitOf = fun _ -> None
                          Checkout = fun _ -> None
                          Credentials = [ source ]
                          Selection = everyResourceAConnection
                          Proxy = WorkSandboxes.ProxyProvider.none
                          Identity = WorkSandboxes.IdentityProvider.none
                          Standing = []
                          Create = fun name _ _ -> if name = SandboxRef.defaultRef then Ok (fakeEnvironment ()) else Error "no room"
                          Log = log
                          Clock = fixedClock
                          Session = sessionId }
                let sandboxes = created
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ]) with
                | Ok _ -> failwith "expected the build to refuse"
                | Error e -> Expect.equal e "no room" "the build's own reason"
                Expect.equal (List.ofSeq revoked) [ "octo/hello:test" ] "and the provision did not outlive the attempt"
            }

        // A source may have nowhere to put a credential in THIS sandbox — a backend with no
        // route to the gateway. That is neither "you have none" nor a silent start without.
        testCaseAsync "a credential that cannot reach this sandbox refuses the start with the reason" <|
            async {
                let log = newLog ()
                let source : WorkSandboxes.CredentialSource =
                    { Name = github
                      Routes = ConnectionRoute.all
                      Provision = fun _ _ -> async { return WorkSandboxes.CredentialForwarding.Unforwardable "no route from here" }
                      Revoke = ignore
                      Lend = fun _ _ _ _ _ _ -> async { return BlockEnv.none }
                      Retire = ignore }
                let! sandboxes, built = registry log [ source ]
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ]) with
                | Ok _ -> failwith "expected a refusal"
                | Error e -> Expect.equal e "no route from here" "the source's own words"
                Expect.isFalse (built |> Seq.exists (fun (name, _) -> name = "octo/hello:test")) "nothing was built"
            }

        testCaseAsync "a credential this session does not know is refused, naming the ones it does" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log [ githubCredential "tok" ]
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "gitlab" ]) with
                | Ok _ -> failwith "expected a refusal"
                | Error e ->
                    Expect.isTrue (e.Contains "gitlab") "it names what was asked for"
                    Expect.isTrue (e.Contains "github") "and what is available"
            }
    ]

// --- the query -------------------------------------------------------------------------------

let private queryTests =
    testList "the work_sandboxes query" [

        // Read from the RUNNING sandbox, not from what the registry was told — the rule
        // the repos listing follows, for the same reason.
        testCaseAsync "reports process truth, and the forwarding by name" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log [ githubCredential "ghp_secret" ]
                let registration = WorkSandboxes.query (fun () -> sandboxes)

                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok (RowsOf [ row ]) ->
                    Expect.equal (row |> List.tryFind (fst >> (=) "name") |> Option.map snd) (Some (CellText "default")) "default is there from boot"
                    Expect.equal (row |> List.tryFind (fst >> (=) "state") |> Option.map snd) (Some (CellText "not started")) "and it has not started"
                | Ok other -> failwithf "expected one row, got %A" other

                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ])
                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok (RowsOf rows) ->
                    Expect.equal (List.length rows) 2 "both sandboxes are listed"
                    let test = rows |> List.find (fun row -> row |> List.contains ("name", CellText "octo/hello:test"))
                    Expect.equal
                        (test |> List.tryFind (fst >> (=) "forwarding") |> Option.map snd)
                        (Some (CellText "github (git, api)"))
                        "the forwarding is named, with its routes"
                    let rendered = sprintf "%A" rows
                    Expect.isFalse (rendered.Contains "ghp_secret") "and the value is not in the answer"
                | Ok other -> failwithf "expected rows, got %A" other
            }

        // The listing is where a person finds out that a sandbox in their session was asked
        // for by a repository rather than by them — which is the whole reason to look at
        // what it runs.
        testCaseAsync "a repo's sandbox says which repo declared it, and the session's says nothing" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let registration = WorkSandboxes.query (fun () -> sandboxes)
                let declared =
                    SandboxRef.inScope (RepoRef.create "octo/hello" |> expect) (SandboxName.create "dev" |> expect)
                let! _ = sandboxes.Ensure starter None None declared SandboxRequest.defaults
                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok (RowsOf rows) ->
                    let cell name row = row |> List.tryFind (fst >> (=) name) |> Option.map snd
                    let repos =
                        rows |> List.find (fun row -> cell "name" row = Some (CellText "octo/hello:dev"))
                    let own = rows |> List.find (fun row -> cell "name" row = Some (CellText "default"))
                    Expect.equal (cell "declared_by" repos) (Some (CellText "octo/hello")) "the repo that asked"
                    Expect.equal (cell "declared_by" own) (Some CellAbsent) "the session's own was asked for by nobody"
                | Ok other -> failwithf "expected rows, got %A" other
            }

        // The panel's half of the degraded story. A sandbox that came up holding something
        // wider than its resources named says so where somebody looking at their session can
        // see it, without reading the log back.
        testCaseAsync "a running sandbox says in the listing where it holds more than was asked" <|
            async {
                let log = newLog ()
                let! sandboxes = registryHolding log [ "the socket at /run/docker.sock — this host cannot scope that, so the sandbox gets any unix socket on this host" ]
                let registration = WorkSandboxes.query (fun () -> sandboxes)
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") SandboxRequest.defaults
                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok (RowsOf rows) ->
                    let test = rows |> List.find (fun row -> row |> List.contains ("name", CellText "octo/hello:test"))
                    match test |> List.tryFind (fst >> (=) "degraded") |> Option.map snd with
                    | Some (CellText said) ->
                        Expect.isTrue (said.Contains "/run/docker.sock") (sprintf "the grant is named, said: %s" said)
                        Expect.isTrue (said.Contains "any unix socket") (sprintf "and what it became, said: %s" said)
                    | other -> failwithf "expected the widening, got %A" other
                | Ok other -> failwithf "expected rows, got %A" other
            }

        // And the column is EMPTY the rest of the time, which is what makes the case above
        // worth looking at. A sandbox nobody started holds nothing at all.
        testCaseAsync "a sandbox that has not started claims no widening" <|
            async {
                let log = newLog ()
                let! sandboxes = registryHolding log [ "the socket at /run/docker.sock — this host cannot scope that, so the sandbox gets any unix socket on this host" ]
                let registration = WorkSandboxes.query (fun () -> sandboxes)
                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok (RowsOf [ row ]) ->
                    Expect.equal
                        (row |> List.tryFind (fst >> (=) "degraded") |> Option.map snd)
                        (Some CellAbsent)
                        "nothing runs, so nothing is claimed"
                | Ok other -> failwithf "expected one row, got %A" other
            }

        testCaseAsync "the answer fits the shape the query declares" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log []
                let registration = WorkSandboxes.query (fun () -> sandboxes)
                match! registration.Read () with
                | Error e -> failwithf "the query failed: %s" e
                | Ok value ->
                    Expect.isTrue (QueryValue.fits registration.Def.Shape value) "the registry would accept it"
            }
    ]

// --- the timeline ------------------------------------------------------------------------------

let private timelineTests =
    testList "sandbox act-lines" [

        // The line says what was forwarded, never what the value was — and nobody's name,
        // because a route is nobody's: whose credential went down it is said per push.
        testCase "a forwarding start reads as a sentence naming the credential" <| fun () ->
            let messageId = MessageId.create "msg-1" |> expect
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 1L |> expect
                  Actor = ActorRef.Agent
                  Timestamp = fixedClock ()
                  Event =
                    SessionEvent.WorkSandboxStarted
                        { MessageId = messageId
                          Sandbox = sandbox "test"
                          Backend = "srt"
                          Description = None
                          Checkout = None
                          Forwarded = [ github ]
                          Realisation = []
                          Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "started sandbox test (srt)" "it reads as a sentence"
                // The sentence every reader that is not a screen gets still names the
                // credential - and nobody, because a route is nobody's: whose credential
                // went down it is said per push. The note carries the event's FACTS, for a
                // screen to arrange; the sentence is a reader's, made on the way out.
                Expect.stringContains (ConversationItem.said item) "forwarding github"
                    "what went in is on the note, and nobody's name"
                match item.Content with
                | ItemContent.Act (Act.SandboxStarted s) ->
                    Expect.equal s.Forwarded [ github ] "the note carries the sandbox's typed facts, for a screen to arrange"
                | _ -> failwith "a sandbox start is an act carrying its facts, not a message"
                Expect.equal item.Author ActorRef.Agent "attributed to whoever acted"
            | other -> failwithf "expected one note, got %A" other

        // What a start forwards is a REFERENCE to the connection, not the word that names
        // it: the prose reader spells it `github`, a screen draws the same GitHub the
        // sidebar's panel is about. The sentence case above cannot tell the two apart.
        testCase "a forwarding start points at each connection it forwards" <| fun () ->
            let aws = ConnectionName.create "aws" |> expect
            let started : WorkSandboxStarted =
                { MessageId = MessageId.create "msg-1" |> expect
                  Sandbox = sandbox "test"
                  Backend = "srt"
                  Description = None
                  Checkout = None
                  Forwarded = [ aws; github ]
                  Realisation = []
                  Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None }
            Expect.equal
                (WorkSandboxStarted.particulars started |> List.collect Phrase.refs)
                [ EntityRef.Connection aws; EntityRef.Connection github ]
                "one reference per connection, in the order forwarded"
            Expect.equal
                (WorkSandboxStarted.particulars started |> List.map Phrase.said)
                [ "forwarding aws, github" ]
                "and the prose reader still gets the one clause"

        // The sandbox a start names is a REFERENCE: prose spells it whole, a screen draws it
        // as that sandbox — and, under the repo that declared it, by its bare name.
        testCase "a start points at its sandbox" <| fun () ->
            let started : WorkSandboxStarted =
                { MessageId = MessageId.create "msg-1" |> expect
                  Sandbox = sandbox "test"
                  Backend = "srt"
                  Description = None
                  Checkout = None
                  Forwarded = []
                  Realisation = []
                  Actor = ActorRef.Agent; OnBehalfOf = None; CausedBy = None }
            Expect.equal (Phrase.refs (WorkSandboxStarted.phrase started)) [ EntityRef.Sandbox (sandbox "test") ] "the sandbox, once"
            Expect.equal (Phrase.said (WorkSandboxStarted.phrase started)) "started sandbox test (srt)" "and prose says it whole"

        // The person whose credential was spent finds out HERE: the block that pushed is on
        // the timeline already, but a block says what ran, not whose key went out on it.
        testCase "a push reads as the act, naming the repository and who it was done for" <| fun () ->
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 5L |> expect
                  Actor = ActorRef.Agent
                  Timestamp = fixedClock ()
                  Event =
                    SessionEvent.GitCredentialSpent
                        { MessageId = MessageId.create "msg-5" |> expect
                          Sandbox = sandbox "test"
                          Terminal = TerminalId.create "term-1" |> expect
                          Block = Some (BlockId.create "b-1" |> expect)
                          Owner = CredentialFor.Person (Principal.User (UserId.create "ada" |> expect))
                          Repo = RepoRef.create "octo/hello" |> expect
                          Actor = ActorRef.Agent } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "pushed to github:octo/hello for user:ada" "where, and for whom — the act first, the credential's owner after it"
                Expect.equal item.Author ActorRef.Agent "by whoever's act the block was"
                Expect.isTrue (isAct item) "an act"
            | other -> failwithf "expected one note, got %A" other

        // The sentence's two names are REFERENCES: what the prose reader spells as
        // `github:octo/hello` and `user:ada`, a screen draws as that repository and that
        // person. A fold that pasted them in as words would say the same sentence and point
        // at nothing — which is exactly what the string case above cannot tell apart.
        testCase "a push points at its repository and the person it was done for" <| fun () ->
            let ada = UserId.create "ada" |> expect
            let spent : GitCredentialSpent =
                { MessageId = MessageId.create "msg-5" |> expect
                  Sandbox = sandbox "test"
                  Terminal = TerminalId.create "term-1" |> expect
                  Block = Some (BlockId.create "b-1" |> expect)
                  Owner = CredentialFor.Person (Principal.User ada)
                  Repo = RepoRef.create "octo/hello" |> expect
                  Actor = ActorRef.Agent }
            Expect.equal
                (Phrase.refs (Act.phrase (Act.CredentialSpent spent)))
                [ EntityRef.Repo (RepoRef.create "octo/hello" |> expect); EntityRef.Actor (UserRef ada) ]
                "the repository, then the person — in the order the sentence names them"

        // The deployment is one party with one set of credentials, and not a thing a screen
        // draws: a push on its own credential names it in words and points at the repo alone.
        testCase "a push on the deployment's credential points at the repository alone" <| fun () ->
            let spent : GitCredentialSpent =
                { MessageId = MessageId.create "msg-5" |> expect
                  Sandbox = sandbox "test"
                  Terminal = TerminalId.create "term-1" |> expect
                  Block = Some (BlockId.create "b-1" |> expect)
                  Owner = CredentialFor.Deployment
                  Repo = RepoRef.create "octo/hello" |> expect
                  Actor = ActorRef.Agent }
            Expect.equal
                (Phrase.refs (Act.phrase (Act.CredentialSpent spent)))
                [ EntityRef.Repo (RepoRef.create "octo/hello" |> expect) ]
                "one reference"
            Expect.equal
                (Phrase.said (Act.phrase (Act.CredentialSpent spent)))
                "pushed to github:octo/hello for this deployment"
                "and the deployment in words"

        // No block says what ran when the push was typed under a lease, so the line says
        // where it was typed instead.
        testCase "a push typed under a lease says so, since no block will" <| fun () ->
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 6L |> expect
                  Actor = ada
                  Timestamp = fixedClock ()
                  Event =
                    SessionEvent.GitCredentialSpent
                        { MessageId = MessageId.create "msg-6" |> expect
                          Sandbox = sandbox "test"
                          Terminal = TerminalId.create "term-1" |> expect
                          Block = None
                          Owner = CredentialFor.Person (Principal.User (UserId.create "ada" |> expect))
                          Repo = RepoRef.create "octo/hello" |> expect
                          Actor = ada } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal
                    (ConversationItem.said item)
                    "pushed to github:octo/hello for user:ada (holding the terminal)"
                    "whose, where, and that it was typed rather than queued"
            | other -> failwithf "expected one note, got %A" other

        testCase "a start with nothing forwarded says nothing about credentials" <| fun () ->
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 2L |> expect
                  Actor = ada
                  Timestamp = fixedClock ()
                  Event =
                    SessionEvent.WorkSandboxStarted
                        { MessageId = MessageId.create "msg-2" |> expect
                          Sandbox = sandbox "test"
                          Backend = "host"
                          Description = None
                          Checkout = None
                          Forwarded = []
                          Realisation = []
                          Actor = ada; OnBehalfOf = None; CausedBy = None } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] -> Expect.equal (ConversationItem.headline item) "started sandbox test (host)" "no forwarding clause"
            | other -> failwithf "expected one note, got %A" other

        // The warning a person reads without going looking. A sandbox that came up holding
        // something wider than its resources named says so on the line that announces it —
        // the timeline is where somebody finds out what was done on their behalf, and "the
        // confinement you were shown is not the confinement you got" is the most consequential
        // thing on it.
        testCase "a start that could not be given exactly says so on the note announcing it" <| fun () ->
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 4L |> expect
                  Actor = ada
                  Timestamp = fixedClock ()
                  Event =
                    SessionEvent.WorkSandboxStarted
                        { MessageId = MessageId.create "msg-4" |> expect
                          Sandbox = sandbox "test"
                          Backend = "srt"
                          Description = None
                          Checkout = None
                          Forwarded = []
                          Realisation = [ "the socket at /run/docker.sock — this host cannot scope that, so the sandbox gets any unix socket on this host" ]
                          Actor = ada; OnBehalfOf = None; CausedBy = None } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                // The grant a person did not get exactly is on the sentence they read, and in
                // the typed realisation the screen shows as its own line.
                let said = ConversationItem.said item
                Expect.equal (ConversationItem.headline item) "started sandbox test (srt)" "still says what started"
                Expect.isTrue (said.Contains "/run/docker.sock") (sprintf "the grant is named, said: %s" said)
                Expect.isTrue (said.Contains "any unix socket") (sprintf "and what it became, said: %s" said)
                match item.Content with
                | ItemContent.Act (Act.SandboxStarted s) ->
                    Expect.equal (List.length s.Realisation) 1 "and the note carries the realisation as a fact, not only as prose"
                | _ -> failwith "a sandbox start is an act carrying its facts"
            | other -> failwithf "expected one note, got %A" other

        // The start above and this are the two outcomes of one declaration. Until this note
        // existed only the first reached the timeline, so a file with a typo in it read
        // exactly like a file nobody had written.
        testCase "a declaration that could not start reads as a sentence too" <| fun () ->
            let hello = RepoRef.create "octo/hello" |> expect
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 3L |> expect
                  Actor = ActorRef.Configured hello
                  Timestamp = fixedClock ()
                  Event =
                    SessionEvent.RepoConfigRefused
                        { RepoConfigRefused.MessageId = MessageId.create "msg-3" |> expect
                          RepoConfigRefused.Repo = hello
                          RepoConfigRefused.Sandbox = Some (sandbox "test")
                          RepoConfigRefused.Reason = "YESSION_SESSION_WORK_NET is empty"
                          RepoConfigRefused.Detail = None
                          RepoConfigRefused.Actor = ActorRef.Configured hello
                          RepoConfigRefused.CausedBy = None } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "could not start sandbox test" "what failed"
                Expect.equal
                    (noteDetail item)
                    (Some "YESSION_SESSION_WORK_NET is empty")
                    "and why, whole, in the words it already used"
                Expect.isTrue (isAct item) "an act, like the start it is the counterpart of"
                Expect.equal item.Author (ActorRef.Configured hello) "attributed to the file that asked"
            | other -> failwithf "expected one note, got %A" other

        // A file that could not be READ has no declaration to name, and its reason already
        // says which repo and where in the file. Anything in front of it would be a second
        // copy of what it says.
        testCase "an unreadable file speaks for itself, with no sandbox to name" <| fun () ->
            let hello = RepoRef.create "octo/hello" |> expect
            let envelope : EventEnvelope<SessionEvent> =
                { EventId = EventId.fresh ()
                  SessionId = sessionId
                  Offset = EventOffset.create 4L |> expect
                  Actor = ActorRef.Configured hello
                  Timestamp = fixedClock ()
                  Event =
                    SessionEvent.RepoConfigRefused
                        { RepoConfigRefused.MessageId = MessageId.create "msg-4" |> expect
                          RepoConfigRefused.Repo = hello
                          RepoConfigRefused.Sandbox = None
                          RepoConfigRefused.Reason = "yession.yaml in octo/hello: unknown key: workdirr"
                          RepoConfigRefused.Detail = None
                          RepoConfigRefused.Actor = ActorRef.Configured hello
                          RepoConfigRefused.CausedBy = None } }
            let proj, _ = ConversationProjection.applyEvents None [ envelope ] ConversationProjection.empty
            match proj.Items with
            | [ item ] ->
                Expect.equal (ConversationItem.headline item) "yession.yaml in octo/hello: unknown key: workdirr" "said as it stands"
            | other -> failwithf "expected one note, got %A" other

        // The wire form, both ways. `sandbox` is the field that can be absent, and a note
        // about a file rather than a declaration is the case that exercises it.
        testCase "a refusal round-trips, with and without a sandbox to name" <| fun () ->
            let hello = RepoRef.create "octo/hello" |> expect
            for named in [ Some (sandbox "test"); None ] do
                let envelope : EventEnvelope<SessionEvent> =
                    { EventId = EventId.fresh ()
                      SessionId = sessionId
                      Offset = EventOffset.create 5L |> expect
                      Actor = ActorRef.Configured hello
                      Timestamp = fixedClock ()
                      Event =
                        SessionEvent.RepoConfigRefused
                            { RepoConfigRefused.MessageId = MessageId.create "msg-5" |> expect
                              RepoConfigRefused.Repo = hello
                              RepoConfigRefused.Sandbox = named
                              RepoConfigRefused.Reason = "the ceiling is closed"
                              RepoConfigRefused.Detail = None
                              RepoConfigRefused.Actor = ActorRef.Configured hello
                              RepoConfigRefused.CausedBy = None } }
                let json = Codec.toString Events.sessionEventEnvelope envelope
                Expect.equal (Codec.fromString Events.sessionEventEnvelope json |> expect) envelope "unchanged by the wire"
    ]

let private backendTests =
    // The scope and the body decide the backend (`SandboxRuntime.backendFor`): the session's
    // own sandboxes keep whatever backend the operator configured, and a repo's run under
    // the one their body names. Pinned here because everything downstream — the registry's
    // describe, the composition's create — only ASKS.
    let repo = RepoRef.create "octo/hello" |> expect
    let container = Container { ContainerSpec.defaults with Image = Some { Name = "nixos/nix"; Tag = None } }
    let onHost = OnHost { HostSpec.Prepare = None; HostSpec.Entrypoint = Some [ "devenv"; "shell"; "--" ] }
    testList "the backend a scope gets" [
        testCase "the session's own sandbox keeps the configured backend" (fun () ->
            Expect.equal
                (SandboxRuntime.backendFor SrtBackend None SessionOwned Confinement)
                (Ok SrtBackend)
                "the default sandbox is the operator's light confinement")

        testCase "the session's own sandbox keeps the configured backend whatever body it names" (fun () ->
            Expect.equal
                ([ container; onHost ] |> List.map (SandboxRuntime.backendFor HostBackend (Some SeatbeltBackend) SessionOwned))
                [ Ok HostBackend; Ok HostBackend ]
                "scope decides for the session's own; the body is reconciled downstream")

        testCase "a repo's container is docker's, whatever the session runs" (fun () ->
            Expect.equal
                (SandboxRuntime.backendFor SrtBackend None (RepoOwned repo) container)
                (Ok DockerBackend)
                "a repo's container runs under docker")

        testCase "a repo's host sandbox runs under the backend the operator named for one" (fun () ->
            Expect.equal
                (SandboxRuntime.backendFor SrtBackend (Some SeatbeltBackend) (RepoOwned repo) onHost)
                (Ok SeatbeltBackend)
                "the body is the repo's to say, and the backend under it the operator's")

        testCase "the backend an operator names for a repo's host sandbox does not move its containers" (fun () ->
            Expect.equal
                (SandboxRuntime.backendFor SrtBackend (Some SeatbeltBackend) (RepoOwned repo) container)
                (Ok DockerBackend)
                "a container is a container on every host")

        testCase "a repo's host sandbox is refused where the operator named no backend for one" (fun () ->
            match SandboxRuntime.backendFor SrtBackend None (RepoOwned repo) onHost with
            | Ok backend -> failwithf "started under %A instead of refusing" backend
            | Error reason ->
                Expect.isTrue
                    (reason.Contains "octo/hello" && reason.Contains "YESSION_SESSION_REPO_BACKEND")
                    (sprintf "the refusal names the repo and what its operator sets, said: %s" reason))

        testCase "a repo's sandbox that names no body is refused, naming both" (fun () ->
            match SandboxRuntime.backendFor SrtBackend (Some SeatbeltBackend) (RepoOwned repo) Confinement with
            | Ok backend -> failwithf "started under %A instead of refusing" backend
            | Error reason ->
                Expect.isTrue
                    (reason.Contains "octo/hello" && reason.Contains "`container:`" && reason.Contains "`host:`")
                    (sprintf "the refusal names the repo and the two bodies, said: %s" reason))

        // The total half on its own, because everything that is not a start asks it: the
        // registry's describe, the workspace, the limits a repo's ask is judged against.
        testCase "a repo's sandbox that cannot start is answered for as a container" (fun () ->
            Expect.equal
                ([ SandboxRuntime.scopedBackend SrtBackend None (RepoOwned repo) onHost
                   SandboxRuntime.scopedBackend SrtBackend (Some SeatbeltBackend) (RepoOwned repo) Confinement ])
                [ SandboxRuntime.containerBackend; SandboxRuntime.containerBackend ]
                "what every repo sandbox was before one could name a host body")

        // The same question for whoever holds a name and no request.
        testCase "a stopped sandbox is answered for by the body its declaration names" (fun () ->
            Expect.equal
                (SandboxRuntime.namedBackend SrtBackend (Some SeatbeltBackend) (RepoOwned repo) (Some onHost) None)
                SeatbeltBackend
                "a stopped sandbox starts as the file says")

        // A file whose body changed under a running sandbox moved the backend that its loans
        // and shares were for, and the sandbox kept the one it started under.
        testCase "a running sandbox is answered for by the backend it runs under, whatever its file says now" (fun () ->
            Expect.equal
                (SandboxRuntime.namedBackend SrtBackend (Some SeatbeltBackend) (RepoOwned repo) (Some onHost) (Some DockerBackend))
                DockerBackend
                "the file does not move a running sandbox")

        testCase "a running sandbox no file declares any more is answered for by the backend it runs under" (fun () ->
            Expect.equal
                (SandboxRuntime.namedBackend SrtBackend None (RepoOwned repo) None (Some SeatbeltBackend))
                SeatbeltBackend
                "it is still running, and under that")

        testCase "a repo's name that is neither declared nor running is answered for as a container" (fun () ->
            Expect.equal
                (SandboxRuntime.namedBackend SrtBackend (Some SeatbeltBackend) (RepoOwned repo) None None)
                SandboxRuntime.containerBackend
                "nothing is known of it yet")

        testCase "the session's own name is the configured backend, whatever is known of it" (fun () ->
            Expect.equal
                (SandboxRuntime.namedBackend SrtBackend (Some SeatbeltBackend) SessionOwned (Some container) (Some DockerBackend))
                SrtBackend
                "scope decides for the session's own")

        // What an operator may name for a repo's host sandbox.
        testCase "no backend is named for a repo's host sandbox unless the operator names one" (fun () ->
            Expect.equal (SandboxBackend.parseRepo None) (Ok None) "unset is none, and none refuses")

        testCase "seatbelt and srt are the backends an operator can name for a repo's host sandbox" (fun () ->
            Expect.equal
                ([ "seatbelt"; "srt" ] |> List.map (Some >> SandboxBackend.parseRepo))
                [ Ok (Some SeatbeltBackend); Ok (Some SrtBackend) ]
                "the two that confine a process on the host's own userland")

        testCase "host is not a backend for a repo's sandbox" (fun () ->
            Expect.isError (SandboxBackend.parseRepo (Some "host")) "it confines nothing")

        testCase "docker is not a backend for a repo's host sandbox" (fun () ->
            Expect.isError (SandboxBackend.parseRepo (Some "docker")) "a host body has no image to give it")

        // A checkout has ONE address. A container used to see it at /repos while every
        // other view saw the host's path, so anything written into a checkout as an
        // absolute path broke in the other view: a git worktree made in `dev` recorded
        // `/repos/…`, the session's git could not read it, and the session read no
        // yession.yaml at all (session TNQDWN3T).
        testCase "a repo's sandbox sees its checkout at the path the host keeps it at" (fun () ->
            let reposDir = "/Users/o/.yession/sessions/S1/workspace/repos"
            let spec = Sandboxes.withSessionShares reposDir "/Users/o/.yession/sessions/S1/workspace/artifacts" DockerBackend EnvironmentSpec.container
            let target =
                match spec.Runtime with
                | Container container ->
                    container.Mounts |> List.tryPick (fun m -> if m.Source = HostPath reposDir then Some m.Target else None)
                | Confinement
                | OnHost _ -> None
            Expect.equal target (Some reposDir) "the bind's target is its source")
    ]

let private workspaceVolumeTests =
    // Whether a mount already provides the workspace path decides if the named workspace
    // volume is attached there. Containment counts: a repo sandbox's workdir is its
    // checkout UNDER the /repos bind, and a volume at the deeper path would shadow the
    // checkout with an empty directory.
    testList "what provides a container's workspace" [
        testCase "a mount at the path itself provides it" (fun () ->
            Expect.isTrue (ContainerMount.provides "/workspace" "/workspace") "exact"
            Expect.isTrue (ContainerMount.provides "/workspace/" "/workspace") "slashes do not matter")

        testCase "a mount above the path provides it" (fun () ->
            Expect.isTrue (ContainerMount.provides "/repos" "/repos/octo/hello") "the checkout rides the bind")

        testCase "a bare prefix is not containment" (fun () ->
            Expect.isFalse (ContainerMount.provides "/repo" "/repos/octo/hello") "directory boundary only"
            Expect.isFalse (ContainerMount.provides "/repos/octo/hello" "/repos") "and never upward")
    ]

/// What a block in a sandbox is lent: the forwarded sources' answers for the credential the
/// block's ACT runs on — which is not who started the sandbox.
let private lentTests =
    let terminal = TerminalId.create "term-a" |> expect
    let block = BlockId.create "b-1" |> expect
    let bob = Principal.Peer (PeerId.create "bob" |> expect)
    testList "what a block is lent" [
        testCaseAsync "a block in a sandbox that forwards github is lent for its act's credential, not the starter's" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log [ githubCredential "route" ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ])
                let! lent = sandboxes.Loans.Lend (sandbox "octo/hello:test") terminal block (Authority.agentFor bob)
                Expect.equal
                    lent.Vars
                    [ "LENT_TO", Some (Principal.token bob) ]
                    "the source was asked for the turn human of THIS block, though ada started the sandbox"
            }

        testCaseAsync "a sandbox that forwards nothing lends nothing" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log [ githubCredential "route" ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:test") SandboxRequest.defaults
                let! lent = sandboxes.Loans.Lend (sandbox "octo/hello:test") terminal block (Authority.agentFor bob)
                Expect.equal lent BlockEnv.none "a source the sandbox does not forward is not asked"
            }

        testCaseAsync "a name the session does not have lends nothing" <|
            async {
                let log = newLog ()
                let! sandboxes, _ = registry log [ githubCredential "route" ]
                let! lent = sandboxes.Loans.Lend (sandbox "nope") terminal block (Authority.agentFor bob)
                Expect.equal lent BlockEnv.none "its environment refuses the spawn; the loan has nothing to add"
            }

        // A default that selects github forwards it from boot, so a block there is lent its
        // act's credential with nobody having started anything — which is what makes
        // `git push` in the default work at all.
        testCaseAsync "a block in a default that selects github is lent it, unstarted" <|
            async {
                let log = newLog ()
                let! sandboxes, _, _ =
                    registryDeclaringWithSpecs
                        log
                        [ githubCredential "route" ]
                        [ SandboxRef.name SandboxRef.defaultRef, forwarding [ "github" ] ]
                let! lent = sandboxes.Loans.Lend SandboxRef.defaultRef terminal block (Authority.agentFor bob)
                Expect.equal
                    lent.Vars
                    [ "LENT_TO", Some (Principal.token bob) ]
                    "the default lends the block's act, though no one started it"
            }
    ]

// --- the operator's sandboxes -------------------------------------------------------------

/// A registry whose operator declared `standing`, by name and request.
let private registryStanding
    (log: EventLog<SessionEvent>)
    (credentials: WorkSandboxes.CredentialSource list)
    (standing: (string * SandboxRequest) list)
    =
    async {
        let! created =
            WorkSandboxes.create
                { Backend = fun _ -> "fake"
                  Describe = fun _ -> None
                  CommitOf = fun _ -> None
                  Checkout = fun _ -> None
                  Credentials = credentials
                  Selection = everyResourceAConnection
                  Proxy = WorkSandboxes.ProxyProvider.none
                  Identity = WorkSandboxes.IdentityProvider.none
                  Standing = standing |> List.map (fun (name, request) -> SandboxName.create name |> expect, request)
                  Create = fun _ _ _ -> Ok (fakeEnvironment ())
                  Log = log
                  Clock = fixedClock
                  Session = sessionId }
        return created
    }

let private unroutable : WorkSandboxes.CredentialSource =
    { Name = github
      Routes = ConnectionRoute.all
      Provision = fun _ _ -> async { return WorkSandboxes.CredentialForwarding.Unforwardable "no route from here" }
      Revoke = ignore
      Lend = fun _ _ _ _ _ _ -> async { return BlockEnv.none }
      Retire = ignore }

let private standingTests =
    testList "the operator's sandboxes" [

        // What the operator declared is a sandbox the session HAS, as it has `default`:
        // nobody asked for it, and a terminal naming it finds it.
        testCaseAsync "an operator's sandbox is there from boot, started by nobody" <|
            async {
                let! sandboxes = registryStanding (newLog ()) [] [ "build", forwarding [] ]
                let build = sandboxes.Listed () |> List.tryFind (fun entry -> entry.Ref = sandbox "build")
                Expect.equal (build |> Option.map (fun entry -> entry.StartedBy)) (Some None) "listed, and nobody's ask"
            }

        // `default` is a name an operator gives a sandbox, not one the session makes up: no
        // declaration, no default — and a terminal that names nothing is told who would
        // declare one rather than landing somewhere nobody chose.
        testCaseAsync "a session whose operator declares no default has none, and says who would" <|
            async {
                let! sandboxes = registryStanding (newLog ()) [ githubCredential "tok" ] []
                Expect.isEmpty (sandboxes.Listed ()) "nothing declared, nothing there"
                match! (sandboxes.EnvironmentFor SandboxRef.defaultRef).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> failwith "expected a refusal"
                | EnvironmentUnavailable reason -> Expect.stringContains reason "operator declares" "who declares the session's own"
            }

        // The session's own sandboxes are exactly the declared ones: a start cannot add one
        // under a name nobody declared, whoever asks.
        testCaseAsync "a session sandbox nobody declared is refused at start" <|
            async {
                let! sandboxes = registryStanding (newLog ()) [] [ "default", forwarding [] ]
                match! sandboxes.Ensure starter None None (sandbox "scratch") SandboxRequest.defaults with
                | Ok _ -> failwith "expected a refusal"
                | Error reason ->
                    Expect.stringContains reason "scratch" "it names the sandbox"
                    Expect.stringContains reason "operator declares" "and who would declare one"
            }

        // A credential the operator named that cannot reach the sandbox is said by the
        // sandbox, in words, and costs nobody else theirs.
        testCaseAsync "an operator's sandbox that cannot forward what it declares refuses in words" <|
            async {
                let! sandboxes = registryStanding (newLog ()) [ unroutable ] [ "build", forwarding [ "github" ]; "default", forwarding [] ]
                match! (sandboxes.EnvironmentFor (sandbox "build")).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> failwith "expected a refusal"
                | EnvironmentUnavailable reason -> Expect.stringContains reason "no route from here" "the source's own words"
                match! (sandboxes.EnvironmentFor SandboxRef.defaultRef).Ensure None "a terminal was opened" with
                | EnvironmentAvailable -> ()
                | EnvironmentUnavailable reason -> failwithf "default should come up regardless: %s" reason
            }

        // A want is silent where it cannot be had, and a connection's "cannot" is its
        // source's to say: one this backend cannot be reached by is left out, and the
        // sandbox comes up without it.
        testCaseAsync "a wanted connection that cannot reach the sandbox is left out" <|
            async {
                let wanting = { Spec = { EnvironmentSpec.defaults with Wants = [ ResourceName.create "github" |> expect ] } }
                let! sandboxes = registryStanding (newLog ()) [ unroutable ] []
                let! started = sandboxes.Ensure starter None None (sandbox "octo/hello:test") wanting
                Expect.equal (WorkSandboxes.SandboxOutcome.sandbox (expect started)).Forwarded Map.empty "up, forwarding nothing"
            }

        // A need is not: the same connection under `uses` refuses the start, in the
        // source's words.
        testCaseAsync "a needed connection that cannot reach the sandbox refuses the start" <|
            async {
                let! sandboxes = registryStanding (newLog ()) [ unroutable ] []
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:test") (forwarding [ "github" ]) with
                | Ok _ -> failwith "expected a refusal"
                | Error reason -> Expect.stringContains reason "no route from here" "the source's own words"
            }

        // Stopping takes down what runs in it; the sandbox itself is the operator's to keep.
        testCaseAsync "stopping an operator's sandbox keeps it, as it was declared" <|
            async {
                let log = newLog ()
                let! sandboxes = registryStanding log [] [ "build", forwarding [] ]
                let! _ = sandboxes.Stop caller (sandbox "build")
                let build = sandboxes.Listed () |> List.tryFind (fun entry -> entry.Ref = sandbox "build")
                Expect.equal (build |> Option.map (fun entry -> entry.Request)) (Some (forwarding [])) "still there, reset"
            }
    ]

// --- the credential proxy, asked for by name ------------------------------------------------

/// A proxy that provides every value as `provided:<name>` for a sandbox, or refuses one it was
/// told to — and records who it provided for and who it forgot.
type private FakeProxy =
    { Asked : ResizeArray<SandboxRef * ProxyValue list>
      Released : ResizeArray<SandboxRef>
      Refuse : string option }

let private fakeProxy (refuse: string option) : FakeProxy * WorkSandboxes.ProxyProvider =
    let fake = { Asked = ResizeArray (); Released = ResizeArray (); Refuse = refuse }
    fake,
    { Provide =
        fun sandbox asked ->
            fake.Asked.Add (sandbox, asked)
            match refuse with
            | Some reason -> Error reason
            | None ->
                Ok (asked |> List.map (fun value -> value, [ TemplatePart.Literal ("provided:" + ProxyValue.name value) ]) |> Map.ofList, WorkSandboxes.Provision.empty)
      Release = fun sandbox -> fake.Released.Add sandbox
      Confine = fun _ _ -> Error "this fake proxy confines no sandbox" }

/// A registry over `proxy`, recording the spec each sandbox was BUILT from.
let private registryProxied (proxy: WorkSandboxes.ProxyProvider) (standing: (string * SandboxRequest) list) =
    let built = ResizeArray<string * EnvironmentSpec> ()
    async {
        let! created =
            WorkSandboxes.create
                { Backend = fun _ -> "fake"
                  Describe = fun _ -> None
                  CommitOf = fun _ -> None
                  Checkout = fun _ -> None
                  Credentials = [ githubCredential "route" ]
                  Selection = everyResourceAConnection
                  Proxy = proxy
                  Identity = WorkSandboxes.IdentityProvider.none
                  Standing = standing |> List.map (fun (name, request) -> SandboxName.create name |> expect, request)
                  Create =
                    fun name spec _ ->
                        built.Add (SandboxRef.render name, spec)
                        Ok (fakeEnvironment ())
                  Log = newLog ()
                  Clock = fixedClock
                  Session = sessionId }
        return created, built
    }

/// An ask whose environment names `text` for `variable`, decoded as a file would decode it —
/// selecting `github`, since the proxy answers only a sandbox forwarding a connection by api.
let private asking (variable: string) (text: string) : SandboxRequest =
    { Spec =
        { EnvironmentSpec.defaults with
            Uses = [ ResourceName.create "github" |> expect ]
            EnvironmentVariables = Map.ofList [ variable, Derived (EnvTemplate.parse text |> expect) ] } }

// --- a token lent into the variables a declaration names ---------------------------------------

/// An ask that forwards `forwarded` and lends each of `lent`'s variables `${github.token}`.
let private lending (forwarded: string list) (lent: string list) : SandboxRequest =
    let request = forwarding forwarded
    { request with
        Spec =
            { request.Spec with
                EnvironmentVariables =
                    lent |> List.map (fun variable -> variable, Lent github) |> Map.ofList } }

let private lentTokenTests =
    let terminal = TerminalId.create "term-a" |> expect
    let block = BlockId.create "b-1" |> expect
    let bob = Principal.Peer (PeerId.create "bob" |> expect)
    testList "a token lent by name" [

        testCaseAsync "a command is lent the token in the variables the declaration names" <|
            async {
                let! sandboxes, _ = registry (newLog ()) [ githubCredential "route" ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (lending [ "github" ] [ "GH_TOKEN" ])
                let! lent = sandboxes.Loans.Lend (sandbox "octo/hello:dev") terminal block (Authority.agentFor bob)
                Expect.isTrue (List.contains ("LENT_INTO", Some "GH_TOKEN") lent.Vars) "the source was asked to lend into it"
            }

        // Nobody would lend it: every command would find nothing there, and never why.
        testCaseAsync "a token lent for a connection the sandbox does not forward refuses the start" <|
            async {
                let! sandboxes, built = registry (newLog ()) [ githubCredential "route" ]
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (lending [] [ "GH_TOKEN" ]) with
                | Ok _ -> failwith "expected a refusal"
                | Error reason ->
                    Expect.stringContains reason "GH_TOKEN" "names the variable"
                    Expect.stringContains reason "uses or wants" "and what to do"
                    Expect.isFalse (built |> Seq.exists (fun (name, _) -> name = "octo/hello:dev")) "and nothing was built"
            }
    ]

let private sessionValueTests =
    testList "what the session says about itself, asked for by name" [

        // Needs no connection: a sandbox that selects nothing still learns which build it runs
        // under, and is built with the value rather than the reference.
        testCaseAsync "a sandbox that names the session's version is built with this build's" <|
            async {
                let _, proxy = fakeProxy None
                let! sandboxes, built = registryProxied proxy []
                let request = { Spec = { (asking "YESSION_SESSION_VERSION" "${session.version}").Spec with Uses = [] } }
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") request with
                | Error e -> failwithf "should start: %s" e
                | Ok _ ->
                    let _, spec = built |> Seq.find (fun (name, _) -> name = "octo/hello:dev")
                    match spec.EnvironmentVariables |> Map.tryFind "YESSION_SESSION_VERSION" with
                    | Some (Derived template) ->
                        Expect.equal (EnvTemplate.resolve None (fun _ -> None) template) Yession.Host.Version.current "the build, written in"
                    | other -> failwithf "expected the answered value, got %A" other
            }

        testCaseAsync "a sandbox that names the session's id is built with this session's" <|
            async {
                let _, proxy = fakeProxy None
                let! sandboxes, built = registryProxied proxy []
                let request = { Spec = { (asking "AWS_ROLE_SESSION_NAME" "${session.id}").Spec with Uses = [] } }
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") request with
                | Error e -> failwithf "should start: %s" e
                | Ok _ ->
                    let _, spec = built |> Seq.find (fun (name, _) -> name = "octo/hello:dev")
                    match spec.EnvironmentVariables |> Map.tryFind "AWS_ROLE_SESSION_NAME" with
                    | Some (Derived template) ->
                        Expect.equal (EnvTemplate.resolve None (fun _ -> None) template) (SessionId.value sessionId) "the id, written in"
                    | other -> failwithf "expected the answered value, got %A" other
            }
    ]

/// A registry whose selection grants identities for `audiences`, and whose identity keeper
/// records what it was asked and answers a path of its own, or `refusal`.
let private registryIdentified (audiences: string list) (refusal: string option) =
    let asked = ResizeArray<SandboxRef * RepoRef * string> ()
    let released = ResizeArray<SandboxRef> ()
    let built = ResizeArray<string * EnvironmentSpec * WorkSandboxes.Provision> ()
    let identity : WorkSandboxes.IdentityProvider =
        { Provide =
            fun sandbox repository audience ->
                async {
                    asked.Add (sandbox, repository, audience)
                    match refusal with
                    | Some reason -> return Error reason
                    | None ->
                        return
                            Ok (
                                "/run/yession/identity/token",
                                { WorkSandboxes.Provision.empty with Reads = [ "/host/identity" ] }
                            )
                }
          Release = released.Add }
    async {
        let! created =
            WorkSandboxes.create
                { Backend = fun _ -> "fake"
                  Describe = fun _ -> None
                  CommitOf = fun _ -> None
                  Checkout = fun _ -> None
                  Credentials = []
                  Selection = fun _ -> Ok { SelectionGrant.none with Identities = audiences }
                  Proxy = WorkSandboxes.ProxyProvider.none
                  Identity = identity
                  Standing = []
                  Create =
                    fun name spec provision ->
                        built.Add (SandboxRef.render name, spec, provision)
                        Ok (fakeEnvironment ())
                  Log = newLog ()
                  Clock = fixedClock
                  Session = sessionId }
        return created, asked, released, built
    }

let private identityTests =
    testList "an identity token, named by its file" [

        testCaseAsync "a repository's sandbox that names the token file gets the file's path and the read of it" <|
            async {
                let! sandboxes, asked, _, built = registryIdentified [ "sts.amazonaws.com" ] None
                let request = { Spec = { (asking "AWS_WEB_IDENTITY_TOKEN_FILE" "${identity.token-file}").Spec with Uses = [] } }
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") request with
                | Error e -> failwithf "should start: %s" e
                | Ok _ ->
                    Expect.equal
                        (List.ofSeq asked)
                        [ sandbox "octo/hello:dev", RepoRef.create "octo/hello" |> expect, "sts.amazonaws.com" ]
                        "the keeper was asked for this sandbox's repository and audience"
                    let _, spec, provision = built |> Seq.find (fun (name, _, _) -> name = "octo/hello:dev")
                    match spec.EnvironmentVariables |> Map.tryFind "AWS_WEB_IDENTITY_TOKEN_FILE" with
                    | Some (Derived template) ->
                        Expect.equal (EnvTemplate.resolve None (fun _ -> None) template) "/run/yession/identity/token" "the path, written in"
                    | other -> failwithf "expected the provided path, got %A" other
                    Expect.isTrue (List.contains "/host/identity" provision.Reads) "and the sandbox can read the file"
            }

        testCaseAsync "a sandbox that grants an identity and names no token file gets no token" <|
            async {
                let! sandboxes, asked, _, _ = registryIdentified [ "sts.amazonaws.com" ] None
                let request = { Spec = { (asking "CI" "1").Spec with Uses = [] } }
                let! started = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") request
                Expect.isOk started "it starts"
                Expect.isEmpty asked "and the keeper mints nothing"
            }

        // A session's own sandbox names no repository, and the keeper takes one
        // (`IdentityProvider.Provide`), so the type refuses that case before a test could.
        testCaseAsync "the token file is refused where no identity or two identities answer it" <|
            async {
                let request = { Spec = { (asking "AWS_WEB_IDENTITY_TOKEN_FILE" "${identity.token-file}").Spec with Uses = [] } }
                for audiences, target, said in
                    [ [], "octo/hello:dev", "no resource it selects grants one"
                      [ "a.example"; "b.example" ], "octo/hello:dev", "a.example, b.example" ] do
                    let! sandboxes, asked, _, _ = registryIdentified audiences None
                    match! sandboxes.Ensure starter None None (sandbox target) request with
                    | Ok _ -> failwithf "%A on %s should be refused" audiences target
                    | Error e ->
                        Expect.stringContains e said "the refusal says why"
                        Expect.isEmpty asked "and nothing was minted"
            }

        testCaseAsync "a first mint that fails refuses the start, with the keeper's reason" <|
            async {
                let! sandboxes, _, released, _ = registryIdentified [ "sts.amazonaws.com" ] (Some "the Manager is away")
                let request = { Spec = { (asking "AWS_WEB_IDENTITY_TOKEN_FILE" "${identity.token-file}").Spec with Uses = [] } }
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") request with
                | Ok _ -> failwith "should be refused"
                | Error e ->
                    Expect.stringContains e "the Manager is away" "the reason reaches the person"
                    Expect.isTrue (released.Contains (sandbox "octo/hello:dev")) "and what was provided is given back"
            }
    ]

/// The keeper itself, with a period short enough to watch. Its first cut renewed on a
/// timer that called itself and never returned, so a session hung at its first sandbox
/// that held a token.
let private keeperTests =
    testList "the identity keeper" [

        testCaseAsync "the keeper writes the token, renews it on its period, and stops at release" <|
            async {
                let dataDir = TestFiles.tempDir "yession-identity-"
                let mutable minted = 0
                let mint (_: Yession.Oidc.IdentityTokenRequest) =
                    async {
                        minted <- minted + 1
                        return Ok ({ Token = sprintf "token-%d" minted; ExpiresAt = 0L } : Yession.Oidc.IdentityTokenResponse)
                    }
                let keeper = IdentityTokens.providerEvery (TimeSpan.FromMilliseconds 20.) dataDir (fun _ -> HostBackend) mint ignore
                let name = sandbox "octo/hello:dev"
                match! keeper.Provide name (RepoRef.create "octo/hello" |> expect) "sts.amazonaws.com" with
                | Error e -> failwithf "should provide: %s" e
                | Ok (path, _) ->
                    Expect.equal path (IdentityTokens.directoryFor dataDir name + "/token") "the path is the host file"
                    do! Support.waitUntil "the keeper to mint again on its period" (fun () -> minted > 2)
                    do! Support.waitUntil "the file to hold the newest token" (fun () -> Fs.readText path = sprintf "token-%d" minted)
                    keeper.Release name
                    let renewed = minted
                    do! Support.quietFor 80
                    Expect.equal minted renewed "and after release it mints no more"
            }
    ]

let private proxyTests =
    testList "the credential proxy, asked for by name" [

        testCaseAsync "a sandbox that asks for the proxy is built with what it provided" <|
            async {
                let fake, proxy = fakeProxy None
                let! sandboxes, built = registryProxied proxy []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (asking "HTTPS_PROXY" "${proxy.https}")
                Expect.equal (List.ofSeq fake.Asked) [ sandbox "octo/hello:dev", [ ProxyValue.Https ] ] "asked for what it named"
                let _, spec = built |> Seq.find (fun (name, _) -> name = "octo/hello:dev")
                match spec.EnvironmentVariables |> Map.tryFind "HTTPS_PROXY" with
                | Some (Derived template) -> Expect.equal (EnvTemplate.resolve None (fun _ -> None) template) "provided:https" "the value, written in"
                | other -> failwithf "expected the provided value, got %A" other
            }

        // The proxy answers what a connection's api route sends it, and under docker its door
        // tunnels anywhere: a sandbox forwarding nothing by api is not admitted to it.
        testCaseAsync "a sandbox that forwards no connection by api is refused the proxy" <|
            async {
                let fake, proxy = fakeProxy None
                let! sandboxes, _ = registryProxied proxy []
                let unforwarded = { Spec = { (asking "HTTPS_PROXY" "${proxy.https}").Spec with Uses = [] } }
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") unforwarded with
                | Ok _ -> failwith "expected a refusal"
                | Error e ->
                    Expect.stringContains e "forwards no connection by api" "it says why"
                    Expect.isEmpty fake.Asked "and the proxy never heard of it"
            }

        // A want is silent where it cannot be had, but why it could not is not lost: a sandbox
        // that WANTED the api route and was refused it names the proxy anyway, and "select a
        // resource granting one" would send its operator to select what was just refused.
        testCaseAsync "a sandbox refused the api route it wanted is told why, not what to select" <|
            async {
                let fake, proxy = fakeProxy None
                let refusing : WorkSandboxes.CredentialSource =
                    { githubCredential "route" with
                        Provision =
                            fun _ routes ->
                                async {
                                    if List.contains ConnectionRoute.Api routes then
                                        return WorkSandboxes.CredentialForwarding.Unforwardable "an srt sandbox takes a connection by git alone"
                                    else
                                        return WorkSandboxes.CredentialForwarding.Forwarded WorkSandboxes.Provision.empty
                                } }
                let! sandboxes =
                    WorkSandboxes.create
                        { Backend = fun _ -> "fake"
                          Describe = fun _ -> None
                          CommitOf = fun _ -> None
                          Checkout = fun _ -> None
                          Credentials = [ refusing ]
                          Selection = everyResourceAConnection
                          Proxy = proxy
                          Identity = WorkSandboxes.IdentityProvider.none
                          Standing = []
                          Create = fun _ _ _ -> Ok (fakeEnvironment ())
                          Log = newLog ()
                          Clock = fixedClock
                          Session = sessionId }
                let wanted =
                    { Spec =
                        { (asking "SSL_CERT_FILE" "${proxy.ca-file}").Spec with
                            Uses = []
                            Wants = [ ResourceName.create "github" |> expect ] } }
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") wanted with
                | Ok _ -> failwith "expected a refusal"
                | Error e ->
                    Expect.stringContains e "'github' was refused it: an srt sandbox takes a connection by git alone" "the reason it was refused"
                    Expect.isFalse (e.Contains "Select a resource") "and not advice to select it again"
                    Expect.isEmpty fake.Asked "and the proxy never heard of it"
            }

        testCaseAsync "a sandbox that names nothing of the proxy is never provided for" <|
            async {
                let fake, proxy = fakeProxy None
                let! sandboxes, _ = registryProxied proxy []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (asking "PATH" "${env.PATH}:/x")
                Expect.isEmpty fake.Asked "the proxy never heard of it"
            }

        testCaseAsync "a sandbox the proxy cannot provide for is refused at start, in its words" <|
            async {
                let _, proxy = fakeProxy (Some "not from here")
                let! sandboxes, built = registryProxied proxy []
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (asking "HTTPS_PROXY" "${proxy.https}") with
                | Ok _ -> failwith "expected a refusal"
                | Error reason ->
                    Expect.stringContains reason "not from here" "the proxy's own words"
                    Expect.isEmpty built "and nothing was built"
            }

        testCaseAsync "a sandbox that leaves gives its admission back" <|
            async {
                let fake, proxy = fakeProxy None
                let! sandboxes, _ = registryProxied proxy []
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (asking "HTTPS_PROXY" "${proxy.https}")
                let! _ = sandboxes.Stop caller (sandbox "octo/hello:dev")
                Expect.equal (List.ofSeq fake.Released) [ sandbox "octo/hello:dev" ] "forgotten"
            }

        // A standing sandbox comes up again on the policy it was built with, which carries the
        // URL its admission opens — so a stop keeps it.
        testCaseAsync "a standing sandbox keeps its admission across a stop" <|
            async {
                let fake, proxy = fakeProxy None
                let! sandboxes, _ = registryProxied proxy [ "default", asking "HTTPS_PROXY" "${proxy.https}" ]
                let! _ = sandboxes.Stop caller SandboxRef.defaultRef
                Expect.isEmpty fake.Released "still admitted"
            }
    ]

// --- what an operator bound in a resource's env --------------------------------------------------

/// A registry over a host whose selection grants exactly `grant`, whatever the spec selects.
let private registryGranting
    (grant: SelectionGrant)
    (credentials: WorkSandboxes.CredentialSource list)
    (proxy: WorkSandboxes.ProxyProvider)
    =
    let built = ResizeArray<string * EnvironmentSpec> ()
    async {
        let! created =
            WorkSandboxes.create
                { Backend = fun _ -> "fake"
                  Describe = fun _ -> None
                  CommitOf = fun _ -> None
                  Checkout = fun _ -> None
                  Credentials = credentials
                  Selection = fun _ -> Ok grant
                  Proxy = proxy
                  Identity = WorkSandboxes.IdentityProvider.none
                  Standing = declaredDefault
                  Create =
                    fun name spec _ ->
                        built.Add (SandboxRef.render name, spec)
                        Ok (fakeEnvironment ())
                  Log = newLog ()
                  Clock = fixedClock
                  Session = sessionId }
        return created, built
    }

/// `github` forwarded by api, which is what the proxy answers.
let private byApi : SelectionGrant =
    { SelectionGrant.none with Connections = { Needed = [ "github", ConnectionRoute.Api ]; Wanted = [] } }

let private boundProxy : Map<string, EnvironmentVariableRef> =
    Map.ofList [ "HTTPS_PROXY", Derived [ TemplatePart.Proxy ProxyValue.Https ] ]

let private boundTests =
    let terminal = TerminalId.create "term-a" |> expect
    let block = BlockId.create "b-1" |> expect
    let bob = Principal.Peer (PeerId.create "bob" |> expect)
    testList "what an operator bound" [

        // The operator's reference reaches the sandbox by the path a repo's does, so the proxy
        // provides it the same way, rather than a second mechanism for the same value.
        testCaseAsync "a bound proxy reference is provided into the sandbox as a declaration's is" <|
            async {
                let fake, proxy = fakeProxy None
                let! sandboxes, built = registryGranting { byApi with Bound = boundProxy } [ githubCredential "route" ] proxy
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") SandboxRequest.defaults
                // The grant is the host's for every selection, the standing `default` included,
                // so only this sandbox's ask is looked at.
                Expect.isTrue (List.contains (sandbox "octo/hello:dev", [ ProxyValue.Https ]) (List.ofSeq fake.Asked)) "the proxy was asked"
                let _, spec = built |> Seq.find (fun (name, _) -> name = "octo/hello:dev")
                match spec.EnvironmentVariables |> Map.tryFind "HTTPS_PROXY" with
                | Some (Derived template) -> Expect.equal (EnvTemplate.resolve None (fun _ -> None) template) "provided:https" "written in"
                | other -> failwithf "expected the provided value, got %A" other
            }

        testCaseAsync "a bound token is lent to each command" <|
            async {
                let grant =
                    { SelectionGrant.none with
                        Connections = { Needed = [ "github", ConnectionRoute.Api ]; Wanted = [] }
                        Bound = Map.ofList [ "GH_TOKEN", Lent github ] }
                let! sandboxes, _ = registryGranting grant [ githubCredential "route" ] WorkSandboxes.ProxyProvider.none
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") SandboxRequest.defaults
                let! lent = sandboxes.Loans.Lend (sandbox "octo/hello:dev") terminal block (Authority.agentFor bob)
                Expect.isTrue (List.contains ("LENT_INTO", Some "GH_TOKEN") lent.Vars) "the source was asked to lend into it"
            }

        // The repo's file is the more specific author of its own sandbox, as it is over a
        // resource's text.
        testCaseAsync "a declaration's own line wins over one a resource bound" <|
            async {
                let fake, proxy = fakeProxy None
                let! sandboxes, built = registryGranting { byApi with Bound = boundProxy } [ githubCredential "route" ] proxy
                let mine = { Spec = { EnvironmentSpec.defaults with EnvironmentVariables = Map.ofList [ "HTTPS_PROXY", PlainValue "mine" ] } }
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") mine
                let _, spec = built |> Seq.find (fun (name, _) -> name = "octo/hello:dev")
                Expect.equal (spec.EnvironmentVariables |> Map.tryFind "HTTPS_PROXY") (Some (PlainValue "mine")) "the declaration's"
            }

        testCaseAsync "a bound token something needs refuses a sandbox that does not forward its connection by api" <|
            async {
                let! sandboxes, _ =
                    registryGranting
                        { SelectionGrant.none with Bound = Map.ofList [ "GH_TOKEN", Lent github ] }
                        []
                        WorkSandboxes.ProxyProvider.none
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") SandboxRequest.defaults with
                | Ok _ -> failwith "expected a refusal"
                | Error e -> Expect.stringContains e "by api" "it names the route"
            }

        // A want is silent where it cannot be had, and a bound token is no exception.
        testCaseAsync "a bound token only a want reached is left out where its connection is not forwarded" <|
            async {
                let grant =
                    { SelectionGrant.none with
                        Bound = Map.ofList [ "GH_TOKEN", Lent github ]
                        WantedOnly = Set.singleton "GH_TOKEN"
                        Identities = [] }
                let! sandboxes, built = registryGranting grant [] WorkSandboxes.ProxyProvider.none
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") SandboxRequest.defaults with
                | Error e -> failwithf "a want refused the sandbox: %s" e
                | Ok _ ->
                    let _, spec = built |> Seq.find (fun (name, _) -> name = "octo/hello:dev")
                    Expect.isFalse (Map.containsKey "GH_TOKEN" spec.EnvironmentVariables) "left out"
            }
    ]

// --- routes: which way a connection is forwarded ----------------------------------------------

/// A source offering `routes`, whose loans say which routes they were asked to lend by.
let private routedSource (routes: ConnectionRoute list) : WorkSandboxes.CredentialSource =
    { Name = github
      Routes = routes
      Provision = fun _ _ -> async { return WorkSandboxes.CredentialForwarding.Forwarded WorkSandboxes.Provision.empty }
      Revoke = ignore
      Lend =
        fun _ _ _ _ lentBy _ ->
            async {
                return
                    { BlockEnv.GitConfig = None
                      BlockEnv.Vars = [ "LENT_BY", Some (lentBy |> List.map ConnectionRoute.name |> String.concat ",") ] }
            }
      Retire = ignore }

/// A registry whose host forwards `github` by exactly these routes, needed, to anything that
/// selects it.
let private registryRouting (routes: ConnectionRoute list) (credentials: WorkSandboxes.CredentialSource list) =
    WorkSandboxes.create
        { Backend = fun _ -> "fake"
          Describe = fun _ -> None
          CommitOf = fun _ -> None
          Checkout = fun _ -> None
          Credentials = credentials
          Selection =
            fun spec ->
                Ok
                    { SelectionGrant.none with
                        Connections =
                            { Needed =
                                spec.Uses
                                |> List.collect (fun name -> routes |> List.map (fun route -> ResourceName.value name, route))
                              Wanted = [] } }
          Proxy = WorkSandboxes.ProxyProvider.none
          Identity = WorkSandboxes.IdentityProvider.none
          Standing = declaredDefault
          Create = fun _ _ _ -> Ok (fakeEnvironment ())
          Log = newLog ()
          Clock = fixedClock
          Session = sessionId }

let private routeTests =
    let terminal = TerminalId.create "term-a" |> expect
    let block = BlockId.create "b-1" |> expect
    let bob = Principal.Peer (PeerId.create "bob" |> expect)
    testList "routes" [

        // A route the source does not have is not a route forwarded as nothing: the sandbox
        // that needs it would come up and find its API calls, or its pushes, unanswered.
        testCaseAsync "a route the source does not offer refuses a sandbox that needs it" <|
            async {
                let! sandboxes = registryRouting [ ConnectionRoute.Api ] [ routedSource [ ConnectionRoute.Git ] ]
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (forwarding [ "github" ]) with
                | Ok _ -> failwith "expected a refusal"
                | Error e -> Expect.stringContains e "not forwarded by api" "it names the route"
            }

        // The point of naming routes: a sandbox that needs a repository's git is not also a
        // sandbox whose API client is lent somebody's token.
        testCaseAsync "a block is lent by the routes its sandbox forwards and no others" <|
            async {
                let! sandboxes = registryRouting [ ConnectionRoute.Git ] [ routedSource ConnectionRoute.all ]
                let! _ = sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (forwarding [ "github" ])
                let! lent = sandboxes.Loans.Lend (sandbox "octo/hello:dev") terminal block (Authority.agentFor bob)
                Expect.equal lent.Vars [ "LENT_BY", Some "git" ] "git, and not api"
            }

        // A token is lent through the credential proxy, which is the `api` route; forwarded by
        // `git` alone, nothing would ever put a token where the declaration asked for one.
        testCaseAsync "a token lent in a sandbox that forwards the connection by git alone refuses the start" <|
            async {
                let! sandboxes = registryRouting [ ConnectionRoute.Git ] [ routedSource ConnectionRoute.all ]
                match! sandboxes.Ensure starter None None (sandbox "octo/hello:dev") (lending [ "github" ] [ "GH_TOKEN" ]) with
                | Ok _ -> failwith "expected a refusal"
                | Error e -> Expect.stringContains e "by api" "it names the route the token needs"
            }
    ]

let tests =
    testList "WorkSandboxes" [
        standingTests
        sessionValueTests
        proxyTests
        identityTests
        keeperTests
        lentTokenTests
        boundTests
        routeTests
        nameTests
        backendTests
        workspaceVolumeTests
        normaliseTests
        ensureTests
        credentialTests
        lentTests
        queryTests
        timelineTests
    ]
