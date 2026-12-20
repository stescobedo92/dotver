using DotVer.Application;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class PromptSettings : JsonSettings
{
    [CommandOption("--format <FORMAT>")]
    public string? Format { get; init; }

    [CommandOption("--prefix <PREFIX>")]
    public string? Prefix { get; init; }
}

internal sealed class PromptCommand : AsyncCommandBase<PromptSettings>
{
    private readonly ISelectionService _selectionService;

    public PromptCommand(IAnsiConsole console, ISelectionService selectionService)
        : base(console)
    {
        _selectionService = selectionService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, PromptSettings settings)
    {
        var trace = await _selectionService.ExplainAsync(CancellationToken.None).ConfigureAwait(false);
        var winner = trace.Steps.FirstOrDefault(static step => step.Winner);
        var active = trace.Error is null ? trace.Selection.Installation : null;
        var version = active?.Version.Raw;
        var source = winner?.Source;
        var hostRoot = active?.HostRoot;

        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForPrompt(version, source, hostRoot, trace.Error));
            return 0;
        }

        if (version is null)
        {
            return 0;
        }

        var format = (settings.Format ?? "text").Trim().ToLowerInvariant();
        var prefix = TerminalText.Sanitize(settings.Prefix ?? string.Empty);
        var line = format switch
        {
            "text" => prefix + version,
            "starship" => $"{prefix}.NET {version} ({TerminalText.Sanitize(source ?? "system")})",
            _ => throw new InvalidOperationException("Unknown prompt format. Supported formats: text, starship.")
        };

        global::System.Console.Out.WriteLine(line);
        return 0;
    }
}
