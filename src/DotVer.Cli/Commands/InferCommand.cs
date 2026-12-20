using DotVer.Application;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class InferSettings : JsonSettings
{
    [CommandArgument(0, "[PATH]")]
    public string? Path { get; init; }
}

internal sealed class InferCommand : AsyncCommandBase<InferSettings>
{
    private readonly IProjectSdkInferenceService _inferenceService;
    private readonly IEnvironmentContext _environment;

    public InferCommand(IAnsiConsole console, IProjectSdkInferenceService inferenceService, IEnvironmentContext environment)
        : base(console)
    {
        _inferenceService = inferenceService;
        _environment = environment;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, InferSettings settings)
    {
        var target = string.IsNullOrWhiteSpace(settings.Path) ? _environment.CurrentDirectory : settings.Path;
        using var cancellation = CtrlCCancellation.Create();
        var inferred = await _inferenceService
            .InferAsync(target, resolveRemoteIfMissing: true, cancellation.Token)
            .ConfigureAwait(false);

        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForInfer(inferred));
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Field");
        table.AddColumn("Value");
        table.AddRow(new Text("Directory"), new Text(TerminalText.Sanitize(inferred.Directory)));
        table.AddRow(new Text("Project files"), new Text(string.Join(", ", inferred.ProjectFiles.Select(static p => TerminalText.Sanitize(Path.GetFileName(p))))));
        table.AddRow(new Text("TargetFrameworks"), new Text(string.Join(", ", inferred.TargetFrameworks.Select(TerminalText.Sanitize))));
        table.AddRow(new Text("Recommended channel"), new Text(inferred.RecommendedChannel));
        table.AddRow(new Text("Installed match"), new Text(inferred.MatchedInstalledVersion ?? "(not installed)"));
        table.AddRow(new Text("Latest in channel"), new Text(inferred.ResolvedRemoteVersion ?? "(already matched or offline)"));
        Console.Write(table);
        return 0;
    }
}
