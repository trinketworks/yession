module Yession.Tests.HeadWatch

// The watch on the refs of each checkout (`app/HeadWatch.fs`). It only says when to read the
// commits again, so these cases pin when it says so, and what it watches.

open Fable.Pyxpecto
open Fable.NodeExtras
open Yession.Host
open Yession.Tests.Support

/// git of the host, for the fixture only, with no config of the operator's.
let private git (args: string list) (cwd: string) : unit =
    execFileSync
        "git"
        args
        { SyncOptions.none with
            Cwd = Some cwd
            Env =
                ChildEnv.Adding (
                    Map.ofList
                        [ "GIT_CONFIG_GLOBAL", "/dev/null"
                          "GIT_CONFIG_SYSTEM", "/dev/null"
                          "GIT_AUTHOR_NAME", "fixture"
                          "GIT_AUTHOR_EMAIL", "f@x"
                          "GIT_COMMITTER_NAME", "fixture"
                          "GIT_COMMITTER_EMAIL", "f@x" ])
            Streams = Some { Stdin = Stdio.Pipe; Stdout = Stdio.Pipe; Stderr = Stdio.Pipe } }
    |> ignore

/// A fake directory watch: what is watched, a way to report a change in it, and what was ended.
type private Watched =
    { Opened : ResizeArray<string * bool>
      Report : System.Collections.Generic.Dictionary<string, string option -> unit>
      Ended : ResizeArray<string> }

let private watched () : Watched =
    { Opened = ResizeArray (); Report = System.Collections.Generic.Dictionary (); Ended = ResizeArray () }

let private over (w: Watched) : string -> bool -> (string option -> unit) -> (unit -> unit) =
    fun path recursive changed ->
        w.Opened.Add (path, recursive)
        w.Report.[path] <- changed
        fun () -> w.Ended.Add path

/// A watch whose quiet period ends when the case says so (`elapse`), and how often it read.
let private watchWith (w: Watched) =
    let pending = ResizeArray<unit -> unit> ()
    let mutable reads = 0
    let watch = HeadWatch.create (over w) (fun f _ -> pending.Add f) 1000 (fun () -> reads <- reads + 1)
    let elapse () =
        let due = List.ofSeq pending
        pending.Clear ()
        for f in due do f ()
    watch, elapse, (fun () -> reads)

let tests =
    testList "the watch on the refs of each checkout" [
        testCase "a run of ref changes reads the commits once" <| fun () ->
            let w = watched ()
            let watch, elapse, reads = watchWith w
            watch.Watch [ "/repos/octo/hello" ]
            for _ in 1..5 do w.Report.["/repos/octo/hello/.git/refs"] (Some "heads/main")
            elapse ()
            Expect.equal (reads ()) 1 "one read for the whole run"

        testCase "a change to HEAD reads the commits" <| fun () ->
            let w = watched ()
            let watch, elapse, reads = watchWith w
            watch.Watch [ "/repos/octo/hello" ]
            w.Report.["/repos/octo/hello/.git"] (Some "HEAD")
            elapse ()
            Expect.equal (reads ()) 1 "HEAD names the commit"

        // The fold runs `git status`, which can write the index. A watch that read the commits
        // for it would wake itself each second.
        testCase "a change to the index reads nothing" <| fun () ->
            let w = watched ()
            let watch, elapse, reads = watchWith w
            watch.Watch [ "/repos/octo/hello" ]
            w.Report.["/repos/octo/hello/.git"] (Some "index")
            elapse ()
            Expect.equal (reads ()) 0 "the index is not a ref"

        testCase "a checkout that the fold no longer lists is not watched" <| fun () ->
            let w = watched ()
            let watch, _, _ = watchWith w
            watch.Watch [ "/repos/octo/hello"; "/repos/octo/world" ]
            watch.Watch [ "/repos/octo/hello" ]
            Expect.equal (List.ofSeq w.Ended |> List.sort) [ "/repos/octo/world/.git"; "/repos/octo/world/.git/refs" ] "both of its watches end"

        testCase "a checkout that the fold still lists is not watched twice" <| fun () ->
            let w = watched ()
            let watch, _, _ = watchWith w
            watch.Watch [ "/repos/octo/hello" ]
            watch.Watch [ "/repos/octo/hello" ]
            Expect.equal w.Opened.Count 2 "two watches, opened once"
    
        // The real watch of this platform, over a real checkout.
        testCaseAsync "a commit in a checkout wakes the watch" <| async {
            let checkout = TestFiles.canonical (TestFiles.tempDir "yession-headwatch-")
            git [ "init"; "-b"; "main" ] checkout
            git [ "commit"; "--allow-empty"; "-m"; "first" ] checkout
            let mutable reads = 0
            let watch = HeadWatch.create Files.watchDirectory Timers.unheld 50 (fun () -> reads <- reads + 1)
            watch.Watch [ checkout ]
            git [ "commit"; "--allow-empty"; "-m"; "second" ] checkout
            let! woke = settledWithin 5000 (fun () -> reads > 0)
            watch.Close ()
            TestFiles.removeTree checkout
            Expect.isTrue woke "the watch said to read the commits"
        }
    ]
