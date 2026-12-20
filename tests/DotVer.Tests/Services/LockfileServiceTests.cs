using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class LockfileServiceTests
{
    [Fact]
    public async Task Generate_Verify_And_Sync_WorkEndToEndAndRejectTamperedDigest()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var projectDir = sandbox.CreateDirectory("locked-repo");
        File.WriteAllText(Path.Combine(projectDir, "global.json"), """{"sdk":{"version":"8.0.412","rollForward":"disable"}}""");

        var sdkTarGz = FakeDotnetFeed.SdkTarGz("8.0.412");
        var officialLinuxUrl = $"{FakeDotnetFeed.OfficialMetadata}/8.0/dotnet-sdk-8.0.412-linux-x64.tar.gz";
        var officialWinUrl = $"{FakeDotnetFeed.OfficialMetadata}/8.0/dotnet-sdk-8.0.412-win-x64.zip";
        var linuxSha = FakeDotnetFeed.Sha512(sdkTarGz);
        var winBytes = FakeDotnetFeed.SdkZip("8.0.412");
        var winSha = FakeDotnetFeed.Sha512(winBytes);

        var feed = new FakeDotnetFeed();
        feed.Files[officialLinuxUrl] = sdkTarGz;
        feed.Files[officialWinUrl] = winBytes;
        feed.Pages[DownloadSources.OfficialReleasesIndexUrl] = FakeDotnetFeed.IndexJson(FakeDotnetFeed.OfficialMetadata, ("8.0", "8.0.412"));
        feed.Pages[$"{FakeDotnetFeed.OfficialMetadata}/8.0/releases.json"] = FakeDotnetFeed.ReleasesJson(
            FakeDotnetFeed.SdkReleaseJson(
                "8.0.412",
                FakeDotnetFeed.FileJson("dotnet-sdk-8.0.412-linux-x64.tar.gz", "linux-x64", officialLinuxUrl, linuxSha),
                FakeDotnetFeed.FileJson("dotnet-sdk-8.0.412-win-x64.zip", "win-x64", officialWinUrl, winSha)));

        var configStore = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(paths, environment, configStore);
        var globalJson = new GlobalJsonService();
        var runner = new FakeProcessRunner();
        var catalog = new ReleaseCatalog(feed);
        var install = new InstallService(paths, environment, feed, runner, inventory, catalog: catalog);
        var download = new SdkDownloadService(install, feed, environment, catalog);
        var workspace = new WorkspaceService(globalJson, inventory, install, environment);
        var tools = new ToolSyncService(new ToolsManifestStore(paths), runner, environment);
        var workloads = new WorkloadSyncService(new WorkloadsManifestStore(paths), runner, environment);
        var lockService = new LockfileService(download, workspace, globalJson, inventory, install, catalog, tools, workloads, environment);

        var (lockPath, generated) = await lockService.GenerateAsync(
            projectDir,
            lockfilePath: null,
            rids: ["linux-x64", "win-x64"],
            fromWorkspace: false,
            CancellationToken.None);

        Assert.True(File.Exists(lockPath));
        var lockedSdk = Assert.Single(generated.Sdks);
        Assert.Equal("8.0.412", lockedSdk.Version);
        Assert.Equal(linuxSha, lockedSdk.Artifacts["linux-x64"].Sha512);

        var beforeVerify = await lockService.VerifyAsync(lockPath, CancellationToken.None);
        Assert.False(beforeVerify.AllSatisfied);

        var tamperedPath = Path.Combine(projectDir, "tampered.lock.json");
        var originalJson = File.ReadAllText(lockPath);
        File.WriteAllText(tamperedPath, originalJson.Replace(linuxSha, new string('a', 128), StringComparison.Ordinal));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lockService.SyncAsync(tamperedPath, syncTools: false, syncWorkloads: false, CancellationToken.None));
        Assert.Contains("does not match trusted release metadata", ex.Message, StringComparison.Ordinal);

        var syncResult = await lockService.SyncAsync(lockPath, syncTools: false, syncWorkloads: false, CancellationToken.None);
        Assert.Equal(["8.0.412"], syncResult.InstalledVersions);

        var afterVerify = await lockService.VerifyAsync(lockPath, CancellationToken.None);
        Assert.True(afterVerify.AllSatisfied);
    }
}
