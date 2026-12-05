namespace Yession.Domain.Sandboxes

/// The jobs that the file tools and `share_artifact` run in a sandbox (`SandboxJob`): each as
/// a script for a container and as a verb of the job program for a sandbox on the host
/// (`SandboxJobs` in the host does each verb). The two forms give the same answer, so a
/// caller reads one answer (`SessionFiles`, `Artifacts`).
///
/// Each path reaches a job as an argument, never inside the script, so a path cannot become
/// code. A path is a `PathOperand` (`ScriptArg`), so no tool reads it as
/// an option.
[<RequireQualifiedAccess>]
module FileJobs =

    let private job (script: string) (verb: JobVerb) (args: ScriptArg list) : SandboxJob =
        { Script = script
          Verb = verb
          Arguments = List.map ScriptArg.render args }

    /// The file at the path, byte for byte, on stdout.
    let read (path: PathOperand) : SandboxJob =
        job
            // `--` alone is not enough: `cat -- -` reads stdin, and the operand reads `./-`.
            "cat -- \"$1\""
            JobVerb.Read
            [ ScriptArg.Path path ]

    /// The file at the path as base64, on stdout.
    let readBase64 (path: PathOperand) : SandboxJob =
        job
            "base64 < \"$1\""
            JobVerb.ReadBase64
            [ ScriptArg.Path path ]

    /// stdin, whole, into the file at the path, with the directories to it made. In place:
    /// the file keeps its inode and its mode, so an executable stays executable.
    let write (path: PathOperand) : SandboxJob =
        job
            "mkdir -p -- \"$(dirname -- \"$1\")\" && cat > \"$1\""
            JobVerb.Write
            [ ScriptArg.Path path ]

    /// The value of a variable of the sandbox, and a newline. Exit 1 when it is not set.
    let variable (name: string) : SandboxJob =
        job
            "printenv -- \"$1\""
            JobVerb.Variable
            [ ScriptArg.Word name ]

    /// The lines that match `pattern` under the start, as `grep -r -n -I -E` prints them:
    /// `<file>:<line>:<text>`, and only `<line>:<text>` when the start is one file. A binary
    /// file (one that holds a NUL byte) and each directory `.git` are left out, and a
    /// symbolic link under the start is not followed. With `glob`, only a file whose name
    /// matches it is read. Exit 0 with a match, 1 with none, and 2 after an error, with the
    /// error on stderr.
    let search (pattern: string) (start: PathOperand) (glob: string option) : SandboxJob =
        let args =
            [ yield! glob |> Option.map (sprintf "--include=%s" >> ScriptArg.Word) |> Option.toList
              yield ScriptArg.Word "-e"
              yield ScriptArg.Word pattern
              yield ScriptArg.Word "--"
              yield ScriptArg.Path start ]
        job
            "grep -r -n -I -E --exclude-dir=.git \"$@\""
            JobVerb.Search
            args

    /// The files under the start whose name (`-name`) or whose path (`-path`) matches the
    /// glob, one path a line, as `find` prints them: the start, a `/`, and the path under
    /// it. A file or a directory named `.git` is left out with what is in it, a symbolic
    /// link is not followed, and only a regular file is printed. Exit 1 after an error,
    /// with the error on stderr.
    ///
    /// `find` reads its FIRST argument as an expression when it starts with `-`, `!` or `(`
    /// — `-delete` included — and no `--` stops that on BSD. So the start is a
    /// `PathOperand`, and the glob is the own argument of `-name` or `-path`.
    let find (start: PathOperand) (test: string) (wanted: string) : SandboxJob =
        job
            "find \"$1\" -name .git -prune -o -type f \"$2\" \"$3\" -print"
            JobVerb.Find
            [ ScriptArg.Path start; ScriptArg.Word test; ScriptArg.Word wanted ]

    /// The size of the file at the path in bytes, on stdout. Each refusal is an exit code:
    /// 3 when nothing is there, 4 for a directory, 5 when it cannot be read.
    let weigh (path: PathOperand) : SandboxJob =
        job
            "if [ ! -e \"$1\" ]; then exit 3
     elif [ -d \"$1\" ]; then exit 4
     elif [ ! -r \"$1\" ]; then exit 5
     else wc -c < \"$1\"
     fi"
            JobVerb.Weigh
            [ ScriptArg.Path path ]

    /// A copy of the file at `source` at `target`, with the directories to `target` made.
    let copy (source: PathOperand) (target: PathOperand) : SandboxJob =
        job
            "mkdir -p -- \"$(dirname -- \"$2\")\" && cp -- \"$1\" \"$2\""
            JobVerb.Copy
            [ ScriptArg.Path source; ScriptArg.Path target ]
