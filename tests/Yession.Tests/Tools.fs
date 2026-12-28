module Yession.Tests.Tools

// The tool registry (Plan 16, part A). What is worth pinning is not "a list holds
// descriptors" — it is the four properties everything downstream leans on:
//
//   * the auto-approve list is COMPUTED from the descriptors, so the model's tool list and
//     what runs without a permission round-trip cannot drift apart;
//   * a namespace is what lets two providers both offer `list`, and the call still reaches
//     the right one;
//   * a genuine collision is REFUSED rather than resolved, because silently shadowing one
//     tool with another shows up only as the wrong thing happening;
//   * a tool that ran and failed is not the same as a call that never happened — the model
//     must be able to read the first and act on it.
//
// And one property that is about the NEXT part rather than this one: `set_secret`'s value
// declares its own secrecy, in the schema, where the redactor will look for it.

open Fable.Pyxpecto
open Yession.Domain
open Yession.Domain.Agent
open Yession.Domain.Content
open Yession.Domain.Files
open Yession.Domain.Prs
open Yession.Domain.Terminals
open Yession.Domain.Tools
open Yession.Session

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

let private expect result =
    match result with
    | Ok v -> v
    | Error e -> failwithf "invariant: %A" e

let private call ns name args : ToolCall = { Namespace = ns; Name = name; Arguments = args; ToolUseId = None }

/// A registry of one tool that answers with its own namespace, so a dispatch test can see
/// WHERE a call landed rather than merely that it landed.
let private echo (ns: string) (name: string) : ToolRegistry =
    ToolRegistry.ofNamespace
        ns
        [ ToolDescriptor.create ns name (sprintf "the %s tool of %s" name ns) ToolSchema.none ]
        (fun c -> async { return Ok (ToolAnswer.text (sprintf "%s/%s" c.Namespace c.Name)) })

let private registryTests =
    testList "the registry" [

        test "the auto-approve list is computed from the descriptors, not kept beside them" {
            let registry = echo "serial" "list_devices"
            Expect.equal
                (ToolRegistry.allowedTools registry)
                [ "mcp__serial__list_devices" ]
                "the wire name is mcp__<namespace>__<tool>"
        }

        // The model calls a tool by its wire name only. A run that read a bare name in the
        // prompt called it, and the CLI refused it before yession heard of it.
        test "text for the model names a tool as the model calls it" {
            let names = ToolRegistry.wireNames (echo "yession" "execute_command")
            Expect.equal
                (ToolRegistry.spoken names "Use execute_command for a build.")
                "Use mcp__yession__execute_command for a build."
                "the wire name"
        }

        test "a name already written as the model calls it is not written again" {
            let names = ToolRegistry.wireNames (echo "yession" "execute_command")
            Expect.equal
                (ToolRegistry.spoken names "Use mcp__yession__execute_command.")
                "Use mcp__yession__execute_command."
                "one prefix"
        }

        test "a word that only contains a tool's name is not a mention of the tool" {
            let names = ToolRegistry.wireNames (echo "yession" "execute_command")
            Expect.equal (ToolRegistry.spoken names "execute_commands") "execute_commands" "a different word"
        }

        test "a tool's name with no underscore is not rewritten, because it can be a word" {
            let names = ToolRegistry.wireNames (echo "serial" "list")
            Expect.equal (ToolRegistry.spoken names "list the files") "list the files" "the English word"
        }

        test "a name that two namespaces share is not rewritten, because it names neither" {
            let registry = ToolRegistry.merge (echo "yession" "list_devices") (echo "serial" "list_devices") |> expect
            Expect.equal (ToolRegistry.spoken (ToolRegistry.wireNames registry) "list_devices") "list_devices" "ambiguous"
        }

        // The namespace is not decoration: it is the whole reason a session can be handed a
        // provider that happens to have chosen a name we already use.
        test "two namespaces may offer the same tool name, and a call reaches its own" {
            let registry = ToolRegistry.merge (echo "yession" "list") (echo "serial" "list") |> expect
            Expect.equal
                (ToolRegistry.allowedTools registry)
                [ "mcp__yession__list"; "mcp__serial__list" ]
                "both survive the merge, under distinct wire names"
            Expect.equal (ToolRegistry.namespaces registry) [ "yession"; "serial" ] "one server each"
        }

        testCaseAsync "…and the call is dispatched to the namespace it named" <|
            async {
                let registry = ToolRegistry.merge (echo "yession" "list") (echo "serial" "list") |> expect
                let! first = registry.Invoke (call "yession" "list" "{}")
                let! second = registry.Invoke (call "serial" "list" "{}")
                Expect.equal first (Ok (ToolAnswer.text "yession/list")) "the first registry answered its own"
                Expect.equal second (Ok (ToolAnswer.text "serial/list")) "and the second answered its own"
            }

        // Resolving a collision by letting one win would make the declared list and the
        // callable set differ, and the difference is invisible until the wrong tool runs.
        test "a genuine collision is refused, and the refusal names the doubled tool" {
            match ToolRegistry.merge (echo "serial" "list") (echo "serial" "list") with
            | Ok _ -> failwith "expected the merge to be refused"
            | Error reason ->
                Expect.stringContains reason "mcp__serial__list" "the refusal says which name is doubled"
        }

        testCaseAsync "a call to a tool nobody declared is an error, not a silent nothing" <|
            async {
                let! answer = (echo "serial" "list").Invoke (call "serial" "acquire" "{}")
                match answer with
                | Ok answer -> failwithf "expected a refusal, got %s" answer.Text
                | Error reason -> Expect.stringContains reason "serial/acquire" "it names what was asked for"
            }

        testCaseAsync "a registry does not answer for a namespace it does not own" <|
            async {
                let! answer = (echo "serial" "list").Invoke (call "yession" "list" "{}")
                Expect.isError answer "a namespace it never declared is not its call to take"
            }
    ]

// --- the yession namespace ------------------------------------------------------------

let private capabilities (execute: ExecuteCommand) : AgentCapabilities =
    { AgentCapabilities.none with Terminals = { AgentCapabilities.none.Terminals with Execute = execute } }

let private ran (command: string) : TerminalCommandOutcome =
    { Terminal = TerminalId.create "t1" |> expect
      Handle = QueueId.create "q1" |> expect
      Block = None
      Status = TerminalCommandRan (CommandSucceeded 0)
      Output = command
      Kept = OutputEnd.Whole
      Elided = 0
      From = None
      Activity = None }

/// An outcome that ran long enough to be cut, keeping `kept`, from a block starting at `from`.
let private elidedAs (kept: OutputEnd) (from: int option) : TerminalCommandOutcome =
    { Terminal = TerminalId.create "t1" |> expect
      Handle = QueueId.create "q1" |> expect
      Block = None
      Status = TerminalCommandRan (CommandSucceeded 0)
      Output = "the middle is gone"
      Kept = kept
      Elided = 48707
      From = from
      Activity = None }

let private elided (from: int option) : TerminalCommandOutcome = elidedAs OutputEnd.Head from

let private queryDef (raw: string) : QueryDef =
    { Name = QueryName.create raw |> expect
      Title = raw
      Description = sprintf "the %s of this session" raw
      Shape = Value
      Legend = [] }

/// Every property of a tool's schema, paired with whether it declares itself write-only.
let private writeOnly (schema: string) : (string * bool) list =
    let property =
        Decode.object (fun get -> get.Optional.Field "writeOnly" Decode.bool |> Option.defaultValue false)
    Decode.fromString (Decode.field "properties" (Decode.keyValuePairs property)) schema |> expect

/// `read_terminal` against a capability that answers with exactly this tail.
let private readingTerminal (tail: TerminalTail) =
    let registry =
        AgentTools.registry { AgentCapabilities.none with Terminals = { AgentCapabilities.none.Terminals with Read = fun _ _ _ -> async { return Ok tail } } }
    registry.Invoke (call "yession" "read_terminal" """{"terminal":"t1"}""")

let private sessionTests =
    testList "the yession namespace" [

        // The bug the whole cut exists to avoid, and the one assertion that goes red if the
        // answer's budget is ever re-merged with the digest's: a string sized between the two
        // survives one path whole and not the other.
        test "output the per-turn digest would cut arrives whole in a command's own answer" {
            let long = String.replicate (Digest.tailCap + 1) "x"
            let kept, whichEnd, elided = TerminalCommandOutcome.cut (TerminalCommandRan (CommandSucceeded 0)) long
            Expect.equal elided 0 "a command's answer is not bounded by the digest's number"
            Expect.equal whichEnd OutputEnd.Whole "so nothing was cut"
            Expect.equal kept.Length long.Length "and it arrives whole"
        }

        // Which end, and why it is the question rather than the size. Measured on one file:
        // through a tail-only cut, a question answered near the top cost five to nine calls
        // and several sessions never arrived; one answered in the last 1,200 characters cost
        // two. The bound was the same in both.
        test "a command that succeeded is previewed from the front" {
            let long = String.replicate (TerminalCommandOutcome.answerCap + 500) "x" + "LAST"
            let kept, whichEnd, _ = TerminalCommandOutcome.cut (TerminalCommandRan (CommandSucceeded 0)) long
            Expect.equal whichEnd OutputEnd.Head "content is read from the front"
            Expect.isFalse (kept.EndsWith "LAST") "so the end is what went, not the beginning"
        }

        test "a command that failed keeps both ends, because a diagnosis needs cause and verdict" {
            let long = "FIRST" + String.replicate (TerminalCommandOutcome.answerCap + 500) "x" + "LAST"
            let kept, whichEnd, elided = TerminalCommandOutcome.cut (TerminalCommandRan (CommandFailed 1)) long
            match whichEnd with
            | OutputEnd.BothEnds _ -> ()
            | other -> failwithf "a failure is read for a diagnosis, got %A" other
            Expect.isTrue (kept.StartsWith "FIRST") "the cause is at the start"
            Expect.isTrue (kept.EndsWith "LAST") "the verdict is at the end"
            Expect.equal elided (long.Length - kept.Length) "and what went is what is missing"
        }

        test "a middle elision is said in the gap, not after the answer" {
            // Anchored on POSITION, and on the count rather than the wording of the note: what
            // has to hold is that a reader meets the warning before the second half, however
            // the sentence is later phrased.
            let said =
                AgentTools.renderOutcome
                    { elidedAs (OutputEnd.BothEnds 8) (Some 41) with Output = "HEADPARTTAILPART" }
            let head, note, tail = said.IndexOf "HEADPART", said.IndexOf "48707", said.IndexOf "TAILPART"
            Expect.isTrue (head < note) "the note follows the head"
            Expect.isTrue (note < tail) "and precedes the tail, rather than trailing the whole answer"
        }

        // A wait names its way out. Asserted on the VERB each answer points at rather than its
        // sentence, because the verb is the mechanism: a model told only that a terminal is
        // busy tries the same terminal again — four times, two minutes each, in one session —
        // and never reaches a verb it was not pointed at.
        test "a wait behind a running command names both ways past it" {
            let said = AgentTools.renderOutcome { elided None with Status = TerminalCommandAwaitingTerminal BehindBlock; Output = "" }
            Expect.stringContains said "open_terminal" "run beside it"
            Expect.stringContains said "write_terminal" "or interrupt it, if the command is yours"
            Expect.stringContains said "close_terminal" "or end it, if the terminal is yours"
            Expect.stringContains said "check_pending" "or wait for it"
        }

        // The scratch-denial hint (Plan F follow-up). A command that reached for /tmp and was
        // refused is told where to write instead, in the same answer — because the raw
        // "Operation not permitted" arrives, on macOS, wrapped in xcode-select noise nowhere
        // near the cause, and an agent read it a turn late if at all.
        test "a /tmp denial is told to use $TMPDIR instead" {
            let denied =
                { elidedAs OutputEnd.Whole None with
                    Status = TerminalCommandRan (CommandFailed 1)
                    Output = "sh: /tmp/patch.py: Operation not permitted" }
            let said = AgentTools.renderOutcome denied
            Expect.stringContains said "$TMPDIR" "it names where to write instead"
        }

        test "an ordinary failure is not given the scratch hint" {
            // The signature is a /tmp path AND a refusal together; a failure that is neither
            // must not grow a sentence about a directory it never touched.
            let failed =
                { elidedAs OutputEnd.Whole None with
                    Status = TerminalCommandRan (CommandFailed 2)
                    Output = "error: test suite failed, 3 assertions" }
            let said = AgentTools.renderOutcome failed
            Expect.isFalse (said.Contains "$TMPDIR") "no /tmp, no denial, no hint"
        }

        // A line the shell refused never ran. Told it was STILL RUNNING, an agent waited on a
        // command that had been thrown away at the prompt; told FAILED, it would read the
        // parser's code as the command's. The word is what it has to act on.
        test "a line the shell refused is told it did not run, in the shell's words" {
            let said =
                AgentTools.renderOutcome
                    { elided None with
                        Status = TerminalCommandRan (CommandNotRun "bash: syntax error near unexpected token `newline'")
                        Output = "" }
            Expect.isTrue (said.StartsWith "DID NOT RUN") (sprintf "the status word says it never started: %s" said)
            Expect.stringContains said "syntax error near unexpected token" "and why, as the shell put it"
        }

        test "a line refused by history expansion is told how to quote it" {
            let said =
                AgentTools.renderOutcome
                    { elided None with Status = TerminalCommandRan (CommandNotRun "bash: !p: event not found"); Output = "" }
            Expect.stringContains said "single quotes" "the fix, which the shell's own words do not suggest"
        }

        test "a line refused for anything else is not given the quoting hint" {
            let said =
                AgentTools.renderOutcome
                    { elided None with
                        Status = TerminalCommandRan (CommandNotRun "bash: syntax error near unexpected token `)'")
                        Output = "" }
            Expect.isFalse (said.Contains "single quotes") "no `!`, no hint about one"
        }

        // Neither ran nor not: a resend could run it twice, and a wait would wait for nothing.
        test "a command whose outcome is not known is told so, not FINISHED or DID NOT RUN" {
            let said =
                AgentTools.renderOutcome
                    { elided None with
                        Status = TerminalCommandRan (CommandOutcomeUnknown "the shell came back to its prompt")
                        Output = "" }
            Expect.isTrue (said.StartsWith "OUTCOME UNKNOWN") (sprintf "its own word: %s" said)
        }

        // A SIGKILL from the OOM killer reads as the cause, not as a bare 137, and says which
        // of the two it was: the answer to "use less" and to "try again later" is opposite.
        test "a command killed at its sandbox's memory limit says so" {
            let said =
                AgentTools.renderOutcome
                    { elidedAs OutputEnd.Whole None with Status = TerminalCommandRan (CommandKilledForMemory SandboxLimit); Output = "" }
            Expect.isTrue (said.StartsWith "KILLED for memory") "the first word is the cause"
            Expect.stringContains said "the sandbox reached its memory limit" "and it was this sandbox's own limit"
        }

        test "a command killed because the machine ran out says so" {
            let said =
                AgentTools.renderOutcome
                    { elidedAs OutputEnd.Whole None with Status = TerminalCommandRan (CommandKilledForMemory MachineOutOfMemory); Output = "" }
            Expect.stringContains said "the machine had no free memory" "the cause was outside the sandbox"
        }

        test "a command still running is told it can be typed into" {
            let said = AgentTools.renderOutcome { elided None with Status = TerminalCommandRunning; Output = "" }
            Expect.stringContains said "write_terminal" "the hand that answers a prompt or ends a stuck one"
        }

        test "a command still running says how long since it printed anything" {
            let said =
                AgentTools.renderOutcome
                    { elided None with
                        Status = TerminalCommandRunning
                        Output = ""
                        Activity =
                            Some
                                { BlockActivity.Running = System.TimeSpan.FromMinutes 6.0
                                  BlockActivity.Quiet = System.TimeSpan.FromMinutes 5.0 } }
            Expect.stringContains said "nothing printed for 5m00s" "the clause that tells a hang from a build"
        }

        // Told to "pass background: true" about a command that already had, an agent read
        // the flag as ignored and polled the command for ten minutes (session NR5KB8B5).
        test "a backgrounded command is not told to pass background: true" {
            let said = AgentTools.renderOutcome { elided None with Status = TerminalCommandStarted; Output = "" }
            Expect.isFalse (said.Contains "pass background: true") "advice it has already taken"
        }

        // A key has one spelling, its name. In session NR5KB8B5 an agent sent the six
        // characters `\u0003` twice into a stuck loop that printed them back and went on.
        testCaseAsync "a key pressed by name arrives as the key" <|
            async {
                let typed = ResizeArray<string> ()
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Terminals =
                                { AgentCapabilities.none.Terminals with
                                    Write = fun _ data -> async { typed.Add data; return Ok "typed into terminal t1" } } }
                let! _ = registry.Invoke (call "yession" "write_terminal" """{"terminal":"t1","keys":["ctrl-c"]}""")
                Expect.equal (List.ofSeq typed) [ "\u0003" ] "the interrupt byte, not its spelling"
            }

        testCaseAsync "text that spells a key is said back as text, with the way to press one" <|
            async {
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Terminals =
                                { AgentCapabilities.none.Terminals with
                                    Write = fun _ _ -> async { return Ok "typed into terminal t1" } } }
                match! registry.Invoke (call "yession" "write_terminal" """{"terminal":"t1","data":"\\u0003"}""") with
                | Error e -> failwith e
                | Ok answer -> Expect.stringContains answer.Text "keys: [\"ctrl-c\"]" "the caller learns it typed text, and what to send"
            }

        test "an unknown key is refused by name, with what there is" {
            Expect.isError (TerminalKeys.bytesOf [ "ctrl-break" ]) "no guess at what was meant"
        }

        test "a wait on a person does not offer to end them" {
            let said = AgentTools.renderOutcome { elided None with Status = TerminalCommandAwaitingTerminal HeldByPerson; Output = "" }
            Expect.isFalse (said.Contains "close_terminal") "a person's hold is not the agent's to end"
            Expect.stringContains said "open_terminal" "but the agent can work elsewhere"
        }

        test "the four waits read as four different answers" {
            let says wait = AgentTools.renderOutcome { elided None with Status = TerminalCommandAwaitingTerminal wait; Output = "" }
            let answers = [ BehindBlock; BehindQueue; HeldByPerson; HeldByProgram ] |> List.map says
            Expect.equal (List.distinct answers |> List.length) 4 "none collapses into another"
        }

        // Refused because its terminal cannot run commands, the command itself is fine: the agent is
        // told to run it elsewhere — not, as a classifier's refusal says, not to run it at all.
        test "a command refused because its terminal cannot run commands says where to run it instead" {
            let said =
                AgentTools.renderOutcome
                    { elided None with
                        Status = TerminalCommandRefused (ActorRef.Session, Some TerminalQueueDrain.cannotRunReason)
                        Output = "" }
            Expect.stringContains said "REFUSED" "the verdict an agent keys on"
            Expect.stringContains said TerminalQueueDrain.cannotRunReason "with the reason, whole"
            Expect.stringContains said "open_terminal" "and the tool that opens somewhere it can run"
        }

        test "a command refused because its terminal cannot run commands is not told never to run it" {
            let said =
                AgentTools.renderOutcome
                    { elided None with
                        Status = TerminalCommandRefused (ActorRef.Session, Some TerminalQueueDrain.cannotRunReason)
                        Output = "" }
            Expect.isFalse (said.Contains "Do not try to run it another way") "running it elsewhere is the point"
        }

        // Two invariants, because they fail at different times and their reds mean different
        // things: one that a cut answer says which END it handed over, one that it says where
        // the rest starts. An answer could gain the first and still leave a reader guessing.
        test "a cut answer says which end of the output it handed over" {
            let said = AgentTools.renderOutcome (elided (Some 41))
            Expect.stringContains said "the first" "it names the end it gave, not just the loss"
        }

        test "a cut answer says where to read the rest from" {
            let said = AgentTools.renderOutcome (elided (Some 41))
            Expect.stringContains said "read_terminal" "it names the call that fetches the rest"
            Expect.stringContains said "from: 41" "and the line that call takes"
        }

        // A command still only a request has no block, so no first line exists to name. It
        // says what it lost and stops there rather than inventing a line to read from.
        test "an answer with no block yet promises no line to read from" {
            let said = AgentTools.renderOutcome (elided None)
            Expect.isFalse (said.Contains "read_terminal") "nothing to page yet, so nothing offered"
        }

        test "every verb is declared once, under the names the model already knew" {
            let registry = AgentTools.registry AgentCapabilities.none
            let allowed = ToolRegistry.allowedTools registry
            let expected =
                [ "execute_command"; "check_pending"; "set_secret"; "list_secrets"
                  "delete_secret"; "add_repo"; "remove_repo"; "switch_branch"; "fetch_repo"
                  "repo_status"; "repo_log"; "repo_diff"
                  "start_work_sandbox"; "stop_work_sandbox"; "set_shell_profile" ]
                |> List.map (sprintf "mcp__yession__%s")
            Expect.containsAll allowed expected "every verb the agent had before is still declared"
            Expect.equal (List.length allowed) (List.length (List.distinct allowed)) "no name is declared twice"
        }

        // Declaring a query is what puts it in front of the agent — there is no second list
        // of query tools to keep in step, which is the whole point of Plan 15's registry.
        test "a registered query becomes a read-only tool, without anyone writing one" {
            let registry =
                AgentTools.registry { AgentCapabilities.none with Queries = { AgentCapabilities.none.Queries with Declared = [ queryDef "repos" ] } }
            let repos = registry.Tools |> List.find (fun t -> t.Name = "repos")
            Expect.isTrue repos.ReadOnly "a query carries MCP's own readOnlyHint"
            Expect.equal repos.Title (Some "repos") "and the title the settings surface shows"
            Expect.equal (writeOnly repos.InputSchema) [] "a query is nullary"
        }

        // remove_repo (Plan 26). `force` is what decides whether uncommitted work is deleted,
        // so what matters at this seam is that its ABSENCE reaches the capability as a
        // decision not to — a default that arrived as `true` would delete somebody's work on
        // a call that never mentioned it.
        testCaseAsync "remove_repo without force asks for a removal that spares uncommitted work" <|
            async {
                let mutable seen : (string * bool) option = None
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Repos =
                              { AgentCapabilities.none.Repos with
                                  Remove =
                                    fun repo force ->
                                      async {
                                          seen <- Some (RepoRef.value repo, force)
                                          return Ok { Status = CommandRan "removed"; Tool = "remove_repo"; Summary = "s"; Handle = None }
                                      } } }
                let! _ = registry.Invoke (call "yession" "remove_repo" """{"repo":"octo/hello"}""")
                Expect.equal seen (Some ("octo/hello", false)) "an unmentioned force is a no"
            }

        testCaseAsync "remove_repo carries an explicit force through to the capability" <|
            async {
                let mutable seen : (string * bool) option = None
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Repos =
                              { AgentCapabilities.none.Repos with
                                  Remove =
                                    fun repo force ->
                                      async {
                                          seen <- Some (RepoRef.value repo, force)
                                          return Ok { Status = CommandRan "removed"; Tool = "remove_repo"; Summary = "s"; Handle = None }
                                      } } }
                let! _ = registry.Invoke (call "yession" "remove_repo" """{"repo":"octo/hello","force":true}""")
                Expect.equal seen (Some ("octo/hello", true)) "the second decision reaches the thing that acts on it"
            }

        // create_pr, watch_pr and unwatch_pr no longer declare themselves here — GitHub's
        // own prose and their draft/repo-number decoding moved to `GitHubPrs.fs`, which
        // this module never opens. What is still this module's to guarantee is the SEAM
        // they arrive through: a tool a repo capability contributes via
        // `Repos.ProviderTools` is reachable by name exactly like one declared in `verbs`
        // — the registry does not care, and must not need to, which provider filled it in.
        testCaseAsync "a tool contributed through Repos.ProviderTools is reachable by name" <|
            async {
                let contributed : ToolDescriptor * (string -> Async<Result<ToolAnswer, string>>) =
                    ToolDescriptor.create "yession" "provider_tool" "" ToolSchema.none,
                    (fun _ -> async { return Ok (ToolAnswer.text "answered by the provider") })
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Repos = { AgentCapabilities.none.Repos with ProviderTools = [ contributed ] } }
                let! answer = registry.Invoke (call "yession" "provider_tool" "{}")
                match answer with
                | Ok said -> Expect.equal said.Text "answered by the provider" "a tool this module never declared still answers"
                | Error e -> failwithf "expected the contributed tool to answer, got %s" e
            }

        // The shell profile (Plan 25). What matters at this seam is that the tool's
        // arguments reach the capability as the capability's own vocabulary — a directory
        // or its absence — because "no directory" is the CLEAR and not a missing argument.
        testCaseAsync "set_shell_profile hands the capability a directory" <|
            async {
                let mutable seen : (string * string option) option = None
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Sandboxes =
                              { AgentCapabilities.none.Sandboxes with
                                  SetShellProfile =
                                    fun name cwd ->
                                      async {
                                          seen <- Some (SandboxRef.render name, cwd)
                                          return Ok { Status = CommandRan "set"; Tool = "set_shell_profile"; Summary = "s"; Handle = None }
                                      } } }
                let! _ =
                    registry.Invoke (call "yession" "set_shell_profile" """{"cwd":"/repos/octo/hello"}""")
                Expect.equal seen (Some ("default", Some "/repos/octo/hello")) "the default sandbox, and the path"
            }

        testCaseAsync "a set_shell_profile with no directory is the clear" <|
            async {
                let mutable seen : (string * string option) option = None
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Sandboxes =
                              { AgentCapabilities.none.Sandboxes with
                                  SetShellProfile =
                                    fun name cwd ->
                                      async {
                                          seen <- Some (SandboxRef.render name, cwd)
                                          return Ok { Status = CommandRan "cleared"; Tool = "set_shell_profile"; Summary = "s"; Handle = None }
                                      } } }
                let! _ = registry.Invoke (call "yession" "set_shell_profile" """{"sandbox":"test"}""")
                Expect.equal seen (Some ("test", None)) "an absent directory is the clear, not a missing argument"
            }

        testCaseAsync "a refused shell profile reads as a refusal, not a failure" <|
            async {
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Sandboxes =
                              { AgentCapabilities.none.Sandboxes with
                                  SetShellProfile =
                                    fun _ _ ->
                                      async {
                                          return
                                              Ok
                                                  { Status = CommandRefusedBy (PeerRef (PeerId.create "ada" |> expect), Some "not there")
                                                    Tool = "set_shell_profile"
                                                    Summary = "set_shell_profile default -> /gone"
                                                    Handle = None }
                                      } } }
                let! answer = registry.Invoke (call "yession" "set_shell_profile" """{"cwd":"/gone"}""")
                match answer with
                | Ok answer -> Expect.isTrue (answer.Text.StartsWith "REFUSED by") "the model reads a decision, not a malfunction"
                | Error e -> failwithf "expected an answer, got %s" e
            }

        // A tool's arguments are declared once, and the schema and the reader are both read
        // off that one declaration — so the key the model is told and the key the body
        // decodes cannot disagree, which they did when they were two lists.
        test "an argument is offered and read under the one key it was declared with" {
            let args =
                toolArgs {
                    let! alpha = ToolArgs.text "alpha" "a string"
                    and! beta = ToolArgs.flag "beta" "a flag"
                    return alpha, beta
                }
            Expect.equal
                (writeOnly (ToolArgs.schema args) |> List.map fst, ToolArgs.read args """{"alpha":"a","beta":true}""")
                ([ "alpha"; "beta" ], Ok ("a", true))
                "the schema offers the keys the reader reads"
        }

        // The mechanism the tool-use record will rely on: secrecy is a property of the
        // FIELD, declared in the schema, so renaming an argument cannot leave the
        // declaration pointing at nothing.
        test "set_secret's value declares itself write-only, and its name does not" {
            let setSecret =
                (AgentTools.registry AgentCapabilities.none).Tools
                |> List.find (fun t -> t.Name = "set_secret")
            Expect.equal
                (writeOnly setSecret.InputSchema |> List.sortBy fst)
                [ "name", false; "value", true ]
                "only the value is a secret"
        }

        // The wire name adds the namespace. A name that carries it already reaches the
        // model as `mcp__yession__mcp__yession__…`, which no prompt or description spells.
        test "no tool's name carries the namespace its wire name adds" {
            let prefixed =
                (AgentTools.registry AgentCapabilities.none).Tools
                |> List.filter (fun t -> t.Name.StartsWith "mcp__")
                |> List.map (fun t -> t.Name)
            Expect.isEmpty prefixed "each name is bare"
        }

        testCaseAsync "a call reaches the capability behind it, with its arguments" <|
            async {
                let mutable seen = ""
                let registry =
                    AgentTools.registry (capabilities (fun (request: CommandRequest) ->
                        async {
                            seen <- request.Command
                            return Ok (ran request.Command)
                        }))
                let! answer = registry.Invoke (call "yession" "execute_command" """{"command":"echo hi"}""")
                Expect.equal seen "echo hi" "the argument was decoded and passed through"
                Expect.equal
                    answer
                    (Ok { ToolAnswer.text "FINISHED with exit code 0 in terminal t1\necho hi" with Queueing = Some (CommandQueued (QueueId.create "q1" |> expect)) })
                    "and the outcome came back as text"
            }

        // The call's id rides the request, so the block the command becomes can name the call
        // from the moment it starts, and the chat draws the two as one chip.
        testCaseAsync "a command names the call that asked for it" <|
            async {
                let mutable named = None
                let registry =
                    AgentTools.registry (capabilities (fun (request: CommandRequest) ->
                        async {
                            named <- request.ToolUseId
                            return Ok (ran request.Command)
                        }))
                let id = ToolUseId.create "t-1" |> expect
                let! _ = registry.Invoke { call "yession" "execute_command" """{"command":"ls"}""" with ToolUseId = Some id }
                Expect.equal named (Some id) "the request carries the call"
            }

        testCase "a finished command is told apart from a running one at the first word" <| fun () ->
            // Two answers with the same output under them — and a devshell's prelude makes
            // that the usual case — have to differ before the output starts. The first word
            // is upper-case on both, so neither reads as a continuation of the other, and
            // the words differ.
            let render (status: TerminalCommandStatus) =
                AgentTools.renderOutcome
                    { Handle = QueueId.create "q1" |> expect
                      Terminal = TerminalId.create "t1" |> expect
                      Block = None
                      Status = status
                      Output = "warning: Git tree is dirty\nRunning tasks devenv:enterShell\n"
                      Kept = OutputEnd.Whole
                      Elided = 0
                      From = None
                      Activity = None }
            let first (text: string) = text.Split(' ').[0]
            let finished = render (TerminalCommandRan (CommandSucceeded 0))
            let running = render TerminalCommandRunning
            Expect.equal (first finished) "FINISHED" "a command that ended says so first"
            Expect.equal (first running) "STILL" "and one that has not says that first"
            for word in [ first finished; first running; first (render (TerminalCommandRan (CommandFailed 1))) ] do
                Expect.equal word (word.ToUpperInvariant ()) (sprintf "%s is shouted, like the rest" word)

        // `open_terminal` hands back an id and says to pass it here as `terminal`. For a
        // while the schema had no such field and the decoder read none, so every command the
        // agent aimed at a terminal it had opened ran in its general-purpose one instead —
        // and queued behind whatever was stuck there. The promise and the door are one now.
        testCaseAsync "a terminal named by id is where the command goes" <|
            async {
                let mutable target = None
                let registry =
                    AgentTools.registry (capabilities (fun (request: CommandRequest) ->
                        async {
                            target <- request.Target
                            return Ok (ran request.Command)
                        }))
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"echo hi","terminal":"T1"}""")
                Expect.equal target (Some (InTerminal (TerminalId.create "T1" |> expect))) "routed to that terminal, not a sandbox's own"
            }

        // The one argument `BlockStdinPolicy` reads. Absent is false — the agent that says
        // nothing gets end-of-file — and the sentence that tells it so is in the description,
        // pinned here because a description is the only place the model learns it from.
        testCaseAsync "stdin is asked for by name, and not asking is the default" <|
            async {
                let asked = ResizeArray<bool> ()
                let registry =
                    AgentTools.registry (capabilities (fun (request: CommandRequest) ->
                        async {
                            asked.Add request.Stdin
                            return Ok (ran request.Command)
                        }))
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"npx create-thing","stdin":true}""")
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"ls"}""")
                Expect.equal (List.ofSeq asked) [ true; false ] "the ask reaches the request, and only when made"
                let description =
                    registry.Tools |> List.find (fun t -> t.Name = "execute_command") |> fun t -> t.Description
                Expect.stringContains description "stdin: true" "and the description says how to ask"
            }

        // What the command is for, in the agent's words: the name its block wears on every
        // surface. Asked for on every call, so the description must say so — the model
        // learns the argument from nowhere else.
        testCaseAsync "a description is read into the request" <|
            async {
                let mutable said = None
                let registry =
                    AgentTools.registry (capabilities (fun (request: CommandRequest) ->
                        async {
                            said <- request.Description
                            return Ok (ran request.Command)
                        }))
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"dotnet test","description":"tested the solution"}""")
                Expect.equal said (Some "tested the solution") "the agent's words reach the request"
            }

        // Optional in the schema: a model that leaves it out still gets its command run, and
        // the block is named after the command instead.
        testCaseAsync "a call without a description still runs, describing nothing" <|
            async {
                let asked = ResizeArray<string option> ()
                let registry =
                    AgentTools.registry (capabilities (fun (request: CommandRequest) ->
                        async {
                            asked.Add request.Description
                            return Ok (ran request.Command)
                        }))
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"ls"}""")
                Expect.equal (List.ofSeq asked) [ None ] "it ran, and said nothing about what for"
            }

        testCaseAsync "the tool asks for a description on every call" <|
            async {
                let registry = AgentTools.registry (capabilities (fun _ -> async { return Ok (ran "") }))
                let description =
                    registry.Tools |> List.find (fun t -> t.Name = "execute_command") |> fun t -> t.Description
                Expect.stringContains description "Always pass `description`" "the model is told to name each command"
            }

        testCaseAsync "a terminal and a sandbox together are refused, and nothing runs" <|
            async {
                let mutable ran' = false
                let registry =
                    AgentTools.registry (capabilities (fun _ -> async { ran' <- true; return Ok (ran "") }))
                let! answer = registry.Invoke (call "yession" "execute_command" """{"command":"ls","terminal":"T1","sandbox":"test"}""")
                Expect.isFalse ran' "the capability was never reached"
                match answer with
                | Ok text -> Expect.stringContains text.Text "not both" "and it says which of the two to drop"
                | Error e -> failwithf "expected an answer, got %s" e
            }

        // The distinction the SDK is told about as `isError`: arguments that cannot be read
        // mean the call never happened, and that is not the same as a command that failed.
        testCaseAsync "arguments that cannot be read are a refusal, not a failed command" <|
            async {
                let registry = AgentTools.registry (capabilities (fun _ -> async { return Ok (ran "") }))
                let! answer = registry.Invoke (call "yession" "execute_command" "{}")
                Expect.isError answer "no command argument, so no call"
            }

        testCaseAsync "a capability that says no answers as text the model can act on" <|
            async {
                let registry =
                    AgentTools.registry (capabilities (fun _ -> async { return Error "no terminal capability" }))
                let! answer = registry.Invoke (call "yession" "execute_command" """{"command":"ls"}""")
                Expect.equal
                    answer
                    (Ok { ToolAnswer.text "could not run the command: no terminal capability" with Queueing = Some NothingQueued })
                    "the call happened; it is the command that did not, and nothing was queued"
            }

        // Reading a terminal with no blocks (Plan 19), paged in Plan 25. Every answer says
        // where it read, because a model told only the text cannot tell "this is everything"
        // from "this is the last 2000 characters of a day" — and it reads it as the first.
        testCaseAsync "a read that reached the live edge says it is up to date" <|
            async {
                let! answer =
                    readingTerminal { Text = "U-Boot 2024.01\n=> "; Elided = 0; From = 0; Through = 2; Length = 2; Matched = None }
                Expect.equal
                    answer
                    (Ok (ToolAnswer.text "lines 0-2 of 2, up to date\nU-Boot 2024.01\n=> "))
                    "the text, and the fact that there is no more of it"
            }

        // The cursor is the whole point of a page: a reader that cannot say where it stopped
        // cannot read on, and a model that is not handed the number will not invent it.
        testCaseAsync "a read with more behind it hands back the line to carry on from" <|
            async {
                let! answer =
                    readingTerminal { Text = "boot\n"; Elided = 0; From = 0; Through = 500; Length = 1200; Matched = None }
                Expect.equal
                    answer
                    (Ok (ToolAnswer.text "lines 0-500 of 1200. To read more, use from: 500\nboot\n"))
                    "where it got to, and how to continue"
            }

        // What matters is the SAME thing that matters for a block's output: a model that
        // cannot tell a short answer from a truncated one describes the wrong thing
        // confidently.
        testCaseAsync "a tail that left something out says how much" <|
            async {
                let! answer = readingTerminal { Text = "=> "; Elided = 4096; From = 700; Through = 1200; Length = 1200; Matched = None }
                Expect.equal
                    answer
                    (Ok (ToolAnswer.text "lines 700-1200 of 1200, up to date\n[4096 earlier characters omitted]\n=> "))
                    "in the words a block's output already uses"
            }

        // Two fields rather than a mode flag, and this is what it buys: a caller that means
        // a pattern and sets the literal field gets a refusal instead of a literal match on a
        // regex string — which would be wrong, silent, and look exactly like a device that
        // never answered.
        testCaseAsync "asking for a literal and a pattern at once is refused" <|
            async {
                let registry = AgentTools.registry AgentCapabilities.none
                let! answer =
                    registry.Invoke (
                        call "yession" "read_terminal"
                            ("""{"terminal":"t1","wait_for":"x","wait_for_pattern":"y"}"""))
                match answer with
                | Error reason -> Expect.stringContains reason "Give only one" "and says what to do about it"
                | Ok other -> failwithf "expected a refusal, got %A" other
            }

        // Compiled at the boundary, so a pattern outside the subset is an answer to THIS call
        // rather than something discovered part-way through a wait that then has to explain
        // why it stopped.
        testCaseAsync "a pattern outside the subset is refused at the call, and named" <|
            async {
                let registry = AgentTools.registry AgentCapabilities.none
                let! answer =
                    registry.Invoke (
                        call "yession" "read_terminal"
                            ("""{"terminal":"t1","wait_for_pattern":"(a)\\1"}"""))
                match answer with
                | Error reason -> Expect.stringContains reason "backreference" "the construct, by name"
                | Ok other -> failwithf "expected a refusal, got %A" other
            }

        testCaseAsync "a terminal that has said nothing says so, rather than answering blank" <|
            async {
                let! answer = readingTerminal { Text = ""; Elided = 0; From = 0; Through = 0; Length = 0; Matched = None }
                Expect.equal answer (Ok (ToolAnswer.text "terminal t1 has said nothing")) "silence is an answer"
            }

        // The refusal is the interesting half: it has to send the model somewhere that
        // works, not merely say no.
        testCaseAsync "reading an instrumented terminal is refused, and names what to use" <|
            async {
                let registry =
                    AgentTools.registry
                        { AgentCapabilities.none with
                            Terminals =
                              { AgentCapabilities.none.Terminals with
                                  Read =
                                      fun _ _ _ ->
                                          async {
                                              return Error "this terminal runs commands as blocks — what one printed comes back from execute_command"
                                          } } }
                let! answer = registry.Invoke (call "yession" "read_terminal" """{"terminal":"t1"}""")
                match answer with
                | Ok text -> Expect.stringContains text.Text "execute_command" "it says where to go instead"
                | Error e -> failwithf "a refusal is an answer, not a failed call: %s" e
            }
    ]

// --- the audit seam (Plan 16, part C) ---------------------------------------------------

/// A log that keeps what it was told, so a test can read it back.
let private recorder () =
    let started = ResizeArray<ToolUseBegin> ()
    let finished = ResizeArray<ToolUseEnd> ()
    let log : ToolUseLog =
        { Started =
            fun begun ->
                async {
                    started.Add begun
                    return Some (ToolUseId.create (sprintf "use-%d" started.Count) |> expect)
                }
          Finished =
            fun _ ended ->
                async { finished.Add ended }
          Noted = fun _ -> async { return [] } }
    log, started, finished

/// A recorder whose calls all set `notes` off, so the seam's own behaviour is testable
/// without a Host: what a session records while a call runs is somebody else's business, and
/// this stands in for whoever that was.
let private recorderNoting (notes: string list) : ToolUseLog =
    { Started = fun _ -> async { return Some (ToolUseId.create "use-1" |> expect) }
      Finished = fun _ _ -> async { return () }
      Noted = fun _ -> async { return notes } }

let private auditTests =
    testList "the audit seam" [

        // What a turn learns about a consequence of its own call. Four invariants, because
        // they break at different times: that the news arrives, that it arrives only when
        // there is some, that a refusal is left alone, and that a flood is bounded.
        testCaseAsync "an answer carries what the session recorded while the call ran" <|
            async {
                let registry =
                    ToolUseLog.wrap
                        (recorderNoting [ "started sandbox repo:dev (docker) — day-to-day work" ])
                        (AgentTools.registry AgentCapabilities.none)
                match! registry.Invoke (call "yession" "list_secrets" "{}") with
                | Ok answer ->
                    Expect.stringContains answer.Text "started sandbox repo:dev" "the note reached the turn"
                    Expect.stringContains answer.Text "day-to-day work" "in the words the timeline uses"
                | Error e -> failwithf "list_secrets should answer: %s" e
            }

        // The ordinary case, and the one that decides whether this is affordable: almost
        // every call sets nothing else off, and an answer that said so each time would be a
        // line the model learns to skip — including on the calls where it matters.
        testCaseAsync "an answer says nothing when the session recorded nothing" <|
            async {
                let registry = ToolUseLog.wrap (recorderNoting []) (AgentTools.registry AgentCapabilities.none)
                match! registry.Invoke (call "yession" "list_secrets" "{}") with
                | Ok answer -> Expect.isFalse (answer.Text.Contains "while this ran") "nothing to report, nothing said"
                | Error e -> failwithf "list_secrets should answer: %s" e
            }

        // `Error` is the call that did not HAPPEN — unreadable arguments, no such tool — as
        // against a call that ran and went badly, which comes back `Ok` saying so and is
        // something the agent should act on. Only the first is left alone: news of a sandbox
        // attached to "could not read the arguments" reads as its cause.
        testCaseAsync "a call that never happened is not given the session's other news" <|
            async {
                let registry =
                    ToolUseLog.wrap (recorderNoting [ "started sandbox repo:dev (docker)" ]) (AgentTools.registry AgentCapabilities.none)
                match! registry.Invoke (call "yession" "add_repo" "{}") with
                | Ok answer -> failwithf "add_repo with no repo argument cannot be read: %s" answer.Text
                | Error reason ->
                    Expect.isFalse (reason.Contains "while this ran") "a call that did not happen is told nothing else"
            }

        testCaseAsync "a flood is bounded, and says how much it left in the session" <|
            async {
                let many = [ for i in 1 .. 9 -> sprintf "started sandbox repo:s%d (docker)" i ]
                let registry = ToolUseLog.wrap (recorderNoting many) (AgentTools.registry AgentCapabilities.none)
                match! registry.Invoke (call "yession" "list_secrets" "{}") with
                | Ok answer ->
                    Expect.stringContains answer.Text "and 5 more" "the rest are counted, not listed"
                    Expect.isFalse (answer.Text.Contains "repo:s9") "and genuinely not listed"
                | Error e -> failwithf "list_secrets should answer: %s" e
            }


        // THE test of this part. `set_secret` was recorded nowhere at all before it, and the
        // log is served in immutable cacheable chunks — so a value that reached it would be
        // durable, fetchable and unrecallable.
        testCaseAsync "set_secret records its name and never its value" <|
            async {
                let log, started, _ = recorder ()
                let registry =
                    AgentTools.registry AgentCapabilities.none |> ToolUseLog.wrap log
                let! _ =
                    registry.Invoke
                        (call "yession" "set_secret" """{"name":"DEPLOY_TOKEN","value":"hunter2"}""")
                let recorded =
                    match (Seq.head started).Arguments with
                    | Some args -> args
                    | None -> failwith "the tool use recorded no arguments"
                Expect.stringContains recorded "DEPLOY_TOKEN" "the name is the whole point of the record"
                Expect.isFalse (recorded.Contains "hunter2") "the value never reached the record"
            }

        // Schema-driven, so no tool carries logging code and a tool added later is covered
        // by having declared its fields rather than by remembering this exists.
        test "the redactor drops every writeOnly field, for any schema" {
            let schema =
                ToolSchema.ofFields
                    [ ToolField.required "keep" "string" "recorded"
                      ToolField.secret "drop" "never recorded"
                      ToolField.secret "also" "never recorded" ]
            let recorded =
                match ToolArguments.redact schema """{"keep":"yes","drop":"a","also":"b"}""" with
                | Some kept -> kept
                | None -> failwith "the redactor dropped every field, keeping nothing to record"
            Expect.stringContains recorded "yes" "an unmarked field is recorded"
            Expect.isFalse (recorded.Contains "\"a\"") "a marked field is not"
            Expect.isFalse (recorded.Contains "\"b\"") "nor the second one"
        }

        // The marker fails open on a field nobody marked; it must not ALSO fail open on a
        // schema it cannot read, where "no field is secret" would record every value.
        test "the redactor records nothing when it cannot read which fields are secret" {
            let schema = """{"type":"object","properties":{"token":{"type":"string","writeOnly":"yes"}}}"""
            Expect.equal (ToolArguments.redact schema """{"token":"hunter2"}""") None "an unreadable schema records no arguments"
        }

        // We do not control a foreign schema, so no marking in it can be trusted. The record
        // still says WHERE the call went and how it ended, which is the part that answers
        // "what did the agent just do".
        testCaseAsync "a foreign tool's call records no argument values at all" <|
            async {
                let log, started, _ = recorder ()
                let foreign =
                    ToolRegistry.ofNamespace
                        "serial"
                        [ ToolDescriptor.foreign "serial" "acquire_device" "claim a device"
                            (ToolSchema.ofFields [ ToolField.required "serial_number" "string" "which one" ]) ]
                        (fun _ -> async { return Ok (ToolAnswer.text "claimed") })
                let! _ =
                    (ToolUseLog.wrap log foreign).Invoke
                        (call "serial" "acquire_device" """{"serial_number":"A700eXYZ"}""")
                let begun = Seq.head started
                Expect.equal begun.Namespace "serial" "the namespace is recorded"
                Expect.equal begun.Name "acquire_device" "and the tool"
                Expect.equal begun.Arguments None "and nothing of the arguments"
            }

        // The result side of the same trust boundary: a foreign body is no more ours to
        // broadcast than a foreign schema was to record. It ran, it answered, and the record
        // says only that it ended — the answer stays in the agent's own transcript.
        testCaseAsync "a foreign tool's answer is not disclosed on the timeline" <|
            async {
                let log, _, finished = recorder ()
                let foreign =
                    ToolRegistry.ofNamespace
                        "serial"
                        [ ToolDescriptor.foreign "serial" "read_device" "read it"
                            (ToolSchema.ofFields [ ToolField.required "serial_number" "string" "which one" ]) ]
                        (fun _ -> async { return Ok (ToolAnswer.text "SECRET-READING-42") })
                let! _ =
                    (ToolUseLog.wrap log foreign).Invoke
                        (call "serial" "read_device" """{"serial_number":"A700eXYZ"}""")
                Expect.equal (Seq.head finished).Result None "a foreign answer is not put on the shared timeline"
            }

        // Where scratch goes, said in the tool the agent runs commands with — the layer the
        // subagent research pointed at, because a line in the tool it is about to use ranks
        // above one buried in the system prompt it read at the top of the turn.
        test "execute_command's description tells the agent where scratch goes" {
            let registry = AgentTools.registry AgentCapabilities.none
            match ToolRegistry.tryFind (call "yession" "execute_command" "{}") registry with
            | Some descriptor ->
                Expect.stringContains descriptor.Description "$TMPDIR" "it names the writable scratch dir"
                Expect.stringContains descriptor.Description "/tmp" "and names /tmp as not the agent's"
            | None -> failwith "execute_command should be in the registry"
        }

        // The point of this PR: one of OUR tools that draws a chip but ran no block now
        // records what it answered, so the chip is not a line that says only that it happened.
        testCaseAsync "our own non-block tool discloses its answer for the chip" <|
            async {
                let log, _, finished = recorder ()
                let registry = AgentTools.registry AgentCapabilities.none |> ToolUseLog.wrap log
                let! _ = registry.Invoke (call "yession" "list_secrets" "{}")
                match (Seq.head finished).Result with
                | Some text -> Expect.isFalse (text = "") "the answer is there for the chip to open"
                | None -> failwith "a non-block call of our own tool should disclose its answer"
            }

        // The backstop under a tool that forgot to cap itself: a huge answer is previewed, not
        // pasted whole into the log the chunked timeline serves.
        testCaseAsync "a large answer is capped before it reaches the record" <|
            async {
                let log, _, finished = recorder ()
                let big = String.replicate 10000 "x"
                let huge =
                    ToolRegistry.ofNamespace
                        "yession"
                        [ ToolDescriptor.create "yession" "spew" "a lot" ToolSchema.none ]
                        (fun _ -> async { return Ok (ToolAnswer.text big) })
                let! _ = (ToolUseLog.wrap log huge).Invoke (call "yession" "spew" "{}")
                match (Seq.head finished).Result with
                | Some text ->
                    Expect.isTrue (text.Length < big.Length) "the record does not carry the whole thing"
                    Expect.stringContains text "more characters" "and says it was cut"
                | None -> failwith "a successful non-block answer should be disclosed"
            }

        testCaseAsync "a call that became a block says so, so the chat does not draw it twice" <|
            async {
                let log, _, finished = recorder ()
                let block = BlockId.create "blk-1" |> expect
                let registry =
                    AgentTools.registry
                        (capabilities (fun (request: CommandRequest) -> async { return Ok { ran request.Command with Block = Some block } }))
                    |> ToolUseLog.wrap log
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"ls"}""")
                Expect.equal
                    (Seq.head finished)
                    { Outcome = ToolCallOk; Block = Some block; Result = None; Queueing = Some (CommandQueued (QueueId.create "q1" |> expect)) }
                    "the block travelled to the record, with no separate result to disclose"
            }

        // The seam mints the id, and the body is the one that queues the command: so the id
        // has to reach the body, or the block cannot name the call when it starts.
        testCaseAsync "a command's request carries the id its call was recorded under" <|
            async {
                let log, _, _ = recorder ()
                let mutable named = None
                let registry =
                    AgentTools.registry
                        (capabilities (fun (request: CommandRequest) ->
                            async {
                                named <- request.ToolUseId
                                return Ok (ran request.Command)
                            }))
                    |> ToolUseLog.wrap log
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"ls"}""")
                Expect.equal named (Some (ToolUseId.create "use-1" |> expect)) "the minted id reached the command"
            }

        // The two ways a command call can end without a block are opposite answers: one is
        // still queued, the other never ran. The record says which, or the chat would guess.
        testCaseAsync "a command that could not run is recorded as having queued nothing" <|
            async {
                let log, _, finished = recorder ()
                let registry =
                    AgentTools.registry (capabilities (fun _ -> async { return Error "that terminal is not open" }))
                    |> ToolUseLog.wrap log
                let! _ = registry.Invoke (call "yession" "execute_command" """{"command":"ls"}""")
                Expect.equal (Seq.head finished).Queueing (Some NothingQueued) "nothing queued, so nothing will start"
            }

        // An audit that loses exactly the calls that went worst is worse than none.
        testCaseAsync "a tool body that throws is still recorded, as a failure" <|
            async {
                let log, started, finished = recorder ()
                let exploding =
                    ToolRegistry.ofNamespace
                        "yession"
                        [ ToolDescriptor.create "yession" "boom" "throws" ToolSchema.none ]
                        (fun _ -> async { return failwith "kaboom" })
                let! answer = (ToolUseLog.wrap log exploding).Invoke (call "yession" "boom" "{}")
                Expect.isError answer "the caller is told, as a value"
                Expect.equal (Seq.length started) 1 "the call was recorded as it started"
                match (Seq.head finished).Outcome with
                | ToolCallFailed reason -> Expect.stringContains reason "kaboom" "and the reason survived"
                | ToolCallOk -> failwith "expected a failure"
            }
    ]

/// `read_file` against a capability that holds exactly these files, and remembers what it
/// was asked for.
let private readingFiles (files: Map<string, string>) =
    let asked = ResizeArray<SandboxRef * string> ()
    let registry =
        AgentTools.registry
            { AgentCapabilities.none with
                Files =
                    { AgentCapabilities.none.Files with
                        Read =
                          fun sandbox path ->
                              async {
                                  asked.Add ((sandbox, path))
                                  return
                                      match Map.tryFind path files with
                                      | Some content -> Ok (FileContent.Text content)
                                      | None -> Error "No such file or directory"
                              } } }
    (fun (args: string) -> registry.Invoke (call "yession" "read_file" args)), asked

/// One PNG, a pixel of it, and `read_file` over a sandbox that answers with it however it is
/// asked. The bytes are shared because what the two cases below ask about is the ANSWER.
let private onePixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="

let private readingAPicture () =
    let image = ToolImage.ofBase64 onePixelPng |> expect
    let registry =
        AgentTools.registry
            { AgentCapabilities.none with
                Files =
                    { AgentCapabilities.none.Files with
                        Read = fun _ _ -> async { return Ok (FileContent.Image image) } } }
    image, (fun () -> registry.Invoke (call "yession" "read_file" """{"path":"shot.png"}"""))

let private fileTests =
    testList "read_file" [

        // A model takes a picture in only as an image block, so a screenshot an agent could
        // only describe by its NAME was a screenshot it described without seeing (NR5KB8B5).
        testCaseAsync "a picture comes back as the picture, and the record keeps only what it was" <|
            async {
                let image, read = readingAPicture ()
                match! read () with
                | Error e -> failwith e
                | Ok answer ->
                    Expect.equal answer.Image (Some image) "the model is shown the picture"
                    Expect.isFalse (answer.Text.Contains onePixelPng) "and the text the log keeps carries no bytes"
            }

        // The other half of that: a model shown a picture has no signal that nobody else was
        // (S2AJDBFBW91CNA6YRE1MGCDR44 reported a restyled layout "verified with real
        // screenshots" and shared none of the four). So the answer carries the verb that
        // would share it — the one thing the agent has to do and could not otherwise know.
        testCaseAsync "a picture says it was shown to the agent alone, and names what shares it" <|
            async {
                let _, read = readingAPicture ()
                match! read () with
                | Error e -> failwith e
                | Ok answer -> Expect.stringContains answer.Text "share_artifact" "the answer names the verb that would show it to the people here"
            }

        // An image block that is not the image it claims to be is a request the model API
        // refuses whole, so the bytes decide — never the name.
        test "a file named as a picture is one only if its bytes are" {
            let html = System.Convert.ToBase64String (System.Text.Encoding.UTF8.GetBytes "<html>404</html>")
            Expect.isError (ToolImage.ofBase64 html) "an error page saved as .png is not a picture"
        }

        test "a PNG is read as a PNG, whatever whitespace base64 wrapped it in" {
            let wrapped = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==".Insert (20, "\n")
            Expect.equal (ToolImage.ofBase64 wrapped |> Result.map (fun i -> i.Type)) (Ok "image/png") "sniffed from its signature"
        }

        test "a path's leading variable is a name, and only ever a name" {
            Expect.equal
                ([ "$TMPDIR/manager.log"; "${HOME}/x"; "~/x"; "src/x"; "$(rm -rf ~)/x" ] |> List.map Yession.Domain.Sandboxes.SandboxPath.leadingVariable)
                [ Some ("TMPDIR", "/manager.log"); Some ("HOME", "/x"); Some ("HOME", "/x"); None; None ]
                "a lookup to make, or none — never an expression to run"
        }

        // `find "-delete"` deletes; `find "./-delete"` looks in a directory of that name.
        test "a path that starts with neither / nor . is an operand with ./ in front" {
            Expect.equal
                ([ "-delete"; "!"; "("; "src" ] |> List.map (Yession.Domain.Sandboxes.PathOperand.ofPath >> Yession.Domain.Sandboxes.PathOperand.value))
                [ "./-delete"; "./!"; "./("; "./src" ]
                "no program reads the first character as an option or an expression"
        }

        test "a path that starts with / or . is an operand as given" {
            Expect.equal
                ([ "."; ".."; ".git"; "/tmp/x" ] |> List.map (Yession.Domain.Sandboxes.PathOperand.ofPath >> Yession.Domain.Sandboxes.PathOperand.value))
                [ "."; ".."; ".git"; "/tmp/x" ]
                "already a path to every program"
        }

        // The window's shape: what the agent CLI's own read tool answers, so a model's habits
        // carry over — numbered lines, 1-based, and a page that says where the next one is.
        test "a window is numbered from its own first line" {
            let slice = FileSlice.ofContent "a\nb\nc\nd\n" (Some 2) (Some 2)
            Expect.equal slice.From 2 "starts where asked"
            Expect.equal slice.Through 3 "and covers the count asked for"
            Expect.equal slice.Total 4 "the trailing newline ends a line rather than starting one"
            Expect.equal slice.Text "2\tb\n3\tc" "each line wears its own number"
        }

        test "an offset past the end is an empty window that still says how long the file is" {
            let slice = FileSlice.ofContent "a\nb" (Some 10) None
            Expect.equal slice.Text "" "nothing to show"
            Expect.equal slice.Total 2 "but the length is known"
            Expect.stringContains (FileSlice.render "f" slice) "has 2 lines; nothing at line 10" "and the answer says both"
        }

        test "a page that is not the end says which offset reads on" {
            let content = List.init 10 (sprintf "line %d") |> String.concat "\n"
            let said = FileSlice.render "f" (FileSlice.ofContent content None (Some 4))
            Expect.stringContains said "lines 1-4 of 10" "the bounds are stated"
            Expect.stringContains said "offset: 5" "and the next page is named"
        }

        test "the last page says nothing about reading on" {
            let said = FileSlice.render "f" (FileSlice.ofContent "a\nb\nc" (Some 2) None)
            Expect.stringContains said "lines 2-3 of 3" "the bounds are stated"
            Expect.isFalse (said.Contains "offset:") "there is no next page to name"
        }

        test "a line longer than the cap is cut, and says so" {
            let long = String.replicate (FileSlice.maxLineChars + 10) "x"
            let slice = FileSlice.ofContent (long + "\nshort") None None
            let first = (slice.Text.Split '\n').[0]
            Expect.equal first.Length (2 + FileSlice.maxLineChars + 1) "number, tab, the cap, and the mark"
            Expect.isTrue (first.EndsWith "…") "the cut is marked"
        }

        test "an empty file is said to be empty rather than shown as nothing" {
            Expect.equal (FileSlice.render "f" (FileSlice.ofContent "" None None)) "f is empty" "one sentence"
        }

        // The tool over the capability: the path goes through untouched, in the sandbox
        // named, and the answer is the rendered window.
        testCaseAsync "read_file asks the named sandbox for the path as given" <|
            async {
                let read, asked = readingFiles (Map.ofList [ "src/Program.fs", "one\ntwo" ])
                let! answer = read """{"path":"src/Program.fs","sandbox":"dev"}"""
                Expect.equal (List.ofSeq asked |> List.map snd) [ "src/Program.fs" ] "the path is the sandbox's business, not rewritten here"
                Expect.equal (fst (Seq.head asked) |> SandboxRef.render) "dev" "in the sandbox named"
                let text = (expect answer).Text
                Expect.stringContains text "lines 1-2 of 2" "the bounds"
                Expect.stringContains text "1\tone\n2\ttwo" "and the numbered lines"
            }

        testCaseAsync "read_file without a sandbox reads the default one" <|
            async {
                let read, asked = readingFiles (Map.ofList [ "f", "x" ])
                let! _ = read """{"path":"f"}"""
                Expect.equal (fst (Seq.head asked)) SandboxRef.defaultRef "the sandbox every terminal starts in"
            }

        // A file that is not there is an ANSWER the model reads and acts on, not a protocol
        // error it would retry another way.
        testCaseAsync "a missing file is told to the model in the sandbox's words" <|
            async {
                let read, _ = readingFiles Map.empty
                let! answer = read """{"path":"nope.fs"}"""
                let text = (expect answer).Text
                Expect.stringContains text "could not read nope.fs" "which file"
                Expect.stringContains text "No such file" "and why, as the sandbox said it"
            }

        test "read_file declares itself read-only" {
            let registry = AgentTools.registry AgentCapabilities.none
            let tool = registry.Tools |> List.find (fun t -> t.Name = "read_file")
            Expect.isTrue tool.ReadOnly "MCP's own readOnlyHint: this is a look, not an act"
        }
    ]

let private editTests =
    testList "edit_file" [

        // The agent CLI's own edit semantics, pinned one invariant at a time: the model's
        // habits are tuned to them, and an edit that silently took the first of three matches
        // is the sed footgun under a new name.
        test "one match is replaced, and the line counts say what moved" {
            let edited = FileEdit.apply "a\nb\nc" "b" "x\ny" false |> expect
            Expect.equal edited.Content "a\nx\ny\nc" "the one occurrence"
            Expect.equal edited.Replaced 1 "once"
            Expect.equal (edited.LinesRemoved, edited.LinesAdded) (1, 2) "−1 +2"
        }

        test "several matches are refused unless every one was meant" {
            match FileEdit.apply "b b b" "b" "x" false with
            | Error (EditFailure.Ambiguous 3) -> ()
            | other -> failwithf "expected an ambiguity naming three, got %A" other
        }

        test "replace_all changes every match and counts them" {
            let edited = FileEdit.apply "b\nb\nb" "b" "x" true |> expect
            Expect.equal edited.Content "x\nx\nx" "all three"
            Expect.equal edited.Replaced 3 "counted"
            Expect.equal (edited.LinesRemoved, edited.LinesAdded) (3, 3) "over every replacement"
        }

        test "text that is not there is a miss the model is told to re-read for" {
            Expect.equal (FileEdit.apply "abc" "zzz" "y" false) (Error EditFailure.NotFound) "not found"
            Expect.stringContains (FileEdit.describe "f" EditFailure.NotFound) "Read the file again" "and the next move is named"
        }

        test "an edit that changes nothing is refused rather than counted as done" {
            Expect.equal (FileEdit.apply "abc" "b" "b" false) (Error EditFailure.NoChange) "same text both sides"
        }

        test "an empty old_string is pointed at write_file" {
            Expect.equal (FileEdit.apply "abc" "" "x" false) (Error EditFailure.EmptyOld) "matches everywhere and nowhere"
            Expect.stringContains (FileEdit.describe "f" EditFailure.EmptyOld) "write_file" "the verb that creates"
        }

        // The classifier reads the summary before the file is touched, so it is computed from
        // the two texts and names the file — never the texts, which for a write is the file.
        test "the summary names the file and the size of the change, not the text" {
            let summary = FileEdit.summary "src/A.fs" "one\ntwo" "three" false
            Expect.equal summary "edit_file src/A.fs −2 +1" "file and counts"
            Expect.stringContains (FileEdit.summary "f" "a" "b" true) "everywhere" "replace_all is said"
            Expect.equal (FileEdit.writeSummary "f" "a\nb\nc\n") "write_file f (3 lines)" "a write says how much"
        }

        test "edit_file and write_file are declared, and are not read-only" {
            let registry = AgentTools.registry AgentCapabilities.none
            for name in [ "edit_file"; "write_file" ] do
                let tool = registry.Tools |> List.find (fun t -> t.Name = name)
                Expect.isFalse tool.ReadOnly (name + " is an act")
        }
    ]

/// A registry whose plan mode starts as given and whose `write_file` remembers each path it
/// was asked to write.
let private planningRegistry (initially: bool) =
    let planning = ref initially
    let written = ResizeArray<string> ()
    let registry =
        AgentTools.registry
            { AgentCapabilities.none with
                Planning =
                  { PlanningCapabilities.Set = fun on -> async { planning.Value <- on; return Ok () }
                    PlanningCapabilities.IsOn = fun () -> async { return planning.Value } }
                Files =
                  { AgentCapabilities.none.Files with
                      Write = fun _ path _ -> async { written.Add path; return Error "not written in a test" } } }
    registry, planning, written

let private writeCall = call "yession" "write_file" """{"path":"a.txt","content":"x"}"""

/// A registry whose task list starts empty and keeps every batch it accepts, as the session's
/// log does.
let private tasksRegistry () =
    let tasks = ref Yession.Domain.Tasks.TaskList.empty
    let registry =
        AgentTools.registry
            { AgentCapabilities.none with
                Tasks =
                  { TaskCapabilities.Update =
                      fun operations ->
                          async {
                              match Yession.Domain.Tasks.TaskList.apply operations tasks.Value with
                              | Ok next ->
                                  tasks.Value <- next
                                  return Ok next
                              | Error reason -> return Error (reason, tasks.Value)
                          } } }
    registry, tasks

let private updateTasks (registry: ToolRegistry) (operations: string) =
    async {
        match! registry.Invoke (call "yession" AgentTools.ToolName.UpdateTasks (sprintf """{"operations":%s}""" operations)) with
        | Ok answer -> return answer.Text
        | Error e -> return failwith e
    }

let private taskTests =
    testList "the task list tool" [

        testCaseAsync "a batch adds, starts and finishes tasks, and the answer numbers them" <|
            async {
                let registry, tasks = tasksRegistry ()
                let! _ =
                    updateTasks
                        registry
                        """[{"add":"Read the code","status":"active"},{"add":"Run the tests","active_form":"Running the tests","description":"The whole suite passes."}]"""
                let! answer = updateTasks registry """[{"update":1,"status":"done"},{"update":2,"status":"active"}]"""
                let progress = Yession.Domain.Tasks.TaskList.progress tasks.Value
                Expect.equal (progress.Done, progress.Total) (1, 2) "one of two done"
                Expect.stringContains answer "2. [active] Run the tests" "the answer names the task in hand by its number"
                Expect.stringContains answer "The whole suite passes." "and says what it covers"
            }

        testCaseAsync "a refused batch changes nothing and shows the list as it stands" <|
            async {
                let registry, tasks = tasksRegistry ()
                let! _ = updateTasks registry """[{"add":"Read the code"}]"""
                let! answer = updateTasks registry """[{"update":1,"status":"done"},{"remove":9}]"""
                Expect.stringContains answer "REFUSED" "it says it was refused"
                Expect.stringContains answer "1. [pending] Read the code" "and shows the list it would have changed"
                Expect.equal (Yession.Domain.Tasks.TaskList.progress tasks.Value).Done 0 "task 1 is not done"
            }

        testCaseAsync "an operation that names no verb, or two, is refused before the list is read" <|
            async {
                let registry, _ = tasksRegistry ()
                let! answer = updateTasks registry """[{"add":"a","remove":1}]"""
                Expect.stringContains answer "exactly one of add, update or remove" "it says what an operation is"
            }

        test "the turn context and the answer show the list in one form" {
            let tasks =
                Yession.Domain.Tasks.TaskList.empty
                |> Yession.Domain.Tasks.TaskList.apply
                    [ Yession.Domain.Tasks.TaskOperation.Add
                        { Yession.Domain.Tasks.TaskAdded.Subject = "Ship it"
                          Yession.Domain.Tasks.TaskAdded.ActiveForm = None
                          Yession.Domain.Tasks.TaskAdded.Description = Some "It is on master."
                          Yession.Domain.Tasks.TaskAdded.Stage = Yession.Domain.Tasks.TaskStage.Done
                          Yession.Domain.Tasks.TaskAdded.Place = None } ]
                |> Result.defaultValue Yession.Domain.Tasks.TaskList.empty
            let text = AgentTools.TaskText.list tasks
            Expect.stringContains text "1. [done] Ship it" "a done task by its subject"
            Expect.isFalse (text.Contains "It is on master.") "and without its description"
        }
    ]

let private planTests =
    testList "plan mode" [

        test "a session that never changed plan mode is not planning" {
            Expect.isFalse (Planning.ofEvents []) "plan mode starts off"
        }

        test "the last change of plan mode is the state" {
            let events =
                [ SessionEvent.PlanningChanged { Planning = true }
                  SessionEvent.PlanningChanged { Planning = false }
                  SessionEvent.PlanningChanged { Planning = true } ]
            Expect.isTrue (Planning.ofEvents events) "the last change wins"
        }

        testCaseAsync "enter_plan_mode turns plan mode on" <|
            async {
                let registry, planning, _ = planningRegistry false
                let! _ = registry.Invoke (call "yession" "enter_plan_mode" "{}")
                Expect.isTrue planning.Value "the agent switched it on itself"
            }

        testCaseAsync "exit_plan_mode turns plan mode off" <|
            async {
                let registry, planning, _ = planningRegistry true
                let! _ = registry.Invoke (call "yession" "exit_plan_mode" "{}")
                Expect.isFalse planning.Value "the agent switched it off itself"
            }

        // The switch and the refusal in one turn: a turn that enters plan mode and then
        // writes must not write, though its context was built before the switch.
        testCaseAsync "a write after enter_plan_mode in the same turn does not reach the file" <|
            async {
                let registry, _, written = planningRegistry false
                let! _ = registry.Invoke (call "yession" "enter_plan_mode" "{}")
                let! _ = registry.Invoke writeCall
                Expect.isEmpty written "plan mode refused the write before it ran"
            }

        testCaseAsync "a write refused by plan mode names the way out" <|
            async {
                let registry, _, _ = planningRegistry true
                match! registry.Invoke writeCall with
                | Error e -> failwith e
                | Ok answer -> Expect.stringContains answer.Text "exit_plan_mode" "the refusal says how the work starts"
            }

        testCaseAsync "a write with plan mode off reaches the file" <|
            async {
                let registry, _, written = planningRegistry false
                let! _ = registry.Invoke writeCall
                Expect.equal (List.ofSeq written) [ "a.txt" ] "the gate lets it through"
            }
    ]

/// `search_files`/`find_files` against a capability that answers with exactly these lines
/// and remembers what it was asked.
let private searching (answer: string) =
    let asked = ResizeArray<string * string option * string option> ()
    let found = ResizeArray<string * string option> ()
    let registry =
        AgentTools.registry
            { AgentCapabilities.none with
                Files =
                    { AgentCapabilities.none.Files with
                        Search =
                          fun _ pattern path glob ->
                              async {
                                  asked.Add ((pattern, path, glob))
                                  return Ok answer
                              }
                        Find =
                          fun _ glob path ->
                              async {
                                  found.Add ((glob, path))
                                  return Ok answer
                              } } }
    (fun name (args: string) -> registry.Invoke (call "yession" name args)), asked, found

let private searchTests =
    testList "search_files and find_files" [

        test "hits past the cap are cut, and the cut is said" {
            let raw = List.init (FileHits.cap + 5) (sprintf "f:%d:x") |> String.concat "\n"
            let said = FileHits.render "nothing" raw
            Expect.equal ((said.Split '\n').Length) (FileHits.cap + 1) "the cap, plus the closing line"
            Expect.stringContains said "5 more not shown" "how many were cut"
        }

        test "no hits is a sentence, not an empty answer" {
            Expect.equal (FileHits.render "nothing matches x" "\n") "nothing matches x" "the caller's own sentence"
        }

        test "hits within the cap arrive whole, blank lines dropped" {
            Expect.equal (FileHits.render "nothing" "a:1:x\n\nb:2:y\n") "a:1:x\nb:2:y" "the sandbox's lines"
        }

        testCaseAsync "search_files passes the pattern, place and glob through as given" <|
            async {
                let invoke, asked, _ = searching "src/A.fs:3:let x"
                let! answer = invoke "search_files" """{"pattern":"let (x|y)","path":"src","glob":"*.fs"}"""
                Expect.equal (List.ofSeq asked) [ "let (x|y)", Some "src", Some "*.fs" ] "untouched"
                Expect.equal (expect answer).Text "src/A.fs:3:let x" "and the hits come back"
            }

        testCaseAsync "search_files without a place or glob asks for everything under where terminals start" <|
            async {
                let invoke, asked, _ = searching ""
                let! answer = invoke "search_files" """{"pattern":"zzz"}"""
                Expect.equal (List.ofSeq asked) [ "zzz", None, None ] "absence is absence, not an empty string"
                Expect.stringContains (expect answer).Text "nothing matches zzz" "and no hit is said as such"
            }

        testCaseAsync "find_files passes the glob and place through as given" <|
            async {
                let invoke, _, found = searching "a/B.fs\nc/D.fs"
                let! answer = invoke "find_files" """{"glob":"*.fs","path":"src"}"""
                Expect.equal (List.ofSeq found) [ "*.fs", Some "src" ] "untouched"
                Expect.equal (expect answer).Text "a/B.fs\nc/D.fs" "one path per line"
            }

        test "both declare themselves read-only" {
            let registry = AgentTools.registry AgentCapabilities.none
            for name in [ "search_files"; "find_files" ] do
                Expect.isTrue (registry.Tools |> List.find (fun t -> t.Name = name)).ReadOnly (name + " is a look")
        }
    ]

/// `read_artifact` over a store that answers with `content` for any address.
let private readingArtifacts (content: FileContent) =
    let asked = ResizeArray<ContentRef> ()
    let registry =
        AgentTools.registry
            { AgentCapabilities.none with
                Artifacts =
                    { AgentCapabilities.none.Artifacts with
                        ArtifactCapabilities.Read =
                          fun ref ->
                              async {
                                  asked.Add ref
                                  return Ok content
                              } } }
    (fun (args: string) -> registry.Invoke (call "yession" "read_artifact" args)), asked

let private artifactReadTests =
    testList "read_artifact" [

        // What makes this verb worth having beside `read_file`: an agent can look at the
        // picture it shared. `read_file` reads a sandbox, and the store is not in one, so
        // before this the only way to see a shared picture was to still have the original.
        testCaseAsync "a shared picture comes back as the picture" <|
            async {
                let image = ToolImage.ofBase64 onePixelPng |> expect
                let read, _ = readingArtifacts (FileContent.Image image)
                match! read """{"artifact":"file:///artifacts/shot.png"}""" with
                | Error e -> failwith e
                | Ok answer -> Expect.equal answer.Image (Some image) "the model is shown it"
            }

        // The other half of `read_file`'s sentence, and the reason they are two verbs: an
        // agent reading a picture has to know which of the two it is looking at, and the
        // answer is the only thing in front of it at the time.
        testCaseAsync "a shared picture is said to be one the people here can already see" <|
            async {
                let read, _ = readingArtifacts (FileContent.Image (ToolImage.ofBase64 onePixelPng |> expect))
                match! read """{"artifact":"file:///artifacts/shot.png"}""" with
                | Error e -> failwith e
                | Ok answer ->
                    Expect.stringContains answer.Text "shared" "it says the picture is shared"
                    Expect.isFalse (answer.Text.Contains "share_artifact") "and never asks for it to be shared again"
            }

        testCaseAsync "an address is taken in any spelling a reader has seen" <|
            async {
                let read, asked = readingArtifacts (FileContent.Text "a report")
                for spelling in [ "file:///artifacts/notes.md"; "/artifacts/notes.md"; "artifacts/notes.md" ] do
                    match! read (sprintf """{"artifact":"%s"}""" spelling) with
                    | Error e -> failwith e
                    | Ok _ -> ()
                Expect.equal
                    (asked |> Seq.map ContentRef.value |> List.ofSeq)
                    [ "artifacts/notes.md"; "artifacts/notes.md"; "artifacts/notes.md" ]
                    "all three mean the one path, so the store is asked one question"
            }

        testCaseAsync "a path that is not an address is refused before the store is asked" <|
            async {
                let read, asked = readingArtifacts (FileContent.Text "a report")
                match! read """{"artifact":"../../etc/passwd"}""" with
                | Error e -> failwith e
                | Ok answer -> Expect.isTrue (answer.Text.Contains "content path") "the refusal says what a content path is"
                Expect.isEmpty asked "and nothing was looked for"
            }

        test "read_artifact declares itself read-only" {
            let registry = AgentTools.registry AgentCapabilities.none
            let tool = registry.Tools |> List.find (fun t -> t.Name = "read_artifact")
            Expect.isTrue tool.ReadOnly "reading what is already shared changes nothing, and passes no gate"
        }
    ]

/// `read_conversation`: the agent's way to the words that an account stands in place of. What
/// an answer holds is `ConversationRecord`'s (pinned in `Compacting.fs`). Here, that the tool
/// asks the record of this turn's capability, with the arguments it was called with.
let private conversationTests =
    let said (n: int64) (body: string) : Yession.Domain.Chat.ConversationItem =
        { MessageId = MessageId.create (sprintf "m-%d" n) |> expect
          Author = ActorRef.Agent
          Content = Yession.Domain.Chat.ItemContent.Message body
          Status = Yession.Domain.Chat.ConversationItemStatus.Complete
          Offset = EventOffset.create n |> expect
          Woke = None
          CausedBy = None }
    let registry =
        AgentTools.registry
            { AgentCapabilities.none with
                Conversation =
                  { ConversationCapabilities.Read =
                      fun () -> async { return Attribution.empty, [ said 3L "the staging database is db-7"; said 8L "the tests passed" ] } } }
    let answerTo (arguments: string) =
        async {
            match! registry.Invoke (call "yession" "read_conversation" arguments) with
            | Ok answer -> return answer.Text
            | Error reason -> return failwithf "read_conversation refused: %s" reason
        }
    testList "read_conversation" [
        testCaseAsync "with no arguments it answers the conversation of this session" <|
            async {
                let! answer = answerTo "{}"
                Expect.stringContains answer "the staging database is db-7" "word for word, from the record"
            }

        testCaseAsync "it searches for the words it was given" <|
            async {
                let! answer = answerTo """{"search":"passed"}"""
                Expect.isFalse (answer.Contains "db-7") "only the item that holds them"
            }

        testCaseAsync "it answers only what came before the item it was given" <|
            async {
                let! answer = answerTo """{"before":8}"""
                Expect.isFalse (answer.Contains "the tests passed") "the item named, and what follows it, stay out"
            }

        testCaseAsync "it answers one item whole when it is given the number of one" <|
            async {
                let! answer = answerTo """{"item":3}"""
                Expect.equal answer "Item #3, whole:\nagent: the staging database is db-7" "that item and no other"
            }
    ]

let tests = testList "Tools" [ registryTests; sessionTests; fileTests; artifactReadTests; editTests; planTests; taskTests; conversationTests; searchTests; auditTests ]
