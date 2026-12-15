namespace Yession.Domain.Access

open Yession.Domain

// The connection-status frame, after `McpConnections.fs` because it carries a person's MCP
// server declarations beside the credential rows of `Connections.fs`.

/// The status-stream frame: every connection the receiving launch may currently read, and
/// the MCP servers declared in the scopes it reads (`McpConnection`). A server's credential,
/// if it has one, is a row of `Connections` under `McpConnection.id`; the declaration is
/// here whether or not there is one, so where a server answers is readable without a turn.
type ConnectionStatusList =
    { Connections : ConnectionStatus list
      McpServers : McpConnection list }

module ConnectionStatusList =

    /// Whether this person is signed in to the launch the frame is for: a person verified
    /// into a launch is one whose own connections it may read, and the frame lists exactly
    /// those. A peer is never verified into anything, and its records are not the Manager's
    /// to refuse, so a peer is always here.
    ///
    /// A person whose connection is bound here on their offline grant (`OfflineGrant`) is
    /// present too, on purpose: the Manager reads their records to this launch on the same
    /// grant, so what the session can do for them matches what the frame says.
    let present (statuses: Map<ConnectionId, ConnectionStatus>) (person: Principal) : bool =
        match person with
        | Principal.User user -> statuses |> Map.exists (fun id _ -> id.Scope = UserScope user)
        | Principal.Peer _ -> true

    /// Whose authority a `forward:` could newly be resolved on, between two frames — in the
    /// shape the `yession.yaml` fold takes it: `Some person` for a credential of theirs,
    /// `None` for one the session reaches with nobody named (its own scope, or the
    /// deployment's unattributed one).
    ///
    /// What it answers is "who just arrived". The Manager grows a launch's readable set on
    /// exactly two occasions: a person verifies into the launch, and a person connects
    /// something new. Both mean there is now a credential to resolve where before there
    /// was not, and the fold that ran at boot on nobody's authority — and refused every
    /// `forward:` for want of one — wants running again. Read off the frame rather than
    /// told by the Manager, because the frame is the one thing the session is already
    /// given about this.
    ///
    /// A connection that LEFT is not an arrival — what a departure calls for is nothing,
    /// since a sandbox already started keeps what it was given.
    let arrivals
        (before: Map<ConnectionId, ConnectionStatus>)
        (after: Map<ConnectionId, ConnectionStatus>)
        : CredentialFor list =
        after
        |> Map.toList
        |> List.choose (fun (id, _) ->
            if Map.containsKey id before then None
            else
                match id.Scope with
                | UserScope user -> Some (CredentialFor.Person (Principal.User user))
                | SessionScope _ | LocalScope -> Some CredentialFor.Deployment)
        |> List.distinct
