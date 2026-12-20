# Security policy

## Reporting a vulnerability

Please do not open a public issue for a security problem.

Report it privately through GitHub: on the repository page open **Security**,
then **Report a vulnerability**. That creates a private advisory only the
maintainers can see. Include what you found, how to reproduce it, the dotver
version (`dotver self-update --check` prints it) and your operating system.

You can expect a first answer within a week. Fixes are released as a new
version and the advisory is published once a fixed version is available.

## Supported versions

Only the latest release receives security fixes.

## What dotver trusts, and what it does not

dotver places itself in front of `dotnet` and installs SDKs, so these are the
boundaries it is designed around:

- **A repository you cloned is not trusted.** `global.json`,
  `.vscode/settings.json`, file names and directory layouts are read as data:
  links are not followed, sizes are bounded, version strings are validated
  before they reach a path or a process argument, and nothing from a
  repository is ever executed or evaluated by dotver itself.
- **Release metadata and archives are verified.** Downloads only go to an
  allow-list of Microsoft hosts (plus a mirror you configured) over https.
  An archive is extracted only after its SHA-512 matches the release
  metadata. With a mirror, the hashes still come from Microsoft unless you ran
  `dotver mirror set --trust-metadata`.
- **`DOTVER_HOME` and your home directory are yours.** Hooks under
  `DOTVER_HOME/hooks` run as you. dotver does not wire a home into `PATH` or
  shell profiles when other users can write to it, skips hooks, automatic
  global-tool sync, `.bak` config backups, and on-disk inventory caching in
  that case, and `self-uninstall` only deletes what dotver created.
  State/auxiliary files (`config.json`, `config.json.bak`, `tools.json`,
  `cache/inventory.json`) reject symbolic links and special files and write
  atomically via `CreateNew` + rename. "Other users can write to it" is
  decided from where the home really is (links are followed the way the system
  follows them) and from every directory on the way there: owner, permission
  bits and ACLs on Linux and macOS, owner and access control list on Windows. A
  location that cannot be inspected counts as shared, and so does one whose
  access is decided by something dotver does not interpret (a CIFS/SMB
  security descriptor on Linux, for example).
- **Release binaries carry build provenance.** Each binary of a release is
  attested by the workflow that built it; `dotver self-update` verifies
  provenance automatically whenever `gh` is on `PATH` and strictly enforces it
  with `--require-attestation` or `DOTVER_REQUIRE_ATTESTATION=1` (you can also
  verify manually with `gh attestation verify <file> --repo stescobedo92/dotver`).
