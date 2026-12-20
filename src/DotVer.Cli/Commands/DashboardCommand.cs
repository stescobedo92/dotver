using DotVer.Application;
using DotVer.Domain;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class DashboardCommand : AsyncCommandBase
{
    private readonly IInventoryService _inventoryService;
    private readonly ISelectionService _selectionService;
    private readonly IStateService _stateService;
    private readonly IInstallService _installService;
    private readonly IDoctorService _doctorService;
    private readonly IAuditService _auditService;
    private readonly IGlobalJsonService _globalJsonService;
    private readonly IEnvironmentContext _environment;

    public DashboardCommand(
        IAnsiConsole console,
        IInventoryService inventoryService,
        ISelectionService selectionService,
        IStateService stateService,
        IInstallService installService,
        IDoctorService doctorService,
        IAuditService auditService,
        IGlobalJsonService globalJsonService,
        IEnvironmentContext environment)
        : base(console)
    {
        _inventoryService = inventoryService;
        _selectionService = selectionService;
        _stateService = stateService;
        _installService = installService;
        _doctorService = doctorService;
        _auditService = auditService;
        _globalJsonService = globalJsonService;
        _environment = environment;
    }

    public override async Task<int> ExecuteAsync(CommandContext context)
    {
        var isInteractive = Console.Profile.Capabilities.Interactive &&
            (!ReferenceEquals(Console, AnsiConsole.Console) || (!global::System.Console.IsInputRedirected && !global::System.Console.IsOutputRedirected));

        while (true)
        {
            if (isInteractive)
            {
                Console.Clear();
            }

            var inventory = await _inventoryService.ScanAsync(CancellationToken.None).ConfigureAwait(false);
            var selection = await _selectionService.ResolveAsync(CancellationToken.None).ConfigureAwait(false);
            var config = await _stateService.GetConfigAsync(CancellationToken.None).ConfigureAwait(false);
            var pin = _globalJsonService.TryFind(_environment.CurrentDirectory);

            Console.Write(
                new FigletText("dotver")
                    .Color(Color.SpringGreen2));

            var summary = new Grid();
            summary.AddColumn();
            summary.AddColumn();
            summary.AddRow(new Markup("[grey]Current[/]"), new Markup($"[aqua]{Markup.Escape(selection.Installation?.Version.Raw ?? "system")}[/]"));
            summary.AddRow(new Markup("[grey]Default[/]"), new Markup($"[aqua]{Markup.Escape(TerminalText.Sanitize(config.DefaultVersion ?? "(unset)"))}[/]"));
            summary.AddRow(new Markup("[grey]global.json[/]"), new Text(pin is null ? "(none)" : $"{pin.Version.Raw} ({TerminalText.Sanitize(pin.FilePath)})"));
            summary.AddRow(new Markup("[grey]Reason[/]"), new Text(TerminalText.Sanitize(selection.Reason)));
            summary.AddRow(new Markup("[grey]Managed[/]"), new Text(inventory.Count(static sdk => sdk.IsManaged).ToString()));

            Console.Write(new Panel(summary).Header("Status").BorderColor(Color.Grey));

            RenderInventoryTable(inventory);

            if (!isInteractive)
            {
                return 0;
            }

            var action = Console.Prompt(
                new SelectionPrompt<string>()
                    .Title("[green]Select an action[/]")
                    .PageSize(12)
                    .AddChoices("use", "default", "local", "install", "uninstall", "audit", "doctor", "doctor --fix", "refresh", "exit"));

            switch (action)
            {
                case "use":
                    await HandleUseOrDefaultAsync(inventory, isDefault: false).ConfigureAwait(false);
                    break;
                case "default":
                    await HandleUseOrDefaultAsync(inventory, isDefault: true).ConfigureAwait(false);
                    break;
                case "local":
                    HandleLocalPin(inventory, pin);
                    break;
                case "install":
                    await HandleInstallAsync().ConfigureAwait(false);
                    break;
                case "uninstall":
                    await HandleUninstallAsync(inventory).ConfigureAwait(false);
                    break;
                case "audit":
                    await RenderAuditPanelAsync().ConfigureAwait(false);
                    Pause();
                    break;
                case "doctor":
                    await RenderDoctorPanelAsync(fix: false).ConfigureAwait(false);
                    Pause();
                    break;
                case "doctor --fix":
                    await RenderDoctorPanelAsync(fix: true).ConfigureAwait(false);
                    Pause();
                    break;
                case "exit":
                    return 0;
            }
        }
    }

    private async Task HandleUseOrDefaultAsync(IReadOnlyList<SdkInstallation> inventory, bool isDefault)
    {
        var choices = inventory
            .Where(static sdk => sdk.CanBeUsedDirectly)
            .Select(static sdk => sdk.Version.Raw)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Append("system")
            .Append("(cancel)")
            .ToArray();

        var selected = Console.Prompt(
            new SelectionPrompt<string>()
                .Title(isDefault ? "Default SDK version" : "Current SDK version")
                .AddChoices(choices));

        if (selected == "(cancel)")
        {
            return;
        }

        if (selected == "system")
        {
            if (isDefault)
            {
                await _stateService.ClearDefaultAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await _stateService.ClearCurrentAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return;
        }

        if (isDefault)
        {
            await _stateService.SetDefaultAsync(selected, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await _stateService.SetCurrentAsync(selected, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void HandleLocalPin(IReadOnlyList<SdkInstallation> inventory, GlobalJsonRequest? pin)
    {
        var choices = inventory
            .Select(static sdk => sdk.Version.Raw)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (pin is not null)
        {
            choices.Add("(clear current global.json)");
        }

        choices.Add("(cancel)");
        var selected = Console.Prompt(
            new SelectionPrompt<string>()
                .Title("Pin version in global.json")
                .AddChoices(choices));

        if (selected == "(cancel)")
        {
            return;
        }

        if (selected == "(clear current global.json)")
        {
            _globalJsonService.ClearPin(_environment.CurrentDirectory, allowParent: false);
            return;
        }

        _globalJsonService.WritePin(_environment.CurrentDirectory, SdkVersion.Parse(selected), SdkRollForward.LatestFeature);
    }

    private async Task HandleInstallAsync()
    {
        var channels = await _installService.ListRemoteAsync(CancellationToken.None).ConfigureAwait(false);
        var choices = new List<string> { "lts", "sts", "latest" };
        foreach (var channel in channels.Take(8))
        {
            choices.Add(channel.Channel);
        }

        choices.Add("(cancel)");
        var token = Console.Prompt(
            new SelectionPrompt<string>()
                .Title("Select channel or alias to install")
                .PageSize(12)
                .AddChoices(choices));
        if (token == "(cancel)")
        {
            return;
        }

        var outcome = await _installService.InstallAsync(token, options: null, CancellationToken.None).ConfigureAwait(false);
        if (Architectures.MatchesHost(outcome.Installation.Architecture, _environment.RuntimeArchitecture))
        {
            await _stateService.SetCurrentAndDefaultAsync(outcome.Installation.Version.Raw, CancellationToken.None).ConfigureAwait(false);
        }

        Console.MarkupLine($"[green]Installed[/] [aqua]{Markup.Escape(outcome.Installation.Version.Raw)}[/] ({Markup.Escape(TerminalText.Sanitize(outcome.Installation.HostRoot))})");
        Pause();
    }

    private async Task HandleUninstallAsync(IReadOnlyList<SdkInstallation> inventory)
    {
        var managed = inventory
            .Where(static sdk => sdk.IsManaged)
            .Select(static sdk => sdk.Version.Raw)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (managed.Count == 0)
        {
            Console.MarkupLine("[yellow]No dotver-managed SDKs available to uninstall.[/]");
            Pause();
            return;
        }

        managed.Add("(cancel)");
        var selected = Console.Prompt(
            new SelectionPrompt<string>()
                .Title("Select managed SDK to uninstall")
                .AddChoices(managed));
        if (selected == "(cancel)")
        {
            return;
        }

        var outcome = await _stateService.UninstallManagedAsync(selected, CancellationToken.None).ConfigureAwait(false);
        Console.MarkupLine($"[green]Uninstalled[/] [aqua]{Markup.Escape(outcome.RemovedVersion)}[/]");
        Pause();
    }

    private async Task RenderAuditPanelAsync()
    {
        var entries = await _auditService.GetAuditAsync(CancellationToken.None).ConfigureAwait(false);
        var table = new Table().Border(TableBorder.Rounded).Title("Security Audit");
        table.AddColumn("Version");
        table.AddColumn("Channel");
        table.AddColumn("Status");
        table.AddColumn("Fixed In");
        table.AddColumn("CVEs");

        foreach (var entry in entries)
        {
            var status = !entry.MetadataKnown
                ? "[yellow]unknown[/]"
                : entry.IsVulnerable ? "[red]vulnerable[/]" : "[green]ok[/]";
            table.AddRow(
                new Text(entry.Installation.Version.Raw),
                new Text(entry.Channel),
                new Markup(status),
                new Text(entry.FixedInSdk ?? "-"),
                new Text(entry.CveIds.Count.ToString()));
        }

        Console.Write(table);
    }

    private async Task RenderDoctorPanelAsync(bool fix)
    {
        var result = fix
            ? await _doctorService.FixAsync(CancellationToken.None).ConfigureAwait(false)
            : await _doctorService.DiagnoseAsync(CancellationToken.None).ConfigureAwait(false);

        var grid = new Grid();
        grid.AddColumn();
        grid.AddColumn();
        grid.AddRow("Mode", fix ? "diagnose + fix" : "diagnose");
        grid.AddRow("Remaining issues", result.Issues.Count.ToString());
        if (fix)
        {
            grid.AddRow("Fixes applied", result.FixesApplied.Count.ToString());
        }

        foreach (var applied in result.FixesApplied)
        {
            grid.AddRow(new Text("Fixed"), new Text(TerminalText.Sanitize(applied)));
        }

        foreach (var issue in result.Issues)
        {
            grid.AddRow(new Text(issue.Code), new Text(TerminalText.Sanitize(issue.Message)));
        }

        Console.Write(new Panel(grid).Header("Doctor").BorderColor(result.Issues.Count == 0 ? Color.Green : Color.Yellow));
    }

    private void Pause()
    {
        try
        {
            Console.Input.ReadKey(false);
        }
        catch (InvalidOperationException)
        {
            // Scripted/non-interactive test input streams may end without an extra keypress.
        }
    }

    private void RenderInventoryTable(IReadOnlyList<SdkInstallation> inventory)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
        table.AddColumn("Version");
        table.AddColumn("Origin");
        table.AddColumn("Selectable");
        table.AddColumn("Host");

        foreach (var sdk in inventory)
        {
            table.AddRow(
                new Text(sdk.Version.Raw),
                new Text(sdk.Origin.ToString()),
                new Markup(sdk.CanBeUsedDirectly ? "[green]yes[/]" : "[yellow]inspect-only[/]"),
                new Text(TerminalText.Sanitize(sdk.HostRoot)));
        }

        Console.Write(table);
    }
}
