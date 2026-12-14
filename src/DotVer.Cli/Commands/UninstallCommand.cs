using DotVer.Application;
using DotVer.Domain;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class UninstallCommand : AsyncCommandBase<UninstallSettings>
{
    private readonly IStateService _stateService;
    private readonly IEnvironmentBootstrapService _bootstrapService;

    public UninstallCommand(IAnsiConsole console, IStateService stateService, IEnvironmentBootstrapService bootstrapService)
        : base(console)
    {
        _stateService = stateService;
        _bootstrapService = bootstrapService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, UninstallSettings settings)
    {
        var outcome = await _stateService.UninstallManagedAsync(settings.Version, CancellationToken.None).ConfigureAwait(false);
        var bootstrap = await _bootstrapService.EnsureConfiguredAsync(CancellationToken.None).ConfigureAwait(false);

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Step");
        table.AddColumn("Value");
        table.AddRow(new Text("SDK removed"), new Text(TerminalText.Sanitize(outcome.RemovedVersion)));
        table.AddRow(new Text("Directory"), new Text(outcome.RemovedDirectory ? "removed" : "not found"));
        table.AddRow(new Text("Current"), new Text(TerminalText.Sanitize(outcome.NewCurrentVersion ?? "(unset)")));
        table.AddRow(new Text("Default"), new Text(TerminalText.Sanitize(outcome.NewDefaultVersion ?? "(unset)")));
        table.AddRow(new Text("Aliases removed"), new Text(outcome.RemovedAliases.Count.ToString()));
        table.AddRow(new Text("Shims"), new Text(TerminalText.Sanitize(bootstrap.ShimsDirectory)));
        Console.Write(table);
        return 0;
    }
}
