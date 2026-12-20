using DotVer.Application;
using DotVer.Cli;
using DotVer.Domain;
using DotVer.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

var services = new ServiceCollection()
    .AddSingleton<IAnsiConsole>(AnsiConsole.Console)
    .AddDotVer();

using var bootstrapProvider = services.BuildServiceProvider();
var bootstrap = bootstrapProvider.GetRequiredService<IEnvironmentBootstrapService>();
var registrar = new TypeRegistrar(services);

// Native shim: the standalone binary copied to shims\dotnet.exe is this same
// program under another name. Every argument then belongs to the real host,
// exactly as if `dotver intercept -- <args>` had been typed.
var hostEnvironment = bootstrapProvider.GetRequiredService<IEnvironmentContext>();
if (ShimIdentity.IsDotnetShim(hostEnvironment.ProcessPath, hostEnvironment.IsSingleFileExecutable))
{
    args = ["intercept", "--", .. args];
}

// The shim path never bootstraps: every `dotnet` call would otherwise re-read
// and possibly rewrite shell profiles and the user PATH. The shim only exists
// because a bootstrapping command already ran.
if (args.Length > 0 && string.Equals(args[0], "intercept", StringComparison.OrdinalIgnoreCase))
{
    var interceptor = bootstrapProvider.GetRequiredService<IInterceptorService>();
    var interceptedArgs = args.Skip(1).ToArray();
    if (interceptedArgs.Length > 0 && interceptedArgs[0] == "--")
    {
        interceptedArgs = interceptedArgs.Skip(1).ToArray();
    }

    try
    {
        var result = await interceptor.ExecuteAsync(interceptedArgs, CancellationToken.None);
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            Console.Out.Write(result.StandardOutput);
        }

        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            Console.Error.Write(result.StandardError);
        }

        return result.ExitCode;
    }
    catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
    {
        // One clean line instead of a stack trace on every `dotnet` call
        // (e.g. DOTVER_VERSION naming an SDK that is not installed).
        Console.Error.WriteLine("dotver: " + TerminalText.Sanitize(exception.Message));
        return 1;
    }
}

var isExec = args.Length > 0 && string.Equals(args[0], "exec", StringComparison.OrdinalIgnoreCase);
var isWhich = args.Length > 0 && string.Equals(args[0], "which", StringComparison.OrdinalIgnoreCase);
var isComplete = args.Length > 0 && string.Equals(args[0], "__complete", StringComparison.OrdinalIgnoreCase);
var isCompletions = args.Length > 0 && string.Equals(args[0], "completions", StringComparison.OrdinalIgnoreCase);
var isAudit = args.Length > 0 && string.Equals(args[0], "audit", StringComparison.OrdinalIgnoreCase);
var isScan = args.Length > 0 && string.Equals(args[0], "scan", StringComparison.OrdinalIgnoreCase);
var isShell = args.Length > 0 && string.Equals(args[0], "shell", StringComparison.OrdinalIgnoreCase);
var isEnv = args.Length > 0 && string.Equals(args[0], "env", StringComparison.OrdinalIgnoreCase);
var isEach = args.Length > 0 && string.Equals(args[0], "each", StringComparison.OrdinalIgnoreCase);
var isExplain = args.Length > 0 && string.Equals(args[0], "explain", StringComparison.OrdinalIgnoreCase);
var isTools = args.Length > 0 && string.Equals(args[0], "tools", StringComparison.OrdinalIgnoreCase);
var isWorkloads = args.Length > 0 && string.Equals(args[0], "workloads", StringComparison.OrdinalIgnoreCase);
var isRuntime = args.Length > 0 && string.Equals(args[0], "runtime", StringComparison.OrdinalIgnoreCase);
var isConfig = args.Length > 0 && string.Equals(args[0], "config", StringComparison.OrdinalIgnoreCase);
var isInfer = args.Length > 0 && string.Equals(args[0], "infer", StringComparison.OrdinalIgnoreCase);
var isLock = args.Length > 0 && string.Equals(args[0], "lock", StringComparison.OrdinalIgnoreCase);
var isPrompt = args.Length > 0 && string.Equals(args[0], "prompt", StringComparison.OrdinalIgnoreCase);
var isInitCi = args.Length > 0 && string.Equals(args[0], "init-ci", StringComparison.OrdinalIgnoreCase);
var isMirror = args.Length > 0 && string.Equals(args[0], "mirror", StringComparison.OrdinalIgnoreCase);
// download only writes archives into the chosen directory; it must stay side-effect free.
var isDownload = args.Length > 0 && string.Equals(args[0], "download", StringComparison.OrdinalIgnoreCase);
// self-uninstall must never re-bootstrap what it is about to remove.
var isSelf = args.Length > 0 && (string.Equals(args[0], "self-update", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "self-uninstall", StringComparison.OrdinalIgnoreCase));
var isVersionFlag = args.Length == 1 &&
    (string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase) ||
     string.Equals(args[0], "-v", StringComparison.OrdinalIgnoreCase));
var isVersionCmd = args.Length > 0 && string.Equals(args[0], "version", StringComparison.OrdinalIgnoreCase);
var isDashboardInvocation = args.Length == 0 ||
    string.Equals(args[0], "dashboard", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(args[0], "home", StringComparison.OrdinalIgnoreCase);
var isHeadlessDashboard = isDashboardInvocation &&
    (Console.IsInputRedirected || Console.IsOutputRedirected || !AnsiConsole.Console.Profile.Capabilities.Interactive);
// For exec/each, only an immediate `exec|each --help` is dotver help; later --help belongs to the child.
var wantsHelp = isExec || isEach
    ? args.Length > 1 && (string.Equals(args[1], "--help", StringComparison.OrdinalIgnoreCase) || string.Equals(args[1], "-h", StringComparison.OrdinalIgnoreCase))
    : args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase);

// exec/which/completions resolve directly and must stay side-effect free for scripts.
if (!wantsHelp && !isExec && !isWhich && !isComplete && !isCompletions && !isAudit && !isScan && !isShell && !isEnv && !isEach && !isExplain && !isTools && !isWorkloads && !isRuntime && !isConfig && !isInfer && !isLock && !isPrompt && !isInitCi && !isMirror && !isDownload && !isSelf && !isVersionFlag && !isVersionCmd && !isHeadlessDashboard)
{
    await bootstrap.EnsureConfiguredAsync(CancellationToken.None);
}

if (isHeadlessDashboard && !Directory.Exists(DotVerPaths.From(hostEnvironment).Home))
{
    Environment.SetEnvironmentVariable("DOTVER_NO_CACHE", "1");
}

// Hidden data source for shell completions: plain lines, never fails the shell.
if (isComplete)
{
    try
    {
        var completionData = bootstrapProvider.GetRequiredService<ICompletionDataService>();
        var candidates = await completionData.GetCandidatesAsync(args.Length > 1 ? args[1] : string.Empty, CancellationToken.None);
        foreach (var candidate in candidates)
        {
            Console.Out.WriteLine(candidate);
        }
    }
    catch (Exception)
    {
        // Completion must produce no output (and no error) on any failure.
    }

    return 0;
}

if (isVersionFlag)
{
    Console.Out.WriteLine(TerminalText.Sanitize(hostEnvironment.ProductVersion));
    return 0;
}

// `exec` is parsed manually so the child's own flags are never seen by Spectre.
if (!wantsHelp && isExec)
{
    if (args.Length < 4 || !string.Equals(args[2], "--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("Usage: dotver exec <version> -- <command> [args...]");
        return 2;
    }

    try
    {
        var exec = bootstrapProvider.GetRequiredService<IExecService>();
        var result = await exec.ExecuteAsync(args[1], args.Skip(3).ToArray(), captureOutput: false, CancellationToken.None);
        return result.ExitCode;
    }
    catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine("Error: " + TerminalText.Sanitize(exception.Message));
        return 1;
    }
}

// `each` is parsed manually like `exec`: everything after `--` is the child's.
if (!wantsHelp && isEach)
{
    var separator = Array.IndexOf(args, "--");
    var beforeSeparator = separator > 1 ? args[1..separator] : [];
    var parallel = beforeSeparator.Contains("--parallel", StringComparer.OrdinalIgnoreCase);
    var eachJson = beforeSeparator.Contains("--json", StringComparer.OrdinalIgnoreCase);
    var unknownFlag = beforeSeparator.Any(static arg =>
        arg.StartsWith("-", StringComparison.Ordinal) &&
        !string.Equals(arg, "--parallel", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase));
    var tokens = beforeSeparator
        .Where(static arg => !arg.StartsWith("-", StringComparison.Ordinal))
        .SelectMany(static arg => arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .ToList();

    if (separator < 0 || unknownFlag || tokens.Count == 0 || separator == args.Length - 1)
    {
        Console.Error.WriteLine("Usage: dotver each <token[,token...]> [--parallel] [--json] -- <command> [args...]");
        return 2;
    }

    try
    {
        using var eachCancellation = CtrlCCancellation.Create();
        var matrix = bootstrapProvider.GetRequiredService<IMatrixService>();
        var result = await matrix.RunAsync(tokens, args.Skip(separator + 1).ToArray(), parallel, eachCancellation.Token);

        if (eachJson)
        {
            Console.Out.WriteLine(JsonReports.ForMatrix(result));
        }
        else
        {
            foreach (var entry in result.Entries)
            {
                Console.Out.WriteLine($"=== {entry.Token} => {entry.Version ?? "unresolved"} (exit {(entry.ExitCode?.ToString() ?? "error")}, {entry.DurationMs} ms) ===");
                if (entry.Error is not null)
                {
                    Console.Error.WriteLine(entry.Error);
                }

                if (entry.StandardOutput.Length > 0)
                {
                    Console.Out.Write(entry.StandardOutput);
                }

                if (entry.StandardError.Length > 0)
                {
                    Console.Error.Write(entry.StandardError);
                }
            }
        }

        return result.AllSucceeded ? 0 : 1;
    }
    catch (OperationCanceledException)
    {
        return 130;
    }
    catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
    {
        Console.Error.WriteLine("Error: " + TerminalText.Sanitize(exception.Message));
        return 2;
    }
}

var app = CliApplication.Create(registrar, hostEnvironment.ProductVersion);

return await app.RunAsync(args);
