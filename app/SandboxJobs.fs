module Yession.Host.SandboxJobs

// The job program: yession's own work inside a sandbox on the host. A session runs it as
// `node SandboxJob.js <verb> <arguments>` (`SandboxJob.exec`), and `SandboxJob.fs` is the
// entry. Each verb (`JobVerb`) does what the script of its job does in a container
// (`FileJobs`, `SandboxVerification.job`), and answers in the same way: the same exit code,
// the same text on stdout, and an error on stderr in the form `<path>: <reason>`.
//
// It uses Node and nothing of the host. A sandbox on the host has on PATH only what an
// operator grants, so a program of the host is not there to call.
//
// It writes to stdout and sets the exit code, and it never ends the process itself. Node
// does not wait for a write to a pipe, and a process that ends at once can leave the end of
// its output unwritten.

open System.Text.RegularExpressions
open Fable.Core
open Node.Api
open Fable.NodeExtras
open Yession.Domain.Sandboxes

/// `fs.constants.R_OK`, the mode that a read check asks `accessSync` about. `Fable.Node`
/// types `accessSync` and not the constants that it takes.
[<Import("constants", "node:fs")>]
let private constants : {| R_OK : int |} = jsNative

/// `stat`, `lstat` and the names in a directory, by the bindings of `Fable.Node`.
let private stat (file: string) = fs.statSync (U2.Case1 file)
let private lstat (file: string) = fs.lstatSync (U2.Case1 file)
let private names (directory: string) : string array = fs.readdirSync (U2.Case1 directory) |> Array.ofSeq

let private out (text: string) : unit = (ProcessStreams.stdout ()).writeText text |> ignore

/// The words of `cat` and `mkdir` for the errors that a file operation gives, so that the
/// two forms of a job say the same.
let private words (error: exn) : string =
    match Errors.errno error with
    | Some "ENOENT" -> "No such file or directory"
    | Some "EACCES" -> "Permission denied"
    | Some "EPERM" -> "Operation not permitted"
    | Some "EISDIR" -> "Is a directory"
    | Some "ENOTDIR" -> "Not a directory"
    | Some "ELOOP" -> "Too many levels of symbolic links"
    | Some "EEXIST" -> "File exists"
    | Some "ENOSPC" -> "No space left on device"
    | Some "EROFS" -> "Read-only file system"
    | _ -> error.Message

/// One error on stderr, as a tool of the host writes it.
let private failed (file: string) (error: exn) : unit =
    (ProcessStreams.stderr ()).writeText (sprintf "%s: %s\n" file (words error)) |> ignore

/// The directory at `path`, made with the directories above it, when it is not there. As
/// `mkdir -p` does: Node's `mkdirSync` with `recursive` calls `mkdir` on a directory that is
/// there too, and a sandbox refuses that call (EPERM) in a directory that it does not let a
/// process write. A write into a granted file of such a directory stays possible.
let private madeDirectory (directory: string) : unit =
    if not (fs.existsSync (U2.Case1 directory)) then Files.mkdirp directory

/// `entry` under the directory `parent`, as `grep` and `find` print it: no second `/`.
let private under (parent: string) (entry: string) : string =
    if parent.EndsWith "/" then parent + entry else parent + "/" + entry

/// A glob as an anchored regular expression, as `fnmatch` reads it: `*` is any text, `?` is
/// one character, and `[...]` is a set, with `!` or `^` first for the set of the other
/// characters. `find -path` lets `*` match `/` too, and a name holds no `/`, so one
/// translation serves `-name`, `-path` and `--include`.
let globRegex (glob: string) : Regex =
    let pattern = System.Text.StringBuilder "^"
    let mutable index = 0
    while index < glob.Length do
        let c = glob.[index]
        let close = if c = '[' && index + 2 <= glob.Length then glob.IndexOf (']', index + 2) else -1
        if c = '*' then pattern.Append "[\\s\\S]*" |> ignore
        elif c = '?' then pattern.Append "[\\s\\S]" |> ignore
        elif close > 0 then
            let set = glob.Substring (index + 1, close - index - 1)
            let set = if set.StartsWith "!" || set.StartsWith "^" then "^" + set.Substring 1 else set
            pattern.Append("[").Append(set.Replace ("\\", "\\\\")).Append "]" |> ignore
            index <- close
        else pattern.Append (Regex.Escape (string c)) |> ignore
        index <- index + 1
    Regex (pattern.Append("$").ToString ())

/// An extended regular expression in the form of the regular expressions of the host: the
/// classes such as `[:alpha:]` as their ranges, and `\<` and `\>` as `\b`. So a pattern
/// means the same in a container and on the host.
let extendedRegex (pattern: string) : string =
    [ "[:alpha:]", "a-zA-Z"
      "[:digit:]", "0-9"
      "[:alnum:]", "a-zA-Z0-9"
      "[:upper:]", "A-Z"
      "[:lower:]", "a-z"
      "[:space:]", "\\s"
      "[:blank:]", " \\t"
      "[:xdigit:]", "0-9A-Fa-f"
      "[:punct:]", "!-\\/:-@\\[-`{-~"
      "[:word:]", "\\w" ]
    |> List.fold (fun (text: string) (named, range) -> text.Replace (named, range)) pattern
    |> fun text -> text.Replace("\\<", "\\b").Replace ("\\>", "\\b")

/// `cat`: the file, byte for byte.
let private read (file: string) : unit =
    try
        (ProcessStreams.stdout ()).writeBytes (buffer.Buffer.from (fs.readFileSync (file, "base64"), "base64")) |> ignore
    with error ->
        failed file error
        Processes.setExitCode 1

/// `base64 <`: the file as base64.
let private readBase64 (file: string) : unit =
    try out (fs.readFileSync (file, "base64"))
    with error ->
        failed file error
        Processes.setExitCode 1

/// `mkdir -p` and `cat >`: stdin, whole, into the file. In place, so the file keeps its
/// inode and its mode.
let private write (file: string) : unit =
    let input = ProcessStreams.stdin ()
    let text = System.Text.StringBuilder ()
    Readables.text input (fun chunk -> text.Append chunk |> ignore)
    input.onEnd (fun () ->
        try
            madeDirectory (path.dirname file)
            fs.writeFileSync (file, box (text.ToString ()))
        with error ->
            failed file error
            Processes.setExitCode 1)

/// `printenv`: the value and a newline, or exit 1 when it is not set.
let private variable (name: string) : unit =
    match ProcessEnv.get name with
    | Some value -> out (value + "\n")
    | None -> Processes.setExitCode 1

/// What `stat` or `lstat` answers, or the error, written as a tool of the host writes it.
let private statted (asked: string -> 'Stats) (file: string) : 'Stats option =
    try Some (asked file)
    with error ->
        failed file error
        None

/// `grep -r -n -I -E --exclude-dir=.git [--include=<glob>] -e <pattern> -- <start>`.
let private search (arguments: string list) : unit =
    let included, rest =
        match arguments with
        | first :: rest when first.StartsWith "--include=" -> Some (globRegex (first.Substring 10)), rest
        | _ -> None, arguments
    match rest with
    | [ "-e"; pattern; "--"; start ] ->
        match (try Ok (Regex (extendedRegex pattern)) with error -> Error error.Message) with
        | Error reason ->
            (ProcessStreams.stderr ()).writeText (reason + "\n") |> ignore
            Processes.setExitCode 2
        | Ok regex ->
            let lines = ResizeArray<string> ()
            let mutable faulted = false
            let scan (file: string) (named: bool) =
                match (try Ok (fs.readFileSync (file, "utf8")) with error -> Error error) with
                | Error error ->
                    failed file error
                    faulted <- true
                // A binary file holds a NUL byte, and `-I` leaves it out.
                | Ok text when text.Contains "\000" -> ()
                | Ok text ->
                    let fileLines = text.Split '\n'
                    let count = if text.EndsWith "\n" then fileLines.Length - 1 else fileLines.Length
                    for index in 0 .. count - 1 do
                        if regex.IsMatch fileLines.[index] then
                            lines.Add ((if named then file + ":" else "") + string (index + 1) + ":" + fileLines.[index])
            let rec walk (entry: string) =
                match statted lstat entry with
                | None -> faulted <- true
                | Some stat when stat.isDirectory () ->
                    if path.basename entry <> ".git" then
                        match (try Ok (names entry) with error -> Error error) with
                        | Error error ->
                            failed entry error
                            faulted <- true
                        | Ok names -> for name in names do walk (under entry name)
                | Some stat when stat.isFile () ->
                    match included with
                    | Some glob when not (glob.IsMatch (path.basename entry)) -> ()
                    | _ -> scan entry true
                | Some _ -> ()
            match statted stat start with
            | None -> Processes.setExitCode 2
            | Some stat when stat.isDirectory () ->
                match (try Ok (names start) with error -> Error error) with
                | Error error ->
                    failed start error
                    Processes.setExitCode 2
                | Ok names ->
                    for name in names do walk (under start name)
            | Some _ -> scan start false
            if lines.Count > 0 then out (String.concat "\n" lines + "\n")
            if Processes.exitCode () = 0 then
                Processes.setExitCode (if faulted then 2 elif lines.Count > 0 then 0 else 1)
    | _ -> Processes.setExitCode 2

/// `find <start> -name .git -prune -o -type f <test> <wanted> -print`.
let private find (start: string) (test: string) (wanted: string) : unit =
    let glob = globRegex wanted
    let found = ResizeArray<string> ()
    let mutable faulted = false
    let rec walk (entry: string) =
        if path.basename entry <> ".git" then
            match statted lstat entry with
            | None -> faulted <- true
            | Some stat when stat.isDirectory () ->
                match (try Ok (names entry) with error -> Error error) with
                | Error error ->
                    failed entry error
                    faulted <- true
                | Ok names -> for name in names do walk (under entry name)
            | Some stat when stat.isFile () ->
                if glob.IsMatch (if test = "-path" then entry else path.basename entry) then found.Add entry
            | Some _ -> ()
    walk start
    if found.Count > 0 then out (String.concat "\n" found + "\n")
    if faulted then Processes.setExitCode 1

/// The size of the file: exit 3 when nothing is there, 4 for a directory, 5 when it cannot
/// be read.
let private weigh (file: string) : unit =
    match (try Some (stat file) with _ -> None) with
    | None -> Processes.setExitCode 3
    | Some stat when stat.isDirectory () -> Processes.setExitCode 4
    | Some stat ->
        match (try fs.accessSync (U2.Case1 file, constants.R_OK); true with _ -> false) with
        | false -> Processes.setExitCode 5
        | true -> out (sprintf "%d\n" (int64 stat.size))

/// `mkdir -p` and `cp`: a copy of `source` at `target`.
let private copy (source: string) (target: string) : unit =
    let directory = path.dirname target
    match (try madeDirectory directory; Ok () with error -> Error error) with
    | Error error ->
        failed directory error
        Processes.setExitCode 1
    | Ok () ->
        try Files.copyFile source target
        with error ->
            failed source error
            Processes.setExitCode 1

/// Whether a write to `path` succeeds: a file made in it and taken away again for a
/// directory or a path that is not there yet, an append for a file, and only that it is
/// there for anything else (a socket, a device). It writes and does not ask `access`: on a
/// Seatbelt host the mode says yes where the profile refuses the write.
let private writable (target: string) : bool =
    try
        match (try Some (stat target) with error when Errors.errno error = Some "ENOENT" -> None) with
        | None ->
            Files.mkdirp target
            let probe = under target ".yession-check"
            fs.writeFileSync (probe, box "")
            fs.unlinkSync (U2.Case1 probe)
        | Some stat when stat.isDirectory () ->
            let probe = under target ".yession-check"
            fs.writeFileSync (probe, box "")
            fs.unlinkSync (U2.Case1 probe)
        | Some stat when stat.isFile () -> fs.closeSync (Files.openAppend target)
        | Some _ -> ()
        true
    with _ -> false

/// The start-up check: each pair of arguments is one check (`w` or `r`, then the path). The
/// index of the first that fails, on stdout, and exit 1.
let private check (arguments: string list) : unit =
    let readable (target: string) =
        try fs.accessSync (U2.Case1 target, constants.R_OK); true with _ -> false
    arguments
    |> List.chunkBySize 2
    |> List.tryFindIndex (fun pair ->
        match pair with
        | [ "w"; target ] -> not (writable target)
        | [ "r"; target ] -> not (readable target)
        | _ -> true)
    |> Option.iter (fun index ->
        out (sprintf "%d\n" index)
        Processes.setExitCode 1)

/// Does the verb that `arguments` name. A verb that is not one, or arguments that are not
/// the verb's, exit 2.
let run (arguments: string list) : unit =
    match arguments with
    | verb :: rest ->
        match JobVerb.parse verb, rest with
        | Some JobVerb.Read, [ file ] -> read file
        | Some JobVerb.ReadBase64, [ file ] -> readBase64 file
        | Some JobVerb.Write, [ file ] -> write file
        | Some JobVerb.Variable, [ name ] -> variable name
        | Some JobVerb.Search, _ -> search rest
        | Some JobVerb.Find, [ start; test; wanted ] -> find start test wanted
        | Some JobVerb.Weigh, [ file ] -> weigh file
        | Some JobVerb.Copy, [ source; target ] -> copy source target
        | Some JobVerb.Check, _ -> check rest
        | _ ->
            (ProcessStreams.stderr ()).writeText (sprintf "not a job: %s\n" (String.concat " " arguments)) |> ignore
            Processes.setExitCode 2
    | [] ->
        (ProcessStreams.stderr ()).writeText "no job was named\n" |> ignore
        Processes.setExitCode 2
