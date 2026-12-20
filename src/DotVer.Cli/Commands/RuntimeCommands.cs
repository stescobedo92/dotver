using DotVer.Application;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

internal sealed class RuntimeAttachSettings : JsonSettings
{
    [CommandArgument(0, "<RUNTIME_VERSION_OR_CHANNEL>")]
    public string RuntimeVersionOrChannel { get; init; } = string.Empty;

    [CommandOption("--to <SDK_TOKEN>")]
    public string? TargetSdkToken { get; init; }

    [CommandOption("--kind <KIND>")]
    public string? Kind { get; init; }
}

internal sealed class RuntimeListSettings : JsonSettings
{
    [CommandArgument(0, "[SDK_TOKEN]")]
    public string? TargetSdkToken { get; init; }
}

internal sealed class RuntimeAttachCommand : AsyncCommandBase<RuntimeAttachSettings>
{
    private readonly IRuntimeAttachService _runtimeAttach;

    public RuntimeAttachCommand(IAnsiConsole console, IRuntimeAttachService runtimeAttach)
        : base(console)
    {
        _runtimeAttach = runtimeAttach;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, RuntimeAttachSettings settings)
    {
        using var cancellation = CtrlCCancellation.Create();
        var outcome = await _runtimeAttach
            .AttachAsync(settings.RuntimeVersionOrChannel, settings.TargetSdkToken, settings.Kind, cancellation.Token)
            .ConfigureAwait(false);

        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForRuntimeAttach(outcome));
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Step");
        table.AddColumn("Value");
        table.AddRow(new Text("Target SDK"), new Text(outcome.TargetSdk.Version.Raw));
        table.AddRow(new Text("Framework"), new Text(outcome.FrameworkName));
        table.AddRow(new Text("Runtime version"), new Text(outcome.ResolvedRuntimeVersion));
        table.AddRow(new Text("Status"), new Text(outcome.WasAlreadyPresent ? "Already attached" : "Attached"));
        table.AddRow(new Text("Target root"), new Text(TerminalText.Sanitize(outcome.TargetSdk.HostRoot)));
        Console.Write(table);
        return 0;
    }
}

internal sealed class RuntimeListCommand : AsyncCommandBase<RuntimeListSettings>
{
    private readonly IInfoService _infoService;

    public RuntimeListCommand(IAnsiConsole console, IInfoService infoService)
        : base(console)
    {
        _infoService = infoService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, RuntimeListSettings settings)
    {
        var info = await _infoService.GetInfoAsync(settings.TargetSdkToken, CancellationToken.None).ConfigureAwait(false);
        if (settings.Json)
        {
            global::System.Console.Out.WriteLine(JsonReports.ForInfo(info));
            return 0;
        }

        Console.MarkupLine($"Runtimes inside SDK [aqua]{Markup.Escape(info.Installation.Version.Raw)}[/] ({Markup.Escape(TerminalText.Sanitize(info.Installation.HostRoot))}):");
        if (info.Runtimes.Count == 0)
        {
            Console.MarkupLine("[grey]None found under shared/.[/]");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Framework");
        table.AddColumn("Versions");
        foreach (var runtime in info.Runtimes)
        {
            table.AddRow(new Text(runtime.Kind), new Text(string.Join(", ", runtime.Versions)));
        }

        Console.Write(table);
        return 0;
    }
}
