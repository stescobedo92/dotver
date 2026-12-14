using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class InstallManyTests
{
    private const string SdkUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.100/dotnet-sdk-8.0.100-linux-x64.tar.gz";

    private static FakeDotnetFeed Feed()
    {
        var archive = FakeDotnetFeed.SdkTarGz("8.0.100");
        var feed = new FakeDotnetFeed();
        feed.Pages[DownloadSources.OfficialReleasesIndexUrl] = FakeDotnetFeed.IndexJson(FakeDotnetFeed.OfficialMetadata, ("8.0", "8.0.100"));
        feed.Pages[FakeDotnetFeed.OfficialMetadata + "/8.0/releases.json"] = FakeDotnetFeed.ReleasesJson(FakeDotnetFeed.SdkReleaseJson(
            "8.0.100", FakeDotnetFeed.FileJson("dotnet-sdk-linux-x64.tar.gz", "linux-x64", SdkUrl, FakeDotnetFeed.Sha512(archive))));
        feed.Files[SdkUrl] = archive;
        return feed;
    }

    [Fact]
    public async Task InstallMany_ContinuesAfterFailuresAndFlagsDuplicates()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.SetUserEnvironmentVariable("DOTVER_NO_CACHE", "1");
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        var feed = Feed();
        var process = new FakeProcessRunner();
        var service = new InstallService(DotVerPaths.From(environment), environment, feed, process, inventory);
        var messages = new List<string>();

        var result = await service.InstallManyAsync(["8.0", "nope", "8.0.100"], options: null, new ListProgress(messages), CancellationToken.None);

        Assert.Equal(3, result.Entries.Count);

        Assert.True(result.Entries[0].Succeeded);
        Assert.Equal("8.0.100", result.Entries[0].Outcome!.Installation.Version.Raw);
        Assert.False(result.Entries[0].Outcome!.WasAlreadyInstalled);

        Assert.False(result.Entries[1].Succeeded);
        Assert.Contains("nope", result.Entries[1].Error, StringComparison.Ordinal);

        Assert.True(result.Entries[2].Duplicate);
        Assert.Null(result.Entries[2].Error);
        Assert.Null(result.Entries[2].Outcome);
        Assert.Equal("8.0.100", result.Entries[2].Plan!.ResolvedVersion);

        Assert.Equal(1, result.Failed);
        Assert.False(result.AllSucceeded);
        Assert.Single(result.Outcomes);
        // One SDK, one verified archive download, and no installer process on Unix.
        Assert.Single(feed.Requests, static url => url == SdkUrl);
        Assert.Empty(process.Invocations);
        Assert.Contains(messages, static message => message.StartsWith("Installing 8.0.100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallMany_WithoutUsableTokens_Throws()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        var service = new InstallService(DotVerPaths.From(environment), environment, Feed(), new FakeProcessRunner(), inventory);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallManyAsync([" ", ""], options: null, progress: null, CancellationToken.None));
    }

    private sealed class ListProgress(List<string> sink) : IProgress<string>
    {
        public void Report(string value) => sink.Add(value);
    }
}
