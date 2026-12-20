using DotVer.Domain;

namespace DotVer.Application;

public sealed class InterceptorService : IInterceptorService
{
    private readonly ISelectionService _selectionService;
    private readonly IInventoryService _inventoryService;
    private readonly IProcessRunner _processRunner;
    private readonly IEnvironmentContext _environment;
    private readonly DotVerPaths _paths;
    private readonly IConfigStore? _configStore;
    private readonly IEnsureService? _ensureService;

    internal Func<string, bool>? PromptConfirm { get; init; }

    public InterceptorService(
        ISelectionService selectionService,
        IInventoryService inventoryService,
        IProcessRunner processRunner,
        IEnvironmentContext environment,
        DotVerPaths paths,
        IConfigStore? configStore = null,
        IEnsureService? ensureService = null)
    {
        _selectionService = selectionService;
        _inventoryService = inventoryService;
        _processRunner = processRunner;
        _environment = environment;
        _paths = paths;
        _configStore = configStore;
        _ensureService = ensureService;
    }

    /// <summary>How many shim hops lead to this process; each hop passes the next value to its child.</summary>
    public const string DepthVariable = "DOTVER_INTERCEPT_DEPTH";

    // Legitimate nesting (a build that itself calls `dotnet`) stays in single
    // digits. Far beyond that, the "host" found on PATH is another launcher
    // that calls dotver again, and without a bound the chain never ends.
    private const int MaxDepth = 32;

    public async Task<ProcessResult> ExecuteAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var depth = int.TryParse(_environment.GetEnvironmentVariable(DepthVariable), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedDepth)
            ? parsedDepth
            : 0;
        if (depth >= MaxDepth)
        {
            return new ProcessResult(
                1,
                string.Empty,
                $"dotver: shim recursion detected ({depth} nested dotnet shims). The dotnet found on PATH is another launcher that calls dotver again; " +
                "install or select an SDK with 'dotver install <version>', or remove that launcher from PATH." + Environment.NewLine);
        }

        var trace = await _selectionService.ExplainAsync(cancellationToken).ConfigureAwait(false);
        if (trace.Error is not null)
        {
            throw new InvalidOperationException(trace.Error);
        }

        if (trace.Steps.FirstOrDefault(static s => string.Equals(s.Source, "DOTVER_VERSION", StringComparison.Ordinal))?.Outcome == SelectionOutcomes.Skipped &&
            trace.Steps.FirstOrDefault(static s => string.Equals(s.Source, "global.json", StringComparison.Ordinal)) is { Outcome: SelectionOutcomes.Unmatched } globalStep &&
            _configStore is not null)
        {
            var config = await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            switch (config.UnmatchedPinPolicy)
            {
                case UnmatchedPinPolicy.Fail:
                    return new ProcessResult(1, string.Empty, "dotver: " + TerminalText.Sanitize(globalStep.Detail) + Environment.NewLine);

                case UnmatchedPinPolicy.AutoInstall:
                case UnmatchedPinPolicy.Prompt:
                    var shouldInstall = config.UnmatchedPinPolicy == UnmatchedPinPolicy.AutoInstall ||
                                        (PromptConfirm is not null ? PromptConfirm(globalStep.Detail) : PromptUserToInstall(globalStep.Detail));
                    if (!shouldInstall || _ensureService is null)
                    {
                        return new ProcessResult(1, string.Empty, "dotver: " + TerminalText.Sanitize(globalStep.Detail) + Environment.NewLine);
                    }

                    await _ensureService.EnsureAsync(setCurrent: false, directory: null, cancellationToken).ConfigureAwait(false);
                    trace = await _selectionService.ExplainAsync(cancellationToken).ConfigureAwait(false);
                    if (trace.Error is not null)
                    {
                        throw new InvalidOperationException(trace.Error);
                    }

                    break;
            }
        }

        var selection = trace.Selection;
        var installations = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);

        if (args.SequenceEqual(["--version"]))
        {
            var value = selection.Installation?.Version.Raw
                ?? installations.OrderByDescending(static sdk => sdk.Version).FirstOrDefault()?.Version.Raw
                ?? "unknown";

            return new ProcessResult(0, value + Environment.NewLine, string.Empty);
        }

        if (args.SequenceEqual(["--list-sdks"]))
        {
            var output = string.Join(
                Environment.NewLine,
                installations
                    .OrderByDescending(static sdk => sdk.Version)
                    .Select(static sdk => $"{sdk.Version.Raw} [{sdk.SdkRoot}]"));

            return new ProcessResult(0, output + Environment.NewLine, string.Empty);
        }

        // Every host candidate is an absolute path: a bare "dotnet" would let
        // process creation resolve through the current directory (an untrusted
        // repository) on Windows and Unix alike.
        var dotnetPath = selection.Installation?.DotnetPath
            ?? _inventoryService.GetSystemDotnetPath()
            ?? FindHostOnPath();

        if (dotnetPath is null)
        {
            return new ProcessResult(
                1,
                string.Empty,
                "dotver: No .NET SDK is selected and no dotnet host was found in the known install roots or on PATH " +
                "(the current directory is intentionally excluded). Run 'dotver install <version>' or 'dotver use <version>'." +
                Environment.NewLine);
        }

        // The child talks to the terminal directly: a shim that captured the
        // output would hold a whole build in memory and show it only at exit.
        var spec = new ProcessSpec(
            dotnetPath,
            args,
            EnvironmentVariables: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [DepthVariable] = (depth + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
            },
            InheritStandardIo: true);

        var result = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
        if (!args.SequenceEqual(["--info"]))
        {
            return result;
        }

        // `--info` printed its own report already; the dotver block follows it.
        var extra = Environment.NewLine +
                    "DotVer:" + Environment.NewLine +
                    $"  Intercepted: yes{Environment.NewLine}" +
                    $"  Reason: {TerminalText.Sanitize(selection.Reason)}{Environment.NewLine}" +
                    $"  Selected SDK: {selection.Installation?.Version.Raw ?? "system-default"}{Environment.NewLine}" +
                    $"  Selected Root: {TerminalText.Sanitize(selection.Installation?.HostRoot ?? "n/a")}{Environment.NewLine}";

        return new ProcessResult(result.ExitCode, extra, string.Empty);
    }

    private string? FindHostOnPath()
    {
        var fileName = _environment.IsWindows ? "dotnet.exe" : "dotnet";

        // The shims directory holds this very shim: resolving there would recurse.
        return ExecutableLocator.FindOnPath(_environment, fileName, [_paths.Shims], IsHostCandidate);
    }

    // Package managers put script launchers on PATH under the tool's name
    // (npm links `dotnet` to a .js file). Such a launcher is not a .NET host,
    // and one that calls dotver again would recurse.
    private static bool IsHostCandidate(string candidate)
    {
        try
        {
            var target = File.ResolveLinkTarget(candidate, returnFinalTarget: true)?.FullName ?? candidate;
            return !target.EndsWith(".js", StringComparison.OrdinalIgnoreCase) &&
                   !target.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase) &&
                   !target.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool PromptUserToInstall(string detail)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected)
        {
            return false;
        }

        Console.Error.Write($"dotver: {TerminalText.Sanitize(detail)} Install now? [y/N] ");
        var answer = Console.In.ReadLine()?.Trim();
        return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }
}
