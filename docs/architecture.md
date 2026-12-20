# Architecture

## Layers

- `DotVer.Domain`
  - immutable models (`SdkInstallation`, `SdkVersion`, `DotVerConfig`)
  - comparison and representation rules.
- `DotVer.Application`
  - use cases and coordination.
  - inventory, resolution, selection, interception, shims, and installation services.
- `DotVer.Infrastructure`
  - operating system, processes, HTTP, JSON persistence, and DI registration.
- `DotVer.Cli`
  - `Spectre.Console` / `Spectre.Console.Cli`.
  - user commands and TUI dashboard.
- `DotVer.Tests`
  - unit tests with filesystem sandboxes and `IConfigStore` / `IProcessRunner` test doubles.

## Key Flows

### Active SDK Resolution

1. If `DOTVER_VERSION` is set, it must name an exact installed version
   (no aliases or prefixes); otherwise resolution fails loudly. `dotver exec`
   sets it for its child process.
2. Search for `global.json` from the current directory upward and resolve it
   with its `rollForward` against the local inventory (`GlobalJsonMatcher`;
   roll-forward never selects a version below the pin). A satisfied project
   pin wins over the persisted global selection. `dotver local` writes pins,
   `dotver ensure` installs a missing pinned SDK.
3. If not applicable, use the persisted `currentVersion` (`dotver use`;
   `use system`/`deactivate` clear it).
4. If not applicable, use `defaultVersion`.
5. If not applicable, fall back to the official system host.

### Inventory

Sources:

- `~/.dotver/installs/*`
- the host's global install location, resolved like `hostfxr` does it
  (`DotnetInstallLocations`: registry `InstallLocation` then `%ProgramFiles%\dotnet`
  on Windows; `/etc/dotnet/install_location[_<arch>]` then `/usr/share/dotnet`
  or `/usr/local/share/dotnet` on Unix), followed by the user-local roots the
  install scripts use
- `DOTNET_ROOT`
- `PATH` entries
- manually registered roots

Each root is classified and then projected into one or more `SdkInstallation` instances.

### Interception

The shims call:

```text
dotver intercept -- <original-args>
```

Rules:

- `dotnet --version` -> returns the resolved active version.
- `dotnet --list-sdks` -> returns the consolidated inventory.
- `dotnet --info` -> delegates to the real host and appends dotver diagnostics.
- any other command -> is forwarded to the resolved `dotnet`.

The forwarded host is always an absolute path: the selected SDK, a known
system root, or a `dotnet` found on `PATH` outside the current directory and
the shims directory. With no host available the shim exits non-zero with a
clear message instead of letting process creation search the cwd. The shim
path never runs the environment bootstrap.

### Automatic Environment Bootstrap

On every useful command (never on `intercept`, `exec`, `which`, `completions`
and the other script-oriented commands), `dotver` ensures:

- idempotent shim generation
- presence of `~/.dotver/shims` in `PATH`
- persistence of `DOTVER_HOME`
- best-effort update of PowerShell profiles on Windows
- best-effort update of shell profiles on Unix (fish only when `~/.config/fish` exists)

`DOTVER_NO_BOOTSTRAP=1` disables everything except the shim files under
`~/.dotver`. Profiles are written atomically through symlinks, the set of
configured profiles is remembered in `~/.dotver/bootstrap.json` so a block the
user deletes is not re-added, and the Windows user `PATH` is read and written
unexpanded so its `REG_EXPAND_SZ` kind survives.

The parent terminal session cannot be modified directly from a child process on Windows; therefore the persistent change is fully reflected only when opening a new terminal.

## Services added in 0.4.0

- `SelectionService.ExplainAsync` builds the `SelectionTrace` behind `dotver explain`; `ResolveAsync` is derived from the same trace so both can never disagree.
- `WorkspaceService.PlanEnsureAsync` backs `scan --ensure --dry-run`; `EnsureRecursiveAsync` reuses it.
- `IdeSettingsService` writes `dotnet.dotnetPath`/`omnisharp.dotnetPath` into `.vscode/settings.json` through the link-safe helpers shared from `GlobalJsonService`.
- `ToolsManifestStore` + `ToolSyncService` keep `~/.dotver/tools.json` and re-run `dotnet tool update --global` with the installed host; `HookRunner` executes `~/.dotver/hooks/<event>` without a shell.
- `InstallService.InstallFromArchiveAsync` (offline `--from`), `ConfigDownloadSources` + `MirrorService` (mirror in `config.json`, hosts added to the download allow-list explicitly).
- `SelfUpdateService` + `GitHubReleaseFeed` (release metadata and assets from GitHub hosts only, verified against `checksums.txt`), `SelfUninstallService` + `EnvironmentBootstrapService.RemoveAsync` (reverse of the bootstrap, scoped to this `DOTVER_HOME`).

## Download module (several versions, several platforms)

- `HostPlatformResolver` derives OS token, architecture and RID the way the
  `dotnet` host and the install scripts do (`win-x64`, `linux-musl-arm64`,
  `osx-arm64`; musl detected through `/lib/ld-musl-<machine>.so.1`), and
  parses/validates user-supplied `--rid` values. `DotnetHostLinks` reproduces
  the `aka.ms/dotnet-core-applaunch` query string the host prints.
- `SdkDownloadService` resolves each token with `InstallService` (exact
  version, channel, `lts`/`sts`/`latest`), reads the channel's `releases.json`
  once, picks the `files[]` entry whose `rid` matches and whose name ends with
  the OS archive extension, streams it to `<file>.part` through
  `IHttpResourceClient.DownloadToFileAsync` (2 GiB cap, host allow-list,
  redirects validated hop by hop), verifies the published SHA-512 and only
  then renames it and writes the `.sha512` sidecar. One failed entry never
  stops the others.
- `InstallService.InstallManyAsync` installs several tokens in order,
  deduplicates tokens that resolve to the same version, and reports per-token
  errors; `InstallCommand` applies selection, bootstrap, tool sync and hooks
  to the SDKs that were actually installed.
- The evidence behind the per-OS rules (decompiled `dotnet.exe` and
  `hostfxr.dll`, runtime trace) is in
  `docs/reverse-engineering/dotnet-host-resolution.md`.

## Features added in 0.6.0

- **Multi-architecture native binaries:** published and attested across 8 RIDs (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `linux-musl-x64`, `linux-musl-arm64`, `osx-arm64`, `osx-x64`) with matching resolution in `SelfUpdateService` and `packaging/npm/scripts/lib.mjs`.
- **Full interactive TUI:** `DashboardCommand` integrates live channel installation, uninstallation, `global.json` pinning, `audit`, and `doctor [--fix]`.
- **Runtime composition (`RuntimeAttachService`):** merges SHA-512 verified `shared/` framework trees into an isolated managed SDK root without touching host binaries.
- **Unmatched pin policies (`UnmatchedPinPolicy` + `dotver config`):** lets the shim fail fast, prompt in interactive terminals, or auto-install when `global.json` is missing.
- **Safe project TFM inference (`ProjectSdkInferenceService`):** inspects `.csproj`/`.fsproj`/`.vbproj` and `Directory.Build.props` using `OpenRegularFile` + `XmlReader` with `DtdProcessing.Prohibit` (no MSBuild execution).
- **Declarative workload sync (`WorkloadsManifestStore` + `WorkloadSyncService`):** tracks and syncs workloads in `~/.dotver/workloads.json` with shared-home and symlink guards.
- **Workspace-aware pruning (`PruneService`):** honors `ProtectedWorkspaces` from `config.json` and `--workspace` flags via `WorkspaceService`.
- **Reproducible lockfiles (`LockfileService`):** records 8-RID Microsoft-anchored SHA-512 digests in `dotver.lock.json` and re-verifies digests against `IReleaseCatalog` before installing.
- **Eval-free directory-change hooks (`completions --use-on-cd`, `env --on-cd`) and `dotver prompt`:** assigns `DOTNET_ROOT` literally without `eval`.
- **Composite GitHub Action (`action.yml`) & `CiTemplateService` (`init-ci`):** verifies `dotver` via Sigstore attestations, installs/caches pinned/locked SDKs, and passes workflow inputs exclusively through environment variables.

## Design Decisions

- Persistent state lives in `~/.dotver/config.json`.
- Managed installations never need elevated privileges. On Windows, Linux, and macOS alike, `dotver` downloads the official release archive directly (`.zip` or `.tar.gz`), verifies its SHA-512 against release metadata, and extracts it safely without executing remote install scripts.
- Release metadata goes through `ReleaseCatalog`: download URLs may come from a mirror, hashes come from Microsoft's own metadata unless the mirror was configured with `--trust-metadata`.
- Shims are simple files (`.ps1`, `bash/fish`) so that behavior is visible and debuggable. The one exception is Windows, where the standalone binary installs a copy of itself as `shims\dotnet.exe` and recognizes that name at startup (`ShimIdentity`): a `.cmd` shim hands its arguments to `cmd.exe`, which re-parses them. The `.cmd` shim is only written when dotver is not a single-file executable (the framework-dependent tool).

## Security Decisions

- SDK version strings are strict SemVer (suffix identifiers of
  `[0-9A-Za-z-]`, dot separated, length capped); they are used in file paths
  and process arguments, so separators and traversal never parse. Remote
  release metadata is re-validated the same way, and managed install roots
  must stay under `~/.dotver/installs`.
- Recursive deletes (uninstall/prune/upgrade) only run on the exact managed
  layout `<installs>/<version>`, reject symlinks/junctions, and prune
  re-validates current/default/alias/`global.json` protections immediately
  before each delete.
- `global.json` and config writes are atomic (temp file with `CreateNew` +
  rename); malformed or oversized (>1 MiB) `global.json` files are ignored on
  reads and never overwritten on writes. Reads *and* the read-modify-write of
  `dotver local` open the file without following links (`O_NOFOLLOW` /
  `FILE_FLAG_OPEN_REPARSE_POINT`), so a symlinked `global.json` in a cloned
  repository can never get its target copied into the repo.
- Child processes never go through a shell (`ArgumentList`), and
  `ProcessRunner` only accepts absolute file names: executables such as
  `pwsh` and the `dotnet` host behind the shim are resolved by
  `ExecutableLocator`, which skips the current directory and the shims
  directory, so a cloned repository cannot plant a fake tool. When no host
  can be found the shim fails loudly instead of spawning a bare `dotnet`.
- No shell does not mean no `cmd.exe`: Windows runs a `.cmd`/`.bat` target
  through it, and it re-parses the command line. `exec`, `each` and hooks
  refuse such a target when its path or an argument contains `& | < > ^ % "`
  or a control character (`BatchFileArguments`), and the interceptor passes a
  depth counter (`DOTVER_INTERCEPT_DEPTH`) so a host that leads back to the
  shim ends instead of spawning forever.
- Text that comes from files, the network or the environment is never
  evaluated or interpreted: errors are rendered as plain text with control
  characters removed (`ErrorRenderer`, not Spectre markup), values written
  into shell profiles and env snippets are quoted as literals for each shell
  (`ShellQuoting`), and alias names are restricted to a charset that cannot
  be read as a version, an option or a path.
- Downloaded archives are untrusted until their SHA-512 matches the official
  metadata: they stream into a `.part` file with a size cap, file names come
  from the validated download URL (plain name, known extension) or are
  rebuilt from validated values, the output directory is never a
  symlink/junction, and `--rid` values are validated before any request.
- Inventory only accepts absolute root hints; relative `PATH`/`DOTNET_ROOT`
  entries are ignored and `register-root` stores the normalized path of an
  existing directory.
- The official `dotnet-install` script and the releases index are fetched by
  a narrow HTTP client: https only, an allow-list of Microsoft hosts checked
  on every redirect hop, a redirect cap and a size cap. Only Windows runs the
  script, and only after `Get-AuthenticodeSignature` reports a valid signature
  issued to Microsoft Corporation (TLS authenticates the CDN, Authenticode the
  publisher). No hash is pinned because Microsoft rotates the script. Linux
  and macOS have no equivalent signature, so there the script is not used at
  all: the archive is verified and extracted by dotver.
- A mirror serves bytes and does not vouch for them. With a mirrored releases
  index the SHA-512 of every archive is still taken from Microsoft's metadata
  (`ReleaseCatalog`), and a file Microsoft does not publish is refused.
  `mirror set --trust-metadata` is the explicit opt-out for networks that
  cannot reach Microsoft; mirror URLs must be https on the default port.
- The npm package embeds the SHA-256 of each release binary (taken from the
  build artifacts of the same workflow run), `postinstall` verifies the
  download and fails on a platform without a published binary, and the
  package exposes `dotver` only: it does not put a `dotnet` launcher on
  `PATH`.
- `DOTVER_HOME` is an environment variable, so its value alone decides
  nothing destructive or persistent. `self-uninstall` refuses a filesystem
  root, the user's home directory and any non-default home without the
  `.dotver-home` marker, and deletes only the entries dotver creates.
  A home used by one command is not written into profiles, `PATH` or user
  variables when the user is already set up for another one;
  `doctor --fix` is how a home is adopted on purpose.
- A home that other users can write to is never wired into `PATH` or a shell
  profile. `SharedLocationProbe` decides that by walking the path the way the
  system does (links replaced where the walk really is, `..` applied to the
  physical directory) and examining every directory on the way: owner, mode
  and ACLs (POSIX and NFSv4 on Linux, ACL entries on macOS), owner and access
  control list on Windows, where links are examined too. Anything it cannot
  inspect or interpret counts as shared.
- Bootstrap is opt-out (`DOTVER_NO_BOOTSTRAP=1`), never runs on the shim
  path, writes profiles atomically through symlinks, remembers configured
  profiles so a deleted block is not re-added, and keeps the Windows user
  `PATH` as unexpanded `REG_EXPAND_SZ`.
- Release workflows run with `contents: read` by default, grant `write` only
  to the jobs that publish, pin every action to a commit SHA, expose tokens
  only to the step that uses them, and derive WinGet/npm checksums from the
  build artifacts rather than from re-downloaded assets. Every job builds the
  commit resolved once at the start of the run, tests gate the build, each
  binary gets a build provenance attestation, and the GitHub release is
  created as a draft and published only when all its assets are in place.
  The WinGet manifest is generated but submitted by hand. `nuget.config`
  fixes the package sources to nuget.org.
- Shell completions consume `dotver __complete`, whose output is filtered to
  shell-inert charsets at the boundary; the bash script reads candidates
  line-by-line instead of `compgen -W` re-expansion.
- `doctor --fix` never destroys config from negative evidence: with missing
  registered roots or an empty inventory it skips the config repair, never
  auto-removes registered roots, and writes a `config.json.bak` backup before
  saving repairs.
