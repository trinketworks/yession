# The installable Nix artifacts, defined independently of devenv so BOTH devenv.nix (as its
# `outputs`) and flake.nix (as `packages.*`) can consume them from one place. Keeping them out
# of devenv's module system is what makes `nix build .#yession` pure — no `devenv` input, no
# DEVENV_ROOT, no GitHub — so `nix profile install github:trinketworks/yession` works for
# consumers. (The flake still uses devenv for `devShells`/`nix develop`, not for packages.)
#
# All compile/bundle/assemble logic lives in tasks.fsx; these derivations only fetch deps
# offline and drive `dotnet fsi tasks.fsx stage`, then wrap/pack the result.
{ pkgs, lib ? pkgs.lib, rev ? null }:
let
  # nixpkgs builds libdatachannel `-DUSE_NICE=ON`, and that backend tears its ICE transport down
  # from the destroying thread while libnice's shared glib loop may already be dispatching a
  # receive for it — a use-after-free that crashed the Native-tagged suites intermittently. The
  # patch moves the detach onto the loop thread; see the patch header for the diagnosis.
  libdatachannel = pkgs.libdatachannel.overrideAttrs (old: {
    patches = (old.patches or [ ]) ++ [ ./libdatachannel-nice-teardown.patch ];
  });

  # A package's tarball as package-lock.json locks it: the lockfile's `integrity` is the
  # fetch's hash, so the native addons below move with `npm install` and keep no hash here.
  # node-addon-api is looked up the way node resolves it: nested under the addon first, then
  # hoisted.
  npmLock = (lib.importJSON ../package-lock.json).packages;
  npmLocked = path:
    let entry = npmLock.${path};
    in pkgs.fetchurl { url = entry.resolved; hash = entry.integrity; };
  npmAddon = name: {
    inherit (npmLock."node_modules/${name}") version;
    src = npmLocked "node_modules/${name}";
    nodeAddonApi = npmLocked (
      if npmLock ? "node_modules/${name}/node_modules/node-addon-api"
      then "node_modules/${name}/node_modules/node-addon-api"
      else "node_modules/node-addon-api");
  };

  # The native WebRTC addon, built from source (its npm prebuild is github-bound).
  node-datachannel = pkgs.callPackage ./node-datachannel.nix
    (npmAddon "node-datachannel" // { inherit libdatachannel; });

  node-pty = pkgs.callPackage ./node-pty.nix (npmAddon "node-pty");

  # The node the installed bins run — on macOS, re-signed ad hoc rather than nixpkgs' own.
  # nixpkgs' node carries only the signature the linker wrote (`linker-signed`), and macOS will
  # not durably record a grant for linker-signed code: the Manager keeps its secrets key in the
  # login keychain (`KeyStore.keyring`), and a node the item was not created by is prompted on
  # every read, "Always Allow" notwithstanding. Every nixpkgs bump that moved node therefore
  # left the Manager hung before it listened, on a prompt no launchd agent can answer — a host
  # tracking master rolled back every build from #980 on. A real ad-hoc signature is one
  # macOS keeps a grant for, keyed by its cdhash, which moves only when node itself does.
  # Sessions run on `process.execPath`, so they inherit this node too.
  node =
    if pkgs.stdenv.hostPlatform.isDarwin then
      pkgs.runCommand "node-adhoc-${pkgs.nodejs_24.version}" {
        nativeBuildInputs = [ pkgs.darwin.sigtool pkgs.cctools ];
      } ''
        mkdir -p $out/bin
        cp ${pkgs.nodejs_24}/bin/node $out/bin/node
        chmod u+w $out/bin/node
        codesign -s - -f $out/bin/node
      ''
    else pkgs.nodejs_24;

  # The `claude` the agent runs is the one its SDK ships: the binary in the SDK's own platform
  # package, which package-lock.json pins by `integrity` like every other package. So the pair
  # moves as one, in the pull request that moves the SDK, and no second pin can fall behind.
  #
  # It used to be nixpkgs' `claude-code` at whatever version this repository's nixpkgs pin
  # carried, which was a second pin and did fall behind: the installable shipped the SDK's
  # 2.1.318 in node_modules and ran nixpkgs' 2.1.317 beside it, forty releases behind the
  # newest. A CLI that does not know a model assumes the smallest context window for it, so the
  # agent compacted its own context at about 170,000 tokens on models that take a million.
  #
  # nixpkgs still supplies the RECIPE, because the binary alone does not run on a Nix host: its
  # ELF interpreter needs patching on Linux, and it needs procps and ripgrep beside it. Only the
  # bytes change. They go in compressed because that is the form the recipe takes its source
  # in; rewriting the recipe's install phase to take a tarball would break without a word the
  # day nixpkgs rewrites that phase.
  agentSdkLock =
    let packages = (lib.importJSON ../package-lock.json).packages;
    in name: packages."node_modules/@anthropic-ai/${name}";
  agentSdkVersion = (agentSdkLock "claude-agent-sdk").version;
  # The name npm gives the platform package, which is the name the SDK looks its binary up by.
  agentSdkPlatform = "claude-agent-sdk-${pkgs.stdenv.hostPlatform.node.platform}-${pkgs.stdenv.hostPlatform.node.arch}";
  agentSdkCli =
    let locked = agentSdkLock agentSdkPlatform;
    in pkgs.runCommand "claude-of-agent-sdk-${agentSdkVersion}.zst" { nativeBuildInputs = [ pkgs.zstd ]; } ''
      tar -xzOf ${pkgs.fetchurl { url = locked.resolved; hash = locked.integrity; }} package/claude \
        | zstd -q -1 -o "$out"
    '';

  # claude-code is unfree; instantiate a nixpkgs that allows just that package.
  claude-code = ((import pkgs.path {
    inherit (pkgs.stdenv.hostPlatform) system;
    config.allowUnfreePredicate = p: lib.getName p == "claude-code";
  }).claude-code).overrideAttrs (_: {
    # Named for what it is. The SDK's version is the one this file can read; the CLI's own is
    # in the SDK's package.json, which only a build can open, so the installable's install
    # check is what compares the two (below) and nixpkgs' version check is switched off here.
    version = "of-agent-sdk-${agentSdkVersion}";
    src = agentSdkCli;
    dontVersionCheck = true;
    # What is left to prove of the binary alone: that it runs on this host at all.
    postInstallCheck = ''
      "$out/bin/claude" --version
    '';
  });

  # Release version via YESSION_VERSION when set (impure builds; `builtins.getEnv` is "" under the
  # pure evaluation `nix build` / `nix profile install` use). A pure build genuinely cannot know a
  # release number — `lib.cleanSource` below strips .git — so it reports the COMMIT it was built
  # from rather than a placeholder that reads like a release. flake.nix passes that rev in.
  #
  # The `0.0.0-` prefix is load-bearing twice over: `npm pack` (the `npm` output) rejects a version
  # that is not semver, and a prerelease sorts below every real release — which is exactly what an
  # untagged build off a working tree is.
  version =
    let fromEnv = builtins.getEnv "YESSION_VERSION";
    in if fromEnv != "" then fromEnv
       else if rev != null then "0.0.0-g${rev}"
       else "0.0.0-gdirty";

  # The build's source: the TRACKED tree, minus the tracked files the build does not consume.
  # Two filters, both load-bearing.
  #
  # 1. `.gitignore`, compiled to a filter from the repo's own file (`nix-gitignore`, pure — it
  #    reads the patterns, it never shells out to git). What git ignores is by construction not
  #    source, and this is the ONLY filter that makes a build off a working tree equal a build
  #    off a fresh checkout. Without it a local build carried ~176MB of the dev shell's output —
  #    dotnet `obj/`/`bin/`, Fable's `.js` emitted beside the F# sources, `app/out`, `dist/`,
  #    `.devenv` — which invalidated the (slow) F#/Fable build on every local `check` and let
  #    stale emitted JS into a derivation that then regenerates it. Worst of it: `node_modules`
  #    is a SYMLINK to ${nodeModules}/node_modules in a dev shell (devenv's enterShell), and that
  #    store path is also a build input of `staged` — so the copy landed a live symlink to a
  #    read-only directory exactly where `staged` copies, and the build died on
  #      cp: cannot create directory './node_modules/node_modules'
  #    No CI job can see any of this: every one of them builds a flake source copy, which git
  #    already filtered. It reproduces only where a working tree reaches the derivation —
  #    `nix build --file nix/worktree.nix …`, `devenv build outputs.…`, `nix build path:.#…`.
  #    `check Nix` is the gate that now covers exactly that route (tasks.fsx).
  #
  # 2. The tracked-but-not-consumed list below, so editing devenv config / CI / docs doesn't
  #    invalidate the build. README.md and LICENSE are kept — tasks.fsx copies them into the package.
  src =
    let
      root = ./..;
      unignored = pkgs.nix-gitignore.gitignoreFilter (builtins.readFile ../.gitignore) root;
      notConsumed = [
        "nix" ".github" "docs" ".claude" ".agents"
        "flake.nix" "flake.lock" "devenv.nix" "devenv.yaml" ".gitignore"
      ];
      # Agent notes live beside the code they govern (`tests/AGENTS.md`, …), so they are matched
      # by name at any depth: editing one must not invalidate the build either.
      agentNotes = [ "AGENTS.md" "CLAUDE.md" ];
      # A directory is matched as itself, not only through its contents: returning false for the
      # directory prunes the walk there and leaves no empty `nix/` and `docs/` behind to suggest
      # the filter half-worked.
      isNotConsumed = rel:
        lib.any (entry: rel == entry || lib.hasPrefix (entry + "/") rel) notConsumed
        || lib.elem (baseNameOf rel) agentNotes;
    in lib.cleanSourceWith {
      src = lib.cleanSource root;
      filter = path: type:
        let rel = lib.removePrefix (toString root + "/") (toString path);
        in unignored path type && !(isNotConsumed rel);
    };

  dotnetEnv = ''
    export HOME="$TMPDIR/home"
    mkdir -p "$HOME"
    export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
    export DOTNET_CLI_HOME="$HOME"
  '';

  # Every NuGet package the projects restore, fetched one by one and pinned by the lockfiles.
  #
  # Each packages.lock.json records a `contentHash` per package — but not of the file nuget.org
  # serves. nuget.org counter-signs every package by appending a `.signature.p7s` entry, and
  # NuGet hashes the package WITHOUT it: the bytes the author uploaded. `zip -d` of that one
  # entry gives exactly those bytes back (checked against every package locked here when this
  # was written), so each fetch strips it and is pinned by the lockfile's own hash — a package
  # changes when its lockfile does, and there is no hash in this file to keep. The stripped
  # package is still a valid one, and restore does not require a repository signature.
  #
  # Read at eval time from the lockfiles in `src`, which is a source copy and not a build, so
  # this is not import-from-derivation.
  nugetPackages =
    let
      lockfiles = lib.filter (f: baseNameOf f == "packages.lock.json")
        (lib.filesystem.listFilesRecursive src.outPath);
      # `Project` entries are the repository's own projects: nothing to fetch.
      locked = lib.concatMap (file:
        lib.concatMap (deps:
          lib.mapAttrsToList (name: dep: {
            id = lib.toLower name;
            version = lib.toLower dep.resolved;
            inherit (dep) contentHash;
          }) (lib.filterAttrs (_: dep: dep ? contentHash) deps))
        (lib.attrValues (lib.importJSON file).dependencies)) lockfiles;
    in lib.unique locked;

  fetchNupkg = { id, version, contentHash }: pkgs.fetchurl {
    name = "${id}.${version}.nupkg";
    url = "https://api.nuget.org/v3-flatcontainer/${id}/${version}/${id}.${version}.nupkg";
    hash = "sha512-${contentHash}";
    downloadToTemp = true;
    nativeBuildInputs = [ pkgs.zip pkgs.unzip ];
    # The file gets a name ending in .nupkg first: zip takes an archive named without an
    # extension to mean `<name>.zip`, finds nothing there and exits 12, "nothing to do" — the
    # same status it gives for a package with no signature to delete. So whether there is one
    # is asked of the listing, never read off the exit code. And every failure stops the fetch
    # here, because fetchurl's builder would not: it would carry on and hash the SIGNED file,
    # and the mismatch would blame the lockfile.
    postFetch = ''
      pkg="$downloadedFile.nupkg"
      mv "$downloadedFile" "$pkg" || exit 1
      if unzip -Z1 "$pkg" | grep -qxF .signature.p7s; then
        zip -q -d "$pkg" .signature.p7s || exit 1
      fi
      mv "$pkg" "$out" || exit 1
    '';
  };

  # The packages as a local feed: a directory of .nupkg files, which is a NuGet source as it
  # stands. `staged` restores from it offline.
  nugetFeed = pkgs.linkFarm "yession-nuget-feed"
    (map (p: { name = "${p.id}.${p.version}.nupkg"; path = fetchNupkg p; }) nugetPackages);

  # The dotnet TOOLS (fable, fsharp-analyzers) — the one NuGet step that still needs a hash
  # kept by hand. `.config/dotnet-tools.json` names a version per tool and no content hash, so
  # nothing here can pin them the way the lockfiles pin packages; this is a fixed-output
  # restore of that manifest alone. Its source is the manifest and nothing else, so the hash
  # moves when a tool does, and only then. To re-derive it:
  # `nix build --file nix/worktree.nix nugetTools` and take the `got:`.
  #
  # NO `version` in the name. A fixed-output derivation's store path comes from its NAME and
  # its HASH, so carrying the version there moved the path every commit — and this derivation
  # reaches the NETWORK, so every build re-downloaded it from nuget.org and inherited
  # nuget.org's bad days (a 503 here fails the build with NU1301, having nothing to do with the
  # change being built). The content is pinned by `outputHash`; what it is called is not part
  # of that guarantee.
  nugetTools = pkgs.stdenv.mkDerivation {
    name = "yession-nuget-tools";
    src = lib.fileset.toSource { root = ./..; fileset = ../.config/dotnet-tools.json; };
    nativeBuildInputs = [ pkgs.dotnet-sdk_10 pkgs.cacert ];
    # dotnet reaches the network itself here, rather than through fetchurl, so it has to be
    # told how to leave the box. A sandboxed fixed-output build gets a cleared environment; without the
    # proxy variables passed through, NuGet dials out directly and a box that only egresses
    # through a proxy answers with `NU1301 … 503`, which reads like nuget.org having a bad day
    # rather than a build that never reached it. .NET's HttpClient picks these up on its own.
    impureEnvVars = lib.fetchers.proxyImpureEnvVars;
    buildPhase = ''
      runHook preBuild
      ${dotnetEnv}
      export NUGET_PACKAGES="$out"
      mkdir -p "$out"
      # nixpkgs' dotnet drops nuget.org (its "_nix" source stays offline); add it back here.
      cat > nuget.config <<'EOF'
      <?xml version="1.0" encoding="utf-8"?>
      <configuration>
        <packageSources>
          <clear/>
          <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3"/>
        </packageSources>
      </configuration>
      EOF
      dotnet tool restore --configfile nuget.config
      runHook postBuild
    '';
    installPhase = ''
      runHook preInstall
      find "$out" -name '*.nupkg.metadata' -delete
      find "$out" -name '.lock' -delete
      runHook postInstall
    '';
    dontFixup = true;
    outputHashMode = "recursive";
    outputHashAlgo = "sha256";
    outputHash = "sha256-FEmRvvl8EWktgiEa3CGspJy6VkcBzcmaUAq3I3hXuk8=";
  };

  # Offline NuGet for a build: the tools already in the global-packages folder, and the locked
  # packages as the only source. NUGET_PACKAGES must be writable (restore writes lock and temp
  # files into it), so the read-only tools are copied rather than pointed at.
  nugetEnv = ''
    export NUGET_PACKAGES="$TMPDIR/nuget-packages"
    cp -r --no-preserve=mode,ownership ${nugetTools} "$NUGET_PACKAGES"
    cat > nuget.config <<EOF
    <?xml version="1.0" encoding="utf-8"?>
    <configuration>
      <packageSources>
        <clear/>
        <add key="locked" value="${nugetFeed}"/>
      </packageSources>
    </configuration>
    EOF
    dotnet tool restore
  '';

  # The npm manifests, alone. What `node_modules` IS depends on these two files and the addon —
  # not on the F# sources and not on the version. Handing the full `src` to the derivations below
  # made every source edit a cache miss on a multi-gigabyte tree: `nix eval` on `nodeModules.drvPath`
  # changed when a comment was appended to app/Version.fs, so a dev shell rebuilt the whole tree
  # after every edit (and, in a dev container, exhausted the disk). The version was the same trap
  # one level up: with `rev` passed (flake, CI) the derivation NAME moved every commit, so CI could
  # never reuse it either.
  npmManifests = pkgs.runCommand "yession-npm-manifests" { } ''
    mkdir -p "$out"
    cp ${../package.json} "$out/package.json"
    cp ${../package-lock.json} "$out/package-lock.json"
  '';

  # One fetch per package, each pinned by the `integrity` package-lock.json already carries — so
  # the lockfile IS the pin, and a dependency bump is `npm install` and nothing else. This was a
  # single `fetchNpmDeps` FOD with a hand-kept hash of the whole cache, which went stale on every
  # bump and could only be re-derived by building it and copying the mismatch back. Read at eval
  # time from the files themselves, not from `npmManifests`: reading a derivation's output here
  # would be import-from-derivation.
  npmDeps = pkgs.importNpmLock {
    package = lib.importJSON ../package.json;
    packageLock = lib.importJSON ../package-lock.json;
  };

  # node_modules as a Nix artifact: the offline npm tree (npmConfigHook installs it from npmDeps
  # with scripts ignored) with the source-built node-datachannel addon overlaid. This is how the
  # dev shell gets a COMPLETE node_modules — the native WebRTC addon included — with no npm
  # postinstall, no GitHub, and no per-file addon linking. enterShell symlinks it into place.
  nodeModules = pkgs.stdenv.mkDerivation {
    # No `version` and no source beyond the manifests: both would move on every commit without
    # changing a byte of what this builds, and this is the derivation the dev shell depends on.
    name = "yession-node-modules";
    src = npmManifests;
    inherit npmDeps;
    nativeBuildInputs = [ pkgs.nodejs_24 pkgs.importNpmLock.npmConfigHook ];
    npmFlags = [ "--ignore-scripts" ];
    dontBuild = true;
    installPhase = ''
      runHook preInstall
      # npmConfigHook populated ./node_modules from the FOD (scripts ignored, so node-datachannel
      # has its JS but no compiled addon); drop the Nix-built .node into place.
      mkdir -p node_modules/node-datachannel/build/Release
      cp ${node-datachannel}/build/Release/node_datachannel.node \
         node_modules/node-datachannel/build/Release/node_datachannel.node
      # node-pty is replaced WHOLE rather than patched with a .node, unlike the addon above.
      # Its unix backend execs a `spawn-helper` binary that sits beside the addon, so the
      # built package is a pair and dropping half of it in would leave a pty that opens and
      # then cannot start a child.
      rm -rf node_modules/node-pty
      cp -r ${node-pty} node_modules/node-pty
      chmod -R u+w node_modules/node-pty
      # npm's hidden lockfile records each package's `resolved`, which importNpmLock pointed at
      # its tarball in the store — so keeping it made every one of ~300 tarballs a runtime
      # dependency of this tree, and of the installable that ships a pruned copy of it. It is a
      # cache npm rebuilds from the tree itself when absent.
      rm node_modules/.package-lock.json
      # Ship it AS `$out/node_modules` so that, once symlinked in, a package's realpath parent is
      # literally `node_modules` — Node resolves siblings (e.g. esbuild → @esbuild/linux-x64) only
      # by that name, so `$out/<pkgs>` directly would break self-resolution.
      mkdir -p "$out"
      cp -a node_modules "$out/node_modules"
      runHook postInstall
    '';
    # The addon and the npm-shipped platform binaries (esbuild, tailwind oxide) are already
    # built; don't let fixup patchelf/strip them.
    dontFixup = true;
  };

  # staged — the offline build shared by both outputs. Delegates to tasks.fsx `stage`
  # (compile + bundle + assemble dist/npm); no bundling logic is duplicated here. $out carries
  # the assembled package dir and a prod-pruned node_modules for the installable to reuse.
  staged = pkgs.stdenv.mkDerivation {
    pname = "yession-staged";
    inherit version src;
    nativeBuildInputs = [ pkgs.dotnet-sdk_10 pkgs.nodejs_24 ];
    # Reuse the cached tree rather than installing a second one. `src` here is the whole
    # source — correct, because this derivation COMPILES it — but npm's tree does not depend
    # on a line of F#, so running npmConfigHook here re-did a multi-gigabyte install on every
    # source change. A COPY, not a symlink: the install phase prunes it with `npm prune`, and
    # the Nix store is read-only.
    buildPhase = ''
      runHook preBuild
      ${dotnetEnv}
      cp -a ${nodeModules}/node_modules ./node_modules
      chmod -R u+w node_modules
      export PATH="$PWD/node_modules/.bin:$PATH"
      ${nugetEnv}
      dotnet fsi tasks.fsx stage "${version}"
      runHook postBuild
    '';
    installPhase = ''
      runHook preInstall
      mkdir -p "$out"
      cp -r dist/npm "$out/dist-npm"
      # The four runtime externals (kept out of the bundles) resolve from here at run time.
      npm prune --omit=dev --offline --no-audit --no-fund || true
      # The SDK's own `claude` is not shipped a second time. The installable runs those same
      # bytes as `claude-code` (above), patched for a Nix host, so the copy npm put here was
      # 300 MB that nothing ran. Asked for by name first: a glob that matched nothing would
      # delete nothing and say so to nobody.
      test -x node_modules/@anthropic-ai/${agentSdkPlatform}/claude \
        || { echo "the agent SDK brought no claude for ${agentSdkPlatform}"; exit 1; }
      rm -r node_modules/@anthropic-ai/claude-agent-sdk-*/
      cp -r node_modules "$out/node_modules"
      runHook postInstall
    '';
    dontStrip = true;
  };

  # The srt backend confines with bubblewrap, reaches its filtering proxy through socat (the
  # network namespace is unshared, so a Unix-socket bridge is the only way out), and finds the
  # files it must deny outright with ripgrep; a terminal's shell takes its pty as its controlling
  # terminal with util-linux's setsid, inside the sandbox, because bubblewrap starts it in a new
  # session that has none. All four are NAMED rather than left to PATH: srt
  # treats an explicit path as a directive and reports it missing, where a PATH lookup would
  # silently pick up someone else's build — or find nothing, and fail a sandbox that had no
  # business depending on the host's incidental tools. macOS confines with Seatbelt, which ships
  # with the OS and needs none of them — hence Linux only.
  #
  # `YESSION_BIN_GIT` below is the same argument and NOT Linux-only, because macOS is
  # where PATH's git is worst: `/usr/bin/git` there is a shim that resolves a developer
  # directory before it is git, through files a scoped sandbox denies.
  #
  # `YESSION_BIN_DOCKER` names the CLI that builds a docker sandbox's image. nixpkgs'
  # docker-client carries the buildx plugin, which a docker CLI on PATH can lack.
  tools = {
    YESSION_BIN_CLAUDE = "${claude-code}/bin/claude";
    YESSION_BIN_GIT = "${pkgs.git}/bin/git";
    YESSION_BIN_DOCKER = "${pkgs.docker-client}/bin/docker";
  } // lib.optionalAttrs pkgs.stdenv.hostPlatform.isLinux {
    YESSION_BIN_BWRAP = "${pkgs.bubblewrap}/bin/bwrap";
    YESSION_BIN_SOCAT = "${pkgs.socat}/bin/socat";
    YESSION_BIN_RIPGREP = "${pkgs.ripgrep}/bin/rg";
    YESSION_BIN_SETSID = lib.getExe' pkgs.util-linux "setsid";
  };

  # A wrapper names this build's tools, and leaves a tool that the operator named.
  #
  # Not `--set-default`, which keeps any value it finds. A Manager's wrapper exports its
  # defaults and each session inherits them, so with `--spawn-bin` on a newer build the
  # session's wrapper found the Manager's paths and kept them: the session ran the `claude` of
  # another build, which did not know the newer models. Not `--set`, which would discard the
  # operator's choice (docs/deployment/nix.md).
  #
  # So a wrapper that fills in a default says so in `<variable>_DEFAULT`. A value equal to that
  # record is a default of some build, and each wrapper replaces it with its own. Any other
  # value is the operator's.
  toolFlags = lib.concatStringsSep " " (lib.mapAttrsToList (name: path: "--run ${lib.escapeShellArg ''
    if [ -z "''${${name}+set}" ] || { [ -n "''${${name}_DEFAULT+set}" ] && [ "''$${name}" = "''$${name}_DEFAULT" ]; }; then
      export ${name}=${path} ${name}_DEFAULT=${path}
    fi''}") tools);

  # nix — the installable: the wrapped Node bins over tasks.fsx's shims, the runtime
  # node_modules, and the Nix node-datachannel addon, with the agent pointed at the `claude`
  # its SDK ships (`claude-code`, above).
  nix = pkgs.stdenv.mkDerivation {
    pname = "yession";
    inherit version;
    dontUnpack = true;
    nativeBuildInputs = [ pkgs.makeWrapper ];
    installPhase = ''
      runHook preInstall
      mkdir -p "$out/bin" "$out/libexec"
      # The tree keeps the mode of each file, and only gets the write bit for the wrapper phase.
      # `--no-preserve=mode` would remove the execute bit from each file, and the tree holds
      # programs that must run: node-pty's `spawn-helper`, and srt's `apply-seccomp`, which runs
      # each command of a Linux sandbox. The install check below compares the two trees.
      cp -r ${staged}/dist-npm "$out/libexec/yession"
      chmod u+w "$out/libexec/yession"
      cp -r ${staged}/node_modules "$out/libexec/yession/node_modules"
      chmod -R u+w "$out/libexec/yession"

      mkdir -p "$out/libexec/yession/node_modules/node-datachannel/build/Release"
      cp ${node-datachannel}/build/Release/node_datachannel.node \
         "$out/libexec/yession/node_modules/node-datachannel/build/Release/node_datachannel.node"

      # The commands this package offers are the ones the MANIFEST offers, read out of the
      # staged package.json this phase has just copied in. `packagedBins` in tasks.fsx is
      # therefore the one list: a command added there is packaged by npm, wrapped here, and —
      # because the install check below runs everything in `$out/bin` — smoked in both, with no
      # second place to remember. Two hand-written wrappers used to sit here instead, which is
      # how a bin came to be shipped by two packages and booted by neither.
      #
      # Read in the BUILD rather than during evaluation, so nothing needs import-from-derivation
      # and no consumer has to allow it.
      #
      # Every bin takes the same decorations today. One that needs its own would need a case in
      # this loop, which is a visible edit at the point it is added rather than a wrapper
      # quietly missing.
      #
      # tasks.fsx's yession-manager shim sets YESSION_SPAWN_MAIN and spawns `node session.js`,
      # which has no wrapper of its own and inherits the tools that this wrapper names.
      # String concatenation rather than a template literal: `${"$"}{…}` is nix interpolation
      # inside this string, and escaping it past two languages to say what `+` says plainly is
      # how a build script becomes unreadable.
      ${pkgs.nodejs_24}/bin/node -e '
        const { bin } = require(process.argv[1])
        for (const [name, entry] of Object.entries(bin)) console.log(name + "\t" + entry)
      ' "$out/libexec/yession/package.json" > bins.tsv

      # A manifest offering nothing would make everything after it vacuous: no wrapper to fail,
      # and an install check that loops over an empty `$out/bin` and passes.
      test -s bins.tsv || { echo "the staged manifest offers no commands to wrap"; exit 1; }

      # Read from a FILE rather than piped into `while`: a pipeline runs the loop in a subshell,
      # where a makeWrapper that failed is reported as the pipeline failing and names the node
      # that produced the list instead of the wrapper that could not be made.
      while IFS="$(printf '\t')" read -r name entry; do
        makeWrapper ${node}/bin/node "$out/bin/$name" \
          --add-flags "$out/libexec/yession/$entry" \
          ${toolFlags}
      done < bins.tsv
      rm bins.tsv

      runHook postInstall
    '';
    dontStrip = true;

    # Every bin this derivation makes is RUN here, so a wrapper that cannot start is a build
    # that fails rather than a package somebody installs.
    #
    # It lives on the derivation because the derivation is what makes the wrappers: a check
    # that has to be REMEMBERED by whoever builds is a check the next caller does not run, and
    # this one had two callers who each wrote their own — `release.yml`'s package-nix job in
    # bash and `tasks.fsx`'s `buildNixPackage` in F#. They had already drifted (only one passed
    # `--secrets ephemeral`), and when the Manager's variables became options the bash copy was
    # the one nothing could catch, because a step in release.yml runs only after a merge. Both
    # are deleted; this is the one that cannot be skipped, and it covers the consumer's `nix
    # build .#yession` and the worktree build `check Nix` drives, because they are this
    # derivation.
    doInstallCheck = true;
    installCheckPhase = ''
      runHook preInstallCheck
      export HOME="$TMPDIR/home"
      mkdir -p "$HOME"

      # Each file that the staged tree can run, the package can run too. The list must not be
      # empty, because the loop passes an empty list with no comparison.
      (cd ${staged}/node_modules && find . -type f -perm -u+x) > programs.txt
      test -s programs.txt || { echo "the staged node_modules holds no program to compare"; exit 1; }
      while read -r program; do
        test -x "$out/libexec/yession/node_modules/$program" \
          || { echo "$program runs in the staged node_modules, but not in the package"; exit 1; }
      done < programs.txt
      echo "smoke: the package keeps the execute bit of $(wc -l < programs.txt) programs"
      rm programs.txt

      # Every bin answers `--version` — the product gives one to each of them from a single
      # boundary (`Cli.fs`), so this asks its own contract rather than an affordance invented
      # for a build. It proves the wrapper exists, that node resolves through it, and that the
      # bundle loads. Over `$out/bin/*` rather than a list written here, so a bin added later
      # is smoked without anyone remembering to add it.
      # Captured into a variable rather than interpolated into the echo: a command
      # substitution inside a larger word has its exit status DISCARDED, so a bin that failed
      # would print an empty version and pass. (The same shape once published a `v` tag — the
      # story is at the top of tasks.fsx.) An assignment carries the status, so `set -e` stops
      # the build.
      for bin in "$out"/bin/*; do
        version="$("$bin" --version)"
        echo "smoke: $(basename "$bin") --version -> $version"
      done

      # The agent runs the CLI its SDK names, and the package carries no other. The SDK says
      # which CLI it was built against in its own package.json; a `claude` from anywhere else
      # is a pair nobody tested, and one from an older release does not know the newer models.
      # A field the SDK stops writing reads as `undefined` here and fails the same way.
      named="$(${pkgs.nodejs_24}/bin/node -p 'require(process.argv[1]).claudeCodeVersion' \
        "$out/libexec/yession/node_modules/@anthropic-ai/claude-agent-sdk/package.json")"
      said="$(${claude-code}/bin/claude --version)"
      case "$said" in
        "$named "*) echo "smoke: the agent's claude is $said, the one its SDK names" ;;
        *) echo "the agent's claude says '$said', and its SDK names $named"; exit 1 ;;
      esac
      spare="$(find "$out/libexec/yession/node_modules/@anthropic-ai" -type f -name claude)"
      test -z "$spare" || { echo "the package carries a second claude: $spare"; exit 1; }

      # A session runs the tools of its own build, whichever build its Manager is. The Manager
      # here is this build's wrapper with another build's paths in it. The probe stands in for
      # both programs: in the Manager it starts `PROBE_SPAWN`, and in what that starts it
      # prints `PROBE_TOOL`, so what is read is what a session process would read.
      cat > probe.cjs <<'EOF'
      const { PROBE_SPAWN, ...env } = process.env
      if (PROBE_SPAWN) require("node:child_process").execFileSync(PROBE_SPAWN, [], { env, stdio: "inherit" })
      else console.log(env[env.PROBE_TOOL])
      process.exit(0)
      EOF
      cp "$out/bin/yession-manager" other-manager
      chmod u+w other-manager
      ${lib.concatStrings (lib.mapAttrsToList (name: path: ''
        substituteInPlace other-manager --replace-fail ${path} /another-build/${name}
      '') tools)}
      reads() { NODE_OPTIONS="--require $PWD/probe.cjs" PROBE_TOOL="$1" PROBE_SPAWN="$2" ./other-manager; }
      expect() { test "$2" = "$3" || { echo "$1: expected '$2', and it reads '$3'"; exit 1; }; }
      ${lib.concatStrings (lib.mapAttrsToList (name: path: ''
        said="$(reads ${name} "$out/bin/yession-session")"
        expect "${name} in a session under another build's Manager" ${path} "$said"
        said="$(${name}=/operator/tool reads ${name} "$out/bin/yession-session")"
        expect "${name} in a session, where the operator named one" /operator/tool "$said"
        # `node session.js`, which a Manager with no `--spawn-bin` starts.
        said="$(reads ${name} ${node}/bin/node)"
        expect "${name} in a session that has no wrapper" /another-build/${name} "$said"
      '') tools)}
      echo "smoke: a session runs its own build's tools, or the operator's"

      # The Manager gets a real boot on top, because "the wrapper starts" and "the surface
      # serves" are different facts and only the second is what an install is for. Ephemeral
      # secrets and a scratch data dir for the reason `tasks.fsx`'s `managerSmokeArgs` passes
      # them everywhere else: a smoke has no business minting a KEK, and a build has no
      # credential manager to mint one in.
      #
      # `yession-session` deliberately gets no more than its `--version`: it cannot start
      # without a launch envelope minted by a Manager, so booting it here would test the
      # envelope this phase would have to invent rather than the wrapper.
      log="$TMPDIR/manager.log"
      "$out/bin/yession-manager" --secrets ephemeral --data-dir "$TMPDIR/data" --port 0 > "$log" 2>&1 &
      manager=$!
      served=
      # Polled to a deadline rather than run under a fixed `timeout`: a boot that works takes
      # about a second, and a smoke every build pays for should cost that rather than the
      # thirty seconds a wait-for-the-timeout shape costs whether it worked or not.
      for _ in $(seq 1 300); do
        if grep -q 'management UI at' "$log"; then served=1; break; fi
        kill -0 $manager 2>/dev/null || break
        sleep 0.1
      done
      kill $manager 2>/dev/null || true
      wait $manager 2>/dev/null || true
      if [ -z "$served" ]; then
        echo "the Manager did not serve. It said:"
        cat "$log"
        exit 1
      fi
      echo "smoke: yession-manager served the management UI"

      # A pty opens through the PACKAGED node-pty, and a shell runs in it. The terminal
      # story — one instrumented shell per terminal, blocks typed into it — stands on this
      # and degrades silently without it, so it is proved where the package is made rather
      # than discovered in a session's transcript. `/bin/sh` is what `TerminalShell.posix`
      # names in production.
      ${pkgs.nodejs_24}/bin/node -e '
        const pty = require(process.argv[1] + "/node_modules/node-pty")
        const p = pty.spawn("/bin/sh", ["-c", "echo pty-ok"], { name: "xterm", cols: 80, rows: 24, cwd: process.env.HOME, env: { PATH: "/usr/bin:/bin" } })
        let out = ""
        p.onData(d => { out += d })
        p.onExit(({ exitCode }) => {
          if (exitCode === 0 && out.includes("pty-ok")) { console.log("smoke: node-pty spawned /bin/sh in a pty"); process.exit(0) }
          console.log("node-pty spawned but the shell did not answer: exit " + exitCode + ", said " + JSON.stringify(out)); process.exit(1)
        })
        setTimeout(() => { console.log("node-pty never reported the shell exiting"); process.exit(1) }, 10000)
      ' "$out/libexec/yession"

      runHook postInstallCheck
    '';
    meta = {
      mainProgram = "yession-manager";
      license = lib.licenses.mit;
    };
  };

  # serial-provider — the EXAMPLE, built as its own installable.
  #
  # Deliberately not part of `nix` (the product installable), and deliberately its own
  # derivation rather than another bin bolted onto that one: an example ships on its own terms
  # or it is not an example. `nix build .#serial-provider` is how you get a runnable copy —
  # which is also what lets a machine run it as a service without vendoring the build.
  serial-provider = pkgs.stdenv.mkDerivation {
    pname = "serial-provider";
    inherit version;
    inherit src;
    nativeBuildInputs = [ pkgs.dotnet-sdk_10 pkgs.nodejs_24 pkgs.makeWrapper ];
    buildPhase = ''
      runHook preBuild
      ${dotnetEnv}
      cp -a ${nodeModules}/node_modules ./node_modules
      chmod -R u+w node_modules
      export PATH="$PWD/node_modules/.bin:$PATH"
      ${nugetEnv}
      dotnet fsi tasks.fsx example serial
      runHook postBuild
    '';
    installPhase = ''
      runHook preInstall
      mkdir -p "$out/bin" "$out/libexec/serial-provider"
      cp examples/serial/dist/main.js "$out/libexec/serial-provider/main.js"
      # `serialport` is an optional native dep the provider imports lazily; absent, it reports
      # no devices rather than failing to start. Not carried here, so this build is the
      # degraded one until somebody installs it beside the bundle — which is honest: the addon
      # is per-platform and the example is not the place to pin one.
      makeWrapper ${pkgs.nodejs_24}/bin/node "$out/bin/serial-provider" \
        --add-flags "$out/libexec/serial-provider/main.js"
      runHook postInstall
    '';
    dontStrip = true;
    meta = {
      mainProgram = "serial-provider";
      license = lib.licenses.mit;
    };
  };

  # crashRepro — `tasks.fsx crash-repro` inside the build sandbox, which is the only place the
  # fable SIGSEGV it chases has ever happened. Not an output anything ships or depends on: an
  # instrument, built on demand (`nix build --file nix/worktree.nix crashRepro`, then
  # `--rebuild` for another go, since a clean run is cached like any other build). The layer and
  # its budget are the verb's own arguments, so the verb's header is the manual; `.override`
  # sets them: `nix build --impure --expr '(import ./nix/worktree.nix).crashRepro.override
  # { layer = "fable"; rounds = "5"; }'`.
  #
  # `sdk` picks the runtime under test: "source" is the nixpkgs source build every other
  # derivation here uses, "bin" is Microsoft's own build of the same release — the A/B that says
  # whether the fault belongs to the runtime or to how nixpkgs compiled it.
  crashRepro = lib.makeOverridable ({ layer ? "regex", rounds ? "20", workers ? "4", seconds ? "60", heapMb ? "2000", env ? "", sdk ? "source" }: pkgs.stdenv.mkDerivation {
    pname = "yession-crash-repro";
    inherit version src;
    nativeBuildInputs = [
      ({ source = pkgs.dotnet-sdk_10; bin = pkgs.dotnetCorePackages.sdk_10_0-bin; }.${sdk})
    ];
    buildPhase = ''
      runHook preBuild
      ${dotnetEnv}
      ${nugetEnv}
      readlink -f "$(command -v dotnet)"
      dotnet fsi tasks.fsx crash-repro ${layer} ${rounds} ${workers} ${seconds} ${heapMb} ${env} | tee crash-repro.log
      runHook postBuild
    '';
    installPhase = ''
      mkdir -p "$out"
      cp crash-repro.log "$out/"
    '';
  }) { };

  # npm — the npm tarball, `npm pack`ed off the same staged package dir.
  npm = pkgs.stdenv.mkDerivation {
    pname = "yession-tarball";
    inherit version;
    dontUnpack = true;
    nativeBuildInputs = [ pkgs.nodejs_24 ];
    installPhase = ''
      runHook preInstall
      export HOME="$TMPDIR"
      mkdir -p "$out"
      cp -r --no-preserve=mode,ownership ${staged}/dist-npm ./pkg
      ( cd pkg && npm pack --pack-destination "$out" )
      runHook postInstall
    '';
  };
in
{
  # nugetTools is exposed for one reason: its `outputHash` can only be re-derived by building it
  # (`nix build --file nix/worktree.nix nugetTools`), and a hash you cannot rebuild on demand is
  # a hash nobody updates until a release job fails.
  inherit libdatachannel node-datachannel node-pty claude-code nugetTools nugetFeed nodeModules staged nix npm serial-provider crashRepro;
}
