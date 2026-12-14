using DotVer.Infrastructure;

namespace DotVer.Tests;

public sealed class SystemEnvironmentContextTests
{
    [Fact]
    public void IsWritableByOthers_OnUnix_FollowsModeOwnerAndLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix permission bits only
        }

        var context = new SystemEnvironmentContext();
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var shared = Path.Combine(Path.GetTempPath(), "dotver-tests", Guid.NewGuid().ToString("N"));
        var privateBase = Path.Combine(userHome, ".dotver-test-" + Guid.NewGuid().ToString("N"));
        var open = Directory.CreateDirectory(Path.Combine(shared, "open")).FullName;
        Directory.CreateDirectory(privateBase);
        try
        {
            File.SetUnixFileMode(open, (UnixFileMode)511); // rwxrwxrwx
            File.SetUnixFileMode(privateBase, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // A chain only its owner can write to.
            Assert.False(context.IsWritableByOthers(Path.Combine(privateBase, "home")));

            // A world-writable ancestor is enough, even for a path that does not exist
            // yet: whoever can write there can create the rest of it.
            Assert.True(context.IsWritableByOthers(Path.Combine(open, "not-created-yet", "home")));

            // A link in a private directory that leads to a private-looking
            // directory INSIDE a world-writable one: every component of the
            // lexical path is owner-only, but whoever can write to `open` can
            // replace `inner`, and with it what the link points at.
            var inner = Directory.CreateDirectory(Path.Combine(open, "inner")).FullName;
            File.SetUnixFileMode(inner, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var link = Path.Combine(privateBase, "link");
            Directory.CreateSymbolicLink(link, inner);
            Assert.True(context.IsWritableByOthers(Path.Combine(link, "home")));

            // Two hops: a private link to a second link that lives in the
            // world-writable directory and points back to a private place.
            // Start and end are private; the middle link can be replaced.
            var real = Directory.CreateDirectory(Path.Combine(privateBase, "real")).FullName;
            var middle = Path.Combine(open, "middle");
            Directory.CreateSymbolicLink(middle, real);
            var first = Path.Combine(privateBase, "first");
            Directory.CreateSymbolicLink(first, middle);
            Assert.True(context.IsWritableByOthers(Path.Combine(first, "home")));

            // Group-writable is only fine for the user's own private group (gid == uid).
            var groupWritable = Directory.CreateDirectory(Path.Combine(privateBase, "group")).FullName;
            File.SetUnixFileMode(groupWritable, (UnixFileMode)509); // rwxrwxr-x
            // Absolute path: other tests replace the PATH of this process.
            var privateGroup = Run("/usr/bin/id", "-u") == Run("/usr/bin/id", "-g");
            Assert.Equal(!privateGroup, context.IsWritableByOthers(groupWritable));
        }
        finally
        {
            Directory.Delete(privateBase, recursive: true);
            Directory.Delete(shared, recursive: true);
        }

        static string Run(string file, string argument)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, argument) { RedirectStandardOutput = true })!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output;
        }
    }

    [Fact]
    public void IsWritableByOthers_OnWindows_ReadsTheAccessControlList()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // ACLs only
        }

        var context = new SystemEnvironmentContext();
        // Under the user profile, whose chain only its owner can change. (The temp
        // directory may itself be shared, which would make every case below true.)
        var root = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotver-test-" + Guid.NewGuid().ToString("N")));
        try
        {
            Assert.False(context.IsWritableByOthers(Path.Combine(root.FullName, "home")));

            var open = root.CreateSubdirectory("open");
            var security = open.GetAccessControl();
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.Modify,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            open.SetAccessControl(security);

            // Every local user may modify this directory...
            Assert.True(context.IsWritableByOthers(open.FullName));
            // ...and whatever gets created in it inherits that.
            Assert.True(context.IsWritableByOthers(Path.Combine(open.FullName, "not-created-yet")));

            // A protected directory (no inheritance, owner only) under that one:
            // its own ACL is clean, but every local user may delete or rename
            // its parent, and with it what the path leads to.
            var guarded = open.CreateSubdirectory("guarded");
            var guardedSecurity = new System.Security.AccessControl.DirectorySecurity();
            guardedSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            guardedSecurity.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            guarded.SetAccessControl(guardedSecurity);
            Assert.True(context.IsWritableByOthers(guarded.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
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
