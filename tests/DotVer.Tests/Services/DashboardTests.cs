using DotVer.Application;
using DotVer.Cli;
using DotVer.Domain;
using Spectre.Console;
using Spectre.Console.Testing;

namespace DotVer.Tests;

public sealed class DashboardTests
{
    [Fact]
    public async Task Dashboard_ExecutesDoctorAndExitsCleanly()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var console = new TestConsole().Width(200);
        console.Interactive();
        // Select "doctor" (index 6 in menu), press Enter for pause, then select "exit" (index 9).
        PushSelection(console, 6);
        console.Input.PushKey(ConsoleKey.Enter);
        PushSelection(console, 9);

        var command = CreateDashboardCommand(sandbox, console);
        var exitCode = await command.ExecuteAsync(null!);

        Assert.Equal(0, exitCode);
        Assert.Contains("current-missing", console.Output, StringComparison.Ordinal);
        Assert.Contains("Remaining issues", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dashboard_NonInteractive_RendersStatusAndExitsZeroWithoutInput()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var console = new TestConsole().Width(200);

        var command = CreateDashboardCommand(sandbox, console);
        var exitCode = await command.ExecuteAsync(null!);

        Assert.Equal(0, exitCode);
        Assert.Contains("Status", console.Output, StringComparison.Ordinal);
        Assert.Contains("8.0.412", console.Output, StringComparison.Ordinal);
    }

    private static DashboardCommand CreateDashboardCommand(TestSandbox sandbox, IAnsiConsole console)
    {
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        Directory.CreateDirectory(paths.Shims);
        File.WriteAllText(Path.Combine(paths.Shims, "dotnet"), string.Empty);

        var configStore = new InMemoryConfigStore(new DotVerConfig(
            "6.0.999",
            "8.0.412",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            []));
        var inventory = new InventoryService(paths, environment, configStore);
        var globalJson = new GlobalJsonService();
        var versionResolver = new VersionResolver(environment);
        var selection = new SelectionService(inventory, configStore, globalJson, versionResolver, environment);
        var state = new StateService(configStore, versionResolver, inventory, paths, environment);
        var feed = new FakeDotnetFeed();
        var runner = new FakeProcessRunner();
        var install = new InstallService(paths, environment, feed, runner, inventory);
        var doctor = new DoctorService(inventory, configStore, globalJson, new StubBootstrap(paths), paths, environment);
        var audit = new AuditService(inventory, new StubMetadataService());

        return new DashboardCommand(console, inventory, selection, state, install, doctor, audit, globalJson, environment);
    }

    private static void PushSelection(TestConsole console, int downSteps)
    {
        for (var i = 0; i < downSteps; i++)
        {
            console.Input.PushKey(ConsoleKey.DownArrow);
        }

        console.Input.PushKey(ConsoleKey.Enter);
    }

    private sealed class StubBootstrap(DotVerPaths paths) : IEnvironmentBootstrapService
    {
        public Task<EnvironmentBootstrapResult> EnsureConfiguredAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new EnvironmentBootstrapResult(paths.Shims, false, false, [], []));

        public Task<EnvironmentBootstrapResult> EnsureConfiguredAsync(bool adoptThisHome, CancellationToken cancellationToken) =>
            EnsureConfiguredAsync(cancellationToken);

        public IReadOnlyList<string> FindConfiguredProfiles() => [];

        public Task<EnvironmentRemovalResult> RemoveAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubMetadataService : IReleaseMetadataService
    {
        public Task<IReadOnlyList<ChannelRelease>> ListChannelReleasesAsync(string channel, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ChannelRelease>>([]);
    }
}
