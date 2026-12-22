namespace Yession.Domain.Sandboxes

open System

// A variable's value composed over what lies beneath it (`${env.NAME}`). Its own file, ahead of
// `Sandbox.fs`, because a sandbox's policy carries templates for its backend to resolve, and
// ahead of `Environment.fs`, whose declaration values can be one.

/// What a sandbox may ask the session's credential proxy for, by name (`${proxy.https}`). Asked
/// for, never given unasked: a declaration that names none of these is a sandbox the proxy
/// knows nothing about.
[<RequireQualifiedAccess>]
type ProxyValue =
    /// `${proxy.https}`: the URL a client is told as `HTTPS_PROXY` — this sandbox's own, with
    /// the capability that admits it.
    | Https
    /// `${proxy.ca-file}`: one file holding the proxy's authority AND every root the session
    /// trusts — a whole trust store, for a variable that replaces the client's.
    | CaFile
    /// `${proxy.ca-dir}`: a directory holding the proxy's authority alone — to ADD to a store
    /// the image already has (`${env.SSL_CERT_DIR}:${proxy.ca-dir}`).
    | CaDir

module ProxyValue =

    /// Each, as a reference writes it after `proxy.`.
    let all : (string * ProxyValue) list = [ "https", ProxyValue.Https; "ca-file", ProxyValue.CaFile; "ca-dir", ProxyValue.CaDir ]

    let name (value: ProxyValue) : string =
        all |> List.find (fun (_, v) -> v = value) |> fst

/// What the session says about itself, by name (`${session.version}`). Answered by the session
/// that starts the sandbox, from what it knows of its own process — never from the sandbox, and
/// never from a connection, so it needs nothing selected and is never refused.
[<RequireQualifiedAccess>]
type SessionValue =
    /// `${session.version}`: which build of Yession is running this session — what its
    /// `--version` says, and what its UI's footer shows (`dev`, `test` or `0.0.0-g<rev>` where
    /// a build cannot know a release number).
    | Version
    /// `${session.id}`: the id of this session, as its address and its events name it. A
    /// value another service can record about the work, such as AWS's role session name.
    | Id

module SessionValue =

    /// Each, as a reference writes it after `session.`.
    let all : (string * SessionValue) list = [ "version", SessionValue.Version; "id", SessionValue.Id ]

    let name (value: SessionValue) : string =
        all |> List.find (fun (_, v) -> v = value) |> fst

/// One piece of a variable's value that is composed rather than written out.
[<RequireQualifiedAccess>]
type TemplatePart =
    /// Text, as written.
    | Literal of string
    /// `${env.NAME}`: the value NAME would have in this sandbox without the declaration that
    /// says this — the image's own `ENV` under docker, the sandbox's baseline elsewhere, and
    /// whatever resources granted on top. Empty where it would have none.
    | Beneath of name: string
    /// `${proxy.…}`: something the session's credential proxy provides this sandbox, known
    /// once the sandbox is admitted to it — provided into the template (`provide`) before the
    /// sandbox is built, and so never left for a backend to resolve.
    | Proxy of ProxyValue
    /// `${session.…}`: something the session says about itself — answered into the template
    /// (`answer`) before the sandbox is built, like a proxy value, so a backend never sees one.
    | Session of SessionValue
    /// `${identity.token-file}`: the path, as the sandbox sees it, of the file that holds its
    /// identity token (`ResourceLeaf.Identity`). Provided (`provideIdentity`) before the
    /// sandbox is built, like a proxy value.
    | IdentityTokenFile
    /// The address at which the sandbox reaches the host its session runs on, which its
    /// backend writes in when it starts the sandbox (`resolve`). Only the session writes one,
    /// into what the credential proxy provides a container: a container's backend knows the
    /// address only when it puts the container on the session's network. A declaration cannot
    /// write one, so `parse` refuses the text `render` gives it.
    | ThisHost

/// A variable's value composed from pieces, rendered by the backend once it knows what lies
/// beneath — which for a container is only after its image has been pulled or built.
type EnvTemplate = TemplatePart list

module EnvTemplate =

    /// The namespaces this build knows. Others are refused by name, so a reference a later
    /// build would understand is never read as text this one silently kept.
    let private namespaces = [ "env.NAME"; "proxy.https"; "proxy.ca-file"; "proxy.ca-dir"; "session.version"; "session.id"; "identity.token-file" ]

    let private isNameChar (c: char) =
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '_'

    /// Whether `text` asks for composition at all. A value without `${` is plain text, and
    /// stays the case it always was.
    let composes (text: string) : bool = text.Contains "${"

    /// `text` as a template: `${env.NAME}` is a reference, `$${` is a literal `${`, and
    /// anything else is text. Refuses a reference it cannot read, naming it — an unclosed
    /// one, an unknown namespace, a name no environment could carry.
    /// The connection a value lends, when the value is exactly `${<connection>.token}` — the
    /// one place a token may be named (`EnvironmentVariableRef.Lent`).
    let lent (text: string) : string option =
        let trimmed = text.Trim ()
        if trimmed.StartsWith "${" && trimmed.EndsWith ".token}" && trimmed.IndexOf '}' = trimmed.Length - 1 then
            let connection = trimmed.Substring (2, trimmed.Length - 2 - ".token}".Length)
            if connection <> "" && connection <> "env" && connection <> "proxy" && connection <> "session" && connection <> "identity" && not (connection.Contains ".") then Some connection
            else None
        else None

    let parse (text: string) : Result<EnvTemplate, string> =
        let literal (acc: TemplatePart list) (piece: string) =
            match acc with
            | TemplatePart.Literal before :: rest -> TemplatePart.Literal (before + piece) :: rest
            | _ -> TemplatePart.Literal piece :: acc
        let rec go (at: int) (acc: TemplatePart list) =
            if at >= text.Length then Ok (List.rev acc)
            elif text.Substring(at).StartsWith "$${" then go (at + 3) (literal acc "${")
            elif text.Substring(at).StartsWith "${" then
                match text.IndexOf ('}', at + 2) with
                | -1 -> Error (sprintf "'%s' opens a reference at '${' that never closes with '}'" text)
                | close ->
                    let inner = text.Substring (at + 2, close - at - 2)
                    let unknown () =
                        Error (
                            sprintf
                                "'${%s}' is not a reference this build knows (it knows %s). Write '$${' for a literal '${'"
                                inner
                                (namespaces |> List.map (sprintf "${%s}") |> String.concat ", "))
                    match inner.Split ([| '.' |], 2) with
                    | [| "env"; name |] ->
                        if name <> "" && Seq.forall isNameChar name then go (close + 1) (TemplatePart.Beneath name :: acc)
                        else Error (sprintf "'${%s}' names no variable an environment could carry. A name holds only letters, digits and '_'" inner)
                    | [| "proxy"; field |] ->
                        match ProxyValue.all |> List.tryFind (fun (name, _) -> name = field) with
                        | Some (_, value) -> go (close + 1) (TemplatePart.Proxy value :: acc)
                        | None -> unknown ()
                    | [| "session"; field |] ->
                        match SessionValue.all |> List.tryFind (fun (name, _) -> name = field) with
                        | Some (_, value) -> go (close + 1) (TemplatePart.Session value :: acc)
                        | None -> unknown ()
                    | [| "identity"; "token-file" |] -> go (close + 1) (TemplatePart.IdentityTokenFile :: acc)
                    // A token composed into a larger value: the one place `lent` did not
                    // already take it, so the one place it is refused.
                    | [| _; "token" |] ->
                        Error (
                            sprintf
                                "'${%s}' is lent to each command for the act it runs as. It is returned when the next command starts. So it can only be a variable's whole value. See 'A lent token rotates per command' in docs/GAPS.md"
                                inner
                        )
                    | [| _; _ |] -> unknown ()
                    | _ ->
                        Error (sprintf "'${%s}' is not a reference. Write '${env.NAME}', or '$${' for a literal '${'" inner)
            else go (at + 1) (literal acc (string text.[at]))
        go 0 []

    /// The template as it would be written, so a declaration that crosses the command gate
    /// reads back as the file said it.
    /// Text as a template would write it: every `${` doubled. Split and joined rather than
    /// `Replace`d, because under Fable a replacement string is JavaScript's, where `$$` means
    /// one `$` — the escape would undo itself on the way out.
    let escape (text: string) : string = String.Join ("$${", text.Split ([| "${" |], System.StringSplitOptions.None))

    let render (template: EnvTemplate) : string =
        template
        |> List.map (fun part ->
            match part with
            | TemplatePart.Literal text -> escape text
            | TemplatePart.Beneath name -> sprintf "${env.%s}" name
            | TemplatePart.Proxy value -> sprintf "${proxy.%s}" (ProxyValue.name value)
            | TemplatePart.Session value -> sprintf "${session.%s}" (SessionValue.name value)
            | TemplatePart.IdentityTokenFile -> "${identity.token-file}"
            | TemplatePart.ThisHost -> "${sandbox.host}")
        |> String.concat ""

    /// What `template` asks the credential proxy for.
    let proxies (template: EnvTemplate) : ProxyValue list =
        template
        |> List.choose (fun part ->
            match part with
            | TemplatePart.Proxy value -> Some value
            | _ -> None)

    /// `template` with what the proxy provided written in — and a reference to something it
    /// did not provide refused by name, so a sandbox is never built with a reference nobody
    /// answered.
    let provide (provided: Map<ProxyValue, EnvTemplate>) (template: EnvTemplate) : Result<EnvTemplate, string> =
        let rec go (acc: TemplatePart list) (parts: TemplatePart list) =
            match parts with
            | [] -> Ok (List.rev acc)
            | TemplatePart.Proxy value :: rest ->
                match Map.tryFind value provided with
                | Some written -> go (List.rev written @ acc) rest
                | None -> Error (sprintf "'${proxy.%s}' was asked for and not provided" (ProxyValue.name value))
            | part :: rest -> go (part :: acc) rest
        go [] template

    /// Whether `template` names the identity token file.
    let asksIdentity (template: EnvTemplate) : bool = List.contains TemplatePart.IdentityTokenFile template

    /// `template` with the token file's path written in. Refused by name where the sandbox
    /// holds no identity, so a sandbox is never built with a reference nobody answered.
    let provideIdentity (tokenFile: string option) (template: EnvTemplate) : Result<EnvTemplate, string> =
        if not (asksIdentity template) then Ok template
        else
            match tokenFile with
            | Some path ->
                Ok (template |> List.map (function TemplatePart.IdentityTokenFile -> TemplatePart.Literal path | other -> other))
            | None ->
                Error
                    "'${identity.token-file}' names the sandbox's identity token, and no resource it selects grants one. Select a resource with identity: { audience: … }"

    /// `template` with what the session says about itself written in, as text. Total: a
    /// session always knows its own values, so there is nothing to refuse.
    let answer (session: SessionValue -> string) (template: EnvTemplate) : EnvTemplate =
        template
        |> List.map (fun part ->
            match part with
            | TemplatePart.Session value -> TemplatePart.Literal (session value)
            | other -> other)

    /// The value, given what lies beneath this sandbox's declaration. A reference to a
    /// variable nothing beneath sets contributes no text — which is what a shell's `$NAME`
    /// does, and what an author appending to a search path wants of an image that never set
    /// one — so the absent case is the empty piece, not an absence passed on. `host` is the
    /// address the sandbox reaches its session's host at, where its backend has one to write
    /// in (`ThisHost`).
    let resolve (host: string option) (beneath: string -> string option) (template: EnvTemplate) : string =
        template
        |> List.map (fun part ->
            match part with
            | TemplatePart.Literal text -> [ text ]
            | TemplatePart.Beneath name -> beneath name |> Option.toList
            | TemplatePart.ThisHost -> Option.toList host
            // Never reached with one: a proxy reference is provided into the template before
            // the sandbox is built (`provide`, in `WorkSandboxes`, which refuses the start
            // when it cannot be), so what reaches a backend holds none.
            | TemplatePart.Proxy _ -> []
            // Nor with one of these: answered (`answer`, in `WorkSandboxes`) before the build.
            | TemplatePart.Session _ -> []
            // Nor this: provided (`provideIdentity`, in `WorkSandboxes`) before the build.
            | TemplatePart.IdentityTokenFile -> [])
        |> List.concat
        |> String.concat ""

    /// Every template in `derived`, resolved over `beneath` — the environment the sandbox
    /// would have without them. So a variable composed over itself extends what it would
    /// otherwise have been, and one derived variable sees what lies beneath another, never
    /// what that other composed. Order-free, which is what makes it a map.
    let resolveAll (host: string option) (beneath: Map<string, string>) (derived: Map<string, EnvTemplate>) : Map<string, string> =
        derived |> Map.map (fun _ template -> resolve host (fun name -> Map.tryFind name beneath) template)

