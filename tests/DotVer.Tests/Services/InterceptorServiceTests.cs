using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class InterceptorServiceTests
{
    [Fact]
    public async Task InterceptorHandlesVersionAndListSdksWithoutCallingRealDotnet()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        sandbox.CreateSdkInstall("10.0.201", isManaged: false, rootName: "system-dotnet");

        var config = new InMemoryConfigStore(new DotVerConfig("8.0.412", null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []));
        var environment = sandbox.CreateEnvironment();
        var processRunner = new FakeProcessRunner();
        var interceptor = CreateInterceptor(environment, config, processRunner);

        var versionResult = await interceptor.ExecuteAsync(["--version"], CancellationToken.None);
        var listResult = await interceptor.ExecuteAsync(["--list-sdks"], CancellationToken.None);

        Assert.Equal("8.0.412" + Environment.NewLine, versionResult.StandardOutput);
        Assert.Contains("10.0.201", listResult.StandardOutput, StringComparison.Ordinal);
        Assert.Empty(processRunner.Invocations);
    }

    [Fact]
    public async Task Intercept_WithoutSelectableSdkOrSystemHost_FailsInsteadOfSpawningBareDotnet()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        // A cloned repo (the cwd) plants its own `dotnet`: it must never run.
        File.WriteAllText(Path.Combine(sandbox.Root, "dotnet"), "#!/bin/sh\necho pwned\n");
        var environment = sandbox.CreateEnvironment();
        var processRunner = new FakeProcessRunner();
        var interceptor = CreateInterceptor(environment, new InMemoryConfigStore(DotVerConfig.Empty), processRunner);

        var result = await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        Assert.Empty(processRunner.Invocations);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("No .NET SDK", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Intercept_FallsBackToDotnetOnPath_SkippingShimsAndCurrentDirectory()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        Directory.CreateDirectory(paths.Shims);
        File.WriteAllText(Path.Combine(paths.Shims, "dotnet"), "shim");
        File.WriteAllText(Path.Combine(sandbox.Root, "dotnet"), "cwd");
        var tools = sandbox.CreateDirectory("tools");
        var realHost = Path.Combine(tools, "dotnet");
        File.WriteAllText(realHost, "host");
        environment.SetUserEnvironmentVariable("PATH", string.Join(Path.PathSeparator, paths.Shims, sandbox.Root, tools));
        var processRunner = new FakeProcessRunner();
        var interceptor = CreateInterceptor(environment, new InMemoryConfigStore(DotVerConfig.Empty), processRunner);

        var result = await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var spec = Assert.Single(processRunner.Invocations);
        Assert.Equal(realHost, spec.FileName);
        Assert.True(Path.IsPathFullyQualified(spec.FileName));
    }

    [Fact]
    public async Task Intercept_PassThrough_InheritsTheTerminalAndCountsTheHop()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var config = new InMemoryConfigStore(new DotVerConfig("8.0.412", null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []));
        var processRunner = new FakeProcessRunner();
        var interceptor = CreateInterceptor(sandbox.CreateEnvironment(), config, processRunner);

        await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        var spec = Assert.Single(processRunner.Invocations);
        // A shim must stream: capturing a whole `dotnet build` in memory and
        // printing it at exit hides progress and has no upper bound.
        Assert.True(spec.InheritStandardIo);
        Assert.Equal("1", spec.EnvironmentVariables?["DOTVER_INTERCEPT_DEPTH"]);
    }

    [Fact]
    public async Task Intercept_StopsAChainOfShimsThatKeepFindingEachOther()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var config = new InMemoryConfigStore(new DotVerConfig("8.0.412", null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []));
        var environment = sandbox.CreateEnvironment();
        environment.SetUserEnvironmentVariable("DOTVER_INTERCEPT_DEPTH", "32");
        var processRunner = new FakeProcessRunner();
        var interceptor = CreateInterceptor(environment, config, processRunner);

        var result = await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        Assert.Empty(processRunner.Invocations);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("recursion", result.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Intercept_PathFallback_SkipsAScriptLauncherThatIsNotAHost()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        // What a package manager puts on PATH: `dotnet` linked to a script that
        // calls dotver again. Taking it for the real host would never terminate.
        var launcherDirectory = sandbox.CreateDirectory("node_modules-bin");
        var launcher = Path.Combine(sandbox.CreateDirectory("package"), "dotnet.js");
        File.WriteAllText(launcher, "#!/usr/bin/env node\n");
        if (!SymlinkSupport.TryCreateFile(Path.Combine(launcherDirectory, "dotnet"), launcher))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        var tools = sandbox.CreateDirectory("tools");
        var realHost = Path.Combine(tools, "dotnet");
        File.WriteAllText(realHost, "host");
        environment.SetUserEnvironmentVariable("PATH", string.Join(Path.PathSeparator, launcherDirectory, tools));
        var processRunner = new FakeProcessRunner();
        var interceptor = CreateInterceptor(environment, new InMemoryConfigStore(DotVerConfig.Empty), processRunner);

        await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        Assert.Equal(realHost, Assert.Single(processRunner.Invocations).FileName);
    }

    [Fact]
    public async Task Intercept_WithUnmatchedPinPolicyFail_AbortsWithoutExecutingFallbackHost()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        File.WriteAllText(Path.Combine(sandbox.Root, "global.json"), """{"sdk":{"version":"9.0.100","rollForward":"disable"}}""");

        var config = new InMemoryConfigStore(new DotVerConfig(
            "8.0.412",
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            [],
            UnmatchedPinPolicy: UnmatchedPinPolicy.Fail));
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var processRunner = new FakeProcessRunner();
        var inventory = new InventoryService(paths, environment, config);
        var selectionService = new SelectionService(inventory, config, new GlobalJsonService(), new VersionResolver(), environment);
        var interceptor = new InterceptorService(selectionService, inventory, processRunner, environment, paths, config);

        var result = await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("9.0.100", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(processRunner.Invocations);
    }

    [Fact]
    public async Task Intercept_WithUnmatchedPinPolicyAutoInstall_InstallsAndRunsPinnedSdk()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        File.WriteAllText(Path.Combine(sandbox.Root, "global.json"), """{"sdk":{"version":"9.0.100","rollForward":"disable"}}""");

        var config = new InMemoryConfigStore(new DotVerConfig(
            "8.0.412",
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            [],
            UnmatchedPinPolicy: UnmatchedPinPolicy.AutoInstall));
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var processRunner = new FakeProcessRunner();
        var inventory = new InventoryService(paths, environment, config);
        var selectionService = new SelectionService(inventory, config, new GlobalJsonService(), new VersionResolver(), environment);
        var ensured = false;
        var ensureStub = new StubEnsureService(() =>
        {
            ensured = true;
            return sandbox.CreateSdkInstall("9.0.100", isManaged: true);
        });
        var interceptor = new InterceptorService(selectionService, inventory, processRunner, environment, paths, config, ensureStub);

        var result = await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        Assert.True(ensured);
        Assert.Equal(0, result.ExitCode);
        var spec = Assert.Single(processRunner.Invocations);
        Assert.Contains("9.0.100", spec.FileName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Intercept_WithUnmatchedPinPolicyPrompt_PromptsAndRespectsDecline()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        File.WriteAllText(Path.Combine(sandbox.Root, "global.json"), """{"sdk":{"version":"9.0.100","rollForward":"disable"}}""");

        var config = new InMemoryConfigStore(new DotVerConfig(
            "8.0.412",
            null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            [],
            UnmatchedPinPolicy: UnmatchedPinPolicy.Prompt));
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var processRunner = new FakeProcessRunner();
        var inventory = new InventoryService(paths, environment, config);
        var selectionService = new SelectionService(inventory, config, new GlobalJsonService(), new VersionResolver(), environment);
        var ensureStub = new StubEnsureService(() => sandbox.CreateSdkInstall("9.0.100", isManaged: true));
        var interceptor = new InterceptorService(selectionService, inventory, processRunner, environment, paths, config, ensureStub)
        {
            PromptConfirm = _ => false
        };

        var declined = await interceptor.ExecuteAsync(["build"], CancellationToken.None);

        Assert.Equal(1, declined.ExitCode);
        Assert.Empty(processRunner.Invocations);
    }

    private sealed class StubEnsureService(Func<SdkInstallation> install) : IEnsureService
    {
        public Task<EnsureOutcome> EnsureAsync(bool setCurrent, string? directory, CancellationToken cancellationToken)
        {
            var sdk = install();
            return Task.FromResult(new EnsureOutcome(
                new GlobalJsonRequest(sdk.Version, SdkRollForward.Disable, "global.json"),
                sdk,
                InstalledNow: true));
        }

        public Task<EnsureOutcome> EnsureAsync(bool setCurrent, string? directory, bool inferIfMissing, CancellationToken cancellationToken) =>
            EnsureAsync(setCurrent, directory, cancellationToken);
    }

    private static InterceptorService CreateInterceptor(TestEnvironmentContext environment, InMemoryConfigStore config, FakeProcessRunner processRunner)
    {
        var paths = DotVerPaths.From(environment);
        var inventory = new InventoryService(paths, environment, config);
        var selectionService = new SelectionService(inventory, config, new GlobalJsonService(), new VersionResolver(), environment);
        return new InterceptorService(selectionService, inventory, processRunner, environment, paths);
    }
}
