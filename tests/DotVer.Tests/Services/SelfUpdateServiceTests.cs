using System.Security.Cryptography;
using System.Text;
using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class SelfUpdateServiceTests
{
    [Fact]
    public async Task Check_ReportsNewerReleaseAndTheAssetForThisPlatform()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "new"));
        var service = new SelfUpdateService(feed, environment);

        var check = await service.CheckAsync(version: null, CancellationToken.None);

        Assert.Equal("0.3.0", check.CurrentVersion);
        Assert.Equal("0.4.0", check.LatestVersion);
        Assert.True(check.UpdateAvailable);
        Assert.True(check.CanSelfUpdate);
        Assert.Equal("dotver-linux-x64", check.AssetName);
        Assert.Equal(environment.ProcessPath, check.ExecutablePath);
    }

    [Fact]
    public async Task Check_WhenAlreadyCurrent_ReportsNoUpdate()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.4.0";
        File.WriteAllText(environment.ProcessPath, "current");
        var service = new SelfUpdateService(FeedWith("v0.4.0", ("dotver-linux-x64", "same")), environment);

        var check = await service.CheckAsync(version: null, CancellationToken.None);

        Assert.False(check.UpdateAvailable);
        var outcome = await service.UpdateAsync(version: null, CancellationToken.None);
        Assert.False(outcome.Updated);
        Assert.Equal("current", File.ReadAllText(environment.ProcessPath));
    }

    [Fact]
    public async Task Update_OnUnix_ReplacesTheBinaryAfterVerifyingTheChecksum()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "new binary"));
        var service = new SelfUpdateService(feed, environment);

        var outcome = await service.UpdateAsync(version: null, CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.Equal("0.4.0", outcome.ToVersion);
        Assert.Equal("new binary", File.ReadAllText(environment.ProcessPath));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(environment.ProcessPath)!, ".dotver-update-*"));
    }

    [Fact]
    public async Task Update_OnWindows_KeepsTheRunningBinaryAsOld()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        var service = new SelfUpdateService(FeedWith("v0.4.0", ("dotver-win-x64.exe", "new binary")), environment);

        var outcome = await service.UpdateAsync(version: null, CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.Equal("new binary", File.ReadAllText(environment.ProcessPath));
        // Windows cannot delete a running image: the old one is parked next to it.
        Assert.Equal("old", File.ReadAllText(environment.ProcessPath + ".old"));
    }

    [Fact]
    public async Task Update_WithChecksumMismatch_LeavesTheBinaryUntouched()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "tampered"));
        feed.Contents["https://example.test/v0.4.0/checksums.txt"] = Encoding.UTF8.GetBytes("dotver-linux-x64  " + new string('0', 64) + "\n");
        var service = new SelfUpdateService(feed, environment);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(version: null, CancellationToken.None));

        Assert.Contains("checksum", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", File.ReadAllText(environment.ProcessPath));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(environment.ProcessPath)!, ".dotver-update-*"));
    }

    [Fact]
    public async Task Update_WhenRunningThroughTheDotnetHost_IsRefused()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var home = Path.Combine(sandbox.Root, "home");
        Directory.CreateDirectory(home);
        var variables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOTVER_HOME"] = Path.Combine(sandbox.Root, ".dotver"),
            ["PATH"] = string.Empty
        };
        // `dotnet dotver.dll`: the process is the shared host, not a dotver binary.
        var environment = new TestEnvironmentContext(home, sandbox.Root, Path.Combine(sandbox.Root, "dotnet"), variables, TestPlatform.Linux)
        {
            ProductVersion = "0.3.0"
        };
        var service = new SelfUpdateService(FeedWith("v0.4.0", ("dotver-linux-x64", "new")), environment);

        var check = await service.CheckAsync(version: null, CancellationToken.None);

        Assert.False(check.CanSelfUpdate);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(version: null, CancellationToken.None));
    }

    [Fact]
    public async Task Update_WithExplicitVersion_UsesThatTag()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.4.0";
        File.WriteAllText(environment.ProcessPath, "current");
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "same"));
        feed.AddRelease("v0.3.1", ("dotver-linux-x64", "older build"));
        var service = new SelfUpdateService(feed, environment);

        var outcome = await service.UpdateAsync("0.3.1", CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.Equal("0.3.1", outcome.ToVersion);
        Assert.Equal("older build", File.ReadAllText(environment.ProcessPath));
    }

    [Fact]
    public async Task Update_FromAnOverriddenRepository_RequiresExplicitAcknowledgement()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        // An environment variable alone must never redirect where the binary comes from.
        environment.SetUserEnvironmentVariable(SelfUpdateService.RepositoryVariable, "someone-else/dotver-fork");
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "fork build"));
        var service = new SelfUpdateService(feed, environment);

        var check = await service.CheckAsync(version: null, CancellationToken.None);
        Assert.Equal("someone-else/dotver-fork", check.Repository);
        Assert.False(check.CanSelfUpdate);
        Assert.Contains("--allow-unofficial-source", check.Reason, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(version: null, CancellationToken.None));
        Assert.Equal("old", File.ReadAllText(environment.ProcessPath));
        Assert.Empty(feed.Requests);

        var outcome = await service.UpdateAsync(version: null, allowUnofficialSource: true, CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.Equal("fork build", File.ReadAllText(environment.ProcessPath));
        Assert.Equal(["someone-else/dotver-fork"], feed.Requests.Distinct());
    }

    // The process is called dotver in all of these, but a package manager owns
    // the file: replacing it would bypass that manager's own integrity record.
    [Theory]
    [InlineData("node_modules/dotver/vendor/dotver", "npm")]
    [InlineData(".dotnet/tools/dotver", "dotnet tool update")]
    [InlineData("AppData/Local/Microsoft/WinGet/Packages/DotVer.DotVer_x/dotver", "winget upgrade")]
    public async Task Check_ForAPackageManagerInstall_CannotSelfUpdateAndNamesTheManager(string relativePath, string expectedHint)
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var processPath = Path.Combine(sandbox.Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(processPath)!);
        File.WriteAllText(processPath, "installed by a package manager");
        var variables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = string.Empty };
        var environment = new TestEnvironmentContext(Path.Combine(sandbox.Root, "home"), sandbox.Root, processPath, variables, TestPlatform.Linux)
        {
            ProductVersion = "0.3.0"
        };
        var service = new SelfUpdateService(FeedWith("v0.4.0", ("dotver-linux-x64", "new")), environment);

        var check = await service.CheckAsync(version: null, CancellationToken.None);

        Assert.False(check.CanSelfUpdate);
        Assert.Contains(expectedHint, check.Reason, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(version: null, CancellationToken.None));
        Assert.Equal("installed by a package manager", File.ReadAllText(processPath));
    }

    [Fact]
    public async Task CompareVersions_OrdersPrereleasesBySemVerRules()
    {
        Assert.True(SelfUpdateService.CompareVersions("0.6.0-rc.2", "0.6.0-rc.1") > 0);
        Assert.True(SelfUpdateService.CompareVersions("0.6.0-alpha.10", "0.6.0-alpha.2") > 0);
        Assert.True(SelfUpdateService.CompareVersions("0.6.0", "0.6.0-rc.2") > 0);
        Assert.Equal(0, SelfUpdateService.CompareVersions("0.6.0+build.1", "0.6.0+build.2"));

        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.6.0-rc.1";
        File.WriteAllText(environment.ProcessPath, "rc1");
        var service = new SelfUpdateService(FeedWith("v0.6.0-rc.2", ("dotver-linux-x64", "rc2")), environment);

        var check = await service.CheckAsync(version: null, CancellationToken.None);

        Assert.True(check.UpdateAvailable);
        Assert.Equal("0.6.0-rc.2", check.LatestVersion);
    }

    [Fact]
    public async Task Update_WithRequireAttestation_VerifiesWithGhBeforeReplacing_AndAbortsOnFailure()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        var tools = sandbox.CreateDirectory("tools");
        File.WriteAllText(Path.Combine(tools, "gh"), string.Empty);
        environment.SetUserEnvironmentVariable("PATH", tools);
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "new binary"));

        var failingRunner = new FakeProcessRunner(_ => new ProcessResult(1, string.Empty, "no attestation found"));
        var failingService = new SelfUpdateService(feed, environment, failingRunner, DotVerPaths.From(environment));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => failingService.UpdateAsync(version: null, allowUnofficialSource: false, requireAttestation: true, CancellationToken.None));
        Assert.Contains("attestation", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", File.ReadAllText(environment.ProcessPath));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(environment.ProcessPath)!, ".dotver-update-*"));

        var passingRunner = new FakeProcessRunner(_ => new ProcessResult(0, "Verified", string.Empty));
        var passingService = new SelfUpdateService(feed, environment, passingRunner, DotVerPaths.From(environment));

        var outcome = await passingService.UpdateAsync(version: null, allowUnofficialSource: false, requireAttestation: true, CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.True(outcome.AttestationVerified);
        Assert.Equal("new binary", File.ReadAllText(environment.ProcessPath));
        var spec = Assert.Single(passingRunner.Invocations);
        Assert.Equal(Path.Combine(tools, "gh"), spec.FileName);
        Assert.Equal("attestation", spec.Arguments[0]);
        Assert.Equal("verify", spec.Arguments[1]);
        Assert.Contains("--repo", spec.Arguments);
        Assert.Contains("stescobedo92/dotver", spec.Arguments);
        Assert.Contains("stescobedo92/dotver/.github/workflows/release.yml", spec.Arguments);
    }

    [Fact]
    public async Task Update_WhenGhIsOnPath_VerifiesAttestationAutomaticallyByDefault_AndFailsClosedOnFailure()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        var tools = sandbox.CreateDirectory("tools");
        File.WriteAllText(Path.Combine(tools, "gh"), string.Empty);
        environment.SetUserEnvironmentVariable("PATH", tools);
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "new binary"));

        var failingRunner = new FakeProcessRunner(_ => new ProcessResult(1, string.Empty, "tampered provenance"));
        var failingService = new SelfUpdateService(feed, environment, failingRunner, DotVerPaths.From(environment));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => failingService.UpdateAsync(version: null, CancellationToken.None));
        Assert.Contains("--skip-attestation", ex.Message, StringComparison.Ordinal);
        Assert.Equal("old", File.ReadAllText(environment.ProcessPath));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(environment.ProcessPath)!, ".dotver-update-*"));

        var passingRunner = new FakeProcessRunner(_ => new ProcessResult(0, "Verified", string.Empty));
        var passingService = new SelfUpdateService(feed, environment, passingRunner, DotVerPaths.From(environment));

        var outcome = await passingService.UpdateAsync(version: null, CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.True(outcome.AttestationVerified);
        Assert.Equal("new binary", File.ReadAllText(environment.ProcessPath));
        Assert.Single(passingRunner.Invocations);
    }

    [Fact]
    public async Task Update_WithSkipAttestation_SkipsGhWhenAllowed_AndRefusesConflictWithRequireAttestation()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.ProductVersion = "0.3.0";
        File.WriteAllText(environment.ProcessPath, "old");
        var tools = sandbox.CreateDirectory("tools");
        File.WriteAllText(Path.Combine(tools, "gh"), string.Empty);
        environment.SetUserEnvironmentVariable("PATH", tools);
        var feed = FeedWith("v0.4.0", ("dotver-linux-x64", "new binary"));
        var failingRunner = new FakeProcessRunner(_ => new ProcessResult(1, string.Empty, "should not run"));
        var service = new SelfUpdateService(feed, environment, failingRunner, DotVerPaths.From(environment));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(version: null, allowUnofficialSource: false, requireAttestation: true, skipAttestation: true, CancellationToken.None));

        environment.SetUserEnvironmentVariable(SelfUpdateService.RequireAttestationVariable, "1");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(version: null, allowUnofficialSource: false, requireAttestation: false, skipAttestation: true, CancellationToken.None));
        environment.DeleteUserEnvironmentVariable(SelfUpdateService.RequireAttestationVariable);

        var outcome = await service.UpdateAsync(
            version: null,
            allowUnofficialSource: false,
            requireAttestation: false,
            skipAttestation: true,
            CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.False(outcome.AttestationVerified);
        Assert.Contains("--skip-attestation", outcome.Note, StringComparison.Ordinal);
        Assert.Empty(failingRunner.Invocations);
        Assert.Equal("new binary", File.ReadAllText(environment.ProcessPath));
    }

    [Fact]
    public async Task Update_ThroughSymlink_ReplacesTargetAndKeepsSymlink()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var realDir = sandbox.CreateDirectory("opt-dotver");
        var realBin = Path.Combine(realDir, "dotver");
        File.WriteAllText(realBin, "old");
        var binDir = sandbox.CreateDirectory("local-bin");
        var linkBin = Path.Combine(binDir, "dotver");
        if (!SymlinkSupport.TryCreateFile(linkBin, realBin))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        var variables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = string.Empty };
        var environment = new TestEnvironmentContext(sandbox.CreateDirectory("home"), sandbox.Root, linkBin, variables, TestPlatform.Linux)
        {
            ProductVersion = "0.3.0"
        };
        var service = new SelfUpdateService(FeedWith("v0.4.0", ("dotver-linux-x64", "new binary")), environment);

        var outcome = await service.UpdateAsync(version: null, CancellationToken.None);

        Assert.True(outcome.Updated);
        Assert.Equal("new binary", File.ReadAllText(realBin));
        Assert.NotNull(new FileInfo(linkBin).LinkTarget);
    }

    [Theory]
    [InlineData(TestPlatform.Windows, "x64", false, "dotver-win-x64.exe")]
    [InlineData(TestPlatform.Windows, "arm64", false, "dotver-win-arm64.exe")]
    [InlineData(TestPlatform.Linux, "x64", false, "dotver-linux-x64")]
    [InlineData(TestPlatform.Linux, "arm64", false, "dotver-linux-arm64")]
    [InlineData(TestPlatform.Linux, "x64", true, "dotver-linux-musl-x64")]
    [InlineData(TestPlatform.Linux, "arm64", true, "dotver-linux-musl-arm64")]
    [InlineData(TestPlatform.MacOS, "arm64", false, "dotver-osx-arm64")]
    [InlineData(TestPlatform.MacOS, "x64", false, "dotver-osx-x64")]
    public async Task Check_MapsAllEightSupportedNativeBinaryPlatforms(
        TestPlatform platform,
        string architecture,
        bool isMusl,
        string expectedAsset)
    {
        using var sandbox = new TestSandbox(platform);
        var environment = sandbox.CreateEnvironment();
        environment.RuntimeArchitecture = architecture;
        environment.ProductVersion = "0.5.2";
        File.WriteAllText(environment.ProcessPath, "current");

        var feed = FeedWith("v0.6.0", (expectedAsset, "binary"));
        var service = new SelfUpdateService(feed, environment)
        {
            FileExistsProbe = _ => isMusl
        };

        var check = await service.CheckAsync(version: null, CancellationToken.None);

        Assert.Equal(expectedAsset, check.AssetName);
        Assert.True(check.CanSelfUpdate);
        Assert.True(check.UpdateAvailable);
    }

    private static FakeReleaseFeed FeedWith(string tag, params (string Name, string Content)[] assets)
    {
        var feed = new FakeReleaseFeed();
        feed.AddRelease(tag, assets);
        feed.LatestTag = tag;
        return feed;
    }

    private sealed class FakeReleaseFeed : IReleaseFeed
    {
        private readonly Dictionary<string, ReleaseInfo> _releases = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, byte[]> Contents { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string LatestTag { get; set; } = string.Empty;

        public List<string> Requests { get; } = [];

        public void AddRelease(string tag, params (string Name, string Content)[] assets)
        {
            var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var checksums = new StringBuilder();
            foreach (var (name, content) in assets)
            {
                var url = $"https://example.test/{tag}/{name}";
                var bytes = Encoding.UTF8.GetBytes(content);
                Contents[url] = bytes;
                urls[name] = url;
                checksums.Append(name).Append("  ").Append(Convert.ToHexStringLower(SHA256.HashData(bytes))).Append('\n');
            }

            var checksumsUrl = $"https://example.test/{tag}/checksums.txt";
            Contents[checksumsUrl] = Encoding.UTF8.GetBytes(checksums.ToString());
            urls["checksums.txt"] = checksumsUrl;
            _releases[tag] = new ReleaseInfo(tag, tag.TrimStart('v'), urls);
        }

        public Task<ReleaseInfo> GetLatestAsync(string repository, CancellationToken cancellationToken)
        {
            Requests.Add(repository);
            return Task.FromResult(_releases[LatestTag]);
        }

        public Task<ReleaseInfo> GetByTagAsync(string repository, string tag, CancellationToken cancellationToken)
        {
            Requests.Add(repository);
            return _releases.TryGetValue(tag, out var release)
                ? Task.FromResult(release)
                : throw new InvalidOperationException($"Release {tag} not found.");
        }

        public Task<byte[]> DownloadAssetAsync(string url, long maxBytes, CancellationToken cancellationToken) =>
            Task.FromResult(Contents[url]);
    }
}
