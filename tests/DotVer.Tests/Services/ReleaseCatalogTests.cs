using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class ReleaseCatalogTests
{
    private const string MirrorIndex = "https://mirror.corp.example/dotnet/releases-index.json";
    private const string MirrorMetadata = "https://mirror.corp.example/dotnet/release-metadata";
    private const string MirrorArchive = "https://mirror.corp.example/dotnet/Sdk/8.0.100/dotnet-sdk-8.0.100-linux-x64.tar.gz";
    private const string OfficialArchive = "https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.100/dotnet-sdk-8.0.100-linux-x64.tar.gz";
    private const string ArchiveName = "dotnet-sdk-linux-x64.tar.gz";

    private static readonly string MirrorHash = new('a', 128);
    private static readonly string MicrosoftHash = new('b', 128);

    private static readonly ReleaseChannel Channel =
        new("8.0", "8.0.100", "active", "lts", MirrorMetadata + "/8.0/releases.json");

    private static FakeDotnetFeed Feed(bool microsoftReachable = true, params string[] extraMirrorFiles)
    {
        var feed = new FakeDotnetFeed();
        var mirrorFiles = new List<string> { FakeDotnetFeed.FileJson(ArchiveName, "linux-x64", MirrorArchive, MirrorHash) };
        mirrorFiles.AddRange(extraMirrorFiles);
        feed.Pages[MirrorMetadata + "/8.0/releases.json"] =
            FakeDotnetFeed.ReleasesJson(FakeDotnetFeed.SdkReleaseJson("8.0.100", [.. mirrorFiles]));
        if (microsoftReachable)
        {
            feed.Pages[DownloadSources.OfficialReleasesIndexUrl] = FakeDotnetFeed.IndexJson(FakeDotnetFeed.OfficialMetadata, ("8.0", "8.0.100"));
            feed.Pages[FakeDotnetFeed.OfficialMetadata + "/8.0/releases.json"] = FakeDotnetFeed.ReleasesJson(
                FakeDotnetFeed.SdkReleaseJson("8.0.100", FakeDotnetFeed.FileJson(ArchiveName, "linux-x64", OfficialArchive, MicrosoftHash)));
        }

        return feed;
    }

    private static ReleaseCatalog Catalog(FakeDotnetFeed feed, bool trustMetadata) =>
        new(feed, new ConfigDownloadSources(new InMemoryConfigStore(
            DotVerConfig.Empty with { Mirror = new MirrorConfig(null, MirrorIndex, trustMetadata) })));

    [Fact]
    public async Task Load_WithAMirroredIndex_TakesTheHashFromMicrosoftAndOnlyTheBytesFromTheMirror()
    {
        var feed = Feed();

        var catalog = await Catalog(feed, trustMetadata: false).LoadAsync(Channel, CancellationToken.None);

        var file = Assert.Single(catalog.Sdks["8.0.100"]);
        // A mirror that controls both the archive and its digest proves nothing:
        // the digest is anchored at Microsoft, the mirror only serves bytes.
        Assert.Equal(MicrosoftHash, file.Sha512);
        Assert.Equal(MirrorArchive, file.Url);
        Assert.False(catalog.HashesFromMirror);
    }

    [Fact]
    public async Task Load_WithAMirroredIndex_LeavesFilesMicrosoftDoesNotPublishWithoutAHash()
    {
        var feed = Feed(extraMirrorFiles: FakeDotnetFeed.FileJson("dotnet-sdk-linux-arm64.tar.gz", "linux-arm64", "https://mirror.corp.example/extra.tar.gz", MirrorHash));

        var catalog = await Catalog(feed, trustMetadata: false).LoadAsync(Channel, CancellationToken.None);

        var extra = Assert.Single(catalog.Sdks["8.0.100"], file => file.Rid == "linux-arm64");
        Assert.Null(extra.Sha512);
    }

    [Fact]
    public async Task Load_WithAMirroredIndex_WhenMicrosoftIsUnreachable_RefusesAndNamesTheOptIn()
    {
        var feed = Feed(microsoftReachable: false);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Catalog(feed, trustMetadata: false).LoadAsync(Channel, CancellationToken.None));

        Assert.Contains("--trust-metadata", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_WithTrustedMirrorMetadata_UsesTheMirrorHashAndNeverContactsMicrosoft()
    {
        var feed = Feed(microsoftReachable: false);

        var catalog = await Catalog(feed, trustMetadata: true).LoadAsync(Channel, CancellationToken.None);

        Assert.Equal(MirrorHash, Assert.Single(catalog.Sdks["8.0.100"]).Sha512);
        Assert.True(catalog.HashesFromMirror);
        Assert.DoesNotContain(feed.Requests, url => url.Contains("builds.dotnet.microsoft.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Load_FromTheOfficialSources_NeedsNoSecondLookup()
    {
        var feed = new FakeDotnetFeed();
        var url = FakeDotnetFeed.OfficialMetadata + "/8.0/releases.json";
        feed.Pages[url] = FakeDotnetFeed.ReleasesJson(
            FakeDotnetFeed.SdkReleaseJson("8.0.100", FakeDotnetFeed.FileJson(ArchiveName, "linux-x64", OfficialArchive, MicrosoftHash)));

        var catalog = await new ReleaseCatalog(feed).LoadAsync(new ReleaseChannel("8.0", "8.0.100", "active", "lts", url), CancellationToken.None);

        Assert.Equal(MicrosoftHash, Assert.Single(catalog.Sdks["8.0.100"]).Sha512);
        Assert.False(catalog.HashesFromMirror);
        Assert.Equal([url], feed.Requests);
    }

    [Fact]
    public void Parse_ReadsRuntimeArchivesNewestFirst()
    {
        var payload = FakeDotnetFeed.ReleasesJson(
            FakeDotnetFeed.RuntimeReleaseJson("aspnetcore-runtime", "8.0.11", FakeDotnetFeed.FileJson("aspnetcore-runtime-linux-x64.tar.gz", "linux-x64", "https://builds.dotnet.microsoft.com/a-8.0.11.tar.gz", MicrosoftHash)),
            FakeDotnetFeed.RuntimeReleaseJson("aspnetcore-runtime", "8.0.10", FakeDotnetFeed.FileJson("aspnetcore-runtime-linux-x64.tar.gz", "linux-x64", "https://builds.dotnet.microsoft.com/a-8.0.10.tar.gz", MicrosoftHash)),
            FakeDotnetFeed.RuntimeReleaseJson("runtime", "8.0.11", FakeDotnetFeed.FileJson("dotnet-runtime-linux-x64.tar.gz", "linux-x64", "https://builds.dotnet.microsoft.com/r-8.0.11.tar.gz", MicrosoftHash)));

        var catalog = ReleaseCatalog.Parse(payload, "8.0");

        Assert.Equal(["8.0.11", "8.0.10"], catalog.AspNetCoreRuntimes.Select(static release => release.Version));
        Assert.Equal("8.0.11", Assert.Single(catalog.DotnetRuntimes).Version);
        Assert.Empty(catalog.Sdks);
    }
}
