using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class ExecServiceTests
{
    [Fact]
    public async Task Execute_DotnetCommand_UsesSelectedHostAndEnvironment()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var harness = new Harness(sandbox, [sdk], new ProcessResult(7, string.Empty, string.Empty));

        var result = await harness.Service.ExecuteAsync("8.0", ["dotnet", "build", "-c", "Release"], captureOutput: false, CancellationToken.None);

        Assert.Equal(7, result.ExitCode);
        var spec = Assert.Single(harness.Process.Invocations);
        Assert.Equal(sdk.DotnetPath, spec.FileName);
        Assert.Equal(["build", "-c", "Release"], spec.Arguments);
        Assert.True(spec.InheritStandardIo);
        Assert.NotNull(spec.EnvironmentVariables);
        Assert.Equal(sdk.HostRoot, spec.EnvironmentVariables!["DOTNET_ROOT"]);
        Assert.Equal("8.0.412", spec.EnvironmentVariables["DOTVER_VERSION"]);
    }

    [Fact]
    public async Task Execute_UnknownToken_ThrowsWithoutRunning()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var harness = new Harness(sandbox, [], new ProcessResult(0, string.Empty, string.Empty));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.ExecuteAsync("9.0.999", ["dotnet", "--version"], captureOutput: false, CancellationToken.None));
        Assert.Empty(harness.Process.Invocations);
    }

    [Fact]
    public async Task Execute_BareCommandNotOnPath_ThrowsWithoutRunning()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var harness = new Harness(sandbox, [sdk], new ProcessResult(0, string.Empty, string.Empty));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.ExecuteAsync("8.0.412", ["definitely-not-a-real-tool-xyz"], captureOutput: false, CancellationToken.None));
        Assert.Empty(harness.Process.Invocations);
    }

    [Fact]
    public async Task Execute_RelativeExplicitPath_IsResolvedAgainstCurrentDirectoryBeforeSpawning()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var harness = new Harness(sandbox, [sdk], new ProcessResult(0, string.Empty, string.Empty));

        await harness.Service.ExecuteAsync("8.0", ["./tools/run.cmd", "x"], captureOutput: false, CancellationToken.None);

        // The user typed the path, so it is honored, but ProcessRunner only
        // accepts fully qualified file names.
        var spec = Assert.Single(harness.Process.Invocations);
        Assert.Equal(Path.GetFullPath(Path.Combine(sandbox.Root, "tools", "run.cmd")), spec.FileName);
    }

    [Theory]
    [InlineData("x&calc")]
    [InlineData("a|b")]
    [InlineData("out>file")]
    [InlineData("in<file")]
    [InlineData("^x")]
    [InlineData("%PATH%")]
    [InlineData("!SECRET!")]
    [InlineData("a\"b")]
    public async Task Execute_BatchFileTarget_RefusesAnArgumentCmdWouldInterpret(string argument)
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var harness = new Harness(sandbox, [sdk], new ProcessResult(0, string.Empty, string.Empty));

        // Windows runs .cmd/.bat through cmd.exe, which re-parses the command
        // line: one "argument" like x&calc becomes a second command.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.ExecuteAsync("8.0", ["./tools/run.cmd", "safe", argument], captureOutput: false, CancellationToken.None));

        Assert.Contains("cmd.exe", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(harness.Process.Invocations);
    }

    [Fact]
    public async Task Execute_BatchFileTarget_StillRunsWithPlainArguments()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var harness = new Harness(sandbox, [sdk], new ProcessResult(0, string.Empty, string.Empty));

        await harness.Service.ExecuteAsync("8.0", ["./tools/run.bat", "-c", "Release", @"C:\Program Files (x86)\out dir"], captureOutput: false, CancellationToken.None);

        Assert.Single(harness.Process.Invocations);
    }

    [Fact]
    public async Task ResolveSdk_ByAlias_Works()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var config = new DotVerConfig(
            null,
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["lts"] = "8.0.412" },
            []);
        var harness = new Harness(sandbox, [sdk], new ProcessResult(0, string.Empty, string.Empty), config);

        var resolved = await harness.Service.ResolveSdkAsync("lts", CancellationToken.None);

        Assert.Equal("8.0.412", resolved.Version.Raw);
    }

    [Fact]
    public async Task Execute_MultiSdkRootNotDirectlySelectable_RefusesWithoutRunning()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sharedSdk = new SdkInstallation(
            SdkVersion.Parse("8.0.412"),
            @"C:\Program Files\dotnet",
            @"C:\Program Files\dotnet\sdk\8.0.412",
            @"C:\Program Files\dotnet\dotnet.exe",
            SdkOriginKind.OfficialInstallRoot,
            "shared",
            IsManaged: false,
            CanBeUsedDirectly: false,
            "known-root");
        var harness = new Harness(sandbox, [sharedSdk], new ProcessResult(0, string.Empty, string.Empty));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.ExecuteAsync("8.0.412", ["dotnet", "--version"], captureOutput: false, CancellationToken.None));

        Assert.Contains("multi-SDK root", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(harness.Process.Invocations);
    }

    private sealed class Harness
    {
        public Harness(TestSandbox sandbox, IReadOnlyList<SdkInstallation> sdks, ProcessResult result, DotVerConfig? config = null)
        {
            var environment = sandbox.CreateEnvironment();
            Process = new RecordingProcessRunner(result);
            Service = new ExecService(
                new FakeInventory(sdks),
                new InMemoryConfigStore(config ?? DotVerConfig.Empty),
                new VersionResolver(),
                Process,
                environment);
        }

        public ExecService Service { get; }
        public RecordingProcessRunner Process { get; }
    }

    private sealed class FakeInventory(IReadOnlyList<SdkInstallation> sdks) : IInventoryService
    {
        public Task<IReadOnlyList<SdkInstallation>> ScanAsync(CancellationToken cancellationToken) =>
            Task.FromResult(sdks);

        public Task<IReadOnlyList<SdkInstallation>> ScanAsync(bool forceRefresh, CancellationToken cancellationToken) =>
            ScanAsync(cancellationToken);

        public string? GetSystemDotnetPath() => null;
    }

    private sealed class RecordingProcessRunner(ProcessResult result) : IProcessRunner
    {
        public List<ProcessSpec> Invocations { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            Invocations.Add(spec);
            return Task.FromResult(result);
        }
    }
}


