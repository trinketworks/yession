namespace Yession.Host

// The in-process Manager (Step 10): the authority that launches Sessions, with every
// Session in the Manager's own Node runtime, each its own composition root on its own port.
// The product's Manager launches each Session as its own OS process (`ProcessManager`); this
// one is what the tests launch through. Either way the Manager owns launch — a Session never
// self-starts with host authority — and keeps the registry of what it launched. See
// docs/technical-design.md §3.

open System
open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Domain.Agent
open Yession.Domain.Link
open Yession.Session

/// A Session the Manager has launched and registered.
type ManagedSession =
    { SessionId : SessionId
      ProcessId : string
      Port : int
      BootstrapUri : string
      Host : Host.SessionHost }

type InProcessManager =
    { /// Launch a Session for a new session and return its bootstrap URI once
      /// the Process has registered (i.e. is listening). Rejects duplicate sessions.
      StartSession : StartSession
      /// The Manager's registry of launched Processes.
      Registered : unit -> ManagedSession list
      /// Look up one registration.
      TryFind : SessionId -> ManagedSession option
      /// Stop every launched Process.
      Stop : unit -> Async<unit> }

[<RequireQualifiedAccess>]
module InProcessManager =

    /// Create a Manager. Each session it launches binds a port the OS chooses, and its
    /// registration names the port it got (`ManagedSession.Port`); `runAgent`
    /// is passed through to each launched Process. When `makeSandbox` is given, each
    /// launched Process owns a lazily-created WorkSandbox over the sandbox seam (the
    /// environment lifecycle of Steps 12–13); the sandbox is created by the SESSION, not
    /// the Manager. `makeLog`/`makeDocStore` give each session its durable event log and
    /// doc store (Step 19).
    let createFull
        (runAgent: RunAgent option)
        (makeSandbox: (SessionId -> CreateSandbox) option)
        (makeLog: (SessionId -> Yession.Session.EventLog<SessionEvent>) option)
        (makeDocStore: (SessionId -> DocStore.DocStore) option)
        : InProcessManager =
        let mutable nextProcessNumber = 0
        let mutable registry : Map<string, ManagedSession> = Map.empty

        let startSession (request: SessionLaunchRequest) : Async<SessionLaunchResult> =
            async {
                let key = SessionId.value request.SessionId
                if Map.containsKey key registry then
                    return failwithf "session %s is already launched" key
                else
                    let processId = sprintf "session-process-%d" nextProcessNumber
                    nextProcessNumber <- nextProcessNumber + 1
                    // Launch. The host's listening resolution is the Process's registration
                    // back to the Manager. The WorkSandbox composition is per session: no
                    // secret references in this in-process topology, so the policy is the
                    // spec's plain values under the host baseline.
                    // Named sandboxes (Plan 15) in this topology are all the same shape: the
                    // in-process Manager has no per-name workspace policy to vary, so a name
                    // only changes the environment id. `default` is what everything reaches.
                    let makeSandboxes =
                        makeSandbox
                        |> Option.map (fun make ->
                            let createSandbox = make request.SessionId
                            fun log ->
                                let create (name: SandboxRef) (spec: EnvironmentSpec) (provision: WorkSandboxes.Provision) =
                                    let prepare =
                                        Sandboxes.preparePolicy
                                            HostBackend
                                            (fun secret -> async { return Error (sprintf "no secrets channel for '%s'" (SecretName.value secret)) })
                                            // This composition has no session data directory to
                                            // give a sandbox any of — it still names it.
                                            (Sandboxes.SessionLayout.nothing name)
                                            // The in-process Manager composition declares no
                                            // resources, so a sandbox here can only select
                                            // nothing — and says so if it tries. A want is
                                            // absent-where-unoffered by definition, so wants
                                            // are simply nothing here.
                                            (fun uses _wants ->
                                                if List.isEmpty uses then Ok ([], Set.empty)
                                                else Error "this composition declares no resources")
                                            spec
                                    Ok (
                                        SessionEnvironment.create
                                            log
                                            createSandbox
                                            (fun () ->
                                                async {
                                                    match! prepare () with
                                                    | Error e -> return Error e
                                                    | Ok policy ->
                                                        return
                                                            Ok
                                                                { policy with
                                                                    Env =
                                                                        Sandboxes.mergeEnv policy.Env provision.Env
                                                                        |> Sandboxes.withGitConfig provision.GitConfig
                                                                    AllowedDomains =
                                                                        policy.AllowedDomains
                                                                        |> Option.map (fun domains -> List.distinct (domains @ provision.Domains)) }
                                                })
                                            (SandboxRuntime.preparation spec.Runtime)
                                            (Sandboxes.summaryFor HostBackend spec)
                                            (sprintf "env-%s-%s" (SessionId.value request.SessionId) (SandboxRef.render name)))
                                async {
                                    return! WorkSandboxes.create
                                            { Backend = fun _ -> SandboxBackend.describe HostBackend
                                              // This composition reads no repo files, so nothing here
                                              // has a description to give.
                                              Describe = fun _ -> None
                                              CommitOf = fun _ -> None
                                              Checkout = fun _ -> None
                                              Credentials = []
                                              Selection = fun _ -> Ok SelectionGrant.none
                                              Proxy = WorkSandboxes.ProxyProvider.none
                                              Identity = WorkSandboxes.IdentityProvider.none
                                              // This composition is its own operator: it declares
                                              // the one sandbox its sessions have, as a resources
                                              // profile would, since nothing makes one up.
                                              Standing = [ SandboxRef.name SandboxRef.defaultRef, SandboxRequest.defaults ]
                                              Create = create
                                              Log = log
                                              Clock = fun () -> DateTimeOffset.UtcNow
                                              Session = request.SessionId }
                                })
                    let baseLog = makeLog |> Option.map (fun make -> make request.SessionId)
                    let docStore = makeDocStore |> Option.map (fun make -> make request.SessionId)
                    // In-process sessions run without an HTTP auth gate (there is no OIDC
                    // provider in this composition — it belongs to the ProcessManager);
                    // peer-token gating still applies, minted via `Host.MintPeerToken`.
                    let! host =
                        // The in-process Manager path has no control RPC, so no notification
                        // channel — the reverse leg exists only across the OS-process boundary.
                        // No mount: an in-process session is served at its own origin root.
                        Host.startFull Clock.system (fun () -> runAgent) (fun _ -> None) (fun _ -> []) (fun _ -> async { return Error "this host has no repo service" }) makeSandboxes None baseLog docStore None None None None (fun _ _ -> ()) None McpClient.McpConnections.none None request.SessionId None "" None false 0
                    let bootstrapUri = sprintf "http://127.0.0.1:%d/" host.Port
                    let managed =
                        { SessionId = request.SessionId
                          ProcessId = processId
                          Port = host.Port
                          BootstrapUri = bootstrapUri
                          Host = host }
                    registry <- Map.add key managed registry
                    return
                        { SessionId = request.SessionId
                          ProcessId = processId
                          LocalBootstrapUri = bootstrapUri }
            }

        { StartSession = startSession
          Registered = fun () -> registry |> Map.toList |> List.map snd
          TryFind = fun sessionId -> Map.tryFind (SessionId.value sessionId) registry
          Stop =
            fun () ->
                async {
                    for _, managed in Map.toList registry do
                        do! managed.Host.Stop ()
                    registry <- Map.empty
                } }

    /// `createFull` without doc persistence.
    let createWith
        (runAgent: RunAgent option)
        (makeSandbox: (SessionId -> CreateSandbox) option)
        (makeLog: (SessionId -> Yession.Session.EventLog<SessionEvent>) option)
        : InProcessManager =
        createFull runAgent makeSandbox makeLog None

    /// `createWith` without durable storage — the deterministic in-memory default.
    let create (runAgent: RunAgent option) (makeSandbox: (SessionId -> CreateSandbox) option) : InProcessManager =
        createWith runAgent makeSandbox None
