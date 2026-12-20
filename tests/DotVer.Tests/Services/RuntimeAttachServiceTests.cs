using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class RuntimeAttachServiceTests
{
    [Fact]
    public async Task Attach_MergesSharedRuntimeIntoManagedSdkWithoutOverwritingHost()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var sdk10 = sandbox.CreateSdkInstall("10.0.201", isManaged: true);
        File.WriteAllText(sdk10.DotnetPath, "sdk-10-host");

        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var configStore = new InMemoryConfigStore(new DotVerConfig(
            "10.0.201",
            "10.0.201",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            []));

        var feed = new FakeDotnetFeed();
        var runtimeArchive = FakeDotnetFeed.RuntimeTarGz("Microsoft.NETCore.App", "8.0.15");
        var runtimeUrl = "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.15/dotnet-runtime-8.0.15-linux-x64.tar.gz";
        feed.Files[runtimeUrl] = runtimeArchive;
        feed.Pages[DownloadSources.OfficialReleasesIndexUrl] = FakeDotnetFeed.IndexJson(FakeDotnetFeed.OfficialMetadata, ("8.0", "8.0.412"));
        feed.Pages[$"{FakeDotnetFeed.OfficialMetadata}/8.0/releases.json"] = FakeDotnetFeed.ReleasesJson(
            FakeDotnetFeed.RuntimeReleaseJson(
                "runtime",
                "8.0.15",
                FakeDotnetFeed.FileJson("dotnet-runtime-8.0.15-linux-x64.tar.gz", "linux-x64", runtimeUrl, FakeDotnetFeed.Sha512(runtimeArchive))));

        var inventory = new InventoryService(paths, environment, configStore);
        var resolver = new VersionResolver(environment);
        var selection = new SelectionService(inventory, configStore, new GlobalJsonService(), resolver, environment);
        var runner = new FakeProcessRunner();
        var catalog = new ReleaseCatalog(feed);
        var install = new InstallService(paths, environment, feed, runner, inventory, catalog: catalog);
        var exec = new ExecService(inventory, configStore, resolver, runner, environment);
        var attach = new RuntimeAttachService(paths, environment, feed, install, exec, selection, catalog);

        var first = await attach.AttachAsync("8.0", "10.0.201", "dotnet", CancellationToken.None);
        var second = await attach.AttachAsync("8.0", "10.0.201", "dotnet", CancellationToken.None);

        Assert.False(first.WasAlreadyPresent);
        Assert.True(second.WasAlreadyPresent);
        Assert.Equal("Microsoft.NETCore.App", first.FrameworkName);
        Assert.Equal("8.0.15", first.ResolvedRuntimeVersion);
        Assert.True(File.Exists(Path.Combine(sdk10.HostRoot, "shared", "Microsoft.NETCore.App", "8.0.15", "Microsoft.NETCore.App.dll")));
        // The SDK root's own dotnet host binary must remain untouched (only shared/ merged).
        Assert.Equal("sdk-10-host", File.ReadAllText(sdk10.DotnetPath));
    }

    [Fact]
    public async Task Attach_RefusesExternalSystemSdkRoot()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        sandbox.CreateSdkInstall("10.0.201", isManaged: false, rootName: "external-dotnet");
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var externalRoot = Path.Combine(sandbox.Root, "external-dotnet");
        var configStore = new InMemoryConfigStore(new DotVerConfig(
            null,
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            [externalRoot]));

        var feed = new FakeDotnetFeed();
        var inventory = new InventoryService(paths, environment, configStore);
        var resolver = new VersionResolver(environment);
        var selection = new SelectionService(inventory, configStore, new GlobalJsonService(), resolver, environment);
        var runner = new FakeProcessRunner();
        var catalog = new ReleaseCatalog(feed);
        var install = new InstallService(paths, environment, feed, runner, inventory, catalog: catalog);
        var exec = new ExecService(inventory, configStore, resolver, runner, environment);
        var attach = new RuntimeAttachService(paths, environment, feed, install, exec, selection, catalog);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => attach.AttachAsync("8.0", "10.0.201", "dotnet", CancellationToken.None));
        Assert.Contains("external", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
