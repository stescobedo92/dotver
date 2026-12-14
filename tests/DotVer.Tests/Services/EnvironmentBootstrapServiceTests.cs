using DotVer.Application;

namespace DotVer.Tests;

public sealed class EnvironmentBootstrapServiceTests
{
    [Fact]
    public async Task NoBootstrapVariable_LeavesProfilesPathAndUserVariablesUntouched()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.SetUserEnvironmentVariable("DOTVER_NO_BOOTSTRAP", "1");
        var writesBefore = environment.UserVariableWrites;
        var paths = DotVerPaths.From(environment);
        var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));

        var result = await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        Assert.Empty(result.ProfilesUpdated);
        Assert.False(result.PersistentPathUpdated);
        Assert.False(result.ProcessPathUpdated);
        Assert.Contains(result.Notes, note => note.Contains("DOTVER_NO_BOOTSTRAP", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(environment.HomeDirectory, ".bashrc")));
        Assert.False(File.Exists(Path.Combine(environment.HomeDirectory, ".profile")));
        Assert.Equal(writesBefore, environment.UserVariableWrites);
        // Shims live inside DOTVER_HOME, which is the directory dotver owns.
        Assert.True(File.Exists(Path.Combine(paths.Shims, "dotnet")));
    }

    [Fact]
    public async Task UnixBootstrap_WritesTheProfileSnippetAsASingleQuotedLiteral()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        environment.SetUserEnvironmentVariable("DOTVER_HOME", Path.Combine(sandbox.Root, "ho$(touch pwned)me", ".dotver"));
        var paths = DotVerPaths.From(environment);
        var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));

        await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        var bashrc = File.ReadAllText(Path.Combine(environment.HomeDirectory, ".bashrc"));
        // `source "…$(touch pwned)…"` would run the substitution at every shell start.
        Assert.Contains("source '" + Path.Combine(paths.Env, "dotver.sh") + "'", bashrc, StringComparison.Ordinal);
        Assert.DoesNotContain("source \"", bashrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WindowsBootstrap_WritesTheProfileSnippetAsASingleQuotedLiteral()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));

        await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        var profile = File.ReadAllText(Path.Combine(environment.DocumentsDirectory, "PowerShell", "Microsoft.PowerShell_profile.ps1"));
        Assert.Contains(". '" + Path.Combine(paths.Env, "dotver.ps1") + "'", profile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnixBootstrap_WithAOneOffHome_LeavesTheConfiguredProfilesAlone()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        await new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment)).EnsureConfiguredAsync(CancellationToken.None);
        var bashrc = Path.Combine(environment.HomeDirectory, ".bashrc");
        var configured = File.ReadAllText(bashrc);

        // `DOTVER_HOME=/tmp/try dotver list`, once, on a machine that is already set up.
        environment.SetUserEnvironmentVariable("DOTVER_HOME", Path.Combine(sandbox.Root, "tmp", "try"));
        var temporary = DotVerPaths.From(environment);
        var result = await new EnvironmentBootstrapService(temporary, environment, new ShimService(temporary, environment))
            .EnsureConfiguredAsync(CancellationToken.None);

        // Every later shell would otherwise source scripts from the temporary directory.
        Assert.Equal(configured, File.ReadAllText(bashrc));
        Assert.Empty(result.ProfilesUpdated);
        Assert.Contains(result.Notes, note => note.Contains("another DOTVER_HOME", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WindowsBootstrap_WithAOneOffHome_LeavesThePersistedSetupAlone()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        await new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment)).EnsureConfiguredAsync(CancellationToken.None);
        var profile = Path.Combine(environment.DocumentsDirectory, "PowerShell", "Microsoft.PowerShell_profile.ps1");
        var configuredProfile = File.ReadAllText(profile);
        // The persisted (registry) values stay what the first setup wrote...
        environment.PersistedUserVariables["DOTVER_HOME"] = paths.Home;
        environment.PersistedUserVariables["PATH"] = environment.GetUserEnvironmentVariable("PATH");

        // ...while this one process runs with a temporary home.
        environment.SetUserEnvironmentVariable("DOTVER_NO_CACHE", "1");
        var processOnly = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["DOTVER_HOME"] = Path.Combine(sandbox.Root, "tmp", "try") };
        var temporary = DotVerPaths.From(new OverlayEnvironment(environment, processOnly));
        var overlay = new OverlayEnvironment(environment, processOnly);
        var result = await new EnvironmentBootstrapService(temporary, overlay, new ShimService(temporary, overlay))
            .EnsureConfiguredAsync(CancellationToken.None);

        Assert.Equal(paths.Home, environment.PersistedUserVariables["DOTVER_HOME"]);
        Assert.DoesNotContain(temporary.Shims, environment.PersistedUserVariables["PATH"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(configuredProfile, File.ReadAllText(profile));
        Assert.False(result.PersistentPathUpdated);
        Assert.Contains(result.Notes, note => note.Contains("another DOTVER_HOME", StringComparison.Ordinal));
    }

    /// <summary>The same machine, with some process-only variables on top.</summary>
    private sealed class OverlayEnvironment(TestEnvironmentContext inner, Dictionary<string, string?> processOnly) : DotVer.Application.IEnvironmentContext
    {
        public string HomeDirectory => inner.HomeDirectory;
        public string DocumentsDirectory => inner.DocumentsDirectory;
        public string CurrentDirectory => inner.CurrentDirectory;
        public string ProcessPath => inner.ProcessPath;
        public string EntryAssemblyPath => inner.EntryAssemblyPath;
        public bool IsWindows => inner.IsWindows;
        public bool IsLinux => inner.IsLinux;
        public bool IsMacOS => inner.IsMacOS;
        public string RuntimeArchitecture => inner.RuntimeArchitecture;
        public bool IsSingleFileExecutable => inner.IsSingleFileExecutable;
        public string ProductVersion => inner.ProductVersion;
        public IReadOnlyList<string> GetPathEntries() => inner.GetPathEntries();
        public IReadOnlyList<string> GetKnownDotnetRoots() => inner.GetKnownDotnetRoots();
        public string? GetEnvironmentVariable(string name) => processOnly.TryGetValue(name, out var value) ? value : inner.GetEnvironmentVariable(name);
        public string? GetUserEnvironmentVariable(string name) => inner.GetUserEnvironmentVariable(name);
        public void SetUserEnvironmentVariable(string name, string value) => inner.SetUserEnvironmentVariable(name, value);
        public void DeleteUserEnvironmentVariable(string name) => inner.DeleteUserEnvironmentVariable(name);
    }

    [Fact]
    public async Task UnixBootstrap_DoesNotReAddSnippetTheUserRemoved()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));
        await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        var bashrc = Path.Combine(environment.HomeDirectory, ".bashrc");
        const string userContent = "# my bashrc, dotver block removed on purpose\n";
        File.WriteAllText(bashrc, userContent);

        var second = await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        Assert.Equal(userContent, File.ReadAllText(bashrc));
        Assert.Empty(second.ProfilesUpdated);
    }

    [Fact]
    public async Task UnixBootstrap_WritesThroughSymlinkedProfileAndKeepsTheLink()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var dotfiles = Directory.CreateDirectory(Path.Combine(environment.HomeDirectory, "dotfiles")).FullName;
        var realBashrc = Path.Combine(dotfiles, "bashrc");
        File.WriteAllText(realBashrc, "# managed by my dotfiles repo\n");
        var bashrc = Path.Combine(environment.HomeDirectory, ".bashrc");
        if (!SymlinkSupport.TryCreateFile(bashrc, realBashrc))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        var paths = DotVerPaths.From(environment);
        var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));

        await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        Assert.NotNull(new FileInfo(bashrc).LinkTarget);
        var content = File.ReadAllText(realBashrc);
        Assert.StartsWith("# managed by my dotfiles repo", content, StringComparison.Ordinal);
        Assert.Contains("dotver.sh", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnixBootstrap_SkipsFishWhenItsConfigDirectoryDoesNotExist()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));

        var result = await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        Assert.DoesNotContain(result.ProfilesUpdated, profile => profile.EndsWith("config.fish", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(environment.HomeDirectory, ".config", "fish")));
    }

    [Fact]
    public async Task WindowsBootstrap_SecondRunWritesNoUserVariables()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));

        await bootstrap.EnsureConfiguredAsync(CancellationToken.None);
        var writesAfterFirst = environment.UserVariableWrites;
        var second = await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

        Assert.Equal(writesAfterFirst, environment.UserVariableWrites);
        Assert.False(second.PersistentPathUpdated);
        Assert.Empty(second.ProfilesUpdated);
    }

    [Fact]
    public async Task WindowsBootstrap_RecognizesShimsBehindAnUnexpandedPathEntry()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var variable = "DOTVER_TEST_SHIMS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, paths.Shims);
        try
        {
            // What a REG_EXPAND_SZ user PATH looks like when read unexpanded.
            // The service splits with the host separator, so the test must too.
            var rawPath = "%" + variable + "%" + Path.PathSeparator + @"C:\other";
            environment.SetUserEnvironmentVariable("PATH", rawPath);
            var bootstrap = new EnvironmentBootstrapService(paths, environment, new ShimService(paths, environment));

            await bootstrap.EnsureConfiguredAsync(CancellationToken.None);

            Assert.Equal(rawPath, environment.GetUserEnvironmentVariable("PATH"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }
}
