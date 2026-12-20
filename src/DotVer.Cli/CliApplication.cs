using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal static class CliApplication
{
    public static CommandApp<DashboardCommand> Create(
        ITypeRegistrar registrar,
        string applicationVersion,
        IAnsiConsole? console = null)
    {
        var outputConsole = console ?? AnsiConsole.Console;
        var app = new CommandApp<DashboardCommand>(registrar);
        app.Configure(config =>
        {
            if (console is not null)
            {
                config.ConfigureConsole(console);
            }

            config.SetApplicationName("dotver");
            config.SetApplicationVersion(applicationVersion);
            config.CaseSensitivity(CaseSensitivity.None);
            config.UseStrictParsing();

            // Every failure goes through one renderer that strips terminal control
            // characters and never treats the message as markup.
            config.SetExceptionHandler((exception, _) => ErrorRenderer.Render(outputConsole, exception));

            config.AddCommand<DashboardCommand>("dashboard")
                .WithAlias("home")
                .WithDescription("Opens the interactive TUI experience.");

            config.AddCommand<VersionCommand>("version")
                .WithDescription("Prints the dotver version.");

            config.AddCommand<ListCommand>("list")
                .WithAlias("ls")
                .WithDescription("Lists detected SDKs.");

            config.AddCommand<CurrentCommand>("current")
                .WithDescription("Shows the active version.");

            config.AddCommand<ExplainCommand>("explain")
                .WithDescription("Shows the whole selection chain (DOTVER_VERSION, global.json, current, default, system) and why each step won or lost.");

            config.AddCommand<UseCommand>("use")
                .WithDescription("Sets the current version.");

            config.AddCommand<LocalCommand>("local")
                .WithAlias("pin")
                .WithDescription("Shows, sets or clears the per-project SDK pin in global.json.");

            config.AddCommand<DefaultCommand>("default")
                .WithDescription("Sets the default version.");

            config.AddCommand<AliasCommand>("alias")
                .WithDescription("Creates or lists aliases.");

            config.AddCommand<UnaliasCommand>("unalias")
                .WithDescription("Removes an alias.");

            config.AddCommand<EnsureCommand>("ensure")
                .WithAlias("sync")
                .WithDescription("Installs the SDK pinned by global.json if it is missing.");

            config.AddCommand<ScanCommand>("scan")
                .WithDescription("Scans a directory tree for global.json pins and reports which are satisfied; --ensure installs the missing SDKs (--dry-run only lists them). Exits non-zero if any pin is missing.");

            config.AddCommand<InstallCommand>("install")
                .WithDescription("Installs one or more isolated SDKs (dotver install 8.0 9.0 lts) from SHA-512 verified official release archives, or a single local archive with --from <zip|tar.gz> --sha256|--sha512 <hex>; then syncs recorded global tools (--no-tools skips) and runs the post-install hook.");

            config.AddCommand<DownloadCommand>("download")
                .WithDescription("Downloads the official SDK archives for one or more versions and RIDs (default: this machine's RID), verifies their SHA-512 and writes .sha512 sidecars: dotver download 8.0 9.0 --rid linux-x64 --rid win-x64 --out ./archives");

            config.AddBranch("mirror", mirror =>
            {
                mirror.SetDescription("Corporate mirror for the install script and release metadata (https only; its host joins the download allow-list).");
                mirror.AddCommand<MirrorShowCommand>("show").WithDescription("Shows the effective download sources.");
                mirror.AddCommand<MirrorSetCommand>("set").WithDescription("dotver mirror set --install-script https://mirror/dotnet/scripts --releases-index https://mirror/dotnet/releases-index.json");
                mirror.AddCommand<MirrorClearCommand>("clear").WithDescription("Returns to the official Microsoft sources.");
            });

            config.AddBranch("tools", tools =>
            {
                tools.SetDescription("Global dotnet tools to keep installed for every SDK (~/.dotver/tools.json).");
                tools.AddCommand<ToolsListCommand>("list").WithDescription("Lists the recorded tools.");
                tools.AddCommand<ToolsAddCommand>("add").WithDescription("Records a tool: dotver tools add dotnet-ef [[--version 8.0.0]]");
                tools.AddCommand<ToolsRemoveCommand>("remove").WithDescription("Forgets a tool (does not uninstall it).");
                tools.AddCommand<ToolsSyncCommand>("sync").WithDescription("Installs/updates every recorded tool with an SDK: dotver tools sync [[token]]");
            });

            config.AddBranch("workloads", workloads =>
            {
                workloads.SetDescription(".NET workloads to keep installed for every managed SDK (~/.dotver/workloads.json).");
                workloads.AddCommand<WorkloadsListCommand>("list").WithDescription("Lists recorded workloads.");
                workloads.AddCommand<WorkloadsAddCommand>("add").WithDescription("Records a workload: dotver workloads add wasm-tools");
                workloads.AddCommand<WorkloadsRemoveCommand>("remove").WithDescription("Forgets a workload.");
                workloads.AddCommand<WorkloadsSyncCommand>("sync").WithDescription("Installs recorded workloads with an SDK: dotver workloads sync [[token]]");
            });

            config.AddBranch("runtime", runtime =>
            {
                runtime.SetDescription("Compose verified shared runtimes inside an isolated managed SDK for multi-targeting.");
                runtime.AddCommand<RuntimeAttachCommand>("attach").WithDescription("Attaches a SHA-512 verified runtime (e.g. 8.0) into a managed SDK root.");
                runtime.AddCommand<RuntimeListCommand>("list").WithDescription("Lists runtimes available inside an SDK root.");
            });

            config.AddBranch("config", cfg =>
            {
                cfg.SetDescription("Configure shim policies and protected workspaces in ~/.dotver/config.json.");
                cfg.AddCommand<ConfigShowCommand>("show").WithDescription("Shows dotver configuration settings.");
                cfg.AddCommand<ConfigUnmatchedPinCommand>("unmatched-pin").WithDescription("Sets shim behavior when a global.json pin is missing: fallback, fail, prompt, auto-install.");
                cfg.AddCommand<ConfigAddWorkspaceCommand>("add-workspace").WithDescription("Registers a workspace directory whose global.json pins are protected during dotver prune.");
                cfg.AddCommand<ConfigRemoveWorkspaceCommand>("remove-workspace").WithDescription("Unregisters a protected workspace directory.");
            });

            config.AddCommand<InferCommand>("infer")
                .WithDescription("Infers the recommended SDK channel from .csproj / Directory.Build.props files without running MSBuild.");

            config.AddBranch("lock", lockCmd =>
            {
                lockCmd.SetDescription("Generate, verify, and synchronize reproducible dotver.lock.json manifests.");
                lockCmd.AddCommand<LockGenerateCommand>("generate").WithDescription("Generates dotver.lock.json with Microsoft-anchored SHA-512 hashes across RIDs.");
                lockCmd.AddCommand<LockVerifyCommand>("verify").WithDescription("Checks whether the current machine satisfies dotver.lock.json.");
                lockCmd.AddCommand<LockSyncCommand>("sync").WithDescription("Installs missing locked SDKs, tools, and workloads after verifying digests.");
            });

            config.AddCommand<PromptCommand>("prompt")
                .WithDescription("Prints the active SDK version cleanly for shell prompts (e.g. Starship / Oh My Posh).");

            config.AddCommand<InitCiCommand>("init-ci")
                .WithDescription("Generates a starter GitHub Actions workflow or DevContainer configuration using dotver.");

            config.AddCommand<AuditCommand>("audit")
                .WithDescription("Reports installed SDKs missing published security fixes (CVE). Exit 1 if vulnerable, 2 if any could not be verified.");

            config.AddCommand<OutdatedCommand>("outdated")
                .WithDescription("Shows SDKs with updates available, end-of-life channels and prereleases.");

            config.AddCommand<UpgradeCommand>("upgrade")
                .WithDescription("Upgrades managed SDKs to the latest release of their channel.");

            config.AddCommand<ListRemoteCommand>("list-remote")
                .WithAlias("ls-remote")
                .WithDescription("Queries official remote channels.");

            config.AddCommand<UninstallCommand>("uninstall")
                .WithDescription("Uninstalls a dotver-managed SDK and repairs current/default/aliases.");

            config.AddCommand<DoctorCommand>("doctor")
                .WithDescription("Runs health and readiness checks. Use --fix to repair fixable issues.");

            config.AddCommand<PruneCommand>("prune")
                .WithDescription("Shows managed SDK disk usage; --keep-latest-per-channel --yes deletes older patches. Only the current directory's global.json pin is protected.");

            config.AddCommand<RegisterRootCommand>("register-root")
                .WithDescription("Registers an additional external root for scanning.");

            config.AddCommand<ExecCommand>("exec")
                .WithDescription("Runs a command with a specific SDK: dotver exec <version> -- <command> [[args...]]");

            config.AddCommand<EachCommand>("each")
                .WithDescription("Runs a command across several SDKs: dotver each 8.0,9.0 --parallel --json -- dotnet test");

            config.AddCommand<InfoCommand>("info")
                .WithDescription("Show runtimes, workloads and architecture of an installed SDK.");

            config.AddCommand<WhichCommand>("which")
                .WithDescription("Prints the dotnet path for a token, or for the active selection.");

            config.AddCommand<ShellCommand>("shell")
                .WithDescription("Opens an interactive shell pinned to one SDK (nothing persists after exit).");

            config.AddCommand<EnvCommand>("env")
                .WithDescription("Prints shell exports (DOTNET_ROOT, DOTVER_VERSION, PATH) for an SDK, writes them with --github, or points VS Code at the SDK with --vscode [[--dir <path>]].");

            config.AddCommand<CompletionsCommand>("completions")
                .WithDescription("Prints the shell completion script for powershell, bash, zsh or fish.");

            config.AddCommand<DeactivateCommand>("deactivate")
                .WithDescription("Clears the persisted current version (falls back to default/global.json/system).");

            config.AddCommand<SelfUpdateCommand>("self-update")
                .WithDescription("Updates the dotver binary from GitHub releases after verifying checksums.txt (add --require-attestation to also verify GitHub build provenance via gh); --check only reports.");

            config.AddCommand<SelfUninstallCommand>("self-uninstall")
                .WithDescription("Removes shims, profile snippets, PATH/registry entries and ~/.dotver (dry run without --yes; --keep-sdks keeps installs/ and runtimes/).");
        });

        return app;
    }
}
