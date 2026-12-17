namespace Yession.Domain.Access

open Yession.Domain

// The connection-status frame, after `McpConnections.fs` because it carries a person's MCP
// server declarations beside the credential rows of `Connections.fs`.

/// The status-stream frame: every connection the receiving launch may currently read, and
/// the MCP servers declared in the scopes it reads (`McpConnection`). A server's credential,
/// if it has one, is a row of `Connections` under `McpConnection.id`; the declaration is
/// here whether or not there is one, so where a server answers is readable without a turn.
///
/// `OpenAway` is how each person signed in to the launch has chosen, from this session, to
/// let their open MCP servers (`McpAuth.Open`, no credential) be used while they are away:
/// one choice for all of them (`OpenServersAway`), because an open server has no credential
/// for a per-server grant to be stored with.
type ConnectionStatusList =
    { Connections : ConnectionStatus list
      McpServers : McpConnection list
      OpenAway : Map<UserId, OfflineChoice> }

/// A person's one grant for all their open MCP servers, apart from any credential: an open
/// server has none to store a grant with. The same `OfflineGrant` a credential carries, read
/// by its owner (`OfflineGrant.coversOwner`), so "this session" and "all my sessions" mean
/// what they mean on every other connection.
type OpenServersAway = { Owner : UserId; Grant : OfflineGrant }

module OpenServersAway =

    /// Whether a declaration is an open server: declared open, and with no credential stored
    /// under its id. A server that asks for a key or a sign-in stays out without its own
    /// credential's grant, whatever this one says.
    let isOpen (credentialed: ConnectionId -> bool) (server: McpConnection) : bool =
        server.Auth = McpAuth.Open && not (credentialed (McpConnection.id server))

    /// The open servers a launch of `sessionId` gets from people NOT signed in to it, on their
    /// grant for open servers. `signedIn` already have every declaration in their scope; a
    /// person's grant brings only the servers declared in their own scope (`UserScope`),
    /// because a session's own servers reach it with nobody signed in already.
    let serversHere
        (sessionId: SessionId)
        (members: Set<UserId>)
        (signedIn: Set<UserId>)
        (grants: OpenServersAway list)
        (declaredIn: SecretScope -> McpConnection list)
        (credentialed: ConnectionId -> bool)
        : McpConnection list =
        grants
        |> List.filter (fun away ->
            not (Set.contains away.Owner signedIn)
            && OfflineGrant.coversOwner sessionId members away.Owner (Some away.Grant))
        |> List.collect (fun away -> declaredIn (UserScope away.Owner) |> List.filter (isOpen credentialed))

    /// How each signed-in person's grant for open servers reads from this session.
    let choices
        (sessionId: SessionId)
        (members: Set<UserId>)
        (signedIn: Set<UserId>)
        (grants: OpenServersAway list)
        : Map<UserId, OfflineChoice> =
        signedIn
        |> Set.toList
        |> List.map (fun user ->
            let grant = grants |> List.tryFind (fun away -> away.Owner = user) |> Option.map (fun away -> away.Grant)
            user, OfflineGrant.hereFor sessionId members user grant)
        |> Map.ofList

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
