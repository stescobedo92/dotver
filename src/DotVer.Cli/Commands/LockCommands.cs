using DotVer.Application;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class LockGenerateSettings : JsonSettings
{
    [CommandOption("--dir <DIR>")]
    public string? Directory { get; init; }

    [CommandOption("--out <FILE>")]
    public string? Output { get; init; }

    [CommandOption("--rid <RID>")]
    public string[] Rids { get; init; } = [];

    [CommandOption("--workspace")]
    public bool Workspace { get; init; }
}

internal sealed class LockVerifySettings : JsonSettings
{
    [CommandOption("--file <FILE>")]
    public string? File { get; init; }
}

internal sealed class LockSyncSettings : JsonSettings
{
    [CommandOption("--file <FILE>")]
    public string? File { get; init; }

    [CommandOption("--no-tools")]
    public bool NoTools { get; init; }

    [CommandOption("--no-workloads")]
    public bool NoWorkloads { get; init; }
}

internal sealed class LockGenerateCommand : AsyncCommandBase<LockGenerateSettings>
{
    private readonly ILockfileService _lockfileService;
    private readonly IEnvironmentContext _environment;

    public LockGenerateCommand(IAnsiConsole console, ILockfileService lockfileService, IEnvironmentContext environment)
        : base(console)
    {
        _lockfileService = lockfileService;
        _environment = environment;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, LockGenerateSettings settings)
    {
        var directory = string.IsNullOrWhiteSpace(settings.Directory) ? _environment.CurrentDirectory : settings.Directory;
        using var cancellation = CtrlCCancellation.Create();
        var (path, lockfile) = await _lockfileService
            .GenerateAsync(directory, settings.Output, settings.Rids, settings.Workspace, cancellation.Token)
            .ConfigureAwait(false);

        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForLockGenerate(path, lockfile));
            return 0;
        }

        Console.MarkupLine($"[green]Generated lockfile:[/] {Markup.Escape(TerminalText.Sanitize(path))}");
        foreach (var sdk in lockfile.Sdks)
        {
            Console.MarkupLine($"  [aqua]{Markup.Escape(sdk.Version)}[/] [grey]({sdk.Artifacts.Count} RID(s))[/]");
        }

        if (lockfile.Tools.Count > 0 || lockfile.Workloads.Count > 0)
        {
            Console.MarkupLine($"[grey]Locked {lockfile.Tools.Count} tool(s) and {lockfile.Workloads.Count} workload(s).[/]");
        }

        return 0;
    }
}

internal sealed class LockVerifyCommand : AsyncCommandBase<LockVerifySettings>
{
    private readonly ILockfileService _lockfileService;

    public LockVerifyCommand(IAnsiConsole console, ILockfileService lockfileService)
        : base(console)
    {
        _lockfileService = lockfileService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, LockVerifySettings settings)
    {
        var result = await _lockfileService.VerifyAsync(settings.File, CancellationToken.None).ConfigureAwait(false);
        var exitCode = result.AllSatisfied ? 0 : 1;

        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForLockVerify(result));
            return exitCode;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("SDK");
        table.AddColumn("RID");
        table.AddColumn("SHA-512");
        table.AddColumn("Status");
        foreach (var entry in result.Entries)
        {
            var shaPreview = entry.ExpectedSha512.Length >= 12 ? entry.ExpectedSha512[..12] + "…" : "(missing)";
            table.AddRow(
                new Text(entry.Version),
                new Text(entry.Rid),
                new Text(shaPreview),
                new Markup(entry.Installed ? "[green]satisfied[/]" : "[red]missing[/]"));
        }

        Console.Write(table);
        return exitCode;
    }
}

internal sealed class LockSyncCommand : AsyncCommandBase<LockSyncSettings>
{
    private readonly ILockfileService _lockfileService;

    public LockSyncCommand(IAnsiConsole console, ILockfileService lockfileService)
        : base(console)
    {
        _lockfileService = lockfileService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, LockSyncSettings settings)
    {
        using var cancellation = CtrlCCancellation.Create();
        var result = await _lockfileService
            .SyncAsync(settings.File, !settings.NoTools, !settings.NoWorkloads, cancellation.Token)
            .ConfigureAwait(false);

        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForLockSync(result));
            return 0;
        }

        Console.MarkupLine($"[green]Synchronized lockfile:[/] {Markup.Escape(TerminalText.Sanitize(result.LockfilePath))} ({Markup.Escape(result.HostRid)})");
        Console.MarkupLine($"  Installed: [aqua]{result.InstalledVersions.Count}[/], Already present: [grey]{result.AlreadyPresentVersions.Count}[/], Tools synced: [grey]{result.ToolsSynced}[/], Workloads synced: [grey]{result.WorkloadsSynced}[/]");
        return 0;
    }
}
