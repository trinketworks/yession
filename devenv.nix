{ pkgs, lib, ... }:

# The single declaration for Yession's dev environment and tasks. The toolchain is the pinned
# nixpkgs (see `languages.*` below); tasks are devenv `scripts`. The installable Nix package and
# the npm tarball are derivations in nix/packages.nix (imported below, re-exposed as `outputs`
# and consumed directly by flake.nix); all compile/bundle/assemble logic lives in tasks.fsx.
let
  # The installable artifacts + the node-datachannel addon + the Nix node_modules tree, defined
  # outside devenv's module system so flake.nix can build them without pulling devenv (that is
  # what keeps `nix build .#yession` pure). Imported here for `outputs` and the dev node_modules.
  yession = import ./nix/packages.nix { inherit pkgs lib; };

  # apm-cli, HELD at 0.35.0: the version `apm.lock.yaml` was written by. nixpkgs has moved to
  # 0.38.0, and that is not a version this repository can follow by running `agents --install`.
  # 0.38 refuses the lock 0.35 wrote, and installed afresh it deploys the agent files somewhere
  # else: an `applyTo: "**"` instruction is no longer written into `.claude/rules/` (Claude's
  # instructions converge on AGENTS.md), and a package arrives as a native plugin under
  # `.agents/plugins/`, declared in `.claude/settings.json`. Following it changes where an agent
  # in this checkout reads its instructions, which is a change to make on purpose and not as the
  # side effect of a nixpkgs bump.
  #
  # Until then this is nixpkgs' own expression for the package, with the source and the two
  # phases that went with it put back as they were at 0.35.0 (its dependencies have not moved).
  # To follow nixpkgs again: delete this, name `pkgs.apm-cli` below, and run `agents --install`.
  apm-cli = pkgs.apm-cli.overridePythonAttrs (old: rec {
    version = "0.35.0";
    src = pkgs.fetchFromGitHub {
      owner = "microsoft";
      repo = "apm";
      tag = "v${version}";
      hash = "sha256-bMitX/+lDi1ba+TuorfYdN5eSJb0U/vrDuEGLelDwxw=";
    };
    # The wheel does not include scripts/, so RuntimeManager's repository-relative fallback
    # does not work once installed.
    postPatch = ''
      substituteInPlace src/apm_cli/runtime/manager.py \
        --replace-fail 'repo_root = current_file.parent.parent.parent.parent  # Go up to repo root' 'repo_root = Path("${placeholder "out"}/share/apm-cli")'
    '';
    postInstall = ''
      install -Dm755 -t "$out/share/apm-cli/scripts/runtime" scripts/runtime/*
      install -Dm755 -t "$out/share/apm-cli/scripts" scripts/github-token-helper.sh
    '';
  });
in
{
  languages.javascript.enable = true;
  languages.javascript.package = pkgs.nodejs_24;
  languages.dotnet.enable = true;
  languages.dotnet.package = pkgs.dotnet-sdk_10;

  # dbus + gnome-keyring back the `Keyring` test capability on headless LINUX hosts:
  # `check Keyring` re-execs itself under a private, empty-password-unlocked Secret
  # Service when no session bus exists (see tasks.fsx keyringWrapper).
  #
  # Linux-only, and not as a preference — gnome-keyring has no darwin build, so listing it
  # unconditionally made the whole shell fail to EVALUATE on macOS ("Refusing to evaluate
  # package 'gnome-keyring' … not available on the requested hostPlatform"). Not a broken
  # test: `nix develop` could not be entered at all, so nothing on a Mac could reach the
  # toolchain through the documented path.
  #
  # Nothing is lost there. `needsKeyringWrap` (tasks.fsx) is gated on `IsLinux`, because a
  # desktop already has a Secret Service — the real Keychain — and `check Keyring` drives
  # that instead. The wrapper exists for hosts with no session bus, which macOS never is.
  #
  # bubblewrap + socat + ripgrep are the srt backend's Linux dependencies (and back the `Srt`
  # test capability). bubblewrap and socat are Linux-only for the same reason gnome-keyring is:
  # no darwin build, and macOS confines with Seatbelt, which ships with the OS. ripgrep is
  # listed with them because it is the same story — srt scans for its mandatory denies with it,
  # on Linux only.
  #
  # eudev backs the `Serial` capability alongside socat, and is Linux-only because the need
  # is: `SerialPort.list()` shells out to `udevadm` on Linux to learn a port's vendor and
  # product, and without it enumeration throws rather than answering. eudev rather than
  # systemd because it is the standalone udev — its `udevadm info` answers from sysfs with no
  # daemon running, which a container has none of. socat is what makes the rest testable with
  # no hardware: a PTY pair is a serial port at both ends.
  # uv + a CPython back the `Jumpstarter` capability: the jumpstarter example is a uv project,
  # and the suite that drives it runs `uv run --project`. UV_PYTHON_DOWNLOADS=never below is
  # what makes this interpreter the one it uses — otherwise uv fetches an interpreter of its
  # own, which is a second, unpinned toolchain arriving over the network mid-run.
  #
  # caddy backs the `Caddy` capability: the fronted-deployment E2E runs the proxy example's
  # own Caddyfile (examples/proxy/caddy) in front of a real Manager, so the file the README
  # tells an operator to deploy is the file the suite drives.
  #
  # zsh is the one dialect the terminal instruments that no host is guaranteed to have at a
  # path: the `Pty` cases open it from PATH to run the zsh rc for real beside bash and sh.
  #
  # gh is for the work sandboxes (yession.yaml), where the operator's `github` connection
  # lends it a stand-in token and the credential proxy. It belongs in the CONTAINER: on
  # macOS gh verifies TLS through the Security framework and ignores SSL_CERT_FILE, so
  # under srt it can trust neither the proxy's authority nor anything else.
  #
  # procps (`ps`, `pkill`) on Linux only: the work sandboxes' nixos/nix image has none, and
  # an agent stopping a scratch Manager there fell back to walking /proc by hand (session
  # NR5KB8B5). macOS has its own, which the store's would shadow for no gain.
  #
  # apm-cli generates the agent files (skills, rules, AGENTS.md) from .apm/ and apm.yml, and
  # checks them for drift (the `agents` verb). `apm.lock.yaml` records the version that wrote
  # it, and a move of that version is followed by `agents --install`. It is held where the lock
  # is, above, and not left to nixpkgs: see `apm-cli`.
  #
  # jq parses the payload of the PreToolUse hook (.claude/direct-tool-hook.sh). The harness runs
  # that hook outside this shell, so it reads jq from this shell's profile, which devenv links
  # at $DEVENV_DOTFILE/profile on every entry, and never from PATH. Declared here and not assumed
  # of the box: without one the hook fails open and says nothing.
  #
  # bashInteractive, explicitly: without it, the first `bash` this shell's PATH finds is
  # nixpkgs' plain `bash` — a dependency some other package pulled in for its own wrapper
  # scripts, built with no readline. yession.yaml's docker sandbox execs exactly that bash
  # as the terminal's shell ("the devshell's bash"), and readline is what turns a PS1's
  # `\[ … \]` into the zero-width bytes a prompt hook needs: without it they print as the
  # four literal characters, once per bootstrap prompt, ahead of every block (and so does
  # devenv's own `(devenv)` prompt branding, which assumes the same thing). Declaring it
  # here puts it ahead of the incidental one on PATH.
  #
  # openssh, on Linux: `sshd` for a person who connects to this repo's `dev` sandbox with
  # SSH (yession.yaml `wants: remote-ssh`, examples/ssh/serve). git brings the ssh client as
  # a dependency of its own, and does not put `sshd` on PATH. Nothing starts the daemon:
  # `serve` runs `sshd -i` for one connection at a time.
  packages =
    [ pkgs.git pkgs.gh pkgs.actionlint apm-cli pkgs.uv pkgs.python312 pkgs.caddy pkgs.zsh pkgs.jq
      pkgs.bashInteractive ]
    ++ lib.optionals pkgs.stdenv.hostPlatform.isLinux
         [ pkgs.dbus pkgs.gnome-keyring pkgs.bubblewrap pkgs.socat pkgs.ripgrep pkgs.eudev pkgs.procps
           pkgs.openssh ];

  # Name the confinement tools for the srt backend exactly as the installable's wrappers do
  # (nix/packages.nix), so a dev-shell run and an installed run confine through the same
  # binaries. Empty on darwin, where Seatbelt needs neither — the backend reads a blank the
  # same as unset.
  env.YESSION_BIN_BWRAP =
    lib.optionalString pkgs.stdenv.hostPlatform.isLinux "${pkgs.bubblewrap}/bin/bwrap";
  env.YESSION_BIN_SOCAT =
    lib.optionalString pkgs.stdenv.hostPlatform.isLinux "${pkgs.socat}/bin/socat";
  env.YESSION_BIN_RIPGREP =
    lib.optionalString pkgs.stdenv.hostPlatform.isLinux "${pkgs.ripgrep}/bin/rg";
  # A terminal's shell is started under it inside the sandbox, to take its pty as its
  # controlling terminal (bubblewrap's new session has none) — `SrtTools.Setsid` says why.
  env.YESSION_BIN_SETSID =
    lib.optionalString pkgs.stdenv.hostPlatform.isLinux "${lib.getExe' pkgs.util-linux "setsid"}";

  # The docker CLI that builds a docker sandbox's image, as the installable's wrappers name it.
  # nixpkgs' docker-client carries the buildx plugin, which the build needs.
  env.YESSION_BIN_DOCKER = "${pkgs.docker-client}/bin/docker";

  env.UV_PYTHON = "${pkgs.python312}/bin/python3.12";
  env.UV_PYTHON_DOWNLOADS = "never";

  env.DOTNET_CLI_TELEMETRY_OPTOUT = "1";
  env.DOTNET_NOLOGO = "1";

  # The Chromium the Browser-tier E2Es drive, from nixpkgs — so it is pinned by the same lock
  # as every other tool here, present before the suite starts, and fetched by Nix rather than
  # by the test run.
  #
  # `browsers-chromium`, not `browsers`: this repo launches Chromium and nothing else, and the
  # full set adds Firefox and WebKit — about a gigabyte no suite here ever opens.
  #
  # It replaces `npx playwright install --with-deps chromium`, and the improvement is not
  # tidiness. That command reached outside the build: `--with-deps` installs SYSTEM packages
  # (apt, as root) as a side effect of running tests, which works on a CI image and on nothing
  # else. nixpkgs instead patchelfs the same upstream build against an explicit X/GTK/NSS
  # closure and wraps it with SSL_CERT_FILE and FONTCONFIG_FILE, so on Linux it needs neither
  # apt nor root; on darwin it is the same app bundle Playwright would have downloaded, where
  # `--with-deps` was never anything but a no-op.
  #
  # The versions need not match. The locked nixpkgs has playwright-driver 1.64.1, whose
  # browsers are chromium-1248. Microsoft.Playwright (Directory.Packages.props) is 1.64.1 too,
  # but the two move apart between bumps, and left alone the NuGet one would look for its own
  # revision. It never looks: Browser.fs and the Node
  # launcher (src/Fable.NodeExtras/Chromium.fs) find the executable by NAME under any
  # `chromium-*` directory and pass it as the launch path, and `check Browser` passes across
  # that gap. What the pin buys is that the browser comes from this lock and not from the host,
  # so the test may not fall back to some other installed Chromium. A `devenv update` that
  # moves playwright-driver moves the revision too, and nothing here names it.
  env.PLAYWRIGHT_BROWSERS_PATH = "${pkgs.playwright-driver.browsers-chromium}";

  # The Node Playwright library that matches those browsers, for an ad hoc script:
  # `import(process.env.PLAYWRIGHT_CORE + "/index.mjs")`. playwright-driver's `$out` IS the
  # `playwright-core` package, so this adds no second pin and nothing to node_modules (a
  # read-only store link, where `import "playwright"` finds nothing). Not `playwright-test`:
  # that drags in Firefox and WebKit, about a gigabyte. A script must launch with
  # `{ channel: "chromium" }`. Plain headless asks for `chromium_headless_shell-<rev>`, and
  # `browsers-chromium` leaves that out on every platform. To LOOK at the UI, use the camera
  # (`frames`, see AGENTS.md). This is the fallback for a question the camera cannot ask.
  env.PLAYWRIGHT_CORE = "${pkgs.playwright-driver}";

  # This Chromium's own wrapper sets a FONTCONFIG_FILE when none is already in the
  # environment — but its template ALSO scans `/usr/share/fonts` and friends, which are the
  # HOST's, not Nix's: a developer's bare container (no fonts at all) and the `ubuntu-latest`
  # runner `verify` and the release gate run on (a full desktop font set) scan different files
  # there, and with no `/etc/fonts/conf.d` present in a container to say which face stands for
  # the generic `sans-serif`/`monospace`, fontconfig's unscoped fallback picks between whatever
  # it found — differently in each place. `app/tokens.css` falls back to exactly those generics
  # (`--fallback-sans`, `--fallback-mono`) whenever a vendored face (Noto Sans, Monaspace Neon)
  # has not painted yet, and a browser E2E that reads a box's width before that paint (`strip
  # shows at least three whole tabs`, Browser.fs) reads a layout that depends on it.
  #
  # `makeFontsConf` does not fix this — it only PREPENDS a directory ahead of the same
  # host-reading template, `/usr/share/fonts` included — so this is a hand-written config
  # instead: one `<dir>`, naming only `dejavu_fonts` (pinned by this same nixpkgs), and explicit
  # `<alias>` stanzas standing the three CSS generics and `system-ui` on its three faces. No
  # host directory is named at all, so every environment resolves the same fallback regardless
  # of what fonts happen to be installed on the machine running it.
  #
  # Linux-only: fontconfig is the Linux font-matching path. Darwin's Chromium app bundle goes
  # through CoreText instead and never reads this variable.
  env.FONTCONFIG_FILE =
    let
      fontsConf = pkgs.writeText "fonts.conf" ''
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE fontconfig SYSTEM "urn:fontconfig:fonts.dtd">
        <fontconfig>
          <dir>${pkgs.dejavu_fonts}/share/fonts</dir>
          <cachedir prefix="xdg">fontconfig</cachedir>
          <alias>
            <family>sans-serif</family>
            <prefer><family>DejaVu Sans</family></prefer>
          </alias>
          <alias>
            <family>serif</family>
            <prefer><family>DejaVu Serif</family></prefer>
          </alias>
          <alias>
            <family>monospace</family>
            <prefer><family>DejaVu Sans Mono</family></prefer>
          </alias>
          <alias>
            <family>system-ui</family>
            <prefer><family>DejaVu Sans</family></prefer>
          </alias>
        </fontconfig>
      '';
    in lib.optionalString pkgs.stdenv.hostPlatform.isLinux "${fontsConf}";

  # devenv's CLI-vs-modules skew banner, printed on EVERY task invocation, can never be
  # actionable here: the CLI always comes from the pinned nixpkgs (`nix profile install
  # nixpkgs#devenv` in both workflows, and .claude/setup.sh does the same), so nobody in this
  # repo picks a devenv version to keep in sync. Worse, it currently misfires — nixpkgs' devenv
  # 2.2.0 source ships a stale `src/modules/latest-version` reading 2.1.2, so the banner fires
  # against devenv's own source and `devenv update` cannot silence it.
  devenv.warnOnNewVersion = false;

  # Where devenv keeps its own state — the task cache (`tasks.db`, a SQLite database in WAL
  # mode), the profile link, `state/` — when the environment asks for it elsewhere. By default
  # it is `.devenv` in the checkout, and every container sandbox in a session bind-mounts the
  # SAME checkout: two containers assembling their devshells at once opened one database
  # from two containers across the host's file share, where SQLite's shared-memory locking does
  # not hold, and one of them died with "Failed to initialize task cache: database is locked"
  # — a sandbox that would not start. yession.yaml names a directory on each container's own
  # disk. Read here because devenv offers no variable for it; unset — a laptop, CI — leaves
  # the default alone.
  devenv.dotfile =
    let elsewhere = builtins.getEnv "CONTAINER_DEVENV_DOTFILE";
    in lib.mkIf (elsewhere != "") elsewhere;

  # Point node_modules at the Nix-built tree (addon baked in). Idempotent; replaces a stale
  # symlink or a leftover npm-installed dir. `restore` then skips `npm install` (dir present).
  enterShell = ''
    if [ "$(readlink node_modules 2>/dev/null)" != "${yession.nodeModules}/node_modules" ]; then
      rm -rf node_modules
      ln -s ${yession.nodeModules}/node_modules node_modules
    fi
    export PATH="$PWD/node_modules/.bin:$PATH"
${lib.optionalString pkgs.stdenv.hostPlatform.isLinux ''
    # The jumpstarter example installs manylinux wheels, and `grpcio`'s extension is compiled
    # against the system C++ runtime. Nix's loader does not search /usr/lib, so inside this
    # shell `import grpc` dies with "libstdc++.so.6: cannot open shared object file" — on a
    # box where that library is right there in /usr/lib and every non-Nix Python finds it.
    # Naming it from this nixpkgs keeps the interpreter pinned instead of handing resolution
    # back to whatever the host happens to ship.
    #
    # APPENDED here rather than declared as `env.LD_LIBRARY_PATH`, because devenv's own dotnet
    # module already owns that option (it puts icu4c on it) and two definitions of one env
    # option is an evaluation error, not a merge.
    export LD_LIBRARY_PATH="''${LD_LIBRARY_PATH:+$LD_LIBRARY_PATH:}${lib.makeLibraryPath [ pkgs.stdenv.cc.cc.lib pkgs.zlib ]}"
''}
    # Nothing in this repo talks to loopback through a proxy. Almost every tier does talk to
    # loopback — an exporter's gRPC, a provider's MCP endpoint, a WebSocket attach, the
    # session's own HTTP — and a box with `https_proxy` set but `no_proxy` unset sends all of
    # it to the proxy, where it comes back 502. That is not hypothetical: it is what a proxied
    # dev container does, and `check Jumpstarter` cannot pass in one without this.
    #
    # PREPENDED to whatever the developer already has, rather than replacing it: their list
    # may name hosts this knows nothing about, and loopback is the only entry this repo has an
    # opinion about.
    export no_proxy="127.0.0.1,localhost,::1''${no_proxy:+,$no_proxy}"
    export NO_PROXY="$no_proxy"
    # The task list orients someone who just landed in the shell. In front of a one-off
    # `devenv shell -- <task>` it is pure noise, printed above every check, build and CI log.
    # devenv says which this is: DEVENV_CMDLINE is a bare `shell` interactively, `shell -- …`
    # for a task.
    case "''${DEVENV_CMDLINE:-}" in
      *" -- "*) ;;
      *)
        # A builtin outranks a script of the same name on PATH, and bash has a `help` of its own.
        enable -n help
        echo "yession — run help for the tasks and capabilities"
        ;;
    esac
  '';

  # --- build outputs (devenv build outputs.<name>) -------------------------------------------
  # Same derivations flake.nix builds, re-exposed so `devenv build outputs.<name>` works too.
  # staged = shared base; nix = the installable bins; npm = the tarball.
  outputs.staged = yession.staged;
  outputs.nix = yession.nix;
  outputs.npm = yession.npm;

  # --- tasks (devenv scripts) ----------------------------------------------------------------
  # Thin wrappers: every task is a verb of tasks.fsx (the complete, standalone build
  # interface). No Yession build logic lives here — delete devenv and call the fsx directly and
  # nothing is lost. `"$@"` forwards args (e.g. `check Browser Ports Native --retry 1`).

  # Lists every verb and every capability, read off the tables the dispatch and `check` run from.
  scripts.help.exec = ''exec dotnet fsi tasks.fsx help'';
  scripts.restore.exec = ''exec dotnet fsi tasks.fsx restore'';
  # Rewrites every packages.lock.json after a NuGet package changes; every other restore is
  # in locked mode and refuses to.
  scripts.lock.exec = ''exec dotnet fsi tasks.fsx lock'';
  scripts.build.exec = ''exec dotnet fsi tasks.fsx build'';
  scripts.start.exec = ''exec dotnet fsi tasks.fsx start "$@"'';
  scripts.dev.exec = ''exec dotnet fsi tasks.fsx dev'';
  # Named `check`, not `test`, because `test` is a shell builtin and would shadow the script.
  scripts.check.exec = ''exec dotnet fsi tasks.fsx check "$@"'';
  scripts.verify.exec = ''exec dotnet fsi tasks.fsx verify'';
  # actionlint over .github/workflows — release.yml is otherwise only validated when it runs,
  # which is on master, after a merge.
  scripts.lint.exec = ''exec dotnet fsi tasks.fsx lint'';
  # npm's advisories against the production tree, less audit-exceptions.json: a pr.yaml step.
  scripts.audit.exec = ''exec dotnet fsi tasks.fsx audit'';
  # The agent files apm generates, against their sources in .apm/: a pr.yaml step.
  scripts.agents.exec = ''exec dotnet fsi tasks.fsx agents "$@"'';
  # lint and check at once, each line marked with its side: pr.yaml's `test` job.
  scripts."pr-gate".exec = ''exec dotnet fsi tasks.fsx pr-gate "$@"'';
  # Measuring, judging and recording, deliberately three: the release records without judging,
  # a pull request judges without recording, and `bench` alone is what a person runs on a branch.
  scripts.bench.exec = ''exec dotnet fsi tasks.fsx bench "$@"'';
  scripts."bench-guard".exec = ''exec dotnet fsi tasks.fsx bench-guard'';
  scripts."bench-publish".exec = ''exec dotnet fsi tasks.fsx bench-publish "$@"'';
  scripts.version.exec = ''exec dotnet fsi tasks.fsx version'';
  # The camera: one picture or a film of a page. `frames --harness replies --still` photographs a
  # conversation that has content (tasks.fsx, `frames`).
  scripts.frames.exec = ''exec dotnet fsi tasks.fsx frames "$@"'';
  # The landing page at yession.dev, rendered into dist/site (tasks.fsx, `site`).
  scripts.site.exec = ''exec dotnet fsi tasks.fsx site'';
  # Local package (compile + bundle + smoke + pack). For the release tarball as a Nix output,
  # use `devenv build outputs.npm`. Usage: package [1.2.3] — with no argument tasks.fsx computes
  # the version from the commit history, so there is no default to duplicate here.
  scripts.package.exec = ''exec dotnet fsi tasks.fsx package "$@"'';
  scripts.clean.exec = ''exec dotnet fsi tasks.fsx clean'';
  # CI helpers (also plain tasks.fsx verbs): install-smoke <tgz>, clean-docker.
  scripts."install-smoke".exec = ''exec dotnet fsi tasks.fsx install-smoke "$@"'';
  scripts."clean-docker".exec = ''exec dotnet fsi tasks.fsx clean-docker'';
}
