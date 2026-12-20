using DotVer.Application;
using DotVer.Domain;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class ConfigShowSettings : JsonSettings;

internal sealed class ConfigUnmatchedPinSettings : JsonSettings
{
    [CommandArgument(0, "<POLICY>")]
    public string Policy { get; init; } = string.Empty;
}

internal sealed class ConfigWorkspaceSettings : JsonSettings
{
    [CommandArgument(0, "<PATH>")]
    public string Path { get; init; } = string.Empty;
}

internal sealed class ConfigShowCommand : AsyncCommandBase<ConfigShowSettings>
{
    private readonly IStateService _stateService;

    public ConfigShowCommand(IAnsiConsole console, IStateService stateService)
        : base(console)
    {
        _stateService = stateService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, ConfigShowSettings settings)
    {
        var config = await _stateService.GetConfigAsync(CancellationToken.None).ConfigureAwait(false);
        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForConfig(config));
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Setting");
        table.AddColumn("Value");
        table.AddRow("currentVersion", config.CurrentVersion ?? "(unset)");
        table.AddRow("defaultVersion", config.DefaultVersion ?? "(unset)");
        table.AddRow("unmatchedPinPolicy", config.UnmatchedPinPolicy.ToString());
        table.AddRow("protectedWorkspaces", (config.ProtectedWorkspaces ?? []).Count == 0
            ? "(none)"
            : string.Join(", ", (config.ProtectedWorkspaces ?? []).Select(TerminalText.Sanitize)));
        table.AddRow("registeredRoots", config.RegisteredRoots.Count == 0
            ? "(none)"
            : string.Join(", ", config.RegisteredRoots.Select(TerminalText.Sanitize)));
        table.AddRow("aliases", config.Aliases.Count.ToString());
        Console.Write(table);
        return 0;
    }
}

internal sealed class ConfigUnmatchedPinCommand : AsyncCommandBase<ConfigUnmatchedPinSettings>
{
    private readonly IStateService _stateService;

    public ConfigUnmatchedPinCommand(IAnsiConsole console, IStateService stateService)
        : base(console)
    {
        _stateService = stateService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, ConfigUnmatchedPinSettings settings)
    {
        var policy = ParsePolicy(settings.Policy);
        var updated = await _stateService.SetUnmatchedPinPolicyAsync(policy, CancellationToken.None).ConfigureAwait(false);
        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForConfig(updated));
            return 0;
        }

        Console.MarkupLine($"[green]Unmatched global.json policy[/] -> [aqua]{policy}[/]");
        return 0;
    }

    internal static UnmatchedPinPolicy ParsePolicy(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "fallback" => UnmatchedPinPolicy.Fallback,
            "fail" => UnmatchedPinPolicy.Fail,
            "prompt" => UnmatchedPinPolicy.Prompt,
            "auto-install" or "autoinstall" => UnmatchedPinPolicy.AutoInstall,
            _ => throw new InvalidOperationException(
                $"Unknown unmatched-pin policy '{TerminalText.Sanitize(value ?? string.Empty)}'. Valid values: fallback, fail, prompt, auto-install.")
        };
}

internal sealed class ConfigAddWorkspaceCommand : AsyncCommandBase<ConfigWorkspaceSettings>
{
    private readonly IStateService _stateService;

    public ConfigAddWorkspaceCommand(IAnsiConsole console, IStateService stateService)
        : base(console)
    {
        _stateService = stateService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, ConfigWorkspaceSettings settings)
    {
        var added = await _stateService.AddProtectedWorkspaceAsync(settings.Path, CancellationToken.None).ConfigureAwait(false);
        if (settings.Json)
        {
            var config = await _stateService.GetConfigAsync(CancellationToken.None).ConfigureAwait(false);
            global::System.Console.Out.WriteLine(JsonReports.ForConfig(config));
            return 0;
        }

        Console.MarkupLine($"[green]Protected workspace added:[/] {Markup.Escape(TerminalText.Sanitize(added))}");
        return 0;
    }
}

internal sealed class ConfigRemoveWorkspaceCommand : AsyncCommandBase<ConfigWorkspaceSettings>
{
    private readonly IStateService _stateService;

    public ConfigRemoveWorkspaceCommand(IAnsiConsole console, IStateService stateService)
        : base(console)
    {
        _stateService = stateService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, ConfigWorkspaceSettings settings)
    {
        var removed = await _stateService.RemoveProtectedWorkspaceAsync(settings.Path, CancellationToken.None).ConfigureAwait(false);
        if (settings.Json)
        {
            var config = await _stateService.GetConfigAsync(CancellationToken.None).ConfigureAwait(false);
            global::System.Console.Out.WriteLine(JsonReports.ForConfig(config));
            return removed ? 0 : 1;
        }

        Console.MarkupLine(removed
            ? $"[green]Protected workspace removed:[/] {Markup.Escape(TerminalText.Sanitize(settings.Path))}"
            : $"[yellow]Workspace was not protected:[/] {Markup.Escape(TerminalText.Sanitize(settings.Path))}");
        return removed ? 0 : 1;
    }
}
