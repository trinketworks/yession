namespace Yession.Manager

open System
open Yession.Domain
open Yession.Codecs
open Yession.Domain.Sandboxes
open Yession.Domain.Access

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

/// The secrets envelope (Plan 06): the pure state behind the Manager's secret store,
/// and its explicit codec — the ONLY path between the store and bytes (the
/// `ManagerState`/`ManagerCodec` discipline). Values exist here only as per-entry
/// AES-256-GCM ciphertext, AAD-bound to the entry's scope+name, so the codec cannot
/// leak what it never holds and a ciphertext transplanted onto another entry fails
/// authentication. Metadata (scopes, names, timestamps) is cleartext BY DESIGN — it is
/// exactly what the list surface serves.
type SecretEntry =
    { Scope : SecretScope
      Name : SecretName
      CreatedAt : DateTimeOffset
      UpdatedAt : DateTimeOffset
      /// base64url, 12 random bytes — fresh per encryption, never reused under the KEK.
      Iv : string
      /// base64url AES-256-GCM output (ciphertext ‖ 16-byte tag, the WebCrypto layout).
      Ciphertext : string
      /// A connection credential's offline grant (`OfflineGrant`): cleartext metadata like
      /// the timestamps, because the Manager decides on it without opening the value. Always
      /// `None` on a generic secret, whose codec neither writes nor reads it.
      Offline : OfflineGrant option }

/// The store's two families, kept in two lists so that no key of one can name an entry of
/// the other (`SecretId` vs `ConnectionId`). A file at `Version` 1 predates the split and
/// holds everything in `Entries`; `SecretStore.openStore` sorts it, because sorting needs
/// the values and only the store can decrypt them.
///
/// Beside them, the MCP servers people declared (`McpConnection`): where each answers, which
/// is configuration and not a secret, so it is cleartext like the entries' metadata. A
/// server's credential, if it has one, is an ordinary connection entry under
/// `McpConnection.id`. One file, so that removing a server removes its credential in the
/// same write.
type SecretsFile =
    { /// Schema version — the migration hook (ManagerState discipline).
      Version : int
      /// Names WHICH KEK sealed these entries, so a decrypt failure distinguishes
      /// "sealed by a different key" from corruption — both loud, differently worded.
      KekId : string
      /// Generic secrets, in first-set order; (Scope, Name) is the key.
      Entries : SecretEntry list
      /// Connection credentials, in first-set order; (Scope, Name) is the key.
      Connections : SecretEntry list
      /// MCP server declarations, in first-put order; (Scope, Server) is the key.
      McpServers : McpConnection list
      /// Each person's one grant for all their open MCP servers, beside the declarations it
      /// is about. A person's choice, not a server's: it stays when they remove their last
      /// open server, and covers the next one they add.
      OpenAway : OpenServersAway list }

/// Insert/find/remove over one family's list, keyed by (Scope, Name). Private to this file:
/// callers go through `SecretsFile`, whose functions name the family by the key's type.
module private EntryList =

    let tryFind (scope: SecretScope) (name: SecretName) (entries: SecretEntry list) : SecretEntry option =
        entries |> List.tryFind (fun e -> e.Scope = scope && e.Name = name)

    /// Insert or replace by (Scope, Name). A replaced entry keeps its CreatedAt and its offline
    /// grant: a refresh, a re-paste or a new sign-in replaces the VALUE, and the owner's
    /// standing choice about where it may be used is not the value. Here, so that no writer of
    /// a credential has to remember to carry it.
    let upsert (entry: SecretEntry) (entries: SecretEntry list) : SecretEntry list =
        match tryFind entry.Scope entry.Name entries with
        | Some existing ->
            entries
            |> List.map (fun e ->
                if e.Scope = entry.Scope && e.Name = entry.Name then
                    { entry with CreatedAt = existing.CreatedAt; Offline = existing.Offline }
                else e)
        | None -> entries @ [ entry ]

    let remove (scope: SecretScope) (name: SecretName) (entries: SecretEntry list) : SecretEntry list =
        entries |> List.filter (fun e -> not (e.Scope = scope && e.Name = name))

module SecretsFile =

    let currentVersion = 2

    let empty (kekId: string) : SecretsFile =
        { Version = currentVersion; KekId = kekId; Entries = []; Connections = []; McpServers = []; OpenAway = [] }

    let tryFind (id: SecretId) (file: SecretsFile) : SecretEntry option =
        EntryList.tryFind id.Scope id.Name file.Entries

    let upsert (entry: SecretEntry) (file: SecretsFile) : SecretsFile =
        { file with Entries = EntryList.upsert entry file.Entries }

    let remove (id: SecretId) (file: SecretsFile) : SecretsFile =
        { file with Entries = EntryList.remove id.Scope id.Name file.Entries }

    /// The metadata listing for one scope. Returns `SecretMetadata` — a type that
    /// cannot carry a value.
    let list (scope: SecretScope) (file: SecretsFile) : SecretMetadata list =
        file.Entries
        |> List.filter (fun e -> e.Scope = scope)
        |> List.map (fun e ->
            { SecretMetadata.Id = { SecretId.Scope = e.Scope; SecretId.Name = e.Name }
              SecretMetadata.CreatedAt = e.CreatedAt
              SecretMetadata.UpdatedAt = e.UpdatedAt })

    let tryFindConnection (id: ConnectionId) (file: SecretsFile) : SecretEntry option =
        EntryList.tryFind id.Scope id.Name file.Connections

    let upsertConnection (entry: SecretEntry) (file: SecretsFile) : SecretsFile =
        { file with Connections = EntryList.upsert entry file.Connections }

    /// Set a stored connection's offline grant without touching its value. `None` when there is
    /// no such connection: a grant on nothing would outlive the thing it is about.
    let setConnectionOffline (id: ConnectionId) (grant: OfflineGrant option) (file: SecretsFile) : SecretsFile option =
        match EntryList.tryFind id.Scope id.Name file.Connections with
        | None -> None
        | Some _ ->
            Some
                { file with
                    Connections =
                        file.Connections
                        |> List.map (fun e -> if e.Scope = id.Scope && e.Name = id.Name then { e with Offline = grant } else e) }

    /// Every stored connection's identity and grant, across every scope: what the Manager
    /// computes a launch's offline set from (`OfflineGrant.grantedHere`).
    let connectionGrants (file: SecretsFile) : (ConnectionId * OfflineGrant option) list =
        file.Connections
        |> List.map (fun e -> { ConnectionId.Scope = e.Scope; ConnectionId.Name = e.Name }, e.Offline)

    let private isMcpServer (id: ConnectionId) (server: McpConnection) = McpConnection.id server = id

    /// Whether anything is stored under this id: a credential, or an MCP server's declaration.
    let holdsConnection (id: ConnectionId) (file: SecretsFile) : bool =
        Option.isSome (tryFindConnection id file) || List.exists (isMcpServer id) file.McpServers

    /// Everything stored under a connection id: its credential with its offline grant, and,
    /// for an MCP server, its declaration. A disconnect is of the id, so it leaves nothing
    /// behind for the next connection of that name to inherit.
    let removeConnection (id: ConnectionId) (file: SecretsFile) : SecretsFile =
        { file with
            Connections = EntryList.remove id.Scope id.Name file.Connections
            McpServers = file.McpServers |> List.filter (isMcpServer id >> not) }

    /// Declare an MCP server, or change one, by (Scope, Server). A changed endpoint drops the
    /// stored credential in the same write: a credential was given for the server at one
    /// address, and anyone who may declare in a shared scope could otherwise point a key
    /// someone else stored at a server of their own.
    let putMcpServer (server: McpConnection) (file: SecretsFile) : SecretsFile =
        let id = McpConnection.id server
        match file.McpServers |> List.tryFind (isMcpServer id) with
        | Some existing when existing = server -> file
        | Some _ ->
            { file with
                Connections = EntryList.remove id.Scope id.Name file.Connections
                McpServers = file.McpServers |> List.map (fun held -> if isMcpServer id held then server else held) }
        | None -> { file with McpServers = file.McpServers @ [ server ] }

    /// Replace one person's grant for their open servers. `None` removes it: off is no grant.
    let setOpenAway (owner: UserId) (grant: OfflineGrant option) (file: SecretsFile) : SecretsFile =
        let others = file.OpenAway |> List.filter (fun away -> away.Owner <> owner)
        match grant with
        | None -> { file with OpenAway = others }
        | Some grant -> { file with OpenAway = others @ [ { Owner = owner; Grant = grant } ] }

    let listMcpServers (scope: SecretScope) (file: SecretsFile) : McpConnection list =
        file.McpServers |> List.filter (fun server -> server.Scope = scope)

    let listConnections (scope: SecretScope) (file: SecretsFile) : ConnectionMetadata list =
        file.Connections
        |> List.filter (fun e -> e.Scope = scope)
        |> List.map (fun e ->
            { ConnectionMetadata.Id = { ConnectionId.Scope = e.Scope; ConnectionId.Name = e.Name }
              ConnectionMetadata.CreatedAt = e.CreatedAt
              ConnectionMetadata.UpdatedAt = e.UpdatedAt
              ConnectionMetadata.Offline = e.Offline })

module SecretsCodec =

    let private secretName : Codec<SecretName> =
        { Encode = SecretName.value >> Encode.string
          Decode =
            Decode.string
            |> Decode.andThen (fun raw ->
                match SecretName.create raw with
                | Ok v -> Decode.succeed v
                | Error e -> Decode.fail e) }

    /// A person's id, as their scope's `sub`. Shared with the control wire.
    let userSubject : Codec<UserId> =
        { Encode = UserId.value >> Encode.string
          Decode =
            Decode.string
            |> Decode.andThen (fun raw ->
                match UserId.create raw with
                | Ok v -> Decode.succeed v
                | Error e -> Decode.fail e) }

    /// Shared with the control wire:
    /// {"kind":"session",...} | {"kind":"user",...} | {"kind":"local"}. A stored `peer` entry
    /// is a scope this build no longer has (see `SecretScope`), and the user said no
    /// deployment holds one — so it is refused as unknown rather than read into anything.
    /// `local` carries no key — the deployment IS the owner, so there is nothing to name.
    let secretScope : Codec<SecretScope> =
        { Encode =
            (fun scope ->
                match scope with
                | SessionScope sessionId ->
                    Encode.object [ "kind", Encode.string "session"; "sessionId", Codec.sessionId.Encode sessionId ]
                | UserScope user ->
                    Encode.object [ "kind", Encode.string "user"; "sub", userSubject.Encode user ]
                | LocalScope ->
                    Encode.object [ "kind", Encode.string "local" ])
          Decode =
            Decode.field "kind" Decode.string
            |> Decode.andThen (function
                | "session" -> Decode.field "sessionId" Codec.sessionId.Decode |> Decode.map SessionScope
                | "user" -> Decode.field "sub" userSubject.Decode |> Decode.map UserScope
                | "local" -> Decode.succeed LocalScope
                | other -> Decode.fail (sprintf "Unknown secret scope: %s" other)) }

    let secretMetadata : Codec<SecretMetadata> =
        { Encode =
            fun (m: SecretMetadata) ->
                Encode.object
                    [ "scope", secretScope.Encode m.Id.Scope
                      "name", secretName.Encode m.Id.Name
                      "createdAt", Codec.timestamp.Encode m.CreatedAt
                      "updatedAt", Codec.timestamp.Encode m.UpdatedAt ]
          Decode =
            Decode.object (fun get ->
                { SecretMetadata.Id =
                    { Scope = get.Required.Field "scope" secretScope.Decode
                      Name = get.Required.Field "name" secretName.Decode }
                  SecretMetadata.CreatedAt = get.Required.Field "createdAt" Codec.timestamp.Decode
                  SecretMetadata.UpdatedAt = get.Required.Field "updatedAt" Codec.timestamp.Decode }) }

    /// `{"kind":"all"}` | `{"kind":"sessions","ids":[...]}`. Shared with the control wire.
    let offlineGrant : Codec<OfflineGrant> =
        { Encode =
            fun grant ->
                match grant with
                | OfflineGrant.AllMySessions -> Encode.object [ "kind", Encode.string "all" ]
                | OfflineGrant.Sessions sessions ->
                    Encode.object
                        [ "kind", Encode.string "sessions"
                          "ids", sessions |> Set.toList |> List.map Codec.sessionId.Encode |> Encode.list ]
          Decode =
            Decode.field "kind" Decode.string
            |> Decode.andThen (function
                | "all" -> Decode.succeed OfflineGrant.AllMySessions
                | "sessions" ->
                    Decode.field "ids" (Decode.list Codec.sessionId.Decode)
                    |> Decode.map (Set.ofList >> OfflineGrant.Sessions)
                | other -> Decode.fail (sprintf "Unknown offline grant: %s" other)) }

    /// A stored entry. `offline` is a connection's alone: written only when there is a grant,
    /// so an entry without one is byte-for-byte what it has always been, and read as `None`
    /// when absent. The file stays version 2: a version 2 build that predates the field
    /// ignores it and drops it at its next write, which reads as "off" — the safe direction.
    ///
    /// A grant this build cannot read (a kind from a newer build, a session id that does not
    /// parse, a "sessions" that names none) reads as no grant rather than refusing the whole
    /// file: refusing it would refuse every credential with it, for the want of a permission
    /// whose absence only ever means "ask the owner to sign in".
    let private entryCodec (withOffline: bool) : Codec<SecretEntry> =
        { Encode =
            fun (e: SecretEntry) ->
                Encode.object
                    ([ "scope", secretScope.Encode e.Scope
                       "name", secretName.Encode e.Name
                       "createdAt", Codec.timestamp.Encode e.CreatedAt
                       "updatedAt", Codec.timestamp.Encode e.UpdatedAt
                       "iv", Encode.string e.Iv
                       "ciphertext", Encode.string e.Ciphertext ]
                     @ (match withOffline, e.Offline with
                        | true, Some grant -> [ "offline", offlineGrant.Encode grant ]
                        | _ -> []))
          Decode =
            Decode.object (fun get ->
                { SecretEntry.Scope = get.Required.Field "scope" secretScope.Decode
                  SecretEntry.Name = get.Required.Field "name" secretName.Decode
                  SecretEntry.CreatedAt = get.Required.Field "createdAt" Codec.timestamp.Decode
                  SecretEntry.UpdatedAt = get.Required.Field "updatedAt" Codec.timestamp.Decode
                  SecretEntry.Iv = get.Required.Field "iv" Decode.string
                  SecretEntry.Ciphertext = get.Required.Field "ciphertext" Decode.string
                  SecretEntry.Offline =
                    if not withOffline then None
                    else
                        get.Optional.Field "offline" (Decode.oneOf [ offlineGrant.Decode |> Decode.map Some; Decode.succeed None ])
                        |> Option.flatten
                        |> Option.filter (fun grant ->
                            match grant with
                            | OfflineGrant.Sessions sessions -> not (Set.isEmpty sessions)
                            | OfflineGrant.AllMySessions -> true) }) }

    /// A declared MCP server. Shared with the control wire.
    let mcpServer : Codec<McpConnection> =
        { Encode =
            fun (server: McpConnection) ->
                Encode.object
                    [ "scope", secretScope.Encode server.Scope
                      "server", Codec.mcpServerName.Encode server.Server
                      "endpoint", Codec.mcpEndpoint.Encode server.Endpoint
                      "auth", Codec.mcpAuth.Encode server.Auth ]
          Decode =
            Decode.object (fun get ->
                { McpConnection.Scope = get.Required.Field "scope" secretScope.Decode
                  McpConnection.Server = get.Required.Field "server" Codec.mcpServerName.Decode
                  McpConnection.Endpoint = get.Required.Field "endpoint" Codec.mcpEndpoint.Decode
                  // Absent from a declaration written before servers said what they ask
                  // for: read as open. A credential it has still says what it is
                  // (`McpAuth.ofCredential`); only one with none reads as working.
                  McpConnection.Auth = get.Optional.Field "auth" Codec.mcpAuth.Decode |> Option.defaultValue McpAuth.Open }) }

    /// The declarations in a file or a frame, each read on its own: one this build cannot read
    /// (a header a newer build admits) is passed over rather than refusing the rest, and with
    /// it every credential in the file. A server passed over is one nobody's turn has, which
    /// claims less. Absent reads as none: a file or a Manager from before declarations.
    let mcpServers (get: Decode.IGetters) : McpConnection list =
        get.Optional.Field "mcpServers" (Decode.list (Decode.oneOf [ mcpServer.Decode |> Decode.map Some; Decode.succeed None ]))
        |> Option.defaultValue []
        |> List.choose id

    /// One person's grant for their open servers, `{"sub":...,"grant":{...}}`.
    let private openAway : Codec<OpenServersAway> =
        { Encode =
            fun (away: OpenServersAway) ->
                Encode.object [ "sub", userSubject.Encode away.Owner; "grant", offlineGrant.Encode away.Grant ]
          Decode =
            Decode.object (fun get ->
                { OpenServersAway.Owner = get.Required.Field "sub" userSubject.Decode
                  OpenServersAway.Grant = get.Required.Field "grant" offlineGrant.Decode }) }

    /// The grants for open servers, each read on its own as an entry's `offline` is: one this
    /// build cannot read (or a "sessions" that names none) is no grant, which only ever means
    /// the owner's open servers wait for them. Absent reads as none: a file from before them.
    let private openAways (get: Decode.IGetters) : OpenServersAway list =
        get.Optional.Field "mcpOpenAway" (Decode.list (Decode.oneOf [ openAway.Decode |> Decode.map Some; Decode.succeed None ]))
        |> Option.defaultValue []
        |> List.choose id
        |> List.filter (fun away ->
            match away.Grant with
            | OfflineGrant.Sessions sessions -> not (Set.isEmpty sessions)
            | OfflineGrant.AllMySessions -> true)

    let private secretEntry : Codec<SecretEntry> = entryCodec false
    let private connectionEntry : Codec<SecretEntry> = entryCodec true

    /// The refusal of a file a newer build wrote, in `ManagerCodec`'s wording.
    let newerBuild (version: int) : string =
        sprintf "secrets store schema version %d was written by a newer build (this one reads %d)" version SecretsFile.currentVersion

    let secretsFile : Codec<SecretsFile> =
        { Encode =
            fun (f: SecretsFile) ->
                Encode.object
                    [ "version", Encode.int f.Version
                      "kekId", Encode.string f.KekId
                      "entries", f.Entries |> List.map secretEntry.Encode |> Encode.list
                      "connections", f.Connections |> List.map connectionEntry.Encode |> Encode.list
                      "mcpServers", f.McpServers |> List.map mcpServer.Encode |> Encode.list
                      "mcpOpenAway", f.OpenAway |> List.map openAway.Encode |> Encode.list ]
          // Version-DISPATCHED, as `ManagerCodec` is. A version 1 file has no `connections`:
          // it predates the split, and everything it holds is in `entries` until the store
          // sorts it. `mcpServers` is optional within version 2, as `offline` is on an entry: a
          // version 2 build from before it ignores it and drops it at its next write, which
          // leaves each server's credential stored with no server to send it to — the safe
          // direction. `mcpOpenAway` likewise: dropped, it reads as off. A version this build has never heard of is refused rather than read as
          // the newest one it knows: read that way, a downgrade would drop what it does not
          // recognise and save the loss back over the original.
          Decode =
            Decode.field "version" Decode.int
            |> Decode.andThen (fun version ->
                let file (connections: Decode.IGetters -> SecretEntry list) =
                    Decode.object (fun get ->
                        { SecretsFile.Version = version
                          SecretsFile.KekId = get.Required.Field "kekId" Decode.string
                          SecretsFile.Entries = get.Required.Field "entries" (Decode.list secretEntry.Decode)
                          SecretsFile.Connections = connections get
                          SecretsFile.McpServers = mcpServers get
                          SecretsFile.OpenAway = openAways get })
                match version with
                | 1 -> file (fun _ -> [])
                | 2 -> file (fun get -> get.Required.Field "connections" (Decode.list connectionEntry.Decode))
                | _ -> Decode.fail (newerBuild version)) }

    let toString (file: SecretsFile) : string =
        secretsFile.Encode file |> Encode.toString 2

    let fromString (json: string) : Result<SecretsFile, string> =
        Decode.fromString secretsFile.Decode json

    /// The schema version a file names, when it names one this build cannot read. Read
    /// before the whole file, so a newer build's file is refused as that and not as corrupt.
    let newerVersionOf (json: string) : int option =
        match Decode.fromString (Decode.field "version" Decode.int) json with
        | Ok version when version > SecretsFile.currentVersion -> Some version
        | _ -> None
