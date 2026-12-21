# Installing Yession

A release is a tarball on GitHub. Check it, then install it. To install Yession with Nix,
read [nix.md](nix.md).

## Checking a release

Each GitHub release carries `SHA256SUMS` beside its assets. The tarball and `SHA256SUMS` also
carry signed build provenance: which workflow, on which commit of this repository, made them.
Download the assets into one directory, then check them before you install the tarball:

```sh
sha256sum -c --ignore-missing SHA256SUMS
gh attestation verify yession-<version>.tgz --repo trinketworks/yession
gh attestation verify SHA256SUMS --repo trinketworks/yession
```

`sha256sum -c` proves that the downloads match the list. `gh attestation verify` proves that
this repository's release workflow made them. If either fails, do not install the tarball.

## Installing a release

The npm package is a release asset, `yession-<version>.tgz`. It carries `npm-shrinkwrap.json`,
which pins every production dependency to the version the release was tested with. Install it
like this:

```sh
mkdir -p ~/.local/share/yession
tar -xzf yession-<version>.tgz --strip-components=1 -C ~/.local/share/yession
(cd ~/.local/share/yession && npm ci --omit=dev)
npm i -g ~/.local/share/yession
```

The directory is the install. `npm i -g` links the commands to it, so do not delete the
directory. To upgrade, delete the directory, then run the same steps with the new tarball.

Do not run `npm i -g yession-<version>.tgz`. npm honours a dependency's shrinkwrap only when
the package came from a registry, so an install by path or URL resolves the version ranges
again and gets dependency versions no release was tested with. `npm ci` in the extracted
directory reads the shrinkwrap as its own lockfile.

A fix in a dependency therefore reaches you in a Yession release, not by reinstalling.
