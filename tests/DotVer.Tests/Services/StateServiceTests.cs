using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class StateServiceTests
{
    [Fact]
    public async Task UninstallManagedSdkRepairsCurrentDefaultAndAliases()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        sandbox.CreateSdkInstall("7.0.410", isManaged: true);

        var configStore = new InMemoryConfigStore(new DotVerConfig(
            "8.0.412",
            "8.0.412",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["lts"] = "8.0.412"
            },
            []));
        var environment = sandbox.CreateEnvironment();
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, configStore);
        var stateService = new StateService(configStore, new VersionResolver(), inventory, DotVerPaths.From(environment), environment);

        var outcome = await stateService.UninstallManagedAsync("8.0.412", CancellationToken.None);

        Assert.Equal("8.0.412", outcome.RemovedVersion);
        Assert.Equal("7.0.410", outcome.NewCurrentVersion);
        Assert.Equal("7.0.410", outcome.NewDefaultVersion);
        Assert.Contains("lts", outcome.RemovedAliases);
    }

    [Theory]
    [InlineData("8.0.412")]      // would shadow the version it spells
    [InlineData("8.0")]          // would shadow a channel prefix
    [InlineData("8")]
    [InlineData("my alias")]
    [InlineData("[red]x")]
    [InlineData("-x")]
    [InlineData("a\u001b[2J")]
    [InlineData("a;b")]
    public async Task AddAlias_RejectsNamesThatAreNotPlainIdentifiers(string name)
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var configStore = new InMemoryConfigStore(DotVerConfig.Empty);
        var environment = sandbox.CreateEnvironment();
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, configStore);
        var stateService = new StateService(configStore, new VersionResolver(), inventory, DotVerPaths.From(environment), environment);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => stateService.AddAliasAsync(name, "8.0.412", CancellationToken.None));

        Assert.DoesNotContain(exception.Message, static c => char.IsControl(c));
        Assert.Empty((await configStore.LoadAsync(CancellationToken.None)).Aliases);
    }

    [Theory]
    [InlineData("lts")]
    [InlineData("work.sdk")]
    [InlineData("net8-team_a")]
    public async Task AddAlias_AcceptsPlainIdentifiers(string name)
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var configStore = new InMemoryConfigStore(DotVerConfig.Empty);
        var environment = sandbox.CreateEnvironment();
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, configStore);
        var stateService = new StateService(configStore, new VersionResolver(), inventory, DotVerPaths.From(environment), environment);

        await stateService.AddAliasAsync(name, "8.0.412", CancellationToken.None);

        Assert.Equal("8.0.412", (await configStore.LoadAsync(CancellationToken.None)).Aliases[name]);
    }

    [Fact]
    public async Task UninstallManaged_FallbackNeverLandsOnForeignArchitecture()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var foreignRoot = Path.Combine(sandbox.Root, ".dotver", "installs", "9.0.100--arm64");
        Directory.CreateDirectory(Path.Combine(foreignRoot, "sdk", "9.0.100"));
        File.WriteAllText(Path.Combine(foreignRoot, "dotnet"), string.Empty);

        var configStore = new InMemoryConfigStore(new DotVerConfig(
            "8.0.412",
            "8.0.412",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            []));
        var environment = sandbox.CreateEnvironment();
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, configStore);
        var stateService = new StateService(configStore, new VersionResolver(), inventory, DotVerPaths.From(environment), environment);

        var outcome = await stateService.UninstallManagedAsync("8.0.412", CancellationToken.None);

        Assert.Null(outcome.NewCurrentVersion);
        Assert.Null(outcome.NewDefaultVersion);
    }

    [Fact]
    public async Task UninstallManaged_OutsideManagedRoot_RefusesRecursiveDelete()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var externalRoot = Path.Combine(sandbox.Root, "external", "8.0.412");
        Directory.CreateDirectory(Path.Combine(externalRoot, "sdk", "8.0.412"));
        var marker = Path.Combine(externalRoot, "keep.txt");
        File.WriteAllText(marker, "keep");

        var fakeSdk = new SdkInstallation(
            SdkVersion.Parse("8.0.412"),
            externalRoot,
            Path.Combine(externalRoot, "sdk", "8.0.412"),
            Path.Combine(externalRoot, "dotnet.exe"),
            SdkOriginKind.ManagedInstall,
            "test",
            IsManaged: true,
            CanBeUsedDirectly: true,
            "test");

        var configStore = new InMemoryConfigStore(DotVerConfig.Empty);
        var environment = sandbox.CreateEnvironment();
        var stateService = new StateService(
            configStore,
            new VersionResolver(),
            new SingleSdkInventory(fakeSdk),
            DotVerPaths.From(environment),
            environment);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => stateService.UninstallManagedAsync("8.0.412", CancellationToken.None));
        Assert.True(File.Exists(marker));
    }

    private sealed class SingleSdkInventory(SdkInstallation sdk) : IInventoryService
    {
        public Task<IReadOnlyList<SdkInstallation>> ScanAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SdkInstallation>>([sdk]);

        public Task<IReadOnlyList<SdkInstallation>> ScanAsync(bool forceRefresh, CancellationToken cancellationToken) =>
            ScanAsync(cancellationToken);

        public string? GetSystemDotnetPath() => null;
    }

    [Fact]
    public async Task RegisterRoot_StoresAbsolutePathResolvedAgainstCurrentDirectory()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        sandbox.CreateDirectory("custom-dotnet");
        var configStore = new InMemoryConfigStore(DotVerConfig.Empty);
        var environment = sandbox.CreateEnvironment();
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, configStore);
        var stateService = new StateService(configStore, new VersionResolver(), inventory, DotVerPaths.From(environment), environment);

        var registered = await stateService.RegisterRootAsync("custom-dotnet", CancellationToken.None);

        var expected = Path.Combine(sandbox.Root, "custom-dotnet");
        Assert.Equal(expected, registered);
        var config = await configStore.LoadAsync(CancellationToken.None);
        Assert.Equal([expected], config.RegisteredRoots);
    }

    [Fact]
    public async Task RegisterRoot_MissingDirectory_ThrowsAndLeavesConfigUntouched()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var configStore = new InMemoryConfigStore(DotVerConfig.Empty);
        var environment = sandbox.CreateEnvironment();
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, configStore);
        var stateService = new StateService(configStore, new VersionResolver(), inventory, DotVerPaths.From(environment), environment);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => stateService.RegisterRootAsync(Path.Combine(sandbox.Root, "does-not-exist"), CancellationToken.None));

        var config = await configStore.LoadAsync(CancellationToken.None);
        Assert.Empty(config.RegisteredRoots);
    }

    [Fact]
    public async Task SetCurrentAndDefault_RefuseMultiSdkRootThatCannotBeUsedDirectly()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var shared = sandbox.CreateSdkInstall("8.0.412", isManaged: false, rootName: "shared-dotnet");
        sandbox.CreateSdkInstall("9.0.100", isManaged: false, rootName: "shared-dotnet");
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var configStore = new InMemoryConfigStore(new DotVerConfig(null, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), [shared.HostRoot]));
        var inventory = new InventoryService(paths, environment, configStore);
        var stateService = new StateService(configStore, new VersionResolver(environment), inventory, paths, environment);

        await Assert.ThrowsAsync<InvalidOperationException>(() => stateService.SetCurrentAsync("8.0.412", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stateService.SetDefaultAsync("9.0.100", CancellationToken.None));

        var saved = await configStore.LoadAsync(CancellationToken.None);
        Assert.Null(saved.CurrentVersion);
        Assert.Null(saved.DefaultVersion);
    }
}
