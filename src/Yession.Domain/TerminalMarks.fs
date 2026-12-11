namespace Yession.Domain.Terminals

open Yession.Domain

/// OSC 133 semantic marks: how the Session learns where a block starts, where it
/// ends, and with what code (Plan 13, stage 2d).
///
/// The marks are emitted by the shell's own prompt hooks — not by a sentinel the drain
/// appends to the command line. A sentinel is the tempting cheaper mechanism and it is wrong
/// for ordinary command lines a person is invited to type and edit: a trailing comment
/// (`ls # check`) swallows it, a heredoc puts it on the delimiter line, a trailing `&`
/// changes what `$?` refers to. Repairing that lands a parser for shell grammar in the
/// drain, which fails silently as a block that never closes.
///
/// EVERY MARK CARRIES A NONCE, and that is the whole of the integrity story. `ESC ] 133 ; D
/// ; 0 BEL` is a dozen bytes of ASCII and the output stream is full of bytes we did not
/// write — a file someone `cat`s, a build log, a filename. Here a mark is not a rendering
/// nicety: it writes the event log. A forged `D` would close the running block early with an
/// exit code nobody produced and a truncated transcript range — a failed command recorded as
/// successful, in the record that exists to be trusted. So a mark without this terminal's
/// nonce is not a mark; it is bytes that happen to look like one, and it stays in the output.
///
/// Warp, whose block model this is, does not use OSC 133 for boundaries at all: it carries
/// hex-encoded JSON on a private DCS channel, because it must move USER DATA out of a shell it
/// does not control — a cwd or a PS1 containing `ESC` would otherwise terminate the sequence
/// carrying it. We need none of that. The drain COMPOSED the command line and already recorded
/// it in `TerminalBlockStarted`, so all that has to come back is "it started" and "it finished,
/// with this code" — which is exactly what `C` and `D` say, and what
/// `registerOscHandler(133, …)` reads without a parser of ours. Anything richer means
/// encoding, and encoding means a payload.
type Mark =
    /// `A` — the shell is about to print its prompt. The handshake the open-probe waits for,
    /// and the only evidence that instrumentation took at all.
    ///
    /// `n=` is the prompt's cycle, where the dialect can carry one (`Marks.rcFor`): it moves
    /// on every prompt the shell prints for a line, and a REDRAW repeats it. A resize sends
    /// the shell SIGWINCH, and readline and zle answer it at an idle prompt by printing the
    /// prompt again, mark included — after a block's line was typed and before its start
    /// mark. That prompt answers no line, and counted as an answer it settled the block as
    /// refused while the command ran.
    | MarkPromptStart of cycle: int option
    /// `A;k=s` — the shell is about to print its CONTINUATION prompt (`PS2`): it has read a
    /// line that does not finish a command and is waiting for more. kitty's spelling of a
    /// secondary prompt, so it stays a legal OSC 133 sequence.
    ///
    /// Not a prompt anybody can type a command at, which is why it is not `MarkPromptStart`.
    /// It is marked at all because it is the other half of one count: a shell prints exactly
    /// one prompt — primary or continuation — for every line it reads, so with both marked
    /// the prompts that come back can be matched to the lines that went in
    /// (`PromptLedger`). With only the primary one marked, a line that ends in a
    /// continuation answers with nothing, and a count of lines against prompts drifts by one
    /// on every multi-line command — every one the agent sends, since its are wrapped in a
    /// brace group (`BlockStdin.wrap`).
    | MarkContinuationPrompt
    /// `C` — the shell has STARTED running a command. Its timing does not depend on how long
    /// the command runs, which is what makes a missing one a reliable signal that the marks
    /// are gone rather than that the command is slow.
    | MarkCommandStart
    /// `D;<code>` — the command finished, with this exit status.
    | MarkCommandDone of exitCode: int

/// One shell's instrumentation: the text to type at it.
///
/// Every dialect here marks a command's START as well as its end, and the drain relies on
/// that for two things a `D` alone cannot give it:
///
///   * Telling this block's completion from a leftover prompt. bash arms
///     `PS1`/`PROMPT_COMMAND` and then types several more rc lines (`__y_armed=1`,
///     `trap … DEBUG`), each ending in a prompt cycle whose `PROMPT_COMMAND` emits a `D`. The
///     open-probe returns on the first `A`, so those stale `D`s are still in flight when the
///     first real block runs — and a `D` accepted without this block's `C` closes it early,
///     with an exit code that is not the command's.
///   * Where the block's OUTPUT begins. The shell prints the line it was handed before it runs
///     it — echo, continuation prompts, a bell for the line-kill — and none of that is the
///     command's. The start mark is the boundary; see `Marks.lineFor`.
///
/// bash and zsh have a preexec hook, real or emulated with a DEBUG trap. A POSIX `sh` has
/// none — its prompt marks ride in `PS1`, which is expanded AFTER a command — so its start
/// mark rides in the typed line instead, as `Marks.lineFor` composes it.
type ShellInstrumentation =
    { /// The rc lines, as text typed at the shell's prompt.
      Rc : string }

/// What a block's line exports before its command runs: the environment the block's whole
/// process tree carries, set for THIS block by whoever's act it is — a person's commit
/// identity, the loan its git requests spend. Exported by `__y_env` (`Marks.envFunction`)
/// in the shell that runs the block, so a process the block forks keeps what the block was
/// lent whatever runs after it, and the next block on the same shell sets its own.
type BlockEnv =
    { /// One git config pair, appended after whatever the shell's env already tells git.
      /// The slot is the shell's to compute (`__y_env`), against a count it captures once:
      /// every block writes the same slot, so nothing accumulates.
      GitConfig : (string * string) option
      /// Plain variables: `Some` exports, `None` unsets — git refuses an empty ident, so an
      /// unknown identity is taken away rather than exported blank.
      Vars : (string * string option) list }

module BlockEnv =

    let none : BlockEnv = { GitConfig = None; Vars = [] }

    /// `text` with every value this block was lent blotted out. The line that carries a loan
    /// is never recorded — the shell's echo of it is dropped for exactly this reason — so a
    /// fact that quotes what the shell printed around that line has to take the loan back
    /// out of it: a durable event replays to every peer for the life of the session, and a
    /// credential's whole value is that it does not.
    let redact (env: BlockEnv) (text: string) : string =
        let values =
            [ yield! env.GitConfig |> Option.map snd |> Option.toList
              yield! env.Vars |> List.choose snd ]
        values
        |> List.filter (fun value -> value <> "")
        |> List.fold (fun (acc: string) value -> acc.Replace (value, "\u2022")) text

    let isNone (env: BlockEnv) : bool = env.GitConfig.IsNone && List.isEmpty env.Vars

    /// Two loans for one block: the later git config wins (there is one slot), the
    /// variables append.
    let merge (a: BlockEnv) (b: BlockEnv) : BlockEnv =
        { GitConfig = (match b.GitConfig with Some _ -> b.GitConfig | None -> a.GitConfig)
          Vars = a.Vars @ b.Vars }

/// One piece of a scanned chunk, in the order the shell printed it.
///
/// Order is the point of this type. A chunk can carry a command's last line, the `D` that
/// ends its block, and the next prompt in one read, and each of those has to land on its own
/// side of the mark: output before the `D` inside the block's range, the prompt after it
/// outside. Handing back "the marks" and "the text" as two values — the shape this replaced
/// — lost that, so a prompt printed after a `D` was recorded before the `D` was acted on and
/// closed inside the block that had already finished.
type Scanned =
    /// Bytes the shell printed, with every mark of ours taken out.
    | Printed of string
    /// A mark of ours, where it fell.
    | Marked of Mark

module Marks =

    [<Literal>]
    let private Esc = '\u001b'

    [<Literal>]
    let private Bel = '\u0007'

    /// The prefix every mark shares: `ESC ] 133 ;`.
    let private prefix = "\u001b]133;"

    /// The shell-side emitter for one mark, as the text a prompt hook prints. `%d` where the
    /// exit code goes; the nonce is baked in by `rcFor`.
    let private emit (nonce: string) (body: string) = sprintf "\\033]133;%s;y=%s\\007" body nonce

    /// Parse one mark body (everything between `ESC ] 133 ;` and the terminator), returning
    /// the mark only when the nonce matches.
    ///
    /// The body is `<kind>[;<param>]*`, and the nonce rides as a `y=` parameter so the shape
    /// stays a legal OSC 133 sequence — a terminal that does not know about `y=` ignores it,
    /// which keeps the emitter usable in a plain terminal for debugging.
    let parseBody (nonce: string) (body: string) : Mark option =
        let parts = body.Split ';' |> Array.toList
        let hasNonce = parts |> List.exists (fun p -> p = "y=" + nonce)
        if not hasNonce then None
        else
            match parts with
            | "A" :: rest when List.contains "k=s" rest -> Some MarkContinuationPrompt
            | "A" :: rest ->
                // A cycle that will not parse is no cycle: a bash with `promptvars` off
                // prints the arithmetic as written, the same text on every prompt, and
                // read as a number every prompt after the first would look redrawn.
                let cycle =
                    rest
                    |> List.tryPick (fun p ->
                        if p.StartsWith "n=" then
                            match System.Int32.TryParse (p.Substring 2) with
                            | true, value -> Some value
                            | _ -> None
                        else None)
                Some (MarkPromptStart cycle)
            | "C" :: _ -> Some MarkCommandStart
            | "D" :: code :: _ ->
                // A `D` whose code will not parse is still a completion — the shell said the
                // command ended and it holds the nonce. Reporting -1 keeps the block closing,
                // which is better than leaving it open for ever over an unreadable integer.
                match System.Int32.TryParse code with
                | true, value -> Some (MarkCommandDone value)
                | _ -> Some (MarkCommandDone -1)
            // `D` with no code at all: same reasoning.
            | [ "D" ] -> Some (MarkCommandDone -1)
            | _ -> None

    /// Scan a chunk of output: what it printed and the marks it carried, in order, and
    /// whatever trailing partial sequence must be carried into the next chunk.
    ///
    /// Three things this has to get right, and each of them is a bug if it does not.
    ///
    /// **Marks are stripped**, so the nonce never reaches the transcript. Chunks are
    /// fetchable over HTTP and, after stage 3b, readable by the agent through
    /// `read_terminal_block` — an unstripped nonce would let one approved command buy the
    /// ability to forge the outcome of every later one. It is independently right: marks are
    /// protocol rather than content, and an asciicast replayed in `asciinema` should not
    /// carry them.
    ///
    /// **A partial sequence is carried, not dropped.** A pty delivers whatever the kernel
    /// had, so a mark can arrive split across two reads. Scanning each chunk independently
    /// would both miss the mark and leave half an escape sequence in the transcript.
    ///
    /// **A foreign mark is left alone.** Anything without our nonce — including a nested
    /// shell's own OSC 133 integration — passes through as ordinary output, because it IS
    /// ordinary output as far as this terminal is concerned.
    ///
    /// **The readline brackets come off with the mark.** The `sh` dialect prints its marks
    /// between `\001` and `\002` so readline measures them as zero width (see `rcFor`).
    /// readline consumes those bytes itself; a shell without it (dash) prints them, and two
    /// invisible control characters around every prompt are protocol, not content. So a
    /// `\001` directly before a mark of ours and a `\002` directly after it are stripped
    /// with it, and a trailing `\001` is carried like a partial prefix. A `\002` split
    /// from its mark by a chunk boundary is the one byte that gets through, and it is
    /// invisible where it lands.
    ///
    /// The `bash` dialect's bracket is `\[ … \]` instead — bash's OWN zero-width marker,
    /// which `PS1`/`PS2` carry as the four literal characters `\`, `[` (or `]`) and which
    /// bash's prompt expansion turns into the readline bytes above when it has readline
    /// compiled in. A bash built without it (nixpkgs' plain `bash`, as opposed to
    /// `bashInteractive`) does not know that escape and leaves it exactly as written —
    /// proved with a raw pty: `\e` and `\033` still expand, `\[`/`\]` do not — so the two
    /// characters print, visibly, around every mark on every prompt. Fixed upstream
    /// (devenv.nix: `pkgs.bashInteractive`) for a shell this repo controls; stripped here
    /// too, because the same four characters are exactly as much ours to take off as the
    /// control bytes they would otherwise have become, and a bash we do not control
    /// (someone's own image, `dialect: bash`) gets no upstream fix at all.
    let scan (nonce: string) (carry: string) (data: string) : Scanned list * string =
        let input = carry + data
        let out = System.Text.StringBuilder ()
        let scanned = ResizeArray<Scanned> ()
        // Text is gathered until a mark of ours cuts it, so consecutive bytes stay one piece
        // and a mark always sits between what came before it and what came after.
        let cut () =
            if out.Length > 0 then
                scanned.Add (Printed (string out))
                out.Clear () |> ignore

        let rec walk (index: int) : string =
            if index >= input.Length then ""
            else
                let start = input.IndexOf (prefix, index)
                if start < 0 then
                    // No mark ahead. Everything is output except a trailing fragment that
                    // could still BECOME our prefix once the next chunk arrives.
                    let keepFrom =
                        let candidate = max index (input.Length - prefix.Length - 2)
                        // The longest suffix that is a proper prefix of `ESC ] 133 ;`, with
                        // or without the bracket a dialect puts in front of it: the sh
                        // dialect's `\001`, or bash's own `\[` (both strip in `walk` once the
                        // mark behind them is read; see the module doc comment).
                        [ candidate .. input.Length - 1 ]
                        |> List.tryFind (fun i ->
                            let suffix = input.Substring i
                            let unbracketed =
                                // A lone trailing `\` is held back too, on the same
                                // "empty string is a prefix of anything" reasoning as a
                                // lone `\u0001`: it is exactly the first half of `\[` and
                                // the rest of the bracket is what the next chunk might
                                // bring.
                                if suffix = "\\" then ""
                                elif suffix.StartsWith "\u0001" then suffix.Substring 1
                                elif suffix.StartsWith "\\[" then suffix.Substring 2
                                else suffix
                            prefix.StartsWith unbracketed)
                        |> Option.defaultValue input.Length
                    out.Append (input.Substring (index, keepFrom - index)) |> ignore
                    input.Substring keepFrom
                else
                    let bodyStart = start + prefix.Length
                    // A mark ends at BEL or at ST (`ESC \`); both spellings are legal and a
                    // shell's `printf` may emit either.
                    let bel = input.IndexOf (Bel, bodyStart)
                    let st = input.IndexOf ("\u001b\\", bodyStart)
                    let terminator =
                        match bel, st with
                        | -1, -1 -> -1
                        | -1, s -> s
                        | b, -1 -> b
                        | b, s -> min b s
                    // Where the output before this mark ends. A `\001` (readline) or `\[`
                    // (bash with no readline, see the module doc comment) directly ahead of
                    // the mark is its bracket and travels with it — carried with a
                    // truncated one, dropped with one of ours, left as output with a foreign
                    // one — so nothing is appended until the mark has been read.
                    let bracketWidth =
                        if start > index && input.[start - 1] = '\u0001' then 1
                        elif start - index >= 2 && input.[start - 2] = '\\' && input.[start - 1] = '[' then 2
                        else 0
                    let textEnd = start - bracketWidth
                    if terminator < 0 then
                        // Truncated: carry the whole thing, terminator and all, to the next
                        // chunk. Emitting it as output here would leak a half-written mark
                        // into the transcript and lose the mark itself.
                        out.Append (input.Substring (index, textEnd - index)) |> ignore
                        input.Substring textEnd
                    else
                        let body = input.Substring (bodyStart, terminator - bodyStart)
                        let width = if input.[terminator] = Bel then 1 else 2
                        match parseBody nonce body with
                        | Some mark ->
                            out.Append (input.Substring (index, textEnd - index)) |> ignore
                            cut ()
                            scanned.Add (Marked mark)
                            // Ours, so the closing bracket that may follow it is ours too.
                            let after = terminator + width
                            let after =
                                if after < input.Length && input.[after] = '\u0002' then after + 1
                                elif after + 1 < input.Length && input.[after] = '\\' && input.[after + 1] = ']' then after + 2
                                else after
                            walk after
                        | None ->
                            // Not ours. It is output, verbatim — bracket, terminator and all.
                            out.Append (input.Substring (index, terminator + width - index)) |> ignore
                            walk (terminator + width)

        let rest = walk 0
        cut ()
        List.ofSeq scanned, rest

    /// The marks in a scan, in order — for a reader that wants only those.
    let marksOf (scanned: Scanned list) : Mark list =
        scanned |> List.choose (fun piece -> match piece with Marked mark -> Some mark | Printed _ -> None)

    /// What a scan printed, joined — for a reader that wants only that.
    let printedOf (scanned: Scanned list) : string =
        scanned |> List.choose (fun piece -> match piece with Printed text -> Some text | Marked _ -> None) |> String.concat ""

    /// The shell instrumentation, as the text of an rc file. Parameterised by the terminal's
    /// nonce, which is minted per terminal and never leaves the Session except into
    /// this file.
    ///
    /// Two habits here cost nothing and are taken from Warp's hooks. Every line begins with a
    /// SPACE, so `HISTCONTROL=ignorespace` / `HIST_IGNORE_SPACE` keeps our instrumentation
    /// out of the user's shell history. And external binaries are invoked through
    /// `command -p`, so a clobbered `PATH` in someone's image cannot break the marks.
    ///
    /// The exit code is captured as the FIRST statement of the prompt hook. Anything run
    /// before it overwrites `$?`, and then every block reports the status of our own
    /// bookkeeping rather than of the command — which would be worse than no mark at all,
    /// because it looks like an answer.
    /// One argv word as the shell reads it back: single-quoted, any quote inside closed,
    /// escaped and reopened. A name with an apostrophe in it is a name.
    let shellQuote (word: string) : string = "'" + word.Replace ("'", "'\\''") + "'"

    /// The function every dialect's rc defines and every block's line calls first
    /// (`envLine`): what the block is lent, exported into the shell that runs it. One
    /// argument shape for the three things it does — `+key=value` appends a git config
    /// pair, `NAME=VALUE` exports, `-NAME` unsets — so the line is short (a tty's canonical
    /// input is capped near 4 KiB) and the definition is one copy.
    ///
    /// The git config slot is the shell's arithmetic, not this Process's: `__y_gc0` is
    /// captured ONCE, from whatever `GIT_CONFIG_COUNT` the shell was spawned with (a
    /// backend's own `safe.directory`, a sandbox's route), and every block writes that one
    /// slot and sets the count past it — so the backend's entries stay, the block's is
    /// after them, and a hundred blocks leave one. `$?` is handed through, for the same
    /// reason `__y_c` hands it through: the command after this may be `echo $?`. POSIX
    /// throughout, because this is typed at dash as readily as at zsh.
    let envFunction : string =
        "__y_env() { __y_r=$?; __y_gc0=${__y_gc0:-${GIT_CONFIG_COUNT:-0}}; "
        + "for __y_a in \"$@\"; do case \"$__y_a\" in "
        + "+*) __y_k=${__y_a#+}; export \"GIT_CONFIG_KEY_$__y_gc0=${__y_k%%=*}\" \"GIT_CONFIG_VALUE_$__y_gc0=${__y_k#*=}\" \"GIT_CONFIG_COUNT=$((__y_gc0+1))\";; "
        + "-*) unset \"${__y_a#-}\";; "
        + "*) export \"$__y_a\";; "
        + "esac; done; return $__y_r; }"

    /// The call that puts a block's loan into its shell, as the head of the block's line —
    /// or nothing, for a block lent nothing, so a line with no loan is the command as
    /// written.
    let envLine (env: BlockEnv) : string =
        if BlockEnv.isNone env then ""
        else
            let git =
                env.GitConfig
                |> Option.map (fun (key, value) -> [ shellQuote ("+" + key + "=" + value) ])
                |> Option.defaultValue []
            let vars =
                env.Vars
                |> List.map (fun (name, value) ->
                    match value with
                    | Some value -> shellQuote (name + "=" + value)
                    | None -> shellQuote ("-" + name))
            "__y_env " + String.concat " " (git @ vars) + "; "

    /// Every dialect's FIRST line turns history expansion off. An interactive bash has
    /// `histexpand` on, and zsh `BANG_HIST`, so a `!` inside double quotes — `"if (!p) …"`,
    /// a block an agent writes routinely — is read as an event designator: the shell
    /// prints `!p: event not found` and discards the whole line. Nothing ran, so no start
    /// mark came, and the detector declared a working shell lost and held its queue.
    /// Every line typed here is machine-authored, never a recall from history, so there is
    /// nothing for expansion to do. First, because expansion happens as each line is
    /// READ: the line that turns it off is the one line it still applies to.
    ///
    /// Every dialect numbers its primary prompts (`MarkPromptStart`), each where a redraw
    /// does not move the number. bash counts in `PS1` itself: readline redraws the prompt
    /// it already expanded, and a line refused for a `!` event is answered by a prompt
    /// expanded again WITHOUT `PROMPT_COMMAND` running. zsh counts in `precmd` and reads
    /// the count through `psvar`, because zle expands the prompt again to redraw it, and
    /// `%v` needs no `PROMPT_SUBST`. Index 99 keeps clear of the low slots themes use.
    /// The `sh` dialect counts in `PS1` too, between its two command substitutions: a
    /// count inside one does not persist. dash does not redraw; bash running as `sh` does.
    let rcFor (shell: string) (nonce: string) : ShellInstrumentation option =
        // Armed BEFORE `PS1` in every dialect, so it adds no prompt cycle after the first
        // `A`: the prompts the bootstrap still owes once the terminal is ready are counted
        // from the `PS1` line on (`promptsOwedBy`), and a line ahead of it costs that count
        // nothing.
        let continuation = emit nonce "A;k=s"
        let commandStart = emit nonce "C"
        let commandDone = emit nonce "D;%d"
        match shell with
        | "bash" ->
            // bash has no `preexec`; the DEBUG trap is the standard emulation. Two guards
            // keep it from marking anything but a real command's start. `__y_armed` fires it
            // once per submitted line rather than once per word. And the `$BASH_COMMAND` case
            // skips the trap when the command it is about to run is `__y_post` — the prompt
            // hook itself, which the trap fires for on EVERY prompt, idle ones included.
            // Without that skip an idle prompt emitted a spurious `C`/`D` pair (the trap ran,
            // `__y_armed` was still set from the last `__y_post`, so out went a `C`), and the
            // drain — which completes a block on the `D` that follows its `C` — could not tell
            // that pair from a real command's. A block still pending when such a pair landed
            // closed early, on a prompt cycle that was not its command. With the skip an idle
            // prompt emits `D`/`A` alone, and the drain drops that `D` for want of a `C`.
            // (`case`/`trap`/`$BASH_COMMAND` are POSIX-and-bash portable — no PS0, so no bash
            // ≥ 4.4 floor.)
            Some
                { Rc =
                    String.concat "\n"
                        [ " set +H"
                          " __y_pre() { case \"$BASH_COMMAND\" in __y_post) return;; esac; [ -n \"$__y_armed\" ] && { command -p printf '" + commandStart + "'; unset __y_armed; }; }"
                          " __y_post() { __y_code=$?; command -p printf '" + commandDone + "' \"$__y_code\"; __y_armed=1; }"
                          // Before `PS1` is armed: nothing typed before the first prompt
                          // mark is recorded, and this is the longest line of the lot.
                          " " + envFunction
                          " PROMPT_COMMAND='__y_post'"
                          " PS2='\\[" + continuation + "\\]'\"$PS2\""
                          " PS1='\\[" + emit nonce "A;n=$((__y_p+=1))" + "\\]'\"$PS1\""
                          " __y_armed=1"
                          " trap '__y_pre' DEBUG" ] }
        | "zsh" ->
            // zsh has real hooks. They are APPENDED to whatever the image's shell already
            // registered, never substituted: replacing a shell's existing hooks breaks the
            // shell (Warp special-cases powerlevel10k for exactly this).
            Some
                { Rc =
                    String.concat "\n"
                        [ " unsetopt BANG_HIST"
                          " __y_pre() { command -p printf '" + commandStart + "'; }"
                          " __y_post() { __y_code=$?; command -p printf '" + commandDone + "' \"$__y_code\"; psvar[99]=$((__y_p+=1)); }"
                          " autoload -Uz add-zsh-hook"
                          " add-zsh-hook preexec __y_pre"
                          " add-zsh-hook precmd __y_post"
                          " " + envFunction
                          // `$'…'`, because zsh's prompt does not expand `\033` the way
                          // bash's does: single-quoted, the mark reached the screen as
                          // eleven characters of backslash text, no `A` ever arrived, and a
                          // zsh terminal never became ready — every block on it hung. `%{…%}`
                          // is zsh's own "zero width" bracket, bash's `\[…\]`.
                          " PS2=$'%{" + continuation + "%}'\"$PS2\""
                          " PS1=$'%{" + emit nonce "A;n=%99v" + "%}'\"$PS1\"" ] }
        | "sh"
        | "dash" ->
            // A bare POSIX shell has NO prompt hook, so the marks ride inside PS1, which the
            // shell re-expands before each prompt. This is the shakiest of the three — there
            // is no `preexec` to hang `C` on at all — and it is exactly why the probe decides
            // by observation rather than by shell name.
            //
            // BOTH marks go through `printf`, never as literal `\033` text, and that is the
            // whole of what makes this dialect work anywhere. PS1 is expanded by the SHELL,
            // and interpreting a `\033` written into a prompt is a bash extension: dash does
            // not have it, and dash is `/bin/sh` on Debian and Ubuntu. So an `A` left as
            // literal text arrived there as the eight characters `\033]133;A;…`, the probe
            // never saw its mark, and every terminal on such a host fell back — silently — to
            // a process per block, which carries no `cd` and no variable into the next one.
            // `printf` interprets the octal in every POSIX shell, which is exactly why `D`
            // reached us from dash all along and `A` never did. `D` before `A`: the previous
            // command's output ends before this prompt begins, the order FTCS gives them.
            //
            // The marks are bracketed in `\001` … `\002` — readline's own zero-width
            // markers, the bytes bash's `\[` and `\]` become — and that bracket is not
            // cosmetic. A prompt is measured by whoever prints it, and bash-as-`sh` prints it
            // through readline, which counts every byte it was not told to ignore. Two marks
            // carrying a UUID nonce are a hundred-odd bytes, so readline believed the prompt
            // was wider than an 80-column terminal and did what it does to a prompt that
            // wraps: typed a line break into it — in the middle of the `A` mark, which then
            // matched nothing, so the open-probe timed out and every terminal on a deployed
            // macOS host ran a process per block. Every fixture in the suite used a short
            // nonce and stayed green. A shell without readline (dash) prints the two bytes
            // as they are; `scan` takes them off around a mark that is ours.
            //
            // `__y_c` is the start mark this dialect has no hook for: `lineFor` puts it at the
            // head of every block's line, so it runs first and prints `C` when the command
            // starts — after the shell has finished echoing the line, which is what makes it
            // the boundary of the block's output. It hands `$?` through untouched, because the
            // command after it may be `echo $?`.
            //
            // History expansion is off here too, conditionally: `/bin/sh` is often bash (macOS,
            // NixOS, this repo's container), and posix mode does not turn it off — an unquoted
            // `!word` expands in every bash, and macOS's 3.2 expands one inside double quotes
            // as well, which is how the pty case found it. dash has no `-H` and refuses an
            // option it does not know, hence the guard.
            Some
                { Rc =
                    String.concat "\n"
                        [ " [ -n \"$BASH_VERSION\" ] && set +H"
                          " __y_c() { __y_r=$?; command -p printf '" + commandStart + "'; return $__y_r; }"
                          " " + envFunction
                          " PS2='$(command -p printf \"\\001" + continuation + "\\002\")'\"$PS2\""
                          " PS1='$(command -p printf \"\\001" + commandDone
                            + emit nonce "A;n=\" $?)$((__y_p+=1))$(command -p printf \""
                            + "\\002\")'" ] }
        | _ -> None

    /// The line typed at an instrumented shell to run `command` as a block, with its stdin
    /// as `stdin` says.
    ///
    /// This is one half of a bargain, and the other half is in the drain: nothing the shell
    /// prints between this line going in and the block's start mark coming out is the
    /// block's output. That is where the shell's rendering of the line goes — the echo, a
    /// `>` per continuation line, the bell readline rings for the line-kill, the
    /// `{ … } </dev/null` around a command whose stdin is closed — and it goes nowhere: the
    /// transcript already holds the command as written, as its input record, and that is the
    /// one rendering of it anybody sees. Cut there rather than by matching the wrapper's text
    /// because there is no text to match: each shell echoes a two-line group differently
    /// (dash verbatim, bash with `> ` and a bell, zsh with cursor movement around every
    /// character), and one host echoed it twice.
    ///
    /// So every dialect has to mark a start, and this is where the one without a hook gets
    /// its mark: `sh` runs `__y_c` (defined by `rcFor`) at the head of the line. A prefix,
    /// so a trailing comment and a heredoc's body are untouched, which a suffix could not
    /// promise — and inside the brace group when stdin is closed, so the mark is printed
    /// with the command's redirection already in place.
    ///
    /// The loan goes first, before the start mark on the dialect that has one in the line:
    /// both hand `$?` through and neither prints, so the order is the reader's — what the
    /// block was lent, then that it started, then the command.
    let lineFor (shell: string) (stdin: BlockStdin) (env: BlockEnv) (command: string) : string =
        let lent = envLine env
        match shell with
        | "sh"
        | "dash" -> BlockStdin.wrap stdin (lent + "__y_c; " + command)
        | _ -> BlockStdin.wrap stdin (lent + command)

    /// The same block as its own process, where there is no shell to have typed the rc at
    /// (the degraded path): the function defined and called in the one line `sh -c` is
    /// handed, and nothing else — no marks, because nothing there reads them.
    let spawnLineFor (stdin: BlockStdin) (env: BlockEnv) (command: string) : string =
        if BlockEnv.isNone env then BlockStdin.wrap stdin command
        else BlockStdin.wrap stdin (envFunction + "; " + envLine env + command)

    /// How many prompts carrying a mark of ours the bootstrap makes the shell print once it
    /// is typed: one after the line that arms `PS1`, and one after every line behind it. A
    /// line ahead of `PS1` is answered by a prompt with no mark in it, so it is not counted;
    /// and none of them is a continuation, because every rc line is a whole command.
    ///
    /// The open-probe returns on the FIRST of these, so the rest are still on their way when
    /// the first block's line goes in — bash types `__y_armed=1` and the `trap` after `PS1` —
    /// and each is a primary prompt answering a line typed BEFORE the block's. Counted off the
    /// text rather than written down beside it, so a line added to an rc moves the count
    /// with it.
    let promptsOwedBy (instrumentation: ShellInstrumentation) : int =
        let lines = instrumentation.Rc.Split '\n'
        match lines |> Array.tryFindIndex (fun line -> line.StartsWith " PS1=") with
        | Some armed -> lines.Length - armed
        | None -> 0

/// The prompts a shell still owes for the lines it has been handed — what tells a prompt
/// that answers THIS block's line from one that answers a line typed before it.
///
/// It rests on one property every dialect here has: a shell prints exactly one prompt for
/// each line it reads, a primary one (`A`) when the line finished a command and a
/// continuation (`A;k=s`) when it did not — whether the command then ran, failed, or was
/// refused unparsed. So the prompts come back in the order the lines went in, and counting
/// is enough to say which line a prompt is for.
///
/// Why it is needed at all: a block whose line the shell REFUSES — a syntax error, a `!`
/// expansion that found no event — answers with a prompt and no start mark, and that
/// prompt is the only evidence the line was refused. But a prompt is also what every
/// earlier line answers with: the bootstrap's own leftovers (`Marks.promptsOwedBy`), and
/// the second line of a two-line block, which a shell that refused the first reads afresh
/// and refuses too. Taken for the next block's answer, either would settle that block as
/// refused before its line was even read.
///
/// Where the count can be wrong, it errs high: a prompt nobody typed for (a person's own
/// Enter while they held the terminal) is floored at nothing owed rather than borrowed
/// against the next line, and a line a running program reads as input is never answered
/// at all. A count that is too high only means a refusal goes unnoticed and the terminal
/// is declared lost instead, which is the older and louder failure.
[<RequireQualifiedAccess>]
type PromptLedger =
    /// This many prompts are owed for lines already typed.
    | Owed of int
    /// Not known: the instrumentation was typed into a shell in a state nobody knows (a
    /// re-arm). Whether its old `PS1` still marked decides how many of the rc's lines answer
    /// with a mark of ours — and that is exactly what is unknown about a terminal declared
    /// lost.
    | Unknown

module PromptLedger =

    /// A shell that has just been handed its bootstrap, from a known state: a fresh one.
    let opened (instrumentation: ShellInstrumentation) : PromptLedger =
        PromptLedger.Owed (Marks.promptsOwedBy instrumentation)

    /// `lines` more lines typed at the shell, each owed a prompt.
    let handed (lines: int) (ledger: PromptLedger) : PromptLedger =
        match ledger with
        | PromptLedger.Owed n -> PromptLedger.Owed (n + lines)
        | PromptLedger.Unknown -> PromptLedger.Unknown

    /// One prompt, of either kind, arrived.
    let prompted (ledger: PromptLedger) : PromptLedger =
        match ledger with
        | PromptLedger.Owed n -> PromptLedger.Owed (max 0 (n - 1))
        | PromptLedger.Unknown -> PromptLedger.Unknown

    /// Whether the NEXT prompt answers one of the last `lines` typed, rather than a line
    /// typed ahead of them.
    let reaches (lines: int) (ledger: PromptLedger) : bool =
        match ledger with
        | PromptLedger.Owed n -> n <= lines
        | PromptLedger.Unknown -> false

    /// Whether every line typed has been answered: the last prompt was the last line's.
    let caughtUp (ledger: PromptLedger) : bool =
        match ledger with
        | PromptLedger.Owed 0 -> true
        | PromptLedger.Owed _
        | PromptLedger.Unknown -> false

/// What a shell printed while the line it was handed for a block was awaited — the window
/// in which nothing is recorded (`Marks.lineFor`), because the shell is rendering the line
/// rather than running it. Kept so that whatever ends the window can SAY what the shell
/// said: a loss quotes it as evidence, and a refused line quotes it as the reason.
[<RequireQualifiedAccess>]
type LineAnswer =
    { /// The line as the shell was handed it, so its echo can be told from the shell's words.
      Line : string
      /// What the block was lent, which is taken back out of anything this says.
      Lent : BlockEnv
      /// The terminal's nonce, taken out too. A re-armed shell echoes its rc — the `PS1`
      /// line, nonce and all — and a mark's key quoted into a durable fact is the key handed
      /// to every reader of the log.
      Nonce : string
      /// Raw, and only its TAIL kept (`keep`).
      Printed : string
      /// What it had printed by the time it first came back to a primary prompt for this
      /// line: the shell's verdict on the first command it read. Kept apart because a
      /// two-line block the shell refused at its first line has its second refused as well —
      /// the `}` closing the agent's brace group, a syntax error of our own making — and the
      /// first refusal is the one that says what was wrong with the command.
      Verdict : string option
      /// Whether ANY primary prompt has come back since the line went in — all a shell whose
      /// prompts cannot be counted (`PromptLedger.Unknown`) can say about it.
      Prompted : bool }

module LineAnswer =

    /// The most a fact quotes of what the shell said.
    let cap = 512

    /// What is kept raw, generous beside `cap` so that the bound is applied AFTER the loan is
    /// taken out. Bounding first let the shell's echo of our own line — the longest thing in
    /// the window, loan and all — spend the whole budget, and the actual error, at the end,
    /// was the part that got cut.
    let private keep = 16 * 1024

    let start (line: string) (lent: BlockEnv) (nonce: string) : LineAnswer =
        { Line = line; Lent = lent; Nonce = nonce; Printed = ""; Verdict = None; Prompted = false }

    let private tail (bound: int) (text: string) : string =
        if text.Length > bound then text.Substring (text.Length - bound) else text

    /// More of what the shell printed.
    let printed (text: string) (answer: LineAnswer) : LineAnswer =
        { answer with Printed = tail keep (answer.Printed + text) }

    /// A prompt for a line typed BEFORE this one: what came ahead of it was that line's.
    let restart (answer: LineAnswer) : LineAnswer = { answer with Printed = "" }

    /// A primary prompt, which nothing can say was this line's or an earlier one's.
    let prompted (answer: LineAnswer) : LineAnswer = { answer with Prompted = true }

    /// The shell is back at a primary prompt for this line.
    let answered (answer: LineAnswer) : LineAnswer =
        match answer.Verdict with
        | Some _ -> prompted answer
        | None -> prompted { answer with Verdict = Some answer.Printed }

    let private redacted (answer: LineAnswer) (text: string) : string =
        let lent = BlockEnv.redact answer.Lent text
        if answer.Nonce = "" then lent else lent.Replace (answer.Nonce, "•")

    /// Control bytes escaped, so what a shell said cannot carry a mark or an escape into a
    /// fact that is read back on every screen.
    let legible (text: string) : string =
        text
        |> Seq.map (fun c -> if System.Char.IsControl c then sprintf "\\x%02x" (int c) else string c)
        |> String.concat ""

    /// Everything the window held, as evidence: the loan and the nonce taken out, control
    /// bytes escaped, and the END kept — which is where a shell's last word is.
    let evidence (answer: LineAnswer) : string = answer.Printed |> redacted answer |> legible |> tail cap

    /// What the shell said about the line, as a person would read it off the screen: a line
    /// per line, a carriage return overwriting what it returned over, escapes dropped, and
    /// the shell's echo of the line we typed left out — that was never the shell's to say,
    /// and with the loan in it, it was most of what used to be quoted.
    let words (answer: LineAnswer) : string =
        let echoes =
            answer.Line.Split '\n'
            |> Array.map (fun line -> (redacted answer line).Trim ())
            |> Array.filter (fun line -> line <> "")
        let echo (line: string) =
            echoes |> Array.exists (fun typed -> line = typed || line.EndsWith (" " + typed))
        answer.Verdict
        |> Option.defaultValue answer.Printed
        |> redacted answer
        |> Ansi.parse
        |> List.map (fun line ->
            let text =
                line.Spans
                |> List.map (fun span -> span.Text)
                |> String.concat ""
                |> String.filter (fun c -> not (System.Char.IsControl c))
            text.Trim ())
        |> List.filter (fun line -> line <> "" && not (echo line))
        |> String.concat "\n"
        |> tail cap
