using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class InstallServiceTests
{
    [Fact]
    public async Task Install_FromChannelWithTraversalVersionInRemoteMetadata_FailsClosed()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        var http = new FakeHttpResourceClient(
            """{"releases-index":[{"channel-version":"8.0","latest-sdk":"8.0.100-a/../../shims","support-phase":"active","release-type":"lts"}]}""");
        var process = new FakeProcessRunner();
        var service = new InstallService(DotVerPaths.From(environment), environment, http, process, inventory);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync("8.0", options: null, CancellationToken.None));

        Assert.Empty(process.Invocations);
        var paths = DotVerPaths.From(environment);
        Assert.False(Directory.Exists(Path.Combine(paths.Home, "shims", "sdk")));
    }

    [Theory]
    [InlineData("x/../dotnet-9.9")]
    [InlineData("-InstallDir")]
    [InlineData("a/b")]
    public async Task InstallRuntime_WithPoisonedChannelInRemoteMetadata_FailsClosed(string poisonedChannel)
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        // The poisoned channel is the ONLY lts entry: without channel-name
        // validation it would be selected and reach the installer. The fake
        // download would throw "Download must not happen", so asserting the
        // failure message is NOT that one proves validation intercepted it.
        var http = new FakeHttpResourceClient(
            "{\"releases-index\":[{\"channel-version\":\"" + poisonedChannel + "\",\"latest-sdk\":\"9.0.100\",\"support-phase\":\"active\",\"release-type\":\"lts\"}]}");
        var process = new FakeProcessRunner();
        var service = new InstallService(DotVerPaths.From(environment), environment, http, process, inventory);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallRuntimeAsync("lts", "dotnet", architecture: null, CancellationToken.None));

        Assert.DoesNotContain("Download must not happen", exception.Message, StringComparison.Ordinal);
        Assert.Empty(process.Invocations);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"nope":[]}""")]
    [InlineData("""{"releases-index":"string-instead-of-array"}""")]
    public async Task ListRemote_OnMalformedIndex_ThrowsACleanError(string payload)
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        var service = new InstallService(DotVerPaths.From(environment), environment, new FakeHttpResourceClient(payload), new FakeProcessRunner(), inventory);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ListRemoteAsync(CancellationToken.None));

        Assert.Contains("Release metadata", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListRemote_SkipsEntriesMissingRequiredFields()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        var http = new FakeHttpResourceClient(
            """{"releases-index":[{"channel-version":"8.0"},"garbage",{"channel-version":"9.0","latest-sdk":"9.0.100","support-phase":"active","release-type":"sts"}]}""");
        var service = new InstallService(DotVerPaths.From(environment), environment, http, new FakeProcessRunner(), inventory);

        var channels = await service.ListRemoteAsync(CancellationToken.None);

        var channel = Assert.Single(channels);
        Assert.Equal("9.0", channel.Channel);
        Assert.Equal("9.0.100", channel.LatestSdkVersion);
    }

    private const string WinSdkUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.100/dotnet-sdk-8.0.100-win-x64.zip";
    private const string WinDesktopRuntimeUrl = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/8.0.11/windowsdesktop-runtime-8.0.11-win-x64.zip";

    [Fact]
    public async Task Install_OnWindows_InstallsFromTheVerifiedZipArchiveAndRunsNoRemoteScript()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = FakeDotnetFeed.SdkZip("8.0.100");
        var (service, feed, process, paths) = CreatePlatform(sandbox, FakeDotnetFeed.SdkReleaseJson(
            "8.0.100", FakeDotnetFeed.FileJson("dotnet-sdk-win-x64.zip", "win-x64", WinSdkUrl, FakeDotnetFeed.Sha512(archive))));
        feed.Files[WinSdkUrl] = archive;

        var outcome = await service.InstallAsync("8.0", options: null, CancellationToken.None);

        Assert.Equal("8.0.100", outcome.Installation.Version.Raw);
        Assert.False(outcome.WasAlreadyInstalled);
        Assert.True(File.Exists(Path.Combine(paths.ManagedInstalls, "8.0.100", "dotnet.exe")));
        Assert.True(File.Exists(Path.Combine(paths.ManagedInstalls, "8.0.100", "sdk", "8.0.100", "dotnet.dll")));
        Assert.Empty(feed.ScriptDownloads);
        Assert.Empty(process.Invocations);
        var downloads = Path.Combine(paths.Cache, "archives");
        Assert.True(!Directory.Exists(downloads) || !Directory.EnumerateFileSystemEntries(downloads).Any());
    }

    [Fact]
    public async Task Install_OnWindows_RefusesAZipArchiveThatDoesNotMatchThePublishedSha512()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var genuine = FakeDotnetFeed.SdkZip("8.0.100");
        var (service, feed, process, paths) = CreatePlatform(sandbox, FakeDotnetFeed.SdkReleaseJson(
            "8.0.100", FakeDotnetFeed.FileJson("dotnet-sdk-win-x64.zip", "win-x64", WinSdkUrl, FakeDotnetFeed.Sha512(genuine))));
        feed.Files[WinSdkUrl] = FakeDotnetFeed.SdkZip("8.0.100").Concat(new byte[] { 0 }).ToArray();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync("8.0.100", options: null, CancellationToken.None));

        Assert.Contains("Checksum mismatch", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(paths.ManagedInstalls, "8.0.100")));
        Assert.Empty(process.Invocations);
        var downloads = Path.Combine(paths.Cache, "archives");
        Assert.True(!Directory.Exists(downloads) || !Directory.EnumerateFileSystemEntries(downloads).Any());
    }

    [Fact]
    public async Task InstallRuntime_OnWindows_InstallsTheVerifiedWindowsDesktopArchive()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = FakeDotnetFeed.RuntimeZip("Microsoft.WindowsDesktop.App", "8.0.11");
        var (service, feed, process, paths) = CreatePlatform(sandbox, FakeDotnetFeed.RuntimeReleaseJson(
            "windowsdesktop", "8.0.11",
            FakeDotnetFeed.FileJson("windowsdesktop-runtime-win-x64.zip", "win-x64", WinDesktopRuntimeUrl, FakeDotnetFeed.Sha512(archive))));
        feed.Files[WinDesktopRuntimeUrl] = archive;

        var outcome = await service.InstallRuntimeAsync("8.0", "windowsdesktop", architecture: null, CancellationToken.None);

        Assert.Equal(["8.0.11"], outcome.InstalledVersions);
        Assert.True(File.Exists(Path.Combine(paths.ManagedRuntimes, "windowsdesktop-8.0", "shared", "Microsoft.WindowsDesktop.App", "8.0.11", "Microsoft.WindowsDesktop.App.deps.json")));
        Assert.Empty(feed.ScriptDownloads);
        Assert.Empty(process.Invocations);
    }

    private const string UnixSdkUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.100/dotnet-sdk-8.0.100-linux-x64.tar.gz";
    private const string UnixRuntimeUrl = "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.11/aspnetcore-runtime-8.0.11-linux-x64.tar.gz";

    private static (InstallService Service, FakeDotnetFeed Feed, FakeProcessRunner Process, DotVerPaths Paths) CreatePlatform(TestSandbox sandbox, params string[] releases)
    {
        var environment = sandbox.CreateEnvironment();
        environment.SetUserEnvironmentVariable("DOTVER_NO_CACHE", "1");
        var paths = DotVerPaths.From(environment);
        var feed = new FakeDotnetFeed();
        feed.Pages[DownloadSources.OfficialReleasesIndexUrl] = FakeDotnetFeed.IndexJson(FakeDotnetFeed.OfficialMetadata, ("8.0", "8.0.100"));
        feed.Pages[FakeDotnetFeed.OfficialMetadata + "/8.0/releases.json"] = FakeDotnetFeed.ReleasesJson(releases);
        var process = new FakeProcessRunner();
        var inventory = new InventoryService(paths, environment, new InMemoryConfigStore(DotVerConfig.Empty));
        return (new InstallService(paths, environment, feed, process, inventory), feed, process, paths);
    }

    private static (InstallService Service, FakeDotnetFeed Feed, FakeProcessRunner Process, DotVerPaths Paths) CreateUnix(TestSandbox sandbox, params string[] releases) =>
        CreatePlatform(sandbox, releases);

    private static string UnixSdkRelease(string? publishedHash) => FakeDotnetFeed.SdkReleaseJson(
        "8.0.100", FakeDotnetFeed.FileJson("dotnet-sdk-linux-x64.tar.gz", "linux-x64", UnixSdkUrl, publishedHash));

    [Fact]
    public async Task Install_OnUnix_InstallsFromTheVerifiedArchiveAndRunsNoRemoteScript()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var archive = FakeDotnetFeed.SdkTarGz("8.0.100");
        var (service, feed, process, paths) = CreateUnix(sandbox, UnixSdkRelease(FakeDotnetFeed.Sha512(archive)));
        feed.Files[UnixSdkUrl] = archive;

        var outcome = await service.InstallAsync("8.0", options: null, CancellationToken.None);

        Assert.Equal("8.0.100", outcome.Installation.Version.Raw);
        Assert.False(outcome.WasAlreadyInstalled);
        Assert.True(File.Exists(Path.Combine(paths.ManagedInstalls, "8.0.100", "dotnet")));
        Assert.True(File.Exists(Path.Combine(paths.ManagedInstalls, "8.0.100", "sdk", "8.0.100", "dotnet.dll")));
        // No script is fetched and nothing is executed: the payload is an
        // archive whose SHA-512 was checked before a single entry was extracted.
        Assert.Empty(feed.ScriptDownloads);
        Assert.Empty(process.Invocations);
        Assert.Equal(["8.0.100"], Directory.EnumerateFileSystemEntries(paths.ManagedInstalls).Select(Path.GetFileName));
        var downloads = Path.Combine(paths.Cache, "archives");
        Assert.True(!Directory.Exists(downloads) || !Directory.EnumerateFileSystemEntries(downloads).Any());
    }

    [Fact]
    public async Task Install_OnUnix_RefusesAnArchiveThatDoesNotMatchThePublishedSha512()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var genuine = FakeDotnetFeed.SdkTarGz("8.0.100");
        var (service, feed, process, paths) = CreateUnix(sandbox, UnixSdkRelease(FakeDotnetFeed.Sha512(genuine)));
        // A complete, well-formed SDK layout that is simply not the published one.
        feed.Files[UnixSdkUrl] = FakeDotnetFeed.SdkTarGz("8.0.100").Concat(new byte[] { 0 }).ToArray();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync("8.0.100", options: null, CancellationToken.None));

        Assert.Contains("Checksum mismatch", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(paths.ManagedInstalls, "8.0.100")));
        Assert.Empty(process.Invocations);
        var downloads = Path.Combine(paths.Cache, "archives");
        Assert.True(!Directory.Exists(downloads) || !Directory.EnumerateFileSystemEntries(downloads).Any());
    }

    [Fact]
    public async Task Install_OnUnix_RefusesAnArchiveWithoutAPublishedSha512()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var (service, feed, _, paths) = CreateUnix(sandbox, UnixSdkRelease(publishedHash: null));
        feed.Files[UnixSdkUrl] = FakeDotnetFeed.SdkTarGz("8.0.100");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync("8.0.100", options: null, CancellationToken.None));

        Assert.Contains("SHA-512", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(UnixSdkUrl, feed.Requests);
        Assert.False(Directory.Exists(Path.Combine(paths.ManagedInstalls, "8.0.100")));
    }

    [Fact]
    public async Task InstallRuntime_OnUnix_InstallsTheVerifiedRuntimeArchive()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var archive = FakeDotnetFeed.RuntimeTarGz("Microsoft.AspNetCore.App", "8.0.11");
        var (service, feed, process, paths) = CreateUnix(sandbox, FakeDotnetFeed.RuntimeReleaseJson(
            "aspnetcore-runtime", "8.0.11",
            FakeDotnetFeed.FileJson("aspnetcore-runtime-linux-x64.tar.gz", "linux-x64", UnixRuntimeUrl, FakeDotnetFeed.Sha512(archive))));
        feed.Files[UnixRuntimeUrl] = archive;

        var outcome = await service.InstallRuntimeAsync("8.0", "aspnetcore", architecture: null, CancellationToken.None);

        Assert.Equal(["8.0.11"], outcome.InstalledVersions);
        Assert.True(File.Exists(Path.Combine(paths.ManagedRuntimes, "aspnetcore-8.0", "shared", "Microsoft.AspNetCore.App", "8.0.11", "Microsoft.AspNetCore.App.dll")));
        Assert.Empty(feed.ScriptDownloads);
        Assert.Empty(process.Invocations);
    }

    [Fact]
    public async Task ResolveInstallPlan_ReturnsTheParsedVersion_NotTheRawMetadataString()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, new InMemoryConfigStore(DotVerConfig.Empty));
        // Trimming for validation and then using the untrimmed string would put
        // the padding into a directory name and an installer argument.
        var http = new FakeHttpResourceClient(
            "{\"releases-index\":[{\"channel-version\":\"8.0\",\"latest-sdk\":\"\\u00a08.0.100 \",\"support-phase\":\"active\",\"release-type\":\"lts\"}]}");
        var service = new InstallService(DotVerPaths.From(environment), environment, http, new FakeProcessRunner(), inventory);

        var plan = await service.ResolveInstallPlanAsync("8.0", CancellationToken.None);

        Assert.Equal("8.0.100", plan.ResolvedVersion);
    }

    private sealed class FakeHttpResourceClient(string payload, bool allowDownloads = false) : IHttpResourceClient
    {
        public Task<string> GetStringAsync(string url, CancellationToken cancellationToken) =>
            Task.FromResult(payload);

        public Task<long> DownloadToFileAsync(string url, string destinationPath, long maxBytes, Action<long, long?>? onProgress, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Streaming downloads are not used by this test.");

        public Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken)
        {
            if (!allowDownloads)
            {
                throw new InvalidOperationException("Download must not happen for invalid remote metadata.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.WriteAllText(destinationPath, "# fake dotnet-install script");
            return Task.CompletedTask;
        }
    }
}

