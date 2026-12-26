# Nix

Use this page to install Yession from its flake, or to run the deployment of
[tailscale.md](tailscale.md) from a home-manager module under nix-darwin.

`packages.<system>.default` is `yession-manager`, `yession-session` and `yession-enter`
([`nix/packages.nix`](../../nix/packages.nix)). The package wraps them with the native WebRTC
addon, which it builds from source, and defaults `YESSION_BIN_CLAUDE`, `YESSION_BIN_GIT` and
`YESSION_BIN_DOCKER` to store paths.

`YESSION_BIN_CLAUDE` is the `claude` that the agent SDK ships, patched to run on a Nix host. The
package does not take it from nixpkgs, so the version of `claude` changes only when the version
of the SDK changes. Set the variable to run a different `claude`.

Set a `YESSION_BIN_*` variable in the environment of the Manager, and each session runs the
program that you named. Leave it unset, and each session runs the program of its own build, also
when `--spawn-bin` starts sessions on a newer build than the Manager. The wrapper records a
default that it filled in as `YESSION_BIN_*_DEFAULT`. Do not set that one.

Pin the input and leave its nixpkgs alone, because the package builds the addon against that
pin:

```nix
inputs.yession.url = "github:trinketworks/yession";
# NOT `inputs.yession.inputs.nixpkgs.follows = "nixpkgs"`: that trades a cached,
# tested native build for an untested one.
```

The module below is the deployment the project itself runs: home-manager under nix-darwin.
Its three agents make up all of [tailscale.md](tailscale.md), with the files of
[`examples/proxy`](../../examples/proxy/README.md) as they ship:

```nix
{ config, pkgs, inputs, ... }:
let
  yession = inputs.yession.packages.${pkgs.stdenv.hostPlatform.system}.default;
  proxy = "${inputs.yession}/examples/proxy";   # the Caddyfile and the reconciler
  origin = "https://host.example.ts.net:8321";  # scheme + host once, feeding both URLs
  stateDir = "${config.home.homeDirectory}/.local/state/yession";
  # The two doors that carry an identity, both sockets (tailscale.md). The proxy's is what
  # `sudo tailscale serve --bg --https=8321 unix:<proxySocket>` targets, once, as root.
  managerSocket = "${stateDir}/manager.sock";
  proxySocket = "${stateDir}/proxy.sock";
  proxyDir = "${stateDir}/proxy";
  logDir = "${config.home.homeDirectory}/Library/Logs/yession";

  # Paths as the kernel sees them (/private/etc, not /etc): the profile refuses
  # symlinked spellings. This repository's yession.yaml `wants:` both
  # `nix-container-store` and `github`. `github` asks the session's user once per
  # repository, because it is spent as them. The volume does not ask: it is shared by
  # every session on this host, so whether a repository may write it is yours, here.
  resources = pkgs.writeText "yession-resources.yaml" ''
    version: 1
    resources:
      # `maintain:` keeps the shared store bounded (resources.md, "Keeping the warm store bounded").
      nix-container-store:
        volume:
          name: yession-nix
          at: /nix
          # Required. `write` lets every repository that selects this change what
          # each other session builds from. `read` does not, and cannot be maintained.
          mode: write
          maintain: { pin: /nix/var/yession/pin, every: 10m }
        env:
          # nix obeys NIX_SSL_CERT_FILE before SSL_CERT_FILE. The nixos/nix image sets
          # NIX_SSL_CERT_FILE to its own bundle. Without this line, a sandbox that also
          # selects `github` cannot fetch a flake input from github.com, and does not start.
          # It is not in `github`, because `ca` sets the same variable. A sandbox that
          # selects two resources with different values for one variable is refused.
          NIX_SSL_CERT_FILE: ''${proxy.ca-file}
      # For a repo's CONTAINER sandboxes: the gateway (its git goes through the credential
      # proxy, told so by the session; an image that sets GIT_SSL_CAINFO must name a bundle
      # that holds the proxy's authority), and the credential proxy's URL, trust bundle
      # (every root, so replacing the image's loses nothing) and a token lent per command.
      github:
        connection: { github: [ git, api ] }
        env:
          HTTPS_PROXY: ''${proxy.https}
          SSL_CERT_FILE: ''${proxy.ca-file}
          # git ignores SSL_CERT_FILE. git obeys GIT_SSL_CAINFO before the
          # `http.<url>.sslCAInfo` that the session tells it. The nixos/nix image sets
          # GIT_SSL_CAINFO to its own bundle. Without this line, git in that image
          # refuses github.com.
          GIT_SSL_CAINFO: ''${proxy.ca-file}
          GH_TOKEN: ''${github.token}
          GITHUB_TOKEN: ''${github.token}
      # For `default`, which runs under srt: srt takes a connection by git alone.
      github-git:
        connection: { github: [ git ] }
      ca:
        mount: { from: /private/etc/ssl/cert.pem, mode: read }
        env:
          NIX_SSL_CERT_FILE: /private/etc/ssl/cert.pem
    # The ceiling on every container on this host. A repo's `mem_limit` and
    # `pids_limit` may be lower, never higher. The pool: one cgroup that holds every
    # session's containers, with a limit below the VM's total, so an overrun of the sum
    # stays inside it and the daemon lives. yession does not make it. The Colima start
    # wrapper makes `/sys/fs/cgroup/yession` at every boot, with memory.max = VM RAM -
    # 768 MiB (~7 GiB of the 8 GiB VM) and pids.max = 32768. A bare name works under
    # both cgroup drivers: `/yession` under cgroupfs, `yession.slice` under systemd.
    container:
      cgroup_parent: yession
    sandboxes:
      default:
        uses: [ ca ]
        wants: [ github-git ]
    agent:
      guidance: |
        A fresh container's first terminal takes minutes to open while the
        devshell is assembled; wait for it rather than retrying. Push to
        feature branches only.
  '';
in
{
  launchd.agents.yession-manager = {
    enable = true;
    config = {
      ProgramArguments = [
        "${yession}/bin/yession-manager"
        "--auth" "trusted-headers"
        "--socket" managerSocket
        # The default data dir is RELATIVE (`.yession`) and launchd does not start in $HOME.
        "--data-dir" "${config.home.homeDirectory}/.yession"
        "--idle-timeout" "30m"
      ];
      RunAtLoad = true;
      KeepAlive = true;
      EnvironmentVariables = {
        HOME = config.home.homeDirectory;
        YESSION_SESSION_RESOURCES = "${resources}";
        YESSION_MANAGER_URL = origin;
        YESSION_SESSION_URL = "${origin}/s/{id}";
        PATH = "/usr/bin:/bin:/usr/sbin:/sbin";
      };
      StandardOutPath = "${logDir}/manager.out.log";
      StandardErrorPath = "${logDir}/manager.err.log";
    };
  };

  # The proxy, on its socket, re-reading the session map under --watch.
  launchd.agents.yession-proxy = {
    enable = true;
    config = {
      ProgramArguments = [
        "${pkgs.caddy}/bin/caddy" "run"
        "--config" "${proxy}/caddy/Caddyfile" "--adapter" "caddyfile" "--watch"
      ];
      RunAtLoad = true;
      KeepAlive = true;
      EnvironmentVariables = {
        HOME = config.home.homeDirectory;
        YESSION_PROXY_SOCKET = proxySocket;
        YESSION_PROXY_MANAGER = "unix/${managerSocket}";
        YESSION_PROXY_SESSIONS = "${proxyDir}/sessions*.caddy";
        XDG_DATA_HOME = "${proxyDir}/caddy";
        XDG_CONFIG_HOME = "${proxyDir}/caddy";
      };
      StandardOutPath = "${logDir}/proxy.out.log";
      StandardErrorPath = "${logDir}/proxy.err.log";
    };
  };

  # The session routes. KeepAlive: it holds the stream open for its whole life.
  launchd.agents.yession-proxy-map = {
    enable = true;
    config = {
      ProgramArguments = [
        "${pkgs.nodejs_24}/bin/node" "${proxy}/main.mjs"
        "--manager" "unix:${managerSocket}"
        "--as" "proxy-map"
        "--out" "${proxyDir}/sessions.caddy"
        "--empty" "# no running sessions"
        "--template" ''
          @s_{id} path /s/{id} /s/{id}/*
          handle @s_{id} {
            reverse_proxy 127.0.0.1:{port}
          }
        ''
      ];
      RunAtLoad = true;
      KeepAlive = true;
      EnvironmentVariables.HOME = config.home.homeDirectory;
      StandardOutPath = "${logDir}/proxy-map.out.log";
      StandardErrorPath = "${logDir}/proxy-map.err.log";
    };
  };
}
```

Four choices in it are deliberate:

- **User agents, not root LaunchDaemons** — durable secrets ride the login Keychain, which only
  a login session has.
- **The profile and the Caddyfile ride the store** — one switch moves policy and process
  together, and one rollback restores both.
- **The session map does not** — a process writes it per launch, under `.local/state`, and
  nothing else writes there.
- **A plist change restarts the Manager, and that evicts every session.** For frequent
  upgrades, point `--spawn-bin` at a symlink that you promote. Its path is constant, so
  `ProgramArguments` do not change with the input, and sessions roll onto new builds as they
  idle ([lifetime.md](lifetime.md)). The proxy and the map ride out a Manager
  restart: the map empties while the Manager is unreachable and refills on the next frame.
