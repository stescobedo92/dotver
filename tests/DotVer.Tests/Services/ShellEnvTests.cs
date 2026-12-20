using DotVer.Application;
using DotVer.Cli;
using DotVer.Domain;
using Spectre.Console.Testing;

namespace DotVer.Tests;

public sealed class ShellEnvTests
{
    [Fact]
    public void EnvScript_Bash_EscapesSingleQuotesAndDollar()
    {
        var sdk = Sdk("/opt/evil'$(touch-pwned)/8.0.412");

        var script = EnvScript.Render(ShellKind.Bash, sdk);

        Assert.Contains("'/opt/evil'\\''$(touch-pwned)/8.0.412'", script, StringComparison.Ordinal);
        Assert.Contains("export DOTVER_VERSION='8.0.412'", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ShellKind.Bash)]
    [InlineData(ShellKind.Cmd)]
    [InlineData(ShellKind.PowerShell)]
    [InlineData(ShellKind.Fish)]
    public void EnvScript_WithControlCharacters_ThrowsInEveryDialect(ShellKind shell)
    {
        var sdk = Sdk("/opt/evil\ntouch-pwned/8.0.412");

        Assert.Throws<ArgumentException>(() => EnvScript.Render(shell, sdk));
    }

    // PowerShell ends a single-quoted string at ANY of these characters, not
    // only at the ASCII apostrophe; all of them are legal in file names.
    [Theory]
    [InlineData('\'')]
    [InlineData('\u2018')]
    [InlineData('\u2019')]
    [InlineData('\u201A')]
    [InlineData('\u201B')]
    public void EnvScript_PowerShell_DoublesEveryCharacterPowerShellTreatsAsASingleQuote(char quote)
    {
        var root = "C:\\sdks\\a" + quote + "; calc; " + quote + "b\\8.0.412";

        var script = EnvScript.Render(ShellKind.PowerShell, Sdk(root));

        var literal = "'C:\\sdks\\a" + quote + quote + "; calc; " + quote + quote + "b\\8.0.412'";
        Assert.Contains("$env:DOTNET_ROOT = " + literal, script, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvScript_Cmd_WithExclamation_Throws()
    {
        var sdk = Sdk("C:\\tools\\bang!dir\\8.0.412");

        Assert.Throws<ArgumentException>(() => EnvScript.Render(ShellKind.Cmd, sdk));
        Assert.Contains("bang!dir", EnvScript.Render(ShellKind.Bash, sdk), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SpawnShell_RelativePathOverride_ThrowsWithoutRunning()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var environment = sandbox.CreateEnvironment();
        var process = new RecordingProcessRunner(new ProcessResult(0, string.Empty, string.Empty));
        var service = new ShellService(new FakeExec(sdk), process, environment);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SpawnShellAsync("8.0", ".\\pwsh.exe", CancellationToken.None));
        Assert.Empty(process.Invocations);
    }

    [Fact]
    public void EnvScript_PowerShell_UsesSingleQuotedLiterals()
    {
        var sdk = Sdk("C:\\tools\\o'brien$home\\8.0.412");

        var script = EnvScript.Render(ShellKind.PowerShell, sdk);

        Assert.Contains("$env:DOTNET_ROOT = 'C:\\tools\\o''brien$home\\8.0.412'", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SpawnShell_ExplicitPath_SetsPinnedEnvironmentAndInheritsIo()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var environment = sandbox.CreateEnvironment();
        var process = new RecordingProcessRunner(new ProcessResult(3, string.Empty, string.Empty));
        var shellExe = Path.Combine(sandbox.Root, "pwsh.exe");
        File.WriteAllText(shellExe, string.Empty);
        var service = new ShellService(new FakeExec(sdk), process, environment);

        var result = await service.SpawnShellAsync("8.0", shellExe, CancellationToken.None);

        Assert.Equal(3, result.ExitCode);
        var spec = Assert.Single(process.Invocations);
        Assert.Equal(shellExe, spec.FileName);
        Assert.Equal(["-NoLogo"], spec.Arguments);
        Assert.True(spec.InheritStandardIo);
        Assert.Equal(sdk.HostRoot, spec.EnvironmentVariables!["DOTNET_ROOT"]);
        Assert.Equal("8.0.412", spec.EnvironmentVariables["DOTVER_VERSION"]);
    }

    [Fact]
    public async Task SpawnShell_UnknownBareShell_ThrowsWithoutRunning()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var environment = sandbox.CreateEnvironment();
        var process = new RecordingProcessRunner(new ProcessResult(0, string.Empty, string.Empty));
        var service = new ShellService(new FakeExec(sdk), process, environment);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SpawnShellAsync("8.0", "definitely-not-a-shell-xyz", CancellationToken.None));
        Assert.Empty(process.Invocations);
    }

    [Fact]
    public async Task PromptCommand_JsonAndStarshipFormat_EmitsSelectedSdkSafely()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var environment = sandbox.CreateEnvironment();
        var config = new InMemoryConfigStore(new DotVerConfig(
            "8.0.412",
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            []));
        var paths = DotVerPaths.From(environment);
        var inventory = new InventoryService(paths, environment, config);
        var selection = new SelectionService(inventory, config, new GlobalJsonService(), new VersionResolver(), environment);
        var console = new TestConsole();
        var command = new PromptCommand(console, selection);
        var envCommand = new EnvCommand(console, new FakeExec(sdk), selection, environment, new IdeSettingsService());

        var originalOut = Console.Out;
        await using var capturedPrompt = new StringWriter();
        await using var capturedOnCd = new StringWriter();
        try
        {
            Console.SetOut(capturedPrompt);
            await command.ExecuteAsync(null!, new PromptSettings { Format = "starship", Prefix = "sdk:" });

            Console.SetOut(capturedOnCd);
            await envCommand.ExecuteAsync(null!, new EnvSettings { OnCd = true });
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.Equal("sdk:.NET 8.0.412 (current)" + Environment.NewLine, capturedPrompt.ToString());
        Assert.Equal(sdk.HostRoot + Environment.NewLine, capturedOnCd.ToString());
    }

    private static SdkInstallation Sdk(string hostRoot) => new(
        SdkVersion.Parse("8.0.412"),
        hostRoot,
        Path.Combine(hostRoot, "sdk", "8.0.412"),
        Path.Combine(hostRoot, "dotnet"),
        SdkOriginKind.ManagedInstall,
        "test",
        true,
        true,
        "test");

    private sealed class FakeExec(SdkInstallation sdk) : IExecService
    {
        public Task<SdkInstallation> ResolveSdkAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(sdk);

        public Task<ProcessResult> ExecuteAsync(string token, IReadOnlyList<string> command, bool captureOutput, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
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

