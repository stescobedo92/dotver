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

    [Fact]
    public async Task Install_OnWindows_VerifiesTheScriptSignatureBeforeRunningIt()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var pwsh = PlantPwsh(sandbox, environment);
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        var http = new FakeHttpResourceClient("{}", allowDownloads: true);
        var process = new FakeProcessRunner();
        var service = new InstallService(DotVerPaths.From(environment), environment, http, process, inventory);

        // The fake installer installs nothing, so validation fails afterwards;
        // the process log is what this test is about.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync("8.0.100", options: null, CancellationToken.None));

        Assert.Equal(2, process.Invocations.Count);
        var check = process.Invocations[0];
        var install = process.Invocations[1];
        Assert.Equal(pwsh, check.FileName);
        Assert.Contains("-Command", check.Arguments);
        Assert.Contains(check.Arguments, argument => argument.Contains("Get-AuthenticodeSignature", StringComparison.Ordinal));
        var scriptPath = Path.Combine(DotVerPaths.From(environment).Scripts, "dotnet-install.ps1");
        Assert.Equal(scriptPath, check.EnvironmentVariables?["DOTVER_SCRIPT"]);
        Assert.Contains("-File", install.Arguments);
        Assert.Contains(scriptPath, install.Arguments);
        // Neither child inherits the caller's directory, which may be a cloned repository.
        Assert.Equal(environment.HomeDirectory, check.WorkingDirectory);
        Assert.Equal(environment.HomeDirectory, install.WorkingDirectory);
    }

    [Fact]
    public async Task Install_OnWindows_WhenTheScriptFails_ReportsASanitizedBoundedError()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        PlantPwsh(sandbox, environment);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, new InMemoryConfigStore(DotVerConfig.Empty));
        var noisy = "\u001b]0;owned\u0007" + new string('x', 20_000) + "the real reason";
        var process = new FakeProcessRunner(spec => spec.Arguments.Contains("-Command")
            ? new ProcessResult(0, string.Empty, string.Empty)
            : new ProcessResult(1, string.Empty, noisy));
        var service = new InstallService(DotVerPaths.From(environment), environment, new FakeHttpResourceClient("{}", allowDownloads: true), process, inventory);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync("8.0.100", options: null, CancellationToken.None));

        // The script's stderr is remote-influenced text headed for the terminal.
        Assert.DoesNotContain(exception.Message, static c => char.IsControl(c));
        Assert.True(exception.Message.Length <= 2200, $"message length {exception.Message.Length}");
        Assert.EndsWith("the real reason", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_OnWindows_AbortsAndDeletesTheScriptWhenTheSignatureCheckFails()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        PlantPwsh(sandbox, environment);
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var inventory = new InventoryService(DotVerPaths.From(environment), environment, config);
        var http = new FakeHttpResourceClient("{}", allowDownloads: true);
        var process = new FakeProcessRunner(spec => spec.Arguments.Contains("-Command")
            ? new ProcessResult(1, string.Empty, "Signature status: NotSigned")
            : new ProcessResult(0, string.Empty, string.Empty));
        var service = new InstallService(DotVerPaths.From(environment), environment, http, process, inventory);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync("8.0.100", options: null, CancellationToken.None));

        Assert.Contains("signature", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(process.Invocations);
        Assert.False(File.Exists(Path.Combine(DotVerPaths.From(environment).Scripts, "dotnet-install.ps1")));
    }

    private const string UnixSdkUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.100/dotnet-sdk-8.0.100-linux-x64.tar.gz";
    private const string UnixRuntimeUrl = "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/8.0.11/aspnetcore-runtime-8.0.11-linux-x64.tar.gz";

    private static (InstallService Service, FakeDotnetFeed Feed, FakeProcessRunner Process, DotVerPaths Paths) CreateUnix(TestSandbox sandbox, params string[] releases)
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

    private static string PlantPwsh(TestSandbox sandbox, TestEnvironmentContext environment)
    {
        var tools = sandbox.CreateDirectory("tools");
        var pwsh = Path.Combine(tools, "pwsh.exe");
        File.WriteAllText(pwsh, string.Empty);
        environment.SetUserEnvironmentVariable("PATH", tools);
        return pwsh;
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

