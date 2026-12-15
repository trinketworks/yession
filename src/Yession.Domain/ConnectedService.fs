namespace Yession.Domain.Access

open Yession.Domain

/// Which service a person's own connection is for, as the agent is told it: the two a person
/// connects from a session's settings by name, and any MCP server they added by address. The
/// Manager cannot tell them apart (the header of `Connections.fs` says why), so the session
/// names the service from the storage name it chose.
///
/// Declared ahead of the events, because an offline ask (`OfflineAccessAsked`) and the wake it
/// owes name it.
[<RequireQualifiedAccess>]
type ConnectedService =
    | GitHub
    | Claude
    /// A person's own MCP server, by the name its tools are prefixed with.
    | Mcp of McpServerName

module ConnectedService =

    /// What an MCP server's word starts with. The same spelling as its storage name
    /// (`McpConnection.StoragePrefix`), and a `/` no `McpServerName` can hold, so no server
    /// is ever read back as "github" or "claude", whatever it is called.
    [<Literal>]
    let McpPrefix = "mcp/"

    /// The word the agent's tools take, and the word the wire keeps.
    let word (service: ConnectedService) : string =
        match service with
        | ConnectedService.GitHub -> "github"
        | ConnectedService.Claude -> "claude"
        | ConnectedService.Mcp server -> McpPrefix + McpServerName.value server

    let ofWord (word: string) : ConnectedService option =
        match word with
        | "github" -> Some ConnectedService.GitHub
        | "claude" -> Some ConnectedService.Claude
        | _ when word.StartsWith McpPrefix ->
            // Only the spelling `word` writes: a name `create` would trim is a different one.
            match McpServerName.create (word.Substring McpPrefix.Length) with
            | Ok server when McpPrefix + McpServerName.value server = word -> Some (ConnectedService.Mcp server)
            | _ -> None
        | _ -> None

    /// What a person calls it. A server is called what its tools are prefixed with: the name
    /// the person gave it, which is the only one this side holds.
    let name (service: ConnectedService) : string =
        match service with
        | ConnectedService.GitHub -> "GitHub"
        | ConnectedService.Claude -> "Claude"
        | ConnectedService.Mcp server -> McpServerName.value server
