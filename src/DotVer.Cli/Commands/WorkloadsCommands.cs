using DotVer.Application;
using DotVer.Domain;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class WorkloadsListSettings : JsonSettings;

internal sealed class WorkloadsAddSettings : CommandSettings
{
    [CommandArgument(0, "<ID>")]
    public string Id { get; init; } = string.Empty;
}

internal sealed class WorkloadsRemoveSettings : CommandSettings
{
    [CommandArgument(0, "<ID>")]
    public string Id { get; init; } = string.Empty;
}

internal sealed class WorkloadsSyncSettings : JsonSettings
{
    [CommandArgument(0, "[TOKEN]")]
    public string? Token { get; init; }

    [CommandOption("--update-manifests")]
    public bool UpdateManifests { get; init; }
}

internal sealed class WorkloadsListCommand : AsyncCommandBase<WorkloadsListSettings>
{
    private readonly IWorkloadSyncService _workloads;
    private readonly IWorkloadsManifestStore _store;

    public WorkloadsListCommand(IAnsiConsole console, IWorkloadSyncService workloads, IWorkloadsManifestStore store)
        : base(console)
    {
        _workloads = workloads;
        _store = store;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, WorkloadsListSettings settings)
    {
        var manifest = await _workloads.ListAsync(CancellationToken.None).ConfigureAwait(false);
        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForWorkloadsManifest(manifest, _store.FilePath));
            return 0;
        }

        if (manifest.Workloads.Count == 0)
        {
            Console.MarkupLine($"[grey]No workloads configured. Add one with[/] [aqua]dotver workloads add <id>[/] [grey]({Markup.Escape(TerminalText.Sanitize(_store.FilePath))}).[/]");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Workload");
        foreach (var workload in manifest.Workloads)
        {
            table.AddRow(new Text(workload));
        }

        Console.Write(table);
        return 0;
    }
}

internal sealed class WorkloadsAddCommand : AsyncCommandBase<WorkloadsAddSettings>
{
    private readonly IWorkloadSyncService _workloads;

    public WorkloadsAddCommand(IAnsiConsole console, IWorkloadSyncService workloads)
        : base(console)
    {
        _workloads = workloads;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, WorkloadsAddSettings settings)
    {
        await _workloads.AddAsync(settings.Id, CancellationToken.None).ConfigureAwait(false);
        Console.MarkupLine($"[green]Workload recorded:[/] {Markup.Escape(settings.Id.Trim())}. It is installed after every [aqua]dotver install[/]; run [aqua]dotver workloads sync[/] to install it now.");
        return 0;
    }
}

internal sealed class WorkloadsRemoveCommand : AsyncCommandBase<WorkloadsRemoveSettings>
{
    private readonly IWorkloadSyncService _workloads;

    public WorkloadsRemoveCommand(IAnsiConsole console, IWorkloadSyncService workloads)
        : base(console)
    {
        _workloads = workloads;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, WorkloadsRemoveSettings settings)
    {
        var removed = await _workloads.RemoveAsync(settings.Id, CancellationToken.None).ConfigureAwait(false);
        Console.MarkupLine(removed
            ? $"[green]Workload removed from the manifest:[/] {Markup.Escape(TerminalText.Sanitize(settings.Id.Trim()))} (installed workloads are untouched)."
            : $"[yellow]Not in the manifest:[/] {Markup.Escape(TerminalText.Sanitize(settings.Id.Trim()))}");
        return removed ? 0 : 1;
    }
}

internal sealed class WorkloadsSyncCommand : AsyncCommandBase<WorkloadsSyncSettings>
{
    private readonly IWorkloadSyncService _workloads;
    private readonly IExecService _execService;
    private readonly ISelectionService _selectionService;

    public WorkloadsSyncCommand(
        IAnsiConsole console,
        IWorkloadSyncService workloads,
        IExecService execService,
        ISelectionService selectionService)
        : base(console)
    {
        _workloads = workloads;
        _execService = execService;
        _selectionService = selectionService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, WorkloadsSyncSettings settings)
    {
        SdkInstallation sdk;
        if (!string.IsNullOrWhiteSpace(settings.Token))
        {
            sdk = await _execService.ResolveSdkAsync(settings.Token, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            var selection = await _selectionService.ResolveAsync(CancellationToken.None).ConfigureAwait(false);
            sdk = selection.Installation
                ?? throw new InvalidOperationException("No SDK is currently selected. Pass a token, e.g. 'dotver workloads sync 9.0'.");
        }

        using var cancellation = CtrlCCancellation.Create();
        var result = await _workloads.SyncAsync(sdk, settings.UpdateManifests, cancellation.Token).ConfigureAwait(false);
        var exitCode = result.Failed > 0 ? 1 : 0;

        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForWorkloadSync(result));
            return exitCode;
        }

        Render(Console, result);
        return exitCode;
    }

    internal static void Render(IAnsiConsole console, WorkloadSyncResult result)
    {
        if (result.Workloads.Count == 0)
        {
            console.MarkupLine("[grey]No workloads configured (dotver workloads add <id>).[/]");
            return;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Workload");
        table.AddColumn("Result");
        foreach (var workload in result.Workloads)
        {
            table.AddRow(
                new Text(workload.Id),
                new Markup(workload.Succeeded ? "[green]synced[/]" : $"[red]failed (exit {workload.ExitCode})[/]"));
        }

        console.Write(table);
        foreach (var workload in result.Workloads.Where(static entry => !entry.Succeeded && entry.Error is not null))
        {
            console.MarkupLine($"[red]{Markup.Escape(workload.Id)}:[/] {Markup.Escape(workload.Error!)}");
        }

        console.MarkupLine($"[grey]Synced with SDK {Markup.Escape(result.Sdk.Version.Raw)} ({Markup.Escape(TerminalText.Sanitize(result.Sdk.HostRoot))}).[/]");
    }
}
