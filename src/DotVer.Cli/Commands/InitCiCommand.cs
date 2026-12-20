using DotVer.Application;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class InitCiSettings : CommandSettings
{
    [CommandOption("--github")]
    public bool GitHub { get; init; }

    [CommandOption("--devcontainer")]
    public bool DevContainer { get; init; }

    [CommandOption("--output <PATH>")]
    public string? Output { get; init; }

    [CommandOption("--audit")]
    public bool Audit { get; init; }

    [CommandOption("--force")]
    public bool Force { get; init; }

    [CommandOption("--stdout")]
    public bool Stdout { get; init; }
}

internal sealed class InitCiCommand : AsyncCommandBase<InitCiSettings>
{
    private readonly ICiTemplateService _ciTemplates;

    public InitCiCommand(IAnsiConsole console, ICiTemplateService ciTemplates)
        : base(console)
    {
        _ciTemplates = ciTemplates;
    }

    public override Task<int> ExecuteAsync(CommandContext context, InitCiSettings settings)
    {
        if (settings.GitHub && settings.DevContainer)
        {
            throw new InvalidOperationException("--github and --devcontainer are mutually exclusive.");
        }

        var kind = settings.DevContainer ? CiTemplateKind.DevContainer : CiTemplateKind.GitHubActions;
        var result = _ciTemplates.Generate(kind, settings.Output, settings.Audit, settings.Force, !settings.Stdout);

        if (settings.Stdout)
        {
            global::System.Console.Out.Write(result.Content);
            return Task.FromResult(0);
        }

        Console.MarkupLine($"[green]Generated {kind} template:[/] {Markup.Escape(TerminalText.Sanitize(result.FilePath))}");
        return Task.FromResult(0);
    }
}
