module Yession.Host.IdentityTokens

// A sandbox's identity token (`ResourceLeaf.Identity`): the Manager signs it, and this
// module keeps it in a file that the sandbox reads (`${identity.token-file}`). The file is
// in the session's data directory, beside the sandbox's home and workspace and never in
// them, so no command in the sandbox can write it.
//
// The session mints the first token before the sandbox starts, and a failure refuses the
// start. A timer then mints a new token every five minutes, and each token lives fifteen. A failed
// renewal keeps the old file and tries again at the next tick, so a relying party sees a
// valid token through two failed renewals. A client reads the file again at each refresh
// (all four AWS SDKs do), so a new token needs no step in the sandbox.

open Yession.Domain
open Yession.Domain.Sandboxes
open Yession.Oidc

/// Where a container sees the directory. The directory is bound, not the file: a bind of
/// one file keeps the old inode when a rename replaces the file.
[<Literal>]
let inContainer = "/run/yession/identity"

[<Literal>]
let fileName = "token"

/// How often the session mints a new token.
let renewEvery = System.TimeSpan.FromMinutes 5.

/// The directory that holds one sandbox's token, on the host.
let directoryFor (dataDir: string) (sandbox: SandboxRef) : string =
    sprintf "%s/sandboxes/%s/identity" dataDir (SandboxRef.slug sandbox)

/// What the sandbox reads, as THIS backend shows it, and what it needs to read it. This
/// refuses srt, as the credential proxy does: an srt sandbox is the agent's, and a token
/// a model can read is a credential that a prompt can spend.
let seen (backend: SandboxBackend) (sandbox: SandboxRef) (hostDir: string) : Result<string * WorkSandboxes.Provision, string> =
    match backend with
    | DockerBackend ->
        Ok (
            inContainer + "/" + fileName,
            { WorkSandboxes.Provision.empty with
                Binds = [ { From = hostDir; At = inContainer; Mode = ResourceMountMode.Read } ] }
        )
    // Its profile confines reads, so it gets the read of the directory.
    | SeatbeltBackend -> Ok (hostDir + "/" + fileName, { WorkSandboxes.Provision.empty with Reads = [ hostDir ] })
    | HostBackend -> Ok (hostDir + "/" + fileName, WorkSandboxes.Provision.empty)
    | SrtBackend ->
        Error (
            sprintf
                "sandbox '%s' is confined by srt. An identity token is for a container or seatbelt sandbox."
                (SandboxRef.render sandbox)
        )

/// The provider a sandbox registry asks. `mint` is the control channel's
/// (`ControlClient.mintIdentityToken`). `log` hears each failed renewal.
let providerEvery
    (every: System.TimeSpan)
    (dataDir: string)
    (backendOf: SandboxRef -> SandboxBackend)
    (mint: IdentityTokenRequest -> Async<Result<IdentityTokenResponse, string>>)
    (log: string -> unit)
    : WorkSandboxes.IdentityProvider =
    let mutable timers : Map<SandboxRef, int> = Map.empty
    let stop (sandbox: SandboxRef) =
        match Map.tryFind sandbox timers with
        | Some handle ->
            Fable.Core.JS.clearInterval handle
            timers <- Map.remove sandbox timers
        | None -> ()
    { Provide =
        fun sandbox repository audience ->
            async {
                let hostDir = directoryFor dataDir sandbox
                match seen (backendOf sandbox) sandbox hostDir with
                | Error e -> return Error e
                | Ok (path, provision) ->
                    let request =
                        { IdentityTokenRequest.Sandbox = SandboxRef.render sandbox
                          IdentityTokenRequest.Repository = RepoRef.value repository
                          IdentityTokenRequest.Audience = audience }
                    let write (response: IdentityTokenResponse) =
                        Fs.writeTextAtomic (hostDir + "/" + fileName) response.Token
                    match! mint request with
                    | Error e -> return Error (sprintf "the Manager did not sign an identity token for '%s': %s" audience e)
                    | Ok first ->
                        write first
                        stop sandbox
                        let renew () =
                            Async.StartImmediate (
                                async {
                                    match! mint request with
                                    | Ok next -> write next
                                    | Error e ->
                                        log (
                                            sprintf
                                                "sandbox '%s': the identity token was not renewed, and the old one stays: %s"
                                                (SandboxRef.render sandbox)
                                                e
                                        )
                                })
                        timers <- Map.add sandbox (Fable.Core.JS.setInterval renew (int every.TotalMilliseconds)) timers
                        return Ok (path, provision)
            }
      Release = stop }

/// `providerEvery` at `renewEvery`, the period a session uses.
let provider dataDir backendOf mint log = providerEvery renewEvery dataDir backendOf mint log
