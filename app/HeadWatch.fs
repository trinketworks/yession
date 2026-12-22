/// The watch on the refs of each checkout
/// (docs/decisions/2026-12-22-a-session-follows-the-commit-of-each-checkout.md).
///
/// A work sandbox, the operator and the session's own verbs can each move a checkout's `HEAD`.
/// A start reads the commits itself (`RepoSandboxes.Follow`), so a start is correct without
/// this watch. The watch only says when to read again, so that a commit that nobody starts
/// a sandbox for still reaches the fold: its notes, its cards and the `repo_config` query.
/// A change that the watch misses is read at the next start, verb or boot.
module Yession.Host.HeadWatch

open System.Collections.Generic

type HeadWatch =
    { /// Watch exactly these checkouts, by their path on this host. A checkout that is not
      /// in the list any more is not watched any more.
      Watch : string list -> unit
      /// End every watch.
      Close : unit -> unit }

/// A watch over `watchDirectory` (a directory, whether to watch beneath it, what to call at a
/// change, and the answer ends the watch). `later` calls its function after the delay, once.
/// `moved` runs once for each run of changes, `quietMs` after the first of them: a git
/// command writes many files, and one read of the commits answers all of them.
///
/// Two directories per checkout: `.git` for `HEAD` and `packed-refs`, and `.git/refs` with
/// what is beneath it, for each branch. In `.git` only those two names count. The fold runs
/// `git status`, which can write `.git/index`, and a watch that counted it would wake itself.
let create
    (watchDirectory: string -> bool -> (string option -> unit) -> (unit -> unit))
    (later: (unit -> unit) -> int -> unit)
    (quietMs: int)
    (moved: unit -> unit)
    : HeadWatch =
    let watching = Dictionary<string, (unit -> unit) list> ()
    let mutable due = false
    let changed () =
        if not due then
            due <- true
            later
                (fun () ->
                    due <- false
                    moved ())
                quietMs
    let unwatch (path: string) =
        match watching.TryGetValue path with
        | true, ends ->
            for ending in ends do ending ()
            watching.Remove path |> ignore
        | _ -> ()
    let watch (checkouts: string list) =
        let wanted = Set.ofList checkouts
        for path in List.ofSeq watching.Keys do
            if not (Set.contains path wanted) then unwatch path
        for path in wanted do
            if not (watching.ContainsKey path) then
                watching.[path] <-
                    [ watchDirectory (path + "/.git") false (fun name ->
                          match name with
                          | Some "HEAD"
                          | Some "packed-refs"
                          | None -> changed ()
                          | Some _ -> ())
                      watchDirectory (path + "/.git/refs") true (fun _ -> changed ()) ]
    { Watch = watch
      Close = fun () -> for path in List.ofSeq watching.Keys do unwatch path }
