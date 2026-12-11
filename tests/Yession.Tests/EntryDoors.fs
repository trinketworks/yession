module Yession.Tests.EntryDoors

// The door of a session: the socket through which a program on the host runs one command in
// one sandbox (`EntryDoor`), the bytes on that socket (`EntryWire`), the bin that dials it
// (`yession-enter`, `app/Enter.fs`), and the record of each entry (`SandboxEntered`,
// `SandboxLeft`, `EntryProjection`).
//
// `wireTests` start nothing. `doorTests` listen on a real socket, run the real bin as a child
// process, and run real commands on the host backend.

open System
open Fable.NodeExtras
open Fable.Pyxpecto
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Sandboxes
open Yession.App.Codecs
open Yession.Session
open Yession.Host
open Yession.Tests.Support

// --- the wire ---------------------------------------------------------------------------------

/// A frame as a value that two runtimes compare in the same way: its name, its bytes and its
/// code.
let private shown (frame: EntryWire.Frame) : string * byte list * int =
    match frame with
    | EntryWire.Frame.Input bytes -> "input", List.ofArray bytes, 0
    | EntryWire.Frame.InputClosed -> "input-closed", [], 0
    | EntryWire.Frame.Output bytes -> "output", List.ofArray bytes, 0
    | EntryWire.Frame.ErrorOutput bytes -> "error-output", List.ofArray bytes, 0
    | EntryWire.Frame.Exited code -> "exited", [], code

/// Read chunks as frames, from an empty reader. The answer is the frames, and the count of
/// bytes that the reader holds at the end.
let private readAll (chunks: byte [] list) : Result<(string * byte list * int) list * int, string> =
    chunks
    |> List.fold
        (fun state chunk ->
            state
            |> Result.bind (fun (frames, reader) ->
                EntryWire.FrameReader.feed reader chunk
                |> Result.map (fun (more, next) -> frames @ List.map shown more, next)))
        (Ok ([], EntryWire.FrameReader.empty))
    |> Result.map (fun (frames, reader) -> frames, EntryWire.FrameReader.held reader)

let private someFrames : EntryWire.Frame list =
    [ EntryWire.Frame.Input bytesThatTextChanges
      EntryWire.Frame.InputClosed
      EntryWire.Frame.Output [| 0uy; 255uy; 10uy |]
      EntryWire.Frame.ErrorOutput (EntryWire.bytesOf "no such file\n")
      EntryWire.Frame.Exited 7 ]

let private aHello : EntryWire.Hello =
    { ToSandbox = "octo/hello:dev"; AsSubject = "ada"; Claims = None; Label = "ssh"; Argv = [ "/run/yession-ssh/serve"; "-e" ]; Bare = false; Offer = None }

let private parsedOptions (options: string list) : Cli.Parsed =
    match Cli.outcome EntryWire.enterSpec "test" (Array.ofList options) with
    | Cli.Outcome.Proceed parsed -> parsed
    | Cli.Outcome.Answered text -> failwithf "the command line was answered: %s" text
    | Cli.Outcome.Refused complaint -> failwithf "the command line was refused: %s" complaint

let private sessionId : SessionId = SessionId.create "S1" |> expect

let private entry (name: string) : EntryId = EntryId.create name |> expect

let private dev : SandboxRef = SandboxRef.parse "octo/hello:dev" |> expect

let private entered (name: string) (sandbox: SandboxRef) : SessionEvent =
    SessionEvent.SandboxEntered
        { SandboxEntered.Entry = entry name
          SandboxEntered.EnteredSandbox = sandbox
          SandboxEntered.EnteredAs = "ada"
          SandboxEntered.ViaLabel = "ssh"
          SandboxEntered.EnteredCommand = [ "/run/yession-ssh/serve" ]
          SandboxEntered.EnteredClaims = None
          SandboxEntered.AllowedBy = EntryAllowance.NoPolicy }

let private left (name: string) : SessionEvent =
    SessionEvent.SandboxLeft
        { SandboxLeft.LeftEntry = entry name
          SandboxLeft.ExitCode = Some 0
          SandboxLeft.EndedBecause = "the command ended" }

let private wayOffered (sandbox: SandboxRef) (label: string) (address: string) : SessionEvent =
    SessionEvent.SandboxWayOffered
        { SandboxWayOffered.WayTo = sandbox
          SandboxWayOffered.WayVia = label
          SandboxWayOffered.WayAddress = address }

let private wayWithdrawn (sandbox: SandboxRef) (label: string) : SessionEvent =
    SessionEvent.SandboxWayWithdrawn
        { SandboxWayWithdrawn.WithdrawnTo = sandbox
          SandboxWayWithdrawn.WithdrawnVia = label }

let private folded (events: SessionEvent list) : EntryProjection =
    events |> List.fold (fun proj event -> EntryProjection.applyEvent proj (DateTimeOffset (2026, 11, 22, 10, 30, 0, TimeSpan.Zero)) event) EntryProjection.empty

let private envelopeOf (event: SessionEvent) : EventEnvelope<SessionEvent> =
    { EventId = EventId.fresh ()
      SessionId = sessionId
      Offset = EventOffset.zero
      Actor = ActorRef.Session
      Timestamp = DateTimeOffset (2026, 11, 22, 10, 30, 0, TimeSpan.FromHours 10.0)
      Event = event }

let wireTests =
    testList "The entry wire" [

        testCase "each frame reads back as it was written" <| fun () ->
            let written = someFrames |> List.map EntryWire.frame
            Expect.equal (readAll written) (Ok (List.map shown someFrames, 0)) "the frames, and nothing held"

        testCase "frames that chunks cut at each byte read back whole" <| fun () ->
            let bytes = someFrames |> List.map EntryWire.frame |> Array.concat
            let chunks = bytes |> Array.chunkBySize 1 |> List.ofArray
            Expect.equal (readAll chunks) (Ok (List.map shown someFrames, 0)) "the frames, and nothing held"

        testCase "the start of a frame waits in the reader" <| fun () ->
            let bytes = EntryWire.frame (EntryWire.Frame.Output [| 1uy; 2uy; 3uy |])
            Expect.equal (readAll [ bytes.[.. 5] ]) (Ok ([], 6)) "no frame yet, and the six bytes held"

        testCase "a frame that says it is longer than the limit is refused" <| fun () ->
            let length = EntryWire.maxPayload + 1
            let header : byte [] =
                [| 2uy; byte ((length >>> 24) &&& 0xFF); byte ((length >>> 16) &&& 0xFF); byte ((length >>> 8) &&& 0xFF); byte (length &&& 0xFF) |]
            Expect.isError (readAll [ header ]) "a length past the limit"

        testCase "a frame of a type that the wire does not have is refused" <| fun () ->
            Expect.isError (readAll [ [| 9uy; 0uy; 0uy; 0uy; 0uy |] ]) "type 9"

        testCase "a chunk longer than one piece goes in more than one frame" <| fun () ->
            let chunk : byte [] = Array.zeroCreate (EntryWire.pieceSize + 1)
            let lengths = EntryWire.pieces chunk |> List.map (fun piece -> piece.Length)
            Expect.equal lengths [ EntryWire.pieceSize; 1 ] "one full piece, and the rest"

        testCase "the first line reads back as it was written" <| fun () ->
            Expect.equal (EntryWire.readHello (EntryWire.hello aHello)) (Ok aHello) "a round trip"

        testCase "a first line of a later version is refused, and the refusal names the two versions" <| fun () ->
            match EntryWire.readHello """{"v":2,"door":"x"}""" with
            | Ok read -> failwithf "version 2 was read: %A" read
            | Error reason -> Expect.isTrue (reason.Contains "version 2" && reason.Contains "version 1") reason

        testCase "the answer that admits reads back" <| fun () ->
            Expect.equal (EntryWire.readAnswer (EntryWire.answer EntryWire.Answer.Admitted)) (Ok EntryWire.Answer.Admitted) "a round trip"

        testCase "the answer that refuses reads back with its reason" <| fun () ->
            let refused = EntryWire.Answer.Refused "The sandbox 'dev' does not run now."
            Expect.equal (EntryWire.readAnswer (EntryWire.answer refused)) (Ok refused) "a round trip"

        testCase "a line that two chunks cut is one line, and the bytes after it stay" <| fun () ->
            let all = EntryWire.bytesOf "{\"ok\":true}\nrest"
            let first =
                match EntryWire.line (Array.zeroCreate 0) all.[.. 3] with
                | EntryWire.Line.Partial soFar -> soFar
                | other -> failwithf "four bytes with no line feed were %A" other
            match EntryWire.line first all.[4 ..] with
            | EntryWire.Line.Whole (text, rest) ->
                Expect.equal (text, List.ofArray rest) ("{\"ok\":true}", List.ofArray (EntryWire.bytesOf "rest")) "the line, and what came after it"
            | other -> failwithf "the line did not end: %A" other

        testCase "bytes past the limit with no line feed are not a line" <| fun () ->
            let chunk : byte [] = Array.create (EntryWire.maxLine + 1) 120uy
            match EntryWire.line (Array.zeroCreate 0) chunk with
            | EntryWire.Line.TooLong -> ()
            | other -> failwithf "a line with no end was %A" other

        testCase "the last word before the two dashes is the sandbox" <| fun () ->
            Expect.equal
                (EntryWire.words [ "--door"; "/run/d.sock"; "--as"; "ada"; "--via"; "ssh"; "dev"; "--"; "cat"; "-n" ])
                ([ "--door"; "/run/d.sock"; "--as"; "ada"; "--via"; "ssh" ], Some "dev", [ "cat"; "-n" ])
                "the options, the sandbox and the command"

        testCase "the value of an option is not the sandbox" <| fun () ->
            Expect.equal
                (EntryWire.words [ "--as"; "ada"; "--via"; "ssh"; "--door"; "/run/d.sock"; "--"; "cat" ])
                ([ "--as"; "ada"; "--via"; "ssh"; "--door"; "/run/d.sock" ], None, [ "cat" ])
                "no sandbox"

        testCase "a whole command line gives the request" <| fun () ->
            let parsed = parsedOptions [ "--door"; "/run/d.sock"; "--as"; "ada"; "--via"; "ssh" ]
            Expect.equal
                (EntryWire.enterRequest parsed (Some "octo/hello:dev") [ "/run/yession-ssh/serve"; "-e" ])
                (Ok { EntryWire.EnterRequest.DoorPath = "/run/d.sock"; EntryWire.EnterRequest.Request = aHello })
                "the door and the first line"

        testCase "a command line with --bare asks for a bare start" <| fun () ->
            let parsed = parsedOptions [ "--door"; "/run/d.sock"; "--as"; "ada"; "--via"; "ssh"; "--bare" ]
            Expect.equal
                (EntryWire.enterRequest parsed (Some "octo/hello:dev") [ "/run/yession-ssh/serve"; "-e" ])
                (Ok
                    { EntryWire.EnterRequest.DoorPath = "/run/d.sock"
                      EntryWire.EnterRequest.Request = { aHello with Bare = true } })
                "the same first line, bare"

        testCase "a bare first line reads back as it was written" <| fun () ->
            let bare = { aHello with Bare = true }
            Expect.equal (EntryWire.readHello (EntryWire.hello bare)) (Ok bare) "a round trip"

        testCase "a first line that is not bare is the line of an earlier build" <| fun () ->
            // A session of an earlier build reads the line of this build, and the reverse.
            Expect.isFalse ((EntryWire.hello aHello).Contains "bare") "no field for the ordinary start"

        testCase "a bare first line starts its command with no entrypoint before it" <| fun () ->
            Expect.equal
                (EntryDoor.request { aHello with Bare = true } |> Result.map (fun (_, exec) -> exec.Via))
                (Ok Direct)
                "bare"

        testCase "a command line with --offer and no command offers a way" <| fun () ->
            let line = [ "--door"; "/run/d.sock"; "--as"; "follow"; "--via"; "ssh"; "--offer"; "ssh -p 22005 root@host"; "octo/hello:dev" ]
            let options, sandbox, command = EntryWire.words line
            Expect.equal (sandbox, command) (Some "octo/hello:dev", []) "the sandbox is the last word, and no command follows"
            Expect.equal
                (EntryWire.enterRequest (parsedOptions options) sandbox command |> Result.map (fun asked -> asked.Request.Offer, asked.Request.Argv))
                (Ok (Some "ssh -p 22005 root@host", []))
                "the address, and no command"

        testCase "a command line with --offer and a command is refused" <| fun () ->
            let parsed = parsedOptions [ "--door"; "/run/d.sock"; "--as"; "follow"; "--via"; "ssh"; "--offer"; "ssh host" ]
            Expect.isError (EntryWire.enterRequest parsed (Some "dev") [ "cat" ]) "an offer runs no command"

        testCase "a first line that offers a way reads back as it was written" <| fun () ->
            let offering = { aHello with Argv = []; Offer = Some "ssh -p 22005 root@host" }
            Expect.equal (EntryWire.readHello (EntryWire.hello offering)) (Ok offering) "a round trip"

        testCase "an offer gives the sandbox, the label and the address" <| fun () ->
            Expect.equal
                (EntryDoor.offer { aHello with Argv = [] } " ssh -p 22005 root@host ")
                (Ok (dev, "ssh", "ssh -p 22005 root@host"))
                "with no space at the ends"

        testCase "an offer with an address of more than one line is refused" <| fun () ->
            Expect.isError (EntryDoor.offer { aHello with Argv = [] } "ssh host\nrm") "one line of text"

        testCase "an offer with a command is refused" <| fun () ->
            Expect.isError (EntryDoor.offer aHello "ssh host") "an offer runs no command"

        testCase "a way is open to its sandbox from its offer" <| fun () ->
            let proj = [ wayOffered dev "ssh" "ssh -p 1 root@host" ] |> List.fold WayProjection.applyEvent WayProjection.empty
            Expect.equal
                (WayProjection.openTo dev proj |> List.map (fun way -> way.OpenWayVia, way.OpenWayAddress))
                [ "ssh", "ssh -p 1 root@host" ]
                "one way, with its label and its address"
            Expect.equal (WayProjection.openTo SandboxRef.defaultRef proj) [] "and none to another sandbox"

        testCase "a second offer of a way replaces its address" <| fun () ->
            let proj =
                [ wayOffered dev "ssh" "ssh -p 1 root@host"; wayOffered dev "ssh" "ssh -p 2 root@host" ]
                |> List.fold WayProjection.applyEvent WayProjection.empty
            Expect.equal (WayProjection.openTo dev proj |> List.map (fun way -> way.OpenWayAddress)) [ "ssh -p 2 root@host" ] "one way"

        testCase "a way that the deployment took back is not open" <| fun () ->
            let proj =
                [ wayOffered dev "ssh" "ssh -p 1 root@host"; wayWithdrawn dev "ssh"; wayWithdrawn dev "ssh" ]
                |> List.fold WayProjection.applyEvent WayProjection.empty
            Expect.equal proj.OpenWays [] "no way, and a second withdrawal changes nothing"

        testCase "a session that starts withdraws each way that the log holds open" <| fun () ->
            let proj = [ wayOffered dev "ssh" "ssh -p 1 root@host" ] |> List.fold WayProjection.applyEvent WayProjection.empty
            Expect.equal (WayProjection.withdrawingAll proj) [ wayWithdrawn dev "ssh" ] "one withdrawal"

        testCase "the offer of a way reads back from the log" <| fun () ->
            let original = envelopeOf (wayOffered dev "ssh" "ssh -p 22005 root@host")
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "a round trip"

        testCase "the withdrawal of a way reads back from the log" <| fun () ->
            let original = envelopeOf (wayWithdrawn dev "ssh")
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "a round trip"

        testCase "a command line with no command is refused" <| fun () ->
            let parsed = parsedOptions [ "--door"; "/run/d.sock"; "--as"; "ada"; "--via"; "ssh" ]
            Expect.isError (EntryWire.enterRequest parsed (Some "dev") []) "nothing after the two dashes"

        testCase "a command line with no door is refused" <| fun () ->
            let parsed = parsedOptions [ "--as"; "ada"; "--via"; "ssh" ]
            Expect.isError (EntryWire.enterRequest parsed (Some "dev") [ "cat" ]) "no --door"

        testCase "the socket of a door is the session id in the directory" <| fun () ->
            Expect.equal (DoorPlace.socket 108 "/var/lib/yession" "/run/yession/doors/" sessionId) (Ok "/run/yession/doors/S1.sock") "the path"

        testCase "a relative directory holds no door" <| fun () ->
            Expect.isError (DoorPlace.socket 108 "/var/lib/yession" "doors" sessionId) "a relative path"

        testCase "a directory in the data directory holds no door" <| fun () ->
            Expect.isError (DoorPlace.socket 108 "/var/lib/yession" "/var/lib/yession/doors" sessionId) "in the data directory"

        testCase "a directory beside the data directory holds a door" <| fun () ->
            Expect.isOk (DoorPlace.socket 108 "/var/lib/yession" "/var/lib/yession-doors" sessionId) "the name starts the same, and the path is not in it"

        testCase "a socket path that the platform cannot bind holds no door" <| fun () ->
            // 104 bytes with the byte that ends it: 103 at most. This path is 103 + 1.
            let directory = "/" + String.replicate (104 - "/S1.sock".Length - 1) "d"
            Expect.isError (DoorPlace.socket 104 "/var/lib/yession" directory sessionId) "one byte too long"

        testCase "the longest socket path that the platform binds holds a door" <| fun () ->
            let directory = "/" + String.replicate (103 - "/S1.sock".Length - 1) "d"
            Expect.isOk (DoorPlace.socket 104 "/var/lib/yession" directory sessionId) "103 bytes"

        testCase "a first line with an empty command is refused" <| fun () ->
            Expect.isError (EntryDoor.request { aHello with Argv = [] }) "no command"

        testCase "a first line whose sandbox is not a name is refused" <| fun () ->
            Expect.isError (EntryDoor.request { aHello with ToSandbox = "a:b:c" }) "not a sandbox"

        testCase "a first line with a subject past the limit is refused" <| fun () ->
            Expect.isError (EntryDoor.request { aHello with AsSubject = String.replicate 129 "a" }) "129 characters"

        testCase "a first line starts its command behind the entrypoint of the sandbox" <| fun () ->
            Expect.equal
                (EntryDoor.request aHello)
                (Ok (dev, { Executable = "/run/yession-ssh/serve"; Arguments = [ "-e" ]; Env = Map.empty; WorkingDirectory = None; Via = Entrypoint }))
                "the sandbox and the command"

        testCase "a command that ends gives its code to the record and to the caller" <| fun () ->
            Expect.equal (EntryDoor.ending false (SandboxExited 7)) (Some 7, "the command ended", 7, None) "code 7"

        testCase "a caller that closed the door has no code in the record" <| fun () ->
            let recorded, reason, _, _ = EntryDoor.ending true (SandboxExited -1)
            Expect.equal (recorded, reason) (None, "the caller closed the door") "no code, and the reason"

        testCase "a command that a signal ended gives the caller the code for no code" <| fun () ->
            let _, _, code, _ = EntryDoor.ending false (SandboxSignalled "SIGTERM")
            Expect.equal code EntryWire.ExitCode.noCode "255"

        testCase "an entry is open in its sandbox from its start" <| fun () ->
            let proj = folded [ entered "e1" dev ]
            Expect.equal (EntryProjection.openIn dev proj |> List.map (fun held -> held.OpenSubject, held.OpenVia)) [ "ada", "ssh" ] "one entry, with who and how"

        testCase "an entry is not open after its end" <| fun () ->
            Expect.isFalse (EntryProjection.anyOpen (folded [ entered "e1" dev; left "e1" ])) "no entry"

        testCase "an entry in one sandbox is not open in another" <| fun () ->
            let proj = folded [ entered "e1" dev ]
            Expect.equal (EntryProjection.openIn SandboxRef.defaultRef proj) [] "nothing in the default sandbox"

        testCase "a start that the log holds two times is one entry" <| fun () ->
            Expect.equal (EntryProjection.count (folded [ entered "e1" dev; entered "e1" dev ])) 1 "one entry"

        testCase "one open entry keeps the session in use while a second has ended" <| fun () ->
            Expect.isTrue (EntryProjection.anyOpen (folded [ entered "e1" dev; entered "e2" dev; left "e1" ])) "e2 is open"

        testCase "a session that starts closes each entry that the log holds open" <| fun () ->
            let closing = EntryProjection.closingAll (folded [ entered "e1" dev; entered "e2" dev; left "e1" ])
            Expect.equal
                closing
                [ SessionEvent.SandboxLeft
                      { SandboxLeft.LeftEntry = entry "e2"
                        SandboxLeft.ExitCode = None
                        SandboxLeft.EndedBecause = SandboxLeft.sessionRestarted } ]
                "the end of e2, with no code"

        testCase "the start of an entry reads back from the log" <| fun () ->
            let original = envelopeOf (entered "e1" dev)
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "a round trip"

        testCase "the end of an entry reads back from the log" <| fun () ->
            let original = envelopeOf (left "e1")
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "a round trip"

        testCase "the end of an entry with no code reads back from the log" <| fun () ->
            let original =
                envelopeOf (
                    SessionEvent.SandboxLeft
                        { SandboxLeft.LeftEntry = entry "e1"
                          SandboxLeft.ExitCode = None
                          SandboxLeft.EndedBecause = "the caller closed the door" })
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "a round trip"
    ]

// --- the grants that admit an entry -------------------------------------------------------------

let private pattern (raw: string) : SandboxPattern = SandboxPattern.parse raw |> expect

let private defaultSandbox : SandboxRef = SandboxRef.defaultRef

let private otherRepoDev : SandboxRef = SandboxRef.parse "octo/other:dev" |> expect

let private key = "example.com/cap/yession"

/// The claims that hold these grants, written as JSON, at the key of the policy.
let private grantsJson (grants: string) : string option = Some (sprintf "{\"%s\":[%s]}" key grants)

/// Decide an entry into `sandbox` through `label` under the policy at `key`.
let private decide (claims: string option) (sandbox: SandboxRef) (label: string) : Result<EntryAllowance, string> =
    EntryClaims.admit (EntryPolicy.GrantsAt key) claims sandbox label

let private isRefused (result: Result<'a, string>) : bool =
    match result with
    | Error _ -> true
    | Ok _ -> false

let grantTests =
    testList "The grants that admit an entry" [

        testCase "the pattern * names each sandbox" <| fun () ->
            Expect.isTrue ([ defaultSandbox; dev; otherRepoDev ] |> List.forall (fun one -> SandboxPattern.matches one (pattern "*"))) "each"

        testCase "the pattern owner/repo:* names a sandbox of that repo" <| fun () ->
            Expect.isTrue (SandboxPattern.matches dev (pattern "octo/hello:*")) "octo/hello:dev"

        testCase "the pattern owner/repo:* does not name a sandbox of another repo" <| fun () ->
            Expect.isFalse (SandboxPattern.matches otherRepoDev (pattern "octo/hello:*")) "octo/other:dev"

        testCase "the pattern owner/repo:* does not name the session's own sandbox" <| fun () ->
            Expect.isFalse (SandboxPattern.matches defaultSandbox (pattern "octo/hello:*")) "default"

        testCase "the name of one sandbox names that sandbox" <| fun () ->
            Expect.isTrue (SandboxPattern.matches dev (pattern "octo/hello:dev")) "octo/hello:dev"

        testCase "the name of one sandbox does not name another" <| fun () ->
            Expect.isFalse (SandboxPattern.matches defaultSandbox (pattern "octo/hello:dev")) "default"

        testCase "a star that is not a whole pattern or a whole sandbox name is refused" <| fun () ->
            Expect.isTrue ([ "octo/*:dev"; "octo/hello:d*"; "de*"; "**" ] |> List.forall (SandboxPattern.parse >> isRefused)) "each form that is not one of the three"

        testCase "each pattern reads back from its rendering" <| fun () ->
            let patterns = [ pattern "*"; pattern "octo/hello:*"; pattern "octo/hello:dev"; pattern "default" ]
            Expect.equal (patterns |> List.map (SandboxPattern.render >> SandboxPattern.parse)) (patterns |> List.map Ok) "a round trip"

        testCase "with no policy, an entry with no claims is admitted with no policy" <| fun () ->
            Expect.equal (EntryClaims.admit EntryPolicy.NoPolicy None dev "ssh") (Ok EntryAllowance.NoPolicy) "no policy"

        testCase "with no policy, claims that hold no grant decide nothing" <| fun () ->
            Expect.equal (EntryClaims.admit EntryPolicy.NoPolicy (Some "{}") dev "ssh") (Ok EntryAllowance.NoPolicy) "no policy"

        testCase "under a policy, an entry with no claims is refused" <| fun () ->
            Expect.isTrue (isRefused (decide None dev "ssh")) "no claims, no grant"

        testCase "under a policy, claims with no grant at the key are refused" <| fun () ->
            Expect.isTrue (isRefused (decide (Some "{\"other.com/cap/x\":[{\"enter\":[\"*\"]}]}") dev "ssh")) "a grant at another key"

        testCase "a grant whose pattern names the sandbox admits the entry, and is the allowance" <| fun () ->
            Expect.equal
                (decide (grantsJson "{\"enter\":[\"octo/hello:*\"]}") dev "ssh")
                (Ok (EntryAllowance.Granted (key, { Enter = [ pattern "octo/hello:*" ]; Via = None })))
                "the grant at the key"

        testCase "a grant whose patterns do not name the sandbox is refused" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"enter\":[\"octo/other:*\"]}") dev "ssh")) "another repo"

        testCase "a grant with an empty enter list opens no sandbox" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"enter\":[]}") dev "ssh")) "no pattern"

        testCase "a grant with a via list admits a label in it" <| fun () ->
            Expect.isFalse (isRefused (decide (grantsJson "{\"enter\":[\"*\"],\"via\":[\"vscode\",\"ssh\"]}") dev "ssh")) "ssh is in the list"

        testCase "a grant with a via list refuses a label that is not in it" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"enter\":[\"*\"],\"via\":[\"ssh\"]}") dev "vscode")) "vscode is not in the list"

        testCase "a grant with an empty via list opens no label" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"enter\":[\"*\"],\"via\":[]}") dev "ssh")) "no label"

        testCase "of several grants, the one that admits the entry is the allowance" <| fun () ->
            Expect.equal
                (decide (grantsJson "{\"enter\":[\"*\"],\"via\":[\"vscode\"]},{\"enter\":[\"octo/hello:dev\"]}") dev "ssh")
                (Ok (EntryAllowance.Granted (key, { Enter = [ pattern "octo/hello:dev" ]; Via = None })))
                "the second grant"

        testCase "claims whose value at the key is not a list are refused" <| fun () ->
            Expect.isTrue (isRefused (decide (Some (sprintf "{\"%s\":{\"enter\":[\"*\"]}}" key)) dev "ssh")) "an object, not a list"

        testCase "a grant that is not an object is refused" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "\"*\"") dev "ssh")) "a string"

        testCase "a grant with no enter list is refused" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"via\":[\"ssh\"]}") dev "ssh")) "no enter"

        testCase "a grant with a field that this build does not know is refused" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"enter\":[\"*\"],\"until\":\"2026-12-31\"}") dev "ssh")) "until"

        testCase "a grant with a pattern that is not one of the three forms is refused" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"enter\":[\"octo/*\"]}") dev "ssh")) "octo/*"

        testCase "a malformed grant refuses the entry even when another grant would admit it" <| fun () ->
            Expect.isTrue (isRefused (decide (grantsJson "{\"enter\":[\"*\"]},{\"enter\":\"*\"}") dev "ssh")) "the policy says what the session cannot read"

        testCase "claims that are not a JSON object are refused at the door" <| fun () ->
            Expect.isTrue ([ "[]"; "\"x\""; "{"; "null" ] |> List.forall (EntryClaims.check >> isRefused)) "each"

        testCase "claims past the limit are refused at the door" <| fun () ->
            Expect.isTrue (isRefused (EntryClaims.check (sprintf "{\"k\":\"%s\"}" (String ('x', EntryClaims.longest))))) "too long"

        testCase "a command line with --claims carries the claims" <| fun () ->
            let parsed = parsedOptions [ "--door"; "/run/d.sock"; "--as"; "ada"; "--claims"; "{\"a\":1}"; "--via"; "ssh" ]
            Expect.equal
                (EntryWire.enterRequest parsed (Some "octo/hello:dev") [ "/run/yession-ssh/serve"; "-e" ] |> Result.map (fun request -> request.Request.Claims))
                (Ok (Some "{\"a\":1}"))
                "the claims, as the caller gave them"

        testCase "a command line with claims that are not a JSON object is refused" <| fun () ->
            let parsed = parsedOptions [ "--door"; "/run/d.sock"; "--as"; "ada"; "--claims"; "[1]"; "--via"; "ssh" ]
            Expect.isTrue (isRefused (EntryWire.enterRequest parsed (Some "octo/hello:dev") [ "cat" ])) "an array"

        testCase "the value of --claims is not the sandbox" <| fun () ->
            Expect.equal
                (EntryWire.words [ "--door"; "/run/d.sock"; "--as"; "ada"; "--claims"; "{}"; "--"; "cat" ])
                ([ "--door"; "/run/d.sock"; "--as"; "ada"; "--claims"; "{}" ], None, [ "cat" ])
                "no sandbox"

        testCase "a first line with claims reads back as it was written" <| fun () ->
            let claimed = { aHello with Claims = Some "{\"k\":[{\"enter\":[\"*\"]}]}" }
            Expect.equal (EntryWire.readHello (EntryWire.hello claimed)) (Ok claimed) "a round trip"

        testCase "a first line with no claims is the line of an earlier build" <| fun () ->
            Expect.isFalse ((EntryWire.hello aHello).Contains "claims") "no field"

        testCase "an empty setting is no grant policy" <| fun () ->
            Expect.equal (EntryPolicy.ofSetting "") (Ok EntryPolicy.NoPolicy) "no policy"

        testCase "a setting names the key of the grants" <| fun () ->
            Expect.equal (EntryPolicy.ofSetting key) (Ok (EntryPolicy.GrantsAt key)) "the key"

        testCase "a setting with a blank in it is refused" <| fun () ->
            Expect.isTrue (isRefused (EntryPolicy.ofSetting (key + " "))) "a trailing blank"

        testCase "the start of an entry that a grant admitted reads back from the log" <| fun () ->
            let original =
                match entered "e1" dev with
                | SessionEvent.SandboxEntered started ->
                    envelopeOf (
                        SessionEvent.SandboxEntered
                            { started with
                                EnteredClaims = Some "{\"k\":[]}"
                                AllowedBy = EntryAllowance.Granted (key, { Enter = [ pattern "*"; pattern "octo/hello:*" ]; Via = Some [ "ssh" ] }) })
                | other -> envelopeOf other
            let json = Codec.toString Events.sessionEventEnvelope original
            Expect.equal (Codec.fromString Events.sessionEventEnvelope json) (Ok original) "a round trip"

        testCase "the start of an entry that an earlier build wrote reads back as admitted with no policy" <| fun () ->
            let line =
                """{"type":"sandboxEntered","payload":{"entry":"e1","sandbox":"default","as":"ada","via":"ssh","command":["serve"]}}"""
            let read = Codec.fromString Events.sessionEvent line
            Expect.equal
                (read |> Result.map (fun event -> match event with SessionEvent.SandboxEntered started -> Some started.AllowedBy | _ -> None))
                (Ok (Some EntryAllowance.NoPolicy))
                "no policy"
    ]

// --- the door, the bin and real commands -------------------------------------------------------

let private policy : SandboxPolicy =
    { ReadPaths = []
      WritePaths = []
      AllowedDomains = None
      Sockets = []
      Binds = []
      Volumes = []
      SeatbeltRules = []
      Devices = []
      LinuxCapabilities = []
      Realisation = []
      Env = Sandboxes.hostBaseline (Sandboxes.ambientEnv ())
      WorkingDirectory = None
      Filesystem = Confined
      Derived = Map.empty }

let private node : string = Node.Api.``process``.execPath

/// The compiled `app/Enter.fs`: the program that the `yession-enter` bin runs.
let private enterProgram () : string = Node.Api.path.join (StandIn.directory (), "app", "Enter.js")

/// One `yession-enter` that runs: the process, what it wrote, and how it ended.
[<NoEquality; NoComparison>]
type private Caller =
    { Process : Node.ChildProcess.ChildProcess
      Out : ResizeArray<byte>
      Err : Text.StringBuilder
      /// `None` while the process runs. `Some None` for a process that a signal ended.
      mutable Code : int option option }

/// Start `yession-enter` with these arguments. The pieces go to its input, and then the
/// input ends.
let private call (arguments: string list) (pieces: byte [] list) : Caller =
    let child =
        ChildProcesses.spawn
            node
            (enterProgram () :: arguments)
            { Cwd = None
              Env = ChildEnv.Replacing Map.empty
              Streams = { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Pipe }
              Detached = false }
    let caller : Caller = { Process = child; Out = ResizeArray<byte> (); Err = Text.StringBuilder (); Code = None }
    Readables.bytes (ChildProcessStreams.stdout child) (fun chunk -> caller.Out.AddRange chunk)
    Readables.text (ChildProcessStreams.stderr child) (fun text -> caller.Err.Append text |> ignore)
    ChildProcessStreams.onClose child (fun code -> caller.Code <- Some code)
    let input = ChildProcessStreams.stdin child
    input.onError ignore
    pieces |> List.iter (fun piece -> input.writeByteArray piece |> ignore)
    input.finish ()
    caller

/// The arguments that enter `sandbox` through `socket` as ada, over ssh.
let private through (socket: string) (sandbox: string) (command: string list) : string list =
    [ "--door"; socket; "--as"; "ada"; "--via"; "ssh"; sandbox; "--" ] @ command

/// Wait for a caller to end. The answer is its exit code.
let private ended (caller: Caller) : Async<int option> =
    async {
        do! waitUntilWithin 20_000 "yession-enter to end" (fun () -> Option.isSome caller.Code)
        return Option.flatten caller.Code
    }

/// A door on a real socket, over one sandbox of the host backend that has the name
/// `default`. The body gets the path of the socket and the events that the door recorded.
let private withDoorUnder (entryPolicy: EntryPolicy) (limit: int) (body: string -> ResizeArray<SessionEvent> -> Async<unit>) : Async<unit> =
    async {
        let! sandbox =
            async {
                match! Sandboxes.HostSandbox.create HostSpec.none policy with
                | Error reason -> return failwithf "host sandbox failed: %s" reason
                | Ok sandbox -> return sandbox
            }
        let recorded = ResizeArray<SessionEvent> ()
        let mutable minted = 0
        let mint () : EntryId =
            minted <- minted + 1
            EntryId.create (sprintf "entry-%d" minted) |> expect
        let spawnIn (asked: SandboxRef) (exec: SandboxExec) (onChunk: OutputStream * byte [] -> unit) : Async<Result<SandboxByteHandle, string>> =
            if asked = SandboxRef.defaultRef then sandbox.SpawnBytes exec onChunk
            else async { return Error "There is no sandbox of that name in this session." }
        let config : EntryDoor.Config =
            { SocketPath = TestFiles.tempDir "yd-" + "/d.sock"
              Limit = limit
              Policy = entryPolicy
              SpawnIn = spawnIn
              Record = fun event -> async { recorded.Add event }
              MintEntry = mint }
        match! EntryDoor.start config with
        | Error reason -> failwithf "the door did not open: %s" reason
        | Ok door ->
            do! body door.ListensAt recorded
            door.Close ()
        do! sandbox.Dispose ()
    }

/// A door with no grant policy.
let private withDoor (limit: int) (body: string -> ResizeArray<SessionEvent> -> Async<unit>) : Async<unit> =
    withDoorUnder EntryPolicy.NoPolicy limit body

/// The key of the claims that holds the grants, in the door cases that have a policy.
let private capKey = "example.com/cap/yession"

/// The arguments that enter `sandbox` through `socket` as ada over ssh, with these claims.
let private claiming (socket: string) (claims: string) (sandbox: string) (command: string list) : string list =
    [ "--door"; socket; "--as"; "ada"; "--claims"; claims; "--via"; "ssh"; sandbox; "--" ] @ command

let doorTests =
    testList "The door of a session" [

        testCaseAsync "each byte goes through yession-enter and comes back as it went in" (withDoor 16 (fun socket _ ->
            async {
                let caller = call (through socket "default" [ "/bin/cat" ]) [ bytesThatTextChanges ]
                let! code = ended caller
                Expect.equal (code, List.ofSeq caller.Out) (Some 0, List.ofArray bytesThatTextChanges) "the bytes, and the code of cat"
            }))

        testCaseAsync "yession-enter ends with the exit code of the command" (withDoor 16 (fun socket _ ->
            async {
                let! code = ended (call (through socket "default" [ "/bin/sh"; "-c"; "exit 7" ]) [])
                Expect.equal code (Some 7) "the code that the command chose"
            }))

        testCaseAsync "the error output of the command is the error output of yession-enter" (withDoor 16 (fun socket _ ->
            async {
                let caller = call (through socket "default" [ "/bin/sh"; "-c"; "printf oops >&2" ]) []
                let! _ = ended caller
                Expect.equal (caller.Err.ToString (), List.ofSeq caller.Out) ("oops", []) "on the error output, and not on the output"
            }))

        testCaseAsync "the session records who entered, and how the entry ended" (withDoor 16 (fun socket recorded ->
            async {
                let! _ = ended (call (through socket "default" [ "/bin/sh"; "-c"; "exit 7" ]) [])
                do! waitUntil "the end of the entry to be recorded" (fun () -> recorded.Count = 2)
                Expect.equal
                    (List.ofSeq recorded)
                    [ SessionEvent.SandboxEntered
                          { SandboxEntered.Entry = entry "entry-1"
                            SandboxEntered.EnteredSandbox = SandboxRef.defaultRef
                            SandboxEntered.EnteredAs = "ada"
                            SandboxEntered.ViaLabel = "ssh"
                            SandboxEntered.EnteredCommand = [ "/bin/sh"; "-c"; "exit 7" ]
                            SandboxEntered.EnteredClaims = None
                            SandboxEntered.AllowedBy = EntryAllowance.NoPolicy }
                      SessionEvent.SandboxLeft
                          { SandboxLeft.LeftEntry = entry "entry-1"
                            SandboxLeft.ExitCode = Some 7
                            SandboxLeft.EndedBecause = "the command ended" } ]
                    "the start, and then the end with its code"
            }))

        testCaseAsync "a caller that offers a way holds it until the caller goes away" (withDoor 16 (fun socket recorded ->
            async {
                let offering = [ "--door"; socket; "--as"; "follow"; "--via"; "ssh"; "--offer"; "ssh -p 22005 root@host"; "default" ]
                let caller = call offering []
                do! waitUntil "the offer to be recorded" (fun () -> recorded.Count = 1)
                Expect.equal
                    recorded.[0]
                    (SessionEvent.SandboxWayOffered
                        { SandboxWayOffered.WayTo = SandboxRef.defaultRef
                          SandboxWayOffered.WayVia = "ssh"
                          SandboxWayOffered.WayAddress = "ssh -p 22005 root@host" })
                    "the way, with its address"
                Expect.isNone caller.Code "the caller stays while it holds the way"
                ChildProcesses.signal caller.Process "SIGKILL" |> ignore
                do! waitUntil "the withdrawal to be recorded" (fun () -> recorded.Count = 2)
                Expect.equal
                    recorded.[1]
                    (SessionEvent.SandboxWayWithdrawn
                        { SandboxWayWithdrawn.WithdrawnTo = SandboxRef.defaultRef
                          SandboxWayWithdrawn.WithdrawnVia = "ssh" })
                    "the way goes with the caller"
            }))

        testCaseAsync "a second caller that offers the same way takes it over" (withDoor 16 (fun socket recorded ->
            async {
                let offering (address: string) = [ "--door"; socket; "--as"; "follow"; "--via"; "ssh"; "--offer"; address; "default" ]
                let first = call (offering "ssh -p 1 root@host") []
                do! waitUntil "the first offer to be recorded" (fun () -> recorded.Count = 1)
                let second = call (offering "ssh -p 2 root@host") []
                do! waitUntil "the second offer to be recorded" (fun () -> recorded.Count = 2)
                ChildProcesses.signal first.Process "SIGKILL" |> ignore
                do! waitUntil "the first caller to end" (fun () -> Option.isSome first.Code)
                ChildProcesses.signal second.Process "SIGKILL" |> ignore
                do! waitUntil "the withdrawal to be recorded" (fun () -> recorded.Count = 3)
                let ways = recorded |> List.ofSeq |> List.fold WayProjection.applyEvent WayProjection.empty
                Expect.equal ways.OpenWays [] "one withdrawal, by the caller that held the way last"
            }))

        testCaseAsync "a sandbox that the session does not have is refused, with the code of a refusal" (withDoor 16 (fun socket _ ->
            async {
                let! code = ended (call (through socket "other" [ "/bin/cat" ]) [])
                Expect.equal code (Some EntryWire.ExitCode.refused) "126"
            }))

        testCaseAsync "a refusal says why on the error output of yession-enter" (withDoor 16 (fun socket _ ->
            async {
                let caller = call (through socket "other" [ "/bin/cat" ]) []
                let! _ = ended caller
                Expect.stringContains (caller.Err.ToString ()) "There is no sandbox of that name in this session." "the reason of the session"
            }))

        testCaseAsync "a refusal records no entry" (withDoor 16 (fun socket recorded ->
            async {
                let! _ = ended (call (through socket "other" [ "/bin/cat" ]) [])
                Expect.equal recorded.Count 0 "no event"
            }))

        testCaseAsync "a path with no door ends yession-enter with the code of no door" (async {
            let socket = TestFiles.tempDir "yd-" + "/none.sock"
            let! code = ended (call (through socket "default" [ "/bin/cat" ]) [])
            Expect.equal code (Some EntryWire.ExitCode.unreachable) "125"
        })

        testCaseAsync "an entry past the limit is refused" (withDoor 1 (fun socket recorded ->
            async {
                // `sleep` reads no input, so the first entry stays open.
                let first = call (through socket "default" [ "/bin/sleep"; "30" ]) []
                do! waitUntil "the first entry to start" (fun () -> recorded.Count = 1)
                let! code = ended (call (through socket "default" [ "/bin/cat" ]) [])
                ChildProcesses.signal first.Process "SIGKILL" |> ignore
                let! _ = ended first
                Expect.equal code (Some EntryWire.ExitCode.refused) "the second entry, with one open and a limit of one"
            }))

        testCaseAsync "the session ends the command of a caller that goes away" (withDoor 16 (fun socket recorded ->
            async {
                let caller = call (through socket "default" [ "/bin/sleep"; "30" ]) []
                do! waitUntil "the entry to start" (fun () -> recorded.Count = 1)
                ChildProcesses.signal caller.Process "SIGKILL" |> ignore
                // The end is recorded when the command has ended, and not after 30 seconds.
                do! waitUntil "the end of the entry to be recorded" (fun () -> recorded.Count = 2)
                Expect.equal
                    recorded.[1]
                    (SessionEvent.SandboxLeft
                        { SandboxLeft.LeftEntry = entry "entry-1"
                          SandboxLeft.ExitCode = None
                          SandboxLeft.EndedBecause = "the caller closed the door" })
                    "the end, with no code, and the reason"
            }))

        testCaseAsync "a socket that a process left does not stop the next door" (async {
            let socket = TestFiles.tempDir "yd-" + "/d.sock"
            TestFiles.write socket "left by a process that ended"
            let config : EntryDoor.Config =
                { SocketPath = socket
                  Limit = 1
                  Policy = EntryPolicy.NoPolicy
                  SpawnIn = fun _ _ _ -> async { return Error "no sandbox" }
                  Record = fun _ -> async { return () }
                  MintEntry = fun () -> entry "entry-1" }
            match! EntryDoor.start config with
            | Error reason -> failwithf "the door did not open: %s" reason
            | Ok door -> door.Close ()
        })
    
        testCaseAsync "under a grant policy, an entry with no grant is refused with the code of a refusal" (withDoorUnder (EntryPolicy.GrantsAt capKey) 16 (fun socket _ ->
            async {
                let! code = ended (call (claiming socket (sprintf "{\"%s\":[{\"enter\":[\"other\"]}]}" capKey) "default" [ "/bin/cat" ]) [])
                Expect.equal code (Some EntryWire.ExitCode.refused) "126"
            }))

        testCaseAsync "under a grant policy, a refusal names the key of the grants" (withDoorUnder (EntryPolicy.GrantsAt capKey) 16 (fun socket _ ->
            async {
                let caller = call (through socket "default" [ "/bin/cat" ]) []
                let! _ = ended caller
                Expect.stringContains (caller.Err.ToString ()) capKey "the reason names where the session looked"
            }))

        testCaseAsync "under a grant policy, an entry that no grant admits records no entry" (withDoorUnder (EntryPolicy.GrantsAt capKey) 16 (fun socket recorded ->
            async {
                let! _ = ended (call (through socket "default" [ "/bin/cat" ]) [])
                Expect.equal recorded.Count 0 "no event"
            }))

        testCaseAsync "under a grant policy, an entry that a grant admits runs its command" (withDoorUnder (EntryPolicy.GrantsAt capKey) 16 (fun socket _ ->
            async {
                let claims = sprintf "{\"%s\":[{\"enter\":[\"*\"],\"via\":[\"ssh\"]}]}" capKey
                let! code = ended (call (claiming socket claims "default" [ "/bin/sh"; "-c"; "exit 7" ]) [])
                Expect.equal code (Some 7) "the code of the command"
            }))

        testCaseAsync "the session records the grant that admitted an entry, and the claims" (withDoorUnder (EntryPolicy.GrantsAt capKey) 16 (fun socket recorded ->
            async {
                let claims = sprintf "{\"%s\":[{\"enter\":[\"*\"],\"via\":[\"ssh\"]}]}" capKey
                let! _ = ended (call (claiming socket claims "default" [ "/bin/true" ]) [])
                do! waitUntil "the start of the entry to be recorded" (fun () -> recorded.Count >= 1)
                let grant : EntryGrant = { Enter = [ SandboxPattern.Any ]; Via = Some [ "ssh" ] }
                match recorded.[0] with
                | SessionEvent.SandboxEntered started ->
                    Expect.equal
                        (started.AllowedBy, started.EnteredClaims)
                        (EntryAllowance.Granted (capKey, grant), Some claims)
                        "the grant and the claims, as the caller gave them"
                | other -> failwithf "the first event is not the start of an entry: %A" other
            }))

        testCaseAsync "under a grant policy, an offer of a way needs no grant" (withDoorUnder (EntryPolicy.GrantsAt capKey) 16 (fun socket recorded ->
            async {
                let caller = call [ "--door"; socket; "--as"; "follow"; "--via"; "ssh"; "--offer"; "ssh -p 22005 root@host"; "default" ] []
                do! waitUntil "the offer to be recorded" (fun () -> recorded.Count = 1)
                let offered = match recorded.[0] with SessionEvent.SandboxWayOffered _ -> true | _ -> false
                ChildProcesses.signal caller.Process "SIGKILL" |> ignore
                let! _ = ended caller
                Expect.isTrue offered "the way was offered, with no claims and no grant"
            }))
    ]

// --- a real session process ---------------------------------------------------------------------

/// The grant policy reaches the door of a real session through the operator's setting. Only
/// a session process reads `YESSION_SESSION_GRANT_CLAIM`, so only one shows the wiring.
let sessionTests =
    testList "The door of a session process" [

        testCaseAsync "a session under a grant policy refuses an entry with no grant, with the code of a refusal" <|
            async {
                let dataDir =
                    sprintf "tests/Yession.Tests/out/.data/grant-%d" (int (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ()) % 1000000)
                let! pm =
                    ProcessManager.create
                        { ProcessManager.Options.defaults dataDir node [ "app/SessionMain.js" ] with
                            Strategy = Some Yession.Oidc.Strategy.localhost }
                let doors = TestFiles.tempDir "yd-"
                let record = pm.CreateSession "door-grant" "Door" |> expect
                let! launched =
                    withEnv
                        [ "YESSION_SESSION_DOORS", Some doors; "YESSION_SESSION_GRANT_CLAIM", Some capKey ]
                        (fun () -> pm.Launch record.SessionId)
                launched |> expect |> ignore
                let caller = call (through (doors + "/door-grant.sock") "default" [ "/bin/true" ]) []
                let! code = ended caller
                do! pm.StopAll ()
                Expect.equal (code, caller.Err.ToString().Contains capKey) (Some EntryWire.ExitCode.refused, true) "126, and the reason names the key"
            }
    ]
