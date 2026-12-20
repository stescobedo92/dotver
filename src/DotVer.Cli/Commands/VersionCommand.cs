using System.Text.Json;
using DotVer.Application;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class VersionSettings : JsonSettings;

internal sealed class VersionCommand : AsyncCommandBase<VersionSettings>
{
    private readonly IEnvironmentContext _environment;

    public VersionCommand(IAnsiConsole console, IEnvironmentContext environment)
        : base(console)
    {
        _environment = environment;
    }

    public override Task<int> ExecuteAsync(CommandContext context, VersionSettings settings)
    {
        var version = TerminalText.Sanitize(_environment.ProductVersion);
        if (settings.Json)
        {
            var json = JsonSerializer.Serialize(new { schemaVersion = 1, version });
            Console.WriteLine(json);
        }
        else
        {
            Console.WriteLine(version);
        }

        return Task.FromResult(0);
    }
}
