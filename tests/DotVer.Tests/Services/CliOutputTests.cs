using DotVer.Application;
using DotVer.Cli;
using DotVer.Domain;
using DotVer.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Spectre.Console.Testing;

namespace DotVer.Tests;

/// <summary>What the commands write to the terminal when a value is hostile.</summary>
public sealed class CliOutputTests
{
    [Fact]
    public void ErrorRenderer_StripsControlCharactersAndNeverInterpretsMarkup()
    {
        var console = new TestConsole();

        var exitCode = ErrorRenderer.Render(console, new InvalidOperationException("bad \u001b]0;owned\u0007 [red]value[/]"));

        Assert.Equal(-1, exitCode);
        Assert.DoesNotContain(console.Output, static c => char.IsControl(c) && c is not ('\r' or '\n'));
        Assert.Contains("Error: bad ]0;owned [red]value[/]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AliasList_PrintsNamesAsText()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        // An alias saved by an older dotver, before names were validated.
        var configStore = new InMemoryConfigStore(new DotVerConfig(
            null, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["[x]"] = "8.0.412" }, []));
        var paths = DotVerPaths.From(environment);
        var state = new StateService(configStore, new VersionResolver(), new InventoryService(paths, environment, configStore), paths, environment);
        var console = new TestConsole();

        await new AliasCommand(console, state).ExecuteAsync(null!, new AliasSettings());

        Assert.Contains("[x]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_PrintsAnSdkRootWithBracketsAsText()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var root = sandbox.CreateDirectory("[sdk]");
        Directory.CreateDirectory(Path.Combine(root, "sdk", "9.0.100"));
        File.WriteAllText(Path.Combine(root, "dotnet"), string.Empty);
        var environment = sandbox.CreateEnvironment();
        environment.SetUserEnvironmentVariable("DOTVER_NO_CACHE", "1");
        var configStore = new InMemoryConfigStore(new DotVerConfig(
            null, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), [root]));
        var paths = DotVerPaths.From(environment);
        var inventory = new InventoryService(paths, environment, configStore);
        var selection = new SelectionService(inventory, configStore, new GlobalJsonService(), new VersionResolver(), environment);
        var state = new StateService(configStore, new VersionResolver(), inventory, paths, environment);
        var console = new TestConsole().Width(400);

        await new ListCommand(console, inventory, selection, state).ExecuteAsync(null!, new ListSettings());

        // A path with [brackets] used to be parsed as markup and crash the command.
        Assert.Contains("[sdk]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliApplication_HelpAndVersion_ExitZeroWithoutMarkupErrors()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var env = sandbox.CreateEnvironment();
        env.ProductVersion = "0.6.1";

        var (helpExit, helpOutput) = await RunCliAsync(env, "--help");
        var (shortHelpExit, shortHelpOutput) = await RunCliAsync(env, "-h");
        var (cmdVersionExit, cmdVersionOutput) = await RunCliAsync(env, "version");
        var (cmdJsonExit, cmdJsonOutput) = await RunCliAsync(env, "version", "--json");

        Assert.Equal(0, helpExit);
        Assert.Equal(0, shortHelpExit);
        Assert.Equal(0, cmdVersionExit);
        Assert.Equal(0, cmdJsonExit);
        Assert.Contains("--vscode", helpOutput, StringComparison.Ordinal);
        Assert.Contains("--vscode", shortHelpOutput, StringComparison.Ordinal);
        Assert.Contains("0.6.1", cmdVersionOutput, StringComparison.Ordinal);
        Assert.Contains("\"version\":\"0.6.1\"", cmdJsonOutput, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output)> RunCliAsync(IEnvironmentContext environment, params string[] args)
    {
        var console = new TestConsole().Width(200);
        var services = new ServiceCollection()
            .AddDotVer()
            .AddSingleton(environment)
            .AddSingleton<IAnsiConsole>(console);
        var app = CliApplication.Create(new TypeRegistrar(services), "0.6.1", console);

        var exitCode = await app.RunAsync(args);
        return (exitCode, console.Output);
    }
}
