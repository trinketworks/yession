module Yession.Tests.Telemetry

// Cheap-tier telemetry suites (no ports beyond localhost, no credentials, no native addons):
//   - the Fable.OpenTelemetry bindings resolve against the real SDK and round-trip a record;
//   - the app/Telemetry.fs emitter maps an AgentUsage onto a log record with the right
//     attributes, never throws, and selects its exporters from the standard OTEL_* env;
//   - a real OTLP payload reaches a stub collector intact — with no message content.
// Every process is a direct emitter now (no Manager-side collector); the stub stands in for a
// real OpenTelemetry Collector.

open Fable.Core
open Fable.Core.JsInterop
open Fable.Pyxpecto
open Fable.OpenTelemetry
open Thoth.Json
open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Sandboxes
open Yession.Domain.Access
open Yession.Host

// Local (not `Support.expect`) so this suite stays free of the WebRTC/native-addon import
// chain — the telemetry tests are pure in-memory / localhost and need none of the client harness.
let private expect = function Ok v -> v | Error e -> failwith e

/// What an emitted record carries, for a suite that asserts on one. OTel attribute keys are
/// dotted, so they are not F# identifiers and cannot be a record's labels — naming them once
/// in a decoder is what lets every case below read a field instead of a string key.
type private Emitted =
    { Body : string
      SessionId : string
      TurnId : string
      InputTokens : int
      OutputTokens : int
      CacheReadTokens : int
      CacheCreationTokens : int
      /// Absent when no model ran, which is a case this suite asserts: a turn the runner
      /// reported no model for carries no model KEY, not an empty one.
      Model : string option
      /// Absent when the runner reported no window, for the same reason.
      ContextWindow : int option }

/// The attributes half of a record; the body is read on its own, since the SDK hands the two
/// back as separate values.
let private emitted (body: string) : Decoder<Emitted> =
    Decode.object (fun get ->
        { Body = body
          SessionId = get.Required.Field "yession.session.id" Decode.string
          TurnId = get.Required.Field "yession.agent.turn.id" Decode.string
          InputTokens = get.Required.Field "gen_ai.usage.input_tokens" Decode.int
          OutputTokens = get.Required.Field "gen_ai.usage.output_tokens" Decode.int
          CacheReadTokens = get.Required.Field "anthropic.usage.cache_read_input_tokens" Decode.int
          CacheCreationTokens = get.Required.Field "anthropic.usage.cache_creation_input_tokens" Decode.int
          Model = get.Optional.Field "gen_ai.response.model" Decode.string
          ContextWindow = get.Optional.Field "yession.agent.turn.context_window" Decode.int })

/// The per-model breakdown a turn that ran several carries. OTel attributes are flat, so N
/// models cross as five arrays of N, aligned by index — this reads them back as the one thing
/// they are, and a set whose lengths DISAGREE is a breakdown nothing can align, which says so
/// rather than indexing past the end of the shorter one.
let private breakdown (record: ReadableLogRecord) : (string * int * int * int * int) list =
    let counts (suffix: string) : Decoder<int list> =
        Decode.optional ("yession.agent.turn.models." + suffix) (Decode.list Decode.int)
        |> Decode.map (Option.defaultValue [])
    let decoder =
        Decode.map5
            (fun models input output cacheRead cacheCreation -> models, input, output, cacheRead, cacheCreation)
            (Decode.optional "yession.agent.turn.models" (Decode.list Decode.string)
             |> Decode.map (Option.defaultValue []))
            (counts "input_tokens")
            (counts "output_tokens")
            (counts "cache_read_input_tokens")
            (counts "cache_creation_input_tokens")
    match Decode.fromString decoder (Attributes.toJson record.attributes) with
    | Error reason -> failwithf "the emitter emitted a breakdown this suite cannot read: %s" reason
    | Ok (models, input, output, cacheRead, cacheCreation) ->
        let n = List.length models
        if [ input; output; cacheRead; cacheCreation ] |> List.exists (fun counts -> List.length counts <> n) then
            failwithf
                "the per-model arrays are not aligned: %d models, but %A counts"
                n
                (List.map List.length [ input; output; cacheRead; cacheCreation ])
        List.init n (fun i -> models.[i], input.[i], output.[i], cacheRead.[i], cacheCreation.[i])

/// A record the exporter finished, read as the shape the emitter promised. A record missing
/// one of these, or carrying something other than a number where a count belongs, fails by
/// name here — where `unbox<int>` off an `$0[$1]` would have compared `undefined` to the
/// expected number and reported only that they differed.
let private read (record: ReadableLogRecord) : Emitted =
    let body =
        match Decode.fromString Decode.string (LogBody.toJson record.body) with
        | Ok body -> body
        | Error reason -> failwithf "the emitter emitted a body this suite cannot read: %s" reason
    match Decode.fromString (emitted body) (Attributes.toJson record.attributes) with
    | Ok emitted -> emitted
    | Error reason -> failwithf "the emitter emitted a record this suite cannot read: %s" reason

/// A log record as the emitter builds one: INFO, a text body, typed attributes.
let private infoRecord (body: string) (attributes: (string * AttributeValue) list) : LogRecord =
    jsOptions<LogRecord> (fun r ->
        r.severityNumber <- severityInfo
        r.body <- body
        r.attributes <- Attributes.ofList attributes)

/// The ordinary turn: one model, and it spent all of it. Named so a fixture says which case
/// it is — the interesting one is the turn that ran TWO, and it is built by hand.
let private ranAll (model: string) (input: int) (output: int) (cacheRead: int) (cacheCreation: int) : ModelSpend =
    { Model = model
      InputTokens = input
      OutputTokens = output
      CacheReadTokens = cacheRead
      CacheCreationTokens = cacheCreation
      ContextWindow = None }

/// A model that ran at a window the runner reported.
let private ranWithin (window: int) (model: string) : ModelSpend =
    { ranAll model 1 1 0 0 with ContextWindow = Some window }

/// The windows of a turn that ran several models, as the collector reads them: one array,
/// aligned with the models by index. `None` when the record carries no such array.
let private windows (record: ReadableLogRecord) : int list option =
    let decoder = Decode.optional "yession.agent.turn.models.context_window" (Decode.list Decode.int)
    match Decode.fromString decoder (Attributes.toJson record.attributes) with
    | Error reason -> failwithf "the emitter emitted windows this suite cannot read: %s" reason
    | Ok windows -> windows

/// A logger backed by an in-memory exporter, plus the exporter for assertions.
let private inMemoryLogger () : Logger * InMemoryLogRecordExporter =
    let mem = inMemoryExporter ()
    let provider =
        loggerProvider
            (resource (Attributes.ofList [ "service.name", AttributeValue.String "yession-test" ]))
            (simpleProcessor (mem :> LogRecordExporter))
    provider.getLogger "yession-test", mem

let private bindingTests =
    testList "bindings" [
        testCase "a logger emits one record into the in-memory exporter" <| fun () ->
            let logger, mem = inMemoryLogger ()
            logger.emit (infoRecord "agent turn usage" [ "gen_ai.usage.input_tokens", AttributeValue.Int 11 ])
            Expect.equal (mem.getFinishedLogRecords ()).Length 1 "exactly one record reached the exporter"

        testCase "a two-processor provider tees one emit to both exporters (console + in-memory)" <| fun () ->
            // The SDK-native tee: console (stdout) + in-memory, one emit, both fire.
            let mem = inMemoryExporter ()
            let provider =
                loggerProviderMulti
                    (resource (Attributes.ofList [ "service.name", AttributeValue.String "yession-test" ]))
                    [ simpleProcessor (consoleLogExporter ())
                      simpleProcessor (mem :> LogRecordExporter) ]
            let logger = provider.getLogger "yession-test"
            logger.emit (infoRecord "tee" [])
            Expect.equal (mem.getFinishedLogRecords ()).Length 1 "the in-memory leg of the tee received the record"
    ]

let private emitterTests =
    testList "emitter (app/Telemetry.fs)" [
        testCase "emitTo maps an AgentUsage onto a log record with the expected attributes" <| fun () ->
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-x" |> expect
            let turnId = AgentTurnId.create "turn-1" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 11
                  OutputTokens = 7
                  CacheReadTokens = 3
                  CacheCreationTokens = 5
                  Models = [ ranAll "claude-opus-4-8" 11 7 3 5 ] }

            let records = mem.getFinishedLogRecords ()
            Expect.equal records.Length 1 "one record emitted"
            let record = records.[0]
            let emitted = read record
            Expect.equal emitted.Body "agent turn usage" "body names the signal"
            Expect.equal emitted.InputTokens 11 "input tokens"
            Expect.equal emitted.OutputTokens 7 "output tokens"
            Expect.equal emitted.CacheReadTokens 3 "cache read tokens"
            Expect.equal emitted.CacheCreationTokens 5 "cache creation tokens"
            Expect.equal emitted.SessionId "sess-x" "session id (an identifier, not content)"
            Expect.equal emitted.TurnId "turn-1" "agent turn id"
            Expect.equal emitted.Model (Some "claude-opus-4-8") "model when the SDK reports it"

        testCase "the model attribute is absent when the runner reports no model" <| fun () ->
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-nomodel" |> expect
            let turnId = AgentTurnId.create "turn-n" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 1; OutputTokens = 1; CacheReadTokens = 0; CacheCreationTokens = 0; Models = [] }
            Expect.isNone (read (mem.getFinishedLogRecords ()).[0]).Model "no model key when no model ran"

        testCase "a turn says which context window its model ran at" <| fun () ->
            // The runner compacts its own context against this number, and a runner that does
            // not know a model gives it the smallest one. The record is where that shows.
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-window" |> expect
            let turnId = AgentTurnId.create "turn-window" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 1; OutputTokens = 1; CacheReadTokens = 0; CacheCreationTokens = 0
                  Models = [ ranWithin 200000 "claude-fable-5-2" ] }
            Expect.equal (read (mem.getFinishedLogRecords ()).[0]).ContextWindow (Some 200000) "the window the runner reported"

        testCase "a turn whose runner reported no window names none" <| fun () ->
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-nowindow" |> expect
            let turnId = AgentTurnId.create "turn-nowindow" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 1; OutputTokens = 1; CacheReadTokens = 0; CacheCreationTokens = 0
                  Models = [ ranAll "claude-opus-5" 1 1 0 0 ] }
            Expect.isNone (read (mem.getFinishedLogRecords ()).[0]).ContextWindow "no window key, not a window of zero"

        testCase "a turn that ran two models says which window each ran at" <| fun () ->
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-windows" |> expect
            let turnId = AgentTurnId.create "turn-windows" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 2; OutputTokens = 2; CacheReadTokens = 0; CacheCreationTokens = 0
                  Models = [ ranWithin 1000000 "claude-opus-5-5"; ranWithin 200000 "claude-fable-5-2" ] }
            Expect.equal
                (windows (mem.getFinishedLogRecords ()).[0])
                (Some [ 1000000; 200000 ])
                "each model's window, in the order of the models"

        testCase "a turn that ran two models names neither as gen_ai.response.model" <| fun () ->
            // The convention's attribute names THE model that produced the response. A turn
            // that ran two has no such answer, and picking one would be this process making
            // the choice the provider declined to make.
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-two" |> expect
            let turnId = AgentTurnId.create "turn-two" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 30; OutputTokens = 3; CacheReadTokens = 0; CacheCreationTokens = 0
                  Models = [ ranAll "claude-opus-5" 10 1 0 0; ranAll "claude-haiku-4-5" 20 2 0 0 ] }
            Expect.isNone (read (mem.getFinishedLogRecords ()).[0]).Model "no single model is claimed"

        testCase "a turn that ran two models reports what each of them spent" <| fun () ->
            // Declining to name one must not lose the answer the provider did give: the
            // breakdown goes out entire, aligned by index.
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-two-b" |> expect
            let turnId = AgentTurnId.create "turn-two-b" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 30; OutputTokens = 3; CacheReadTokens = 0; CacheCreationTokens = 0
                  Models = [ ranAll "claude-opus-5" 10 1 4 5; ranAll "claude-haiku-4-5" 20 2 6 7 ] }
            // Read back the way a collector would: the arrays are one breakdown, aligned by
            // index, so they are asserted as the one thing they are.
            Expect.equal
                (breakdown (mem.getFinishedLogRecords ()).[0])
                [ "claude-opus-5", 10, 1, 4, 5; "claude-haiku-4-5", 20, 2, 6, 7 ]
                "every model that ran, in the order the provider reported them, with what each spent"

        testCase "a turn that ran one model reports it as the response model and nothing else" <| fun () ->
            // The breakdown is what a turn with no single answer falls back to, so a turn
            // that HAS one does not also carry it — `gen_ai.response.model` already says it.
            let logger, mem = inMemoryLogger ()
            let sessionId = SessionId.create "sess-one" |> expect
            let turnId = AgentTurnId.create "turn-one" |> expect
            Telemetry.emitTo logger sessionId turnId
                { InputTokens = 10; OutputTokens = 1; CacheReadTokens = 0; CacheCreationTokens = 0
                  Models = [ ranAll "claude-opus-5" 10 1 0 0 ] }
            Expect.isEmpty (breakdown (mem.getFinishedLogRecords ()).[0]) "no breakdown beside a single answer"

        testCase "the disabled emitter is a no-op and never throws" <| fun () ->
            let turnId = AgentTurnId.create "turn-2" |> expect
            Telemetry.disabled.Emit turnId
                { InputTokens = 1; OutputTokens = 1; CacheReadTokens = 0; CacheCreationTokens = 0; Models = [] }
            Telemetry.disabled.Log "manager started" [ "k", AttributeValue.String "v" ]

        testCaseAsync "OTEL_LOGS_EXPORTER=none (or OTEL_SDK_DISABLED) yields a disabled emitter" <|
            async {
                let sessionId = SessionId.create "sess-none" |> expect
                do! Support.withEnv [ "OTEL_LOGS_EXPORTER", Some "none" ] (fun () -> async {
                    let off = Telemetry.fromEnv sessionId
                    off.Emit (AgentTurnId.create "t" |> expect)
                        { InputTokens = 9; OutputTokens = 9; CacheReadTokens = 0; CacheCreationTokens = 0; Models = [] }
                    do! off.Shutdown () |> Interop.awaitPromise
                })
            }

        testCaseAsync "a dead OTLP endpoint never throws on Emit; Shutdown flushes cleanly" <|
            async {
                let sessionId = SessionId.create "sess-z" |> expect
                // A deadline shorter than the SDK's first backoff, so the refused connect is
                // given up on rather than retried for seven seconds: what is under test is that
                // the failure stays inside the emitter, not how long the SDK keeps trying.
                let dead = Telemetry.createOtlp sessionId "http://127.0.0.1:1/v1/logs" (System.TimeSpan.FromMilliseconds 100.0)
                dead.Emit (AgentTurnId.create "t2" |> expect)
                    { InputTokens = 2; OutputTokens = 2; CacheReadTokens = 0; CacheCreationTokens = 0; Models = [] }
                do! dead.Shutdown () |> Interop.awaitPromise
            }
    ]

let private forwardingTests =
    testList "forwarding to a collector (stub stands in for a real OTel Collector)" [
        // The resource block is optional in OTLP, and the decoder must not assume it — a payload
        // without one is a decode with no resource attributes, never a throw.
        testCase "a payload with no resource block still decodes" <| fun () ->
            let json = """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"x"},"attributes":[]}]}]}]}"""
            match OtlpStub.decode json with
            | [ record ] ->
                Expect.isTrue (Map.isEmpty record.Resource) "no resource block means no resource attributes"
                Expect.equal (OtlpStub.resourceAttr "service.version" record) None "and nothing to read off it"
            | other -> failwithf "expected one record, got %d" (List.length other)

        testCaseAsync "round-trip: the emitter's real OTLP payload reaches the collector with counts + ids, no content" <|
            async {
                let! stub = OtlpStub.start ()
                let sessionId = SessionId.create "rt-sess" |> expect
                let emitter = Telemetry.createOtlp sessionId stub.Url (System.TimeSpan.FromSeconds 10.0)
                emitter.Emit (AgentTurnId.create "rt-turn" |> expect)
                    { InputTokens = 42; OutputTokens = 9; CacheReadTokens = 4; CacheCreationTokens = 6
                      Models = [ ranAll "claude-opus-4-8" 42 9 4 6 ] }
                do! emitter.Shutdown () |> Interop.awaitPromise

                let received = stub.Received ()
                Expect.equal received.Length 1 "the collector received exactly one record"
                match OtlpStub.turnUsage received.[0] with
                | Some u ->
                    Expect.equal u.SessionId "rt-sess" "session id survives the wire"
                    Expect.equal u.TurnId "rt-turn" "turn id survives the wire"
                    Expect.equal (u.InputTokens, u.OutputTokens, u.CacheReadTokens, u.CacheCreationTokens) (42, 9, 4, 6) "all four counts survive"
                    Expect.equal u.Model (Some "claude-opus-4-8") "model survives"
                    Expect.equal received.[0].Body "agent turn usage" "the body names the signal — never message content"
                | None -> failwith "the received record was not recognised as agent-turn usage"
                // The emitting BUILD, off the resource — this is the whole path: code default ->
                // OTel resource -> OTLP payload -> decode. Without it a collector cannot tell two
                // releases' counts apart.
                Expect.equal
                    (OtlpStub.resourceAttr "service.version" received.[0])
                    (Some Version.current)
                    "the record names the build that emitted it"
                Expect.equal
                    (OtlpStub.resourceAttr "service.name" received.[0])
                    (Some "yession-session")
                    "alongside the identity it already carried"
                stub.Close ()
            }

        testCaseAsync "OTEL_LOGS_EXPORTER=otlp + OTEL_EXPORTER_OTLP_ENDPOINT routes fromEnv to the collector" <|
            async {
                let! stub = OtlpStub.start ()
                let sessionId = SessionId.create "env-sess" |> expect
                do! Support.withEnv
                        [ "OTEL_LOGS_EXPORTER", Some "otlp"
                          "OTEL_EXPORTER_OTLP_ENDPOINT", Some stub.Url ]
                        (fun () -> async {
                            let emitter = Telemetry.fromEnv sessionId
                            emitter.Emit (AgentTurnId.create "env-turn" |> expect)
                                { InputTokens = 5; OutputTokens = 6; CacheReadTokens = 0; CacheCreationTokens = 0; Models = [] }
                            do! emitter.Shutdown () |> Interop.awaitPromise
                        })

                match stub.Received () |> List.choose OtlpStub.turnUsage with
                | [ u ] ->
                    Expect.equal u.SessionId "env-sess" "the env-configured emitter reached the collector"
                    Expect.equal (u.InputTokens, u.OutputTokens) (5, 6) "counts intact"
                | other -> failwithf "expected one record via the env-configured exporter, got %d" (List.length other)
                stub.Close ()
            }

        // Env beats the code default, per the standard OTel precedence `resourceOf` implements.
        // This is precisely why `service.version` must NOT go into the OTEL_RESOURCE_ATTRIBUTES
        // the Manager injects into a child: doing so would override the child's own build with
        // the Manager's, and a version skew would become invisible instead of obvious.
        testCaseAsync "OTEL_RESOURCE_ATTRIBUTES overrides the built-in service.version" <|
            async {
                let! stub = OtlpStub.start ()
                let sessionId = SessionId.create "ovr-sess" |> expect
                do! Support.withEnv
                        [ "OTEL_LOGS_EXPORTER", Some "otlp"
                          "OTEL_EXPORTER_OTLP_ENDPOINT", Some stub.Url
                          "OTEL_RESOURCE_ATTRIBUTES", Some "service.version=set-by-operator" ]
                        (fun () -> async {
                            let emitter = Telemetry.fromEnv sessionId
                            emitter.Emit (AgentTurnId.create "ovr-turn" |> expect)
                                { InputTokens = 1; OutputTokens = 1; CacheReadTokens = 0; CacheCreationTokens = 0; Models = [] }
                            do! emitter.Shutdown () |> Interop.awaitPromise
                        })

                match stub.Received () with
                | r :: _ ->
                    Expect.equal
                        (OtlpStub.resourceAttr "service.version" r)
                        (Some "set-by-operator")
                        "an operator-set resource attribute wins over the code default"
                | [] -> failwith "no record reached the collector"
                stub.Close ()
            }
    ]

// --- Manager audit records (Plan 06 telemetry) -------------------------------------------

let private auditTests =
    let sessionId = SessionId.create "audit-sess" |> expect
    let name = SecretName.create "deploy-token" |> expect
    let id : SecretId = { Scope = SessionScope sessionId; Name = name }
    let record : RecordId =
        { RecordId.Owner = UserOwner (UserId.create "alice" |> expect)
          RecordId.Name = RecordName.create "repo-trust/v1/github/42" |> expect }
    let stringAttr key (r: SecretStore.Audit.Record) =
        match Map.tryFind key r.Attributes with
        | Some (SecretStore.Audit.StringValue s) -> Some s
        | _ -> None
    testList "audit (Manager in-process records)" [
        testCase "every constructor carries event.name, service.name, and its severity" <| fun () ->
            let alice = UserId.create "alice" |> expect
            let cases =
                [ SecretStore.Audit.secretSet sessionId id true, "yession.secret.set", 9
                  SecretStore.Audit.secretSet sessionId id false, "yession.secret.set", 13
                  SecretStore.Audit.secretDelete sessionId id true, "yession.secret.delete", 9
                  SecretStore.Audit.secretList sessionId (SessionScope sessionId) 2, "yession.secret.list", 9
                  SecretStore.Audit.authzDeny sessionId (SecretAccess (SetSecret, SecretResource id)) "why", "yession.authz.deny", 13
                  SecretStore.Audit.inject sessionId name "session", "yession.secret.inject", 9
                  SecretStore.Audit.injectMiss sessionId name "none left", "yession.secret.inject", 13
                  SecretStore.Audit.storeOpen "durable" "in-memory" true 0 0, "yession.secrets.store_open", 9
                  SecretStore.Audit.recordWrite sessionId record "written", "yession.record.write", 9
                  SecretStore.Audit.recordWrite sessionId record "failed", "yession.record.write", 13
                  SecretStore.Audit.recordsRefused "a newer build wrote it", "yession.secrets.records_refused", 17
                  // The two ways to an in-memory store part company on SEVERITY: the
                  // operator's own choice is information, a host that could not offer a
                  // credential manager is a warning.
                  SecretStore.Audit.storeEphemeral true, "yession.secrets.store_open", 9
                  SecretStore.Audit.storeEphemeral false, "yession.secrets.store_open", 13
                  SecretStore.Audit.storeInaccessible "/tmp/x", "yession.secrets.store_open", 13
                  SecretStore.Audit.storeOpenFailed "corrupt" "detail", "yession.secrets.store_open_failed", 17
                  SecretStore.Audit.bindingRecorded sessionId alice, "yession.auth.binding_recorded", 9
                  SecretStore.Audit.bindingRevoked sessionId, "yession.auth.binding_revoked", 9
                  SecretStore.Audit.controlUnauthorized "/control/secrets/set", "yession.control.unauthorized", 13 ]
            for r, expectedName, severity in cases do
                Expect.equal (stringAttr "event.name" r) (Some expectedName) "event.name"
                Expect.equal (stringAttr "service.name" r) (Some "yession-manager") "service.name"
                Expect.equal r.Severity severity (sprintf "severity of %s" expectedName)

        testCase "the deny record keeps the old printfn's full sentence and attributes" <| fun () ->
            let r = SecretStore.Audit.authzDeny sessionId (SecretAccess (SetSecret, SecretResource id)) "not the owning session"
            Expect.equal r.Body "secrets: DENY SetSecret for session audit-sess: not the owning session" "printfn parity"
            Expect.equal (stringAttr "yession.authz.action" r) (Some "SetSecret") "action attr"
            Expect.equal (stringAttr "yession.secret.name" r) (Some "deploy-token") "resource name attr"
            Expect.equal (stringAttr "yession.secret.scope" r) (Some "session") "scope attr"

        // The only two rendered-string pins — everything else asserts attributes.
        testCase "format renders one deterministic INFO line" <| fun () ->
            let line = SecretStore.Audit.format (SecretStore.Audit.inject sessionId name "session")
            Expect.equal
                line
                "audit INFO yession.secret.inject yession.inject.source=session yession.secret.name=deploy-token yession.session.id=audit-sess :: secret injected into environment"
                "stable field order (Map is key-sorted)"
        testCase "format renders one deterministic WARN line" <| fun () ->
            let line = SecretStore.Audit.format (SecretStore.Audit.controlUnauthorized "/control/start")
            Expect.equal
                line
                "audit WARN yession.control.unauthorized yession.http.path=/control/start :: invalid control secret"
                "stable WARN rendering"
    ]

/// What a test reads off a finished span: its name, its parent's name, and whether it failed.
let private shapeOf (spans: ReadableSpan array) : (string * string option * bool) list =
    let nameOf (id: string) =
        spans |> Array.tryFind (fun s -> (s.spanContext ()).spanId = id) |> Option.map (fun s -> s.name)
    spans
    |> Array.map (fun s ->
        s.name, (s.parentSpanContext |> Option.bind (fun c -> nameOf c.spanId)), s.status.code = spanStatusError)
    |> List.ofArray

let private spanTests =
    testList "spans (app/Telemetry.fs)" [
        testCaseAsync "a span started inside another's work is its child, across awaits" <|
            async {
                let exporter = inMemorySpanExporter ()
                let tracer = Telemetry.tracerTo exporter
                // Each await crosses a turn of the event loop, which is what "across awaits"
                // means: a span that only survived a synchronous continuation would pass
                // without them.
                let! answer =
                    Telemetry.span tracer "outer" [] (async {
                        do! Support.nextTurn ()
                        let! inner =
                            Telemetry.span tracer "inner" [] (async {
                                do! Support.nextTurn ()
                                return 41 })
                        return inner + 1 })
                Expect.equal answer 42 "the work's answer comes through unchanged"
                Expect.equal
                    (shapeOf (exporter.getFinishedSpans ()))
                    [ "inner", Some "outer", false; "outer", None, false ]
                    "the inner span hangs off the outer one"
            }

        // The page sends how long ago each moment was, and no clock: the session places the
        // navigation at the report's arrival less its age.
        testCase "a page's opening is one trace: the whole, and under it each stretch between two moments" <| fun () ->
            let exporter = inMemorySpanExporter ()
            let received = System.DateTimeOffset.FromUnixTimeMilliseconds 1_800_000_010_000L
            Telemetry.recordOpening
                { Telemetry.disabled with Tracer = Telemetry.tracerTo exporter }
                received
                { Marks = [ Yession.App.OpenMark.Shown, 4000.0; Yession.App.OpenMark.Booted, 1000.0 ]; SentAt = 10_000.0 }
            let spans = exporter.getFinishedSpans ()
            let seconds (time: float array) = time.[0] - 1_800_000_000.0 + time.[1] / 1e9
            let nameOf (id: string) =
                spans |> Array.tryFind (fun s -> (s.spanContext ()).spanId = id) |> Option.map (fun s -> s.name)
            Expect.equal
                [ for span in spans ->
                    span.name,
                    (span.parentSpanContext |> Option.bind (fun parent -> nameOf parent.spanId)),
                    seconds span.startTime,
                    seconds span.endTime ]
                [ "booted", Some "yession.client.open", 0.0, 1.0
                  "shown", Some "yession.client.open", 1.0, 4.0
                  "yession.client.open", None, 0.0, 4.0 ]
                "from the navigation, ten seconds before the report arrived"

        testCaseAsync "an Error outcome marks its span failed, and the answer is untouched" <|
            async {
                let exporter = inMemorySpanExporter ()
                let tracer = Telemetry.tracerTo exporter
                let! answer = Telemetry.spanResult tracer "clone" [] (async { return Error "not found" })
                Expect.equal answer (Error "not found" : Result<unit, string>) "the failure is still the caller's to read"
                let span = (exporter.getFinishedSpans ()).[0]
                Expect.equal span.status.code spanStatusError "the span says it failed"
                Expect.equal span.status.message (Some "not found") "and why"
            }

        testCaseAsync "a throw marks its span failed and still propagates" <|
            async {
                let exporter = inMemorySpanExporter ()
                let tracer = Telemetry.tracerTo exporter
                let! caught =
                    Telemetry.span tracer "boom" [] (async { return failwith "kaboom" })
                    |> Async.Catch
                match caught with
                | Choice1Of2 () -> failwith "the throw was swallowed"
                | Choice2Of2 e -> Expect.stringContains e.Message "kaboom" "the caller sees the throw"
                Expect.equal (shapeOf (exporter.getFinishedSpans ())) [ "boom", None, true ] "and the span ended, failed"
            }

        // `spanWith` starts the work as a promise, and then awaits the promise. Fable's
        // trampoline moves a workflow to a timer after 2000 steps. When it moved the
        // workflow between the start and the await, work that threw at once had a
        // rejection with no handler for one turn, and Node ends a process for that. Where
        // the trampoline is depends on how many steps ran before, so this case runs the
        // span after each number of steps in one full cycle.
        testCaseAsync "a throw has a handler at each step where the trampoline can move the workflow" <|
            async {
                let unhandledSoFar, stopWatching = Support.watchUnhandledRejections ()
                let tracer = Telemetry.tracerTo (inMemorySpanExporter ())
                let rec steps (count: int) : Async<unit> = async { if count > 0 then return! steps (count - 1) }
                let swallowed = ResizeArray<int> ()
                for before in 0 .. 2100 do
                    // Started on its own, so its trampoline counts from zero.
                    let! caught =
                        async {
                            do! steps before
                            return! Telemetry.span tracer "boom" [] (async { return failwith "kaboom" }) |> Async.Catch
                        }
                        |> Async.StartAsPromise
                        |> Interop.awaitPromise
                    match caught with
                    | Choice1Of2 () -> swallowed.Add before
                    | Choice2Of2 _ -> ()
                do! Support.nextTurn ()
                let unhandled = unhandledSoFar ()
                stopWatching ()
                Expect.equal (List.ofSeq swallowed) [] "the caller sees each throw"
                Expect.equal unhandled 0 "and Node reports no rejection as unhandled, which would end the process"
            }

        testCaseAsync "with the tracer off the work runs as written" <|
            async {
                let! answer = Telemetry.span Telemetry.Tracer.Off "nothing" [] (async { return "same" })
                Expect.equal answer "same" "no span, same answer"
            }

        testCaseAsync "OTEL_TRACES_EXPORTER unset leaves tracing off" <|
            async {
                do! Support.withEnv [ "OTEL_TRACES_EXPORTER", None ] (fun () -> async {
                    let emitter = Telemetry.fromEnv (SessionId.create "sess-no-traces" |> expect)
                    Expect.equal emitter.Tracer Telemetry.Tracer.Off "a span listing is opt-in"
                    do! emitter.Shutdown () |> Interop.awaitPromise
                })
            }
    ]

/// What a test reads off one exported histogram: its name, its unit, and for each attribute
/// set the count and the sum recorded under it.
let private histogramsOf (exports: ResourceMetrics array) : (string * string * (string * int * float) list) list =
    [ for export in exports do
        for scope in export.scopeMetrics do
            for metric in scope.metrics ->
                metric.descriptor.name,
                metric.descriptor.unit,
                [ for point in metric.dataPoints ->
                    Attributes.toJson point.attributes, point.value.count, defaultArg point.value.sum 0.0 ] ]

let private slotTests =
    testList "metric slots (app/Telemetry.fs)" [
        testCase "the first session takes slot 0" <| fun () ->
            Expect.equal (Telemetry.MetricSlot.lowestFree Set.empty) 0 "nobody holds one"

        testCase "a slot a session gave up is the next one taken" <| fun () ->
            Expect.equal (Telemetry.MetricSlot.lowestFree (Set.ofList [ 0; 2; 3 ])) 1 "the lowest nobody holds"

        testCase "with every slot below it held, the next is one more" <| fun () ->
            Expect.equal (Telemetry.MetricSlot.lowestFree (Set.ofList [ 0; 1; 2 ])) 3 "as many slots as sessions alive at once"

        testCase "a session given a slot records its metrics as that slot, and names no session" <| fun () ->
            Expect.equal
                (Telemetry.MetricSlot.identity (
                    Map.ofList
                        [ "service.name", "yession-session"
                          "service.instance.id", "swift-heron-41"
                          "yession.session.id", "swift-heron-41"
                          "yession.session.slot", "2" ]))
                (Map.ofList [ "service.name", "yession-session"; "service.instance.id", "slot-2" ])
                "the id is in neither attribute that carried it"

        testCase "a session given no slot records its metrics as itself" <| fun () ->
            let own = Map.ofList [ "service.name", "yession-session"; "service.instance.id", "swift-heron-41" ]
            Expect.equal (Telemetry.MetricSlot.identity own) own "one process with no Manager is one set of series"
    ]

let private timingTests =
    testList "timings (app/Telemetry.fs)" [
        testCaseAsync "launches are one histogram in seconds, a series for each outcome" <|
            async {
                let exporter = inMemoryMetricExporter ()
                let time, flush = Telemetry.timerTo exporter
                time (Telemetry.Timing.SessionLaunch true) (System.TimeSpan.FromMilliseconds 700.0)
                time (Telemetry.Timing.SessionLaunch true) (System.TimeSpan.FromMilliseconds 300.0)
                time (Telemetry.Timing.SessionLaunch false) (System.TimeSpan.FromSeconds 15.0)
                do! flush () |> Interop.awaitPromise
                Expect.equal
                    (histogramsOf (exporter.getMetrics ()))
                    [ "yession.session.launch.duration",
                      "s",
                      [ """{"yession.session.launch.outcome":"ready"}""", 2, 1.0
                        """{"yession.session.launch.outcome":"failed"}""", 1, 15.0 ] ]
                    "two launches that came up and one that did not, in seconds"
            }

        // The two parts are one metric so that a backend adds them up to a boot, and two
        // series so that it can tell which part moved.
        testCaseAsync "a boot is one histogram, a series for each of its two parts" <|
            async {
                let exporter = inMemoryMetricExporter ()
                let time, flush = Telemetry.timerTo exporter
                time (Telemetry.Timing.SessionBoot Telemetry.BootPhase.Load) (System.TimeSpan.FromMilliseconds 500.0)
                time (Telemetry.Timing.SessionBoot Telemetry.BootPhase.Start) (System.TimeSpan.FromMilliseconds 250.0)
                do! flush () |> Interop.awaitPromise
                Expect.equal
                    (histogramsOf (exporter.getMetrics ()))
                    [ "yession.session.boot.duration",
                      "s",
                      [ """{"yession.session.boot.phase":"load"}""", 1, 0.5
                        """{"yession.session.boot.phase":"start"}""", 1, 0.25 ] ]
                    "the load and the start, in seconds"
            }

        testCaseAsync "a page's opening is one histogram, a series for each moment" <|
            async {
                let exporter = inMemoryMetricExporter ()
                let time, flush = Telemetry.timerTo exporter
                Telemetry.recordOpening
                    { Telemetry.disabled with Time = time }
                    (System.DateTimeOffset.FromUnixTimeMilliseconds 0L)
                    { Marks = [ Yession.App.OpenMark.Booted, 250.0; Yession.App.OpenMark.Shown, 1500.0 ]; SentAt = 1600.0 }
                do! flush () |> Interop.awaitPromise
                Expect.equal
                    (histogramsOf (exporter.getMetrics ()))
                    [ "yession.client.open.duration",
                      "s",
                      [ """{"yession.client.open.mark":"booted"}""", 1, 0.25
                        """{"yession.client.open.mark":"shown"}""", 1, 1.5 ] ]
                    "each moment's time from the navigation, in seconds"
            }

        // A turn's two durations are two metrics, not one with a label: a first output and
        // a whole turn are different quantities, and a sum across them means nothing.
        testCaseAsync "a turn's first output and its length are two histograms, the length by how it ended" <|
            async {
                let exporter = inMemoryMetricExporter ()
                let time, flush = Telemetry.timerTo exporter
                for timing in
                    [ TurnTiming.FirstOutput (System.TimeSpan.FromSeconds 2.0)
                      TurnTiming.Ended (TurnEnding.Completed, System.TimeSpan.FromSeconds 90.0)
                      TurnTiming.Ended (TurnEnding.Interrupted, System.TimeSpan.FromSeconds 5.0) ] do
                    let metric, took = Telemetry.Timing.ofTurn timing
                    time metric took
                do! flush () |> Interop.awaitPromise
                Expect.equal
                    (histogramsOf (exporter.getMetrics ()) |> List.sortBy (fun (name, _, _) -> name))
                    [ "yession.agent.turn.duration",
                      "s",
                      [ """{"yession.agent.turn.outcome":"completed"}""", 1, 90.0
                        """{"yession.agent.turn.outcome":"interrupted"}""", 1, 5.0 ]
                      "yession.agent.turn.first_output.duration", "s", [ "{}", 1, 2.0 ] ]
                    "the first output alone, and each ending as its own series"
            }

        // The one fold a session puts on its log (`SessionTimings`): what it hands back is
        // already the metric and the duration, so this is the whole path from an appended
        // event to a recorded point, short of the listener's one line.
        testCaseAsync "a sandbox start read off the log is recorded by its backend and how it ended" <|
            async {
                let exporter = inMemoryMetricExporter ()
                let time, flush = Telemetry.timerTo exporter
                let at (seconds: float) = System.DateTimeOffset (2026, 11, 15, 9, 0, 0, System.TimeSpan.Zero) + System.TimeSpan.FromSeconds seconds
                let beginning : SessionEvent =
                    WorkSandboxStarting
                        { MessageId = MessageId.create "start-1" |> expect
                          Sandbox = SandboxRef.defaultRef
                          Backend = "docker"
                          Description = None
                          Commit = None
                          Actor = ActorRef.System
                          OnBehalfOf = None
                          CausedBy = None }
                let failure : SessionEvent =
                    WorkSandboxStartFailed
                        { MessageId = MessageId.create "start-1" |> expect
                          Sandbox = SandboxRef.defaultRef
                          Reason = "the image could not be pulled"
                          Actor = ActorRef.System
                          OnBehalfOf = None
                          CausedBy = None }
                let state, none = Telemetry.SessionTimings.step Telemetry.SessionTimings.empty (at 0.0) beginning
                let _, timed = Telemetry.SessionTimings.step state (at 30.0) failure
                Expect.isEmpty none "a beginning times nothing yet"
                for metric, took in timed do
                    time metric took
                do! flush () |> Interop.awaitPromise
                Expect.equal
                    (histogramsOf (exporter.getMetrics ()))
                    [ "yession.sandbox.start.duration",
                      "s",
                      [ """{"yession.sandbox.backend":"docker","yession.sandbox.start.outcome":"failed"}""", 1, 30.0 ] ]
                    "thirty seconds to a failure, on docker"
            }

        testCase "the disabled emitter records no timing and never throws" <| fun () ->
            Telemetry.disabled.Time (Telemetry.Timing.SessionLaunch true) (System.TimeSpan.FromSeconds 1.0)

        // A dead endpoint is the ordinary state of a machine with no collector. The record
        // must cost the launch nothing, and the shutdown must end.
        testCaseAsync "OTEL_METRICS_EXPORTER=otlp with nothing listening never throws; Shutdown ends" <|
            async {
                do! Support.withEnv
                        [ "OTEL_METRICS_EXPORTER", Some "otlp"
                          "OTEL_LOGS_EXPORTER", Some "none"
                          "OTEL_EXPORTER_OTLP_ENDPOINT", Some "http://127.0.0.1:1"
                          // The exporter's own deadline for one export, retries included.
                          "OTEL_EXPORTER_OTLP_TIMEOUT", Some "500" ]
                        (fun () -> async {
                            let emitter = Telemetry.managerFromEnv ()
                            emitter.Time (Telemetry.Timing.SessionLaunch true) (System.TimeSpan.FromSeconds 1.0)
                            do! emitter.Shutdown () |> Interop.awaitPromise
                        })
            }
    ]

let private shutdownTests =
    let start = System.DateTimeOffset (2026, 1, 1, 0, 0, 0, System.TimeSpan.Zero)
    let deadline = System.TimeSpan.FromSeconds 5.0
    let shuttingDownAs (shutdown: unit -> Fable.Core.JS.Promise<unit>) : Telemetry.Emitter =
        { Telemetry.disabled with Shutdown = shutdown }
    testList "shutdown before a process ends (app/Telemetry.fs)" [
        testCaseAsync "a shutdown that answers is over without the deadline" <|
            async {
                let clock = Support.virtualClock start
                do! Telemetry.shutdownWithin clock.Clock deadline Telemetry.disabled
            }

        testCaseAsync "a shutdown that fails is over at once, and the failure stays here" <|
            async {
                let clock = Support.virtualClock start
                let failing = shuttingDownAs (fun () -> Fable.Core.JS.Constructors.Promise.reject (exn "collector gone"))
                do! Telemetry.shutdownWithin clock.Clock deadline failing
            }

        // The collector that accepts a connection and never answers: the process must still
        // end, and no sooner than it said it would wait.
        testCaseAsync "a shutdown that never answers is over at the deadline, not before" <|
            async {
                let clock = Support.virtualClock start
                let never = shuttingDownAs (fun () -> Fable.Core.JS.Constructors.Promise.Create (fun _ _ -> ()))
                let mutable over = false
                Async.StartImmediate (
                    async {
                        do! Telemetry.shutdownWithin clock.Clock deadline never
                        over <- true
                    })
                do! clock.Armed ()
                clock.Advance (deadline - System.TimeSpan.FromMilliseconds 1.0)
                Expect.isFalse over "still waiting a moment before the deadline"
                clock.Advance (System.TimeSpan.FromMilliseconds 1.0)
                Expect.isTrue over "and over at it"
            }
    ]

let tests =
    testList "Telemetry" [ bindingTests; emitterTests; forwardingTests; auditTests; spanTests; slotTests; timingTests; shutdownTests ]
