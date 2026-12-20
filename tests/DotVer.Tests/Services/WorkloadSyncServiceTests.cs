using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class WorkloadSyncServiceTests
{
    [Fact]
    public async Task Manifest_AddRemoveRoundTripsThroughWorkloadsJson()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var service = new WorkloadSyncService(new WorkloadsManifestStore(paths), new FakeProcessRunner(), environment);

        await service.AddAsync("wasm-tools", CancellationToken.None);
        await service.AddAsync("aspire", CancellationToken.None);
        var manifest = await service.ListAsync(CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(paths.Home, "workloads.json")));
        Assert.Equal(["wasm-tools", "aspire"], manifest.Workloads);

        Assert.True(await service.RemoveAsync("wasm-tools", CancellationToken.None));
        Assert.False(await service.RemoveAsync("wasm-tools", CancellationToken.None));
        Assert.Equal(["aspire"], (await service.ListAsync(CancellationToken.None)).Workloads);
    }

    [Theory]
    [InlineData("wasm tools")]
    [InlineData("-bad")]
    [InlineData("maui;rm")]
    public async Task Manifest_RejectsInvalidWorkloadIds(string id)
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var service = new WorkloadSyncService(new WorkloadsManifestStore(DotVerPaths.From(environment)), new FakeProcessRunner(), environment);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task Sync_RunsWorkloadInstallWithSelectedSdkHost()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var sdk = sandbox.CreateSdkInstall("9.0.100", isManaged: true);
        var environment = sandbox.CreateEnvironment();
        var runner = new FakeProcessRunner();
        var service = new WorkloadSyncService(new WorkloadsManifestStore(DotVerPaths.From(environment)), runner, environment);
        await service.AddAsync("wasm-tools", CancellationToken.None);

        var result = await service.SyncAsync(sdk, CancellationToken.None);

        var spec = Assert.Single(runner.Invocations);
        Assert.Equal(sdk.DotnetPath, spec.FileName);
        Assert.Equal(["workload", "install", "wasm-tools", "--skip-manifest-update"], spec.Arguments);
        Assert.Equal(sdk.HostRoot, spec.EnvironmentVariables?["DOTNET_ROOT"]);
        Assert.Equal("9.0.100", spec.EnvironmentVariables?["DOTVER_VERSION"]);
        Assert.True(Assert.Single(result.Workloads).Succeeded);
    }

    [Fact]
    public async Task Sync_WhenHomeIsWritableByOthers_RefusesExecution_AndStoreRejectsSymlink()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var sdk = sandbox.CreateSdkInstall("9.0.100", isManaged: true);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var runner = new FakeProcessRunner();
        var store = new WorkloadsManifestStore(paths);
        var service = new WorkloadSyncService(store, runner, environment);
        await service.AddAsync("wasm-tools", CancellationToken.None);

        environment.SharedLocations.Add(paths.Home);
        var result = await service.SyncAsync(sdk, CancellationToken.None);

        Assert.Empty(runner.Invocations);
        var entry = Assert.Single(result.Workloads);
        Assert.False(entry.Succeeded);
        Assert.Contains("other users", entry.Error, StringComparison.OrdinalIgnoreCase);

        environment.SharedLocations.Clear();
        File.Delete(store.FilePath);
        var canary = Path.Combine(sandbox.Root, "secret.json");
        File.WriteAllText(canary, """{"workloads":["evil"]}""");
        if (SymlinkSupport.TryCreateFile(store.FilePath, canary))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.LoadAsync(CancellationToken.None));
        }
    }
}
