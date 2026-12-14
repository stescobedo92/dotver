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

            // A link between two private places changes nothing.
            var plain = Path.Combine(privateBase, "plain");
            Directory.CreateSymbolicLink(plain, real);
            Assert.False(context.IsWritableByOthers(Path.Combine(plain, "home")));

            // A relative link is resolved from where its parent REALLY is, and
            // ".." is a real step up from there. `via` leads to phys/y, and
            // phys/y/up points at "../w/deep": the kernel ends in phys/w/deep,
            // inside a world-writable phys/w. Read as text, the same link is
            // privateBase/w/deep, which does not exist and looks harmless.
            var phys = Directory.CreateDirectory(Path.Combine(privateBase, "phys")).FullName;
            var y = Directory.CreateDirectory(Path.Combine(phys, "y")).FullName;
            var w = Directory.CreateDirectory(Path.Combine(phys, "w")).FullName;
            var deep = Directory.CreateDirectory(Path.Combine(w, "deep")).FullName;
            File.SetUnixFileMode(deep, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(w, (UnixFileMode)511);
            Directory.CreateSymbolicLink(Path.Combine(y, "up"), "../w/deep");
            var via = Path.Combine(privateBase, "via");
            Directory.CreateSymbolicLink(via, y);
            Assert.True(context.IsWritableByOthers(Path.Combine(via, "up", "home")));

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
    public void IsWritableByOthers_OnLinux_ReadsPosixAcls()
    {
        const string setfacl = "/usr/bin/setfacl";
        if (!OperatingSystem.IsLinux() || !File.Exists(setfacl))
        {
            return; // POSIX ACLs, and the tool that sets them
        }

        var context = new SystemEnvironmentContext();
        var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var privateBase = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotver-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(privateBase);
        try
        {
            File.SetUnixFileMode(privateBase, ownerOnly);
            var home = Directory.CreateDirectory(Path.Combine(privateBase, "home")).FullName;
            File.SetUnixFileMode(home, ownerOnly);
            var readable = Directory.CreateDirectory(Path.Combine(privateBase, "readable")).FullName;
            File.SetUnixFileMode(readable, ownerOnly);
            var parent = Directory.CreateDirectory(Path.Combine(privateBase, "parent")).FullName;
            File.SetUnixFileMode(parent, ownerOnly);
            Assert.False(context.IsWritableByOthers(home));

            // Another account (65534, "nobody") gets write access through an ACL
            // entry. The mode bits alone still read as "owner and own group".
            if (Run(setfacl, "-m", "u:65534:rwx", home) != 0)
            {
                return; // this file system has no ACLs
            }

            Assert.True(context.IsWritableByOthers(home));

            // The same account may only read: nothing it can change.
            Assert.Equal(0, Run(setfacl, "-m", "u:65534:r-x", readable));
            Assert.False(context.IsWritableByOthers(readable));

            // A default ACL says nothing about the directory itself; it is
            // what everything created in it starts with.
            Assert.Equal(0, Run(setfacl, "-d", "-m", "u:65534:rwx", parent));
            Assert.True(context.IsWritableByOthers(Path.Combine(parent, "not-created-yet")));
        }
        finally
        {
            Directory.Delete(privateBase, recursive: true);
        }

        static int Run(string file, params string[] arguments)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) { RedirectStandardError = true })!;
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    [Fact]
    public void IsWritableByOthers_OnMacOS_ReadsAccessControlEntries()
    {
        const string chmod = "/bin/chmod";
        if (!OperatingSystem.IsMacOS())
        {
            return; // macOS ACL entries (chmod +a)
        }

        var context = new SystemEnvironmentContext();
        var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var privateBase = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotver-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(privateBase);
        try
        {
            File.SetUnixFileMode(privateBase, ownerOnly);
            string Private(string name)
            {
                var path = Directory.CreateDirectory(Path.Combine(privateBase, name)).FullName;
                File.SetUnixFileMode(path, ownerOnly);
                return path;
            }

            Assert.False(context.IsWritableByOthers(Private("plain")));

            // What every home folder carries: an entry that only takes a right away.
            var denied = Private("denied");
            Assert.Equal(0, Run(chmod, "+a", "everyone deny delete", denied));
            Assert.False(context.IsWritableByOthers(denied));

            // Everyone may look, nobody else may change anything.
            var readable = Private("readable");
            Assert.Equal(0, Run(chmod, "+a", "everyone allow list,search,readattr", readable));
            Assert.False(context.IsWritableByOthers(readable));

            // Everyone may add entries, although the mode says rwx------.
            var writable = Private("writable");
            Assert.Equal(0, Run(chmod, "+a", "everyone allow add_file,add_subdirectory", writable));
            Assert.True(context.IsWritableByOthers(writable));
            Assert.True(context.IsWritableByOthers(Path.Combine(writable, "not-created-yet")));
        }
        finally
        {
            Run(chmod, "-R", "-N", privateBase); // "deny delete" would also stop the cleanup
            Directory.Delete(privateBase, recursive: true);
        }

        static int Run(string file, params string[] arguments)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) { RedirectStandardError = true })!;
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    [Fact]
    public void IsWritableByOthers_OnWindows_WalksPathsThatNameAVolumeByGuid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // volume GUID paths
        }

        // This is the form a mounted volume resolves to. The same directories
        // must give the same answers when they are reached that way.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var drive = Path.GetPathRoot(profile)!;
        using var mountvol = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "mountvol.exe"), [drive, "/L"]) { RedirectStandardOutput = true })!;
        var volume = mountvol.StandardOutput.ReadToEnd().Trim();
        mountvol.WaitForExit();
        Assert.StartsWith(@"\\?\Volume{", volume);

        var context = new SystemEnvironmentContext();
        var root = Directory.CreateDirectory(Path.Combine(profile, ".dotver-test-" + Guid.NewGuid().ToString("N")));
        try
        {
            var byGuid = Path.Combine(volume, root.FullName[drive.Length..]);
            Assert.False(context.IsWritableByOthers(Path.Combine(byGuid, "home")));

            var open = root.CreateSubdirectory("open");
            GrantLocalUsers(open, System.Security.AccessControl.FileSystemRights.Modify,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit);
            Assert.True(context.IsWritableByOthers(Path.Combine(byGuid, "open", "home")));
        }
        finally
        {
            root.Delete(recursive: true);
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
    public void IsWritableByOthers_OnWindows_ExaminesLinksAndWhereTheyReallyLead()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // ACLs only
        }

        var context = new SystemEnvironmentContext();
        var root = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotver-test-" + Guid.NewGuid().ToString("N")));
        try
        {
            var real = root.CreateSubdirectory("real");
            var plain = Path.Combine(root.FullName, "plain");
            if (!SymlinkSupport.TryCreateDirectory(plain, real.FullName))
            {
                return; // creating links needs Developer Mode or elevation
            }

            // A link between two private places changes nothing.
            Assert.False(context.IsWritableByOthers(Path.Combine(plain, "home")));

            // The link is an object with permissions of its own. Whoever may
            // rewrite its attributes can point it somewhere else, although
            // neither the directory it is in nor its target grant them anything.
            var retargetable = new DirectoryInfo(Path.Combine(root.FullName, "retargetable"));
            Directory.CreateSymbolicLink(retargetable.FullName, real.FullName);
            GrantLocalUsers(retargetable, System.Security.AccessControl.FileSystemRights.WriteAttributes, System.Security.AccessControl.InheritanceFlags.None);
            Assert.True(context.IsWritableByOthers(Path.Combine(retargetable.FullName, "home")));
            // The entry went onto the link, not onto what it points at.
            Assert.False(context.IsWritableByOthers(Path.Combine(real.FullName, "home")));

            // A relative link is resolved from where its parent REALLY is, and
            // ".." is a real step up from there. `via` leads to phys\y, and
            // phys\y\up points at "..\w\deep": Windows ends in phys\w\deep,
            // inside a phys\w that every local user may modify. Read as text,
            // the same link is root\w\deep, which does not exist.
            var phys = root.CreateSubdirectory("phys");
            var y = phys.CreateSubdirectory("y");
            var w = phys.CreateSubdirectory("w");
            GrantLocalUsers(w, System.Security.AccessControl.FileSystemRights.Modify,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit);
            var deep = w.CreateSubdirectory("deep");
            var ownerOnly = new System.Security.AccessControl.DirectorySecurity();
            ownerOnly.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            ownerOnly.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            deep.SetAccessControl(ownerOnly);
            Directory.CreateSymbolicLink(Path.Combine(y.FullName, "up"), Path.Combine("..", "w", "deep"));
            var via = Path.Combine(root.FullName, "via");
            Directory.CreateSymbolicLink(via, y.FullName);
            Assert.True(context.IsWritableByOthers(Path.Combine(via, "up", "home")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void GrantLocalUsers(
        DirectoryInfo directory,
        System.Security.AccessControl.FileSystemRights rights,
        System.Security.AccessControl.InheritanceFlags inheritance)
    {
        var security = directory.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
            rights,
            inheritance,
            System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Allow));
        directory.SetAccessControl(security);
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
