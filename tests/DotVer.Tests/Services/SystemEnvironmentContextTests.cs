using DotVer.Infrastructure;

namespace DotVer.Tests;

public sealed class SystemEnvironmentContextTests
{
    [Fact]
    public void IsWritableByOthers_FollowsTheModeOfTheDirectoryAndItsAncestors()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix permission bits only
        }

        var root = Path.Combine(Path.GetTempPath(), "dotver-tests", Guid.NewGuid().ToString("N"));
        var ownerOnly = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
        var open = Directory.CreateDirectory(Path.Combine(root, "open")).FullName;
        try
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(ownerOnly, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(open, (UnixFileMode)511); // rwxrwxrwx
            var context = new SystemEnvironmentContext();

            // A world-writable ancestor is enough, even for a path that does not exist yet:
            // whoever can write there can create the rest of it.
            Assert.True(context.IsWritableByOthers(Path.Combine(open, "not-created-yet", "home")));
            // A path whose whole chain only its owner can write to does not count.
            Assert.False(context.IsWritableByOthers(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EntryAssemblyPath_IsNeverEmpty()
    {
        var context = new SystemEnvironmentContext();

        Assert.False(string.IsNullOrWhiteSpace(context.EntryAssemblyPath));
        Assert.Equal(Path.GetFullPath(Environment.GetCommandLineArgs()[0]), context.EntryAssemblyPath);
    }

    [Fact]
    public void GetKnownDotnetRoots_IncludesDotnetInstallDefaultLocation()
    {
        var context = new SystemEnvironmentContext();

        // dotnet-install.ps1/.sh default to these when -InstallDir is omitted;
        // missing them makes the interceptor fall back to an unqualified host.
        var expected = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");

        Assert.Contains(expected, context.GetKnownDotnetRoots());
    }

    [Fact]
    public void UserEnvironmentVariable_RoundTripPreservesUnexpandedExpandStringValue()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the user-scope registry only exists on Windows
        }

        var name = "DOTVER_TEST_" + Guid.NewGuid().ToString("N");
        const string raw = @"%USERPROFILE%\bin";
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Environment", writable: true)!;
        try
        {
            key.SetValue(name, raw, Microsoft.Win32.RegistryValueKind.ExpandString);
            var context = new SystemEnvironmentContext();

            // Read the stored text, not its expansion, so a rewrite cannot
            // bake the current %USERPROFILE% into the value.
            Assert.Equal(raw, context.GetUserEnvironmentVariable(name));

            context.SetUserEnvironmentVariable(name, @"C:\shims;" + raw);

            Assert.Equal(Microsoft.Win32.RegistryValueKind.ExpandString, key.GetValueKind(name));
            Assert.Equal(@"C:\shims;" + raw, key.GetValue(name, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames));
        }
        finally
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
    }
}
