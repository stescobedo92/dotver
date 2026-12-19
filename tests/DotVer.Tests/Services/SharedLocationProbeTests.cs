using DotVer.Infrastructure;

namespace DotVer.Tests;

/// <summary>
/// The decision the probe takes for one Unix directory, without a file system:
/// the same rules run on every platform the suite runs on.
/// </summary>
public sealed class SharedLocationProbeTests
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode WorldReadable =
        OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode GroupWritable =
        OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;

    [Fact]
    public void UnixDirectory_OwnedByTheUserOrByRoot_IsPrivate()
    {
        Assert.False(SharedLocationProbe.IsSharedUnixDirectory(OwnerOnly, (1000, 1000), user: 1000, group: 1000));
        Assert.False(SharedLocationProbe.IsSharedUnixDirectory(WorldReadable, (0, 0), user: 1000, group: 1000));
    }

    [Fact]
    public void UnixDirectory_WhoseOwnerCannotBeRead_IsShared()
    {
        // The owner can change the mode at any time. Without knowing who that
        // is, "nobody else can write here" cannot be claimed, whatever the
        // mode says today.
        Assert.True(SharedLocationProbe.IsSharedUnixDirectory(OwnerOnly, owner: null, user: 1000, group: 1000));
    }

    [Fact]
    public void UnixDirectory_OwnedBySomeoneElse_IsShared()
    {
        Assert.True(SharedLocationProbe.IsSharedUnixDirectory(OwnerOnly, (1001, 1001), user: 1000, group: 1000));
    }

    [Fact]
    public void UnixDirectory_WritableByEveryone_IsShared()
    {
        Assert.True(SharedLocationProbe.IsSharedUnixDirectory(OwnerOnly | UnixFileMode.OtherWrite, (1000, 1000), user: 1000, group: 1000));
    }

    [Fact]
    public void UnixDirectory_WritableByAGroup_IsPrivateOnlyForTheUsersOwnGroup()
    {
        // The gid == uid convention: a group whose only member is the user.
        Assert.False(SharedLocationProbe.IsSharedUnixDirectory(GroupWritable, (1000, 1000), user: 1000, group: 1000));

        // A group with other members ("users", "staff"), even as the user's primary group.
        Assert.True(SharedLocationProbe.IsSharedUnixDirectory(GroupWritable, (1000, 100), user: 1000, group: 100));

        // Root's group is not this user's.
        Assert.True(SharedLocationProbe.IsSharedUnixDirectory(GroupWritable, (0, 0), user: 1000, group: 1000));
    }

    // The on-disk form of a POSIX ACL (the system.posix_acl_* attributes):
    // a little-endian version word, then { tag, permissions, id } per entry.
    private const ushort UserObj = 0x01, NamedUser = 0x02, GroupObj = 0x04, NamedGroup = 0x08, Mask = 0x10, Other = 0x20;
    private const ushort ReadExecute = 5, All = 7;
    private const uint NoId = 0xFFFFFFFF;

    private static byte[] Acl(params (ushort Tag, ushort Permissions, uint Id)[] entries)
    {
        var bytes = new byte[4 + (8 * entries.Length)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, 2);
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = bytes.AsSpan(4 + (8 * index));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(entry, entries[index].Tag);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], entries[index].Permissions);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], entries[index].Id);
        }

        return bytes;
    }

    [Fact]
    public void PosixAcl_ThatLetsAnotherAccountWrite_IsShared()
    {
        // setfacl -m u:1001:rwx: the mode shows rwxrwx---, and with a private
        // owning group that looks like nobody else can write.
        var namedUser = Acl((UserObj, All, NoId), (NamedUser, All, 1001), (GroupObj, ReadExecute, NoId), (Mask, All, NoId), (Other, 0, NoId));
        Assert.True(SharedLocationProbe.PosixAclGrantsOthersWrite(namedUser, owningGroup: 1000, user: 1000, group: 1000));

        var namedGroup = Acl((UserObj, All, NoId), (GroupObj, ReadExecute, NoId), (NamedGroup, All, 2000), (Mask, All, NoId), (Other, 0, NoId));
        Assert.True(SharedLocationProbe.PosixAclGrantsOthersWrite(namedGroup, owningGroup: 1000, user: 1000, group: 1000));

        var everyone = Acl((UserObj, All, NoId), (GroupObj, ReadExecute, NoId), (Other, All, NoId));
        Assert.True(SharedLocationProbe.PosixAclGrantsOthersWrite(everyone, owningGroup: 1000, user: 1000, group: 1000));

        var owningGroupOfOthers = Acl((UserObj, All, NoId), (GroupObj, All, NoId), (Mask, All, NoId), (Other, 0, NoId));
        Assert.True(SharedLocationProbe.PosixAclGrantsOthersWrite(owningGroupOfOthers, owningGroup: 100, user: 1000, group: 100));
    }

    [Fact]
    public void PosixAcl_ThatOnlyLetsOthersRead_IsPrivate()
    {
        // A backup agent that may read: no reason to call the directory shared.
        var readOnly = Acl((UserObj, All, NoId), (NamedUser, ReadExecute, 1001), (GroupObj, ReadExecute, NoId), (Mask, ReadExecute, NoId), (Other, 0, NoId));
        Assert.False(SharedLocationProbe.PosixAclGrantsOthersWrite(readOnly, owningGroup: 1000, user: 1000, group: 1000));

        // The mask caps named entries: rwx capped to r-x writes nothing.
        var masked = Acl((UserObj, All, NoId), (NamedUser, All, 1001), (GroupObj, ReadExecute, NoId), (Mask, ReadExecute, NoId), (Other, 0, NoId));
        Assert.False(SharedLocationProbe.PosixAclGrantsOthersWrite(masked, owningGroup: 1000, user: 1000, group: 1000));

        // Entries for the user, for root, and for the user's own private group.
        var own = Acl((UserObj, All, NoId), (NamedUser, All, 1000), (NamedUser, All, 0), (GroupObj, All, NoId), (NamedGroup, All, 1000), (Mask, All, NoId), (Other, 0, NoId));
        Assert.False(SharedLocationProbe.PosixAclGrantsOthersWrite(own, owningGroup: 1000, user: 1000, group: 1000));
    }

    [Fact]
    public void PosixAcl_InAFormThisCodeDoesNotKnow_IsShared()
    {
        Assert.True(SharedLocationProbe.PosixAclGrantsOthersWrite([], owningGroup: 1000, user: 1000, group: 1000));
        Assert.True(SharedLocationProbe.PosixAclGrantsOthersWrite([3, 0, 0, 0], owningGroup: 1000, user: 1000, group: 1000));
        Assert.True(SharedLocationProbe.PosixAclGrantsOthersWrite([2, 0, 0, 0, 1, 0, 7], owningGroup: 1000, user: 1000, group: 1000));
    }

    // An NFSv4 ACL as the system.nfs4_acl attribute holds it: big-endian, a
    // count, then { type, flags, access mask, who } per entry, the who string
    // padded to four bytes.
    private const uint Allow = 0, Deny = 1;
    private const uint ListAndSearch = 0x1 | 0x20 | 0x80 | 0x20000 | 0x100000;
    private const uint AddFile = 0x2, AddSubdirectory = 0x4, WriteAcl = 0x40000;
    private const uint Everything = 0x1601FF;

    private static byte[] Nfs4Acl(params (uint Type, uint Flags, uint Mask, string Who)[] entries)
    {
        using var stream = new MemoryStream();
        Word((uint)entries.Length);
        foreach (var (type, flags, mask, who) in entries)
        {
            var name = System.Text.Encoding.UTF8.GetBytes(who);
            Word(type);
            Word(flags);
            Word(mask);
            Word((uint)name.Length);
            stream.Write(name);
            stream.Write(new byte[(4 - (name.Length % 4)) % 4]);
        }

        return stream.ToArray();

        void Word(uint value)
        {
            Span<byte> word = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(word, value);
            stream.Write(word);
        }
    }

    [Fact]
    public void Nfs4Acl_ThatMirrorsAPrivateMode_IsPrivate()
    {
        // What an NFS server reports for rwxr-xr-x: there is always an ACL.
        var mirrored = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0x40, ListAndSearch, "GROUP@"), (Allow, 0, ListAndSearch, "EVERYONE@"));
        Assert.False(SharedLocationProbe.Nfs4AclGrantsOthersWrite(mirrored, owningGroup: 100, user: 1000, group: 100));

        // Entries that deny take nothing away from this question.
        var denied = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Deny, 0, AddFile | AddSubdirectory, "EVERYONE@"));
        Assert.False(SharedLocationProbe.Nfs4AclGrantsOthersWrite(denied, owningGroup: 100, user: 1000, group: 100));

        // The user's own private group, and the user by number.
        var own = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0x40, Everything, "GROUP@"), (Allow, 0, Everything, "1000"));
        Assert.False(SharedLocationProbe.Nfs4AclGrantsOthersWrite(own, owningGroup: 1000, user: 1000, group: 1000));
    }

    [Fact]
    public void Nfs4Acl_ThatLetsOthersWrite_IsShared()
    {
        var everyone = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0, ListAndSearch | AddFile, "EVERYONE@"));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite(everyone, owningGroup: 1000, user: 1000, group: 1000));

        var someoneElse = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0, AddSubdirectory, "alice@example.org"));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite(someoneElse, owningGroup: 1000, user: 1000, group: 1000));

        var mayRewriteTheAcl = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0, ListAndSearch | WriteAcl, "1001"));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite(mayRewriteTheAcl, owningGroup: 1000, user: 1000, group: 1000));

        var sharedGroup = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0x40, Everything, "GROUP@"));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite(sharedGroup, owningGroup: 100, user: 1000, group: 100));

        // A group that happens to have the user's number is still a group.
        var groupByNumber = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0x40, Everything, "1000"));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite(groupByNumber, owningGroup: 100, user: 1000, group: 100));
    }

    [Fact]
    public void Nfs4Acl_InAFormThisCodeDoesNotKnow_IsShared()
    {
        var valid = Nfs4Acl((Allow, 0, Everything, "OWNER@"));

        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite([], owningGroup: 1000, user: 1000, group: 1000));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite(valid.AsSpan(0, valid.Length - 2), owningGroup: 1000, user: 1000, group: 1000));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite([.. valid, 0, 0, 0, 0], owningGroup: 1000, user: 1000, group: 1000));
        Assert.True(SharedLocationProbe.Nfs4AclGrantsOthersWrite([0, 0, 0, 2, .. valid.AsSpan(4)], owningGroup: 1000, user: 1000, group: 1000));
    }

    private const int NoSuchAttribute = 61, NotSupported = 95, AccessDenied = 13;

    [Fact]
    public void AclAttributes_WhenThereAreNone_ArePrivate()
    {
        Assert.False(SharedLocationProbe.LinuxAclAttributesGrantOthersWrite(_ => (null, NoSuchAttribute), owningGroup: 1000, user: 1000, group: 1000));
        Assert.False(SharedLocationProbe.LinuxAclAttributesGrantOthersWrite(_ => (null, NotSupported), owningGroup: 1000, user: 1000, group: 1000));
    }

    [Fact]
    public void AclAttributes_OfAFileSystemWithoutPosixAcls_AreStillRead()
    {
        // NFSv4 answers "not supported" for the POSIX attributes and keeps its
        // own. "Not supported" for one kind of ACL says nothing about the others.
        var open = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0, AddFile, "EVERYONE@"));
        var closed = Nfs4Acl((Allow, 0, Everything, "OWNER@"), (Allow, 0, ListAndSearch, "EVERYONE@"));

        Assert.True(SharedLocationProbe.LinuxAclAttributesGrantOthersWrite(
            name => name == "system.nfs4_acl" ? (open, 0) : (null, NotSupported), owningGroup: 1000, user: 1000, group: 1000));
        Assert.False(SharedLocationProbe.LinuxAclAttributesGrantOthersWrite(
            name => name == "system.nfs4_acl" ? (closed, 0) : (null, NotSupported), owningGroup: 1000, user: 1000, group: 1000));
    }

    [Theory]
    [InlineData("system.cifs_acl")]
    [InlineData("system.smb3_acl")]
    [InlineData("system.richacl")]
    public void AclAttributes_InAFormThatIsNotRead_AreShared(string attribute)
    {
        // Something decides access here that this code cannot interpret.
        Assert.True(SharedLocationProbe.LinuxAclAttributesGrantOthersWrite(
            name => name == attribute ? (new byte[] { 1 }, 0) : (null, NotSupported), owningGroup: 1000, user: 1000, group: 1000));
    }

    [Fact]
    public void AclAttributes_ThatCannotBeRead_AreShared()
    {
        Assert.True(SharedLocationProbe.LinuxAclAttributesGrantOthersWrite(
            name => name == "system.posix_acl_default" ? (null, AccessDenied) : (null, NoSuchAttribute), owningGroup: 1000, user: 1000, group: 1000));
    }

    [Fact]
    public void WindowsMountedVolume_IsFollowedToTheRootOfThatVolume()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // volume mount points
        }

        // A folder another volume is mounted on reports the volume by GUID.
        // It leads to that volume's root directory, whose permissions are the
        // ones that count; the folder underneath only holds the mount point.
        var (root, remainder) = SharedLocationProbe.SplitLinkTarget(@"Volume{0f3a9c1e-7b2d-4c55-9a10-6f2e8d4b1c33}\", @"C:\mnt");

        Assert.Equal(@"\\?\Volume{0f3a9c1e-7b2d-4c55-9a10-6f2e8d4b1c33}\", root);
        Assert.Equal(string.Empty, remainder.Trim('\\'));
    }

    [Fact]
    public void LinuxOwner_IsAlsoReadWithoutTheLibcWrapper()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // the statx system call is Linux only
        }

        // musl before 1.2.5 and glibc before 2.28 have no statx() function; the
        // system call behind it is older than both and gives the same answer.
        var directory = Directory.CreateTempSubdirectory("dotver-owner-");
        try
        {
            var throughLibc = SharedLocationProbe.ReadOwner(directory.FullName);
            var throughSystemCall = SharedLocationProbe.ReadLinuxOwnerWithSystemCall(directory.FullName);

            Assert.NotNull(throughLibc);
            Assert.Equal(throughLibc, throughSystemCall);
            Assert.Equal(uint.Parse(Run("/usr/bin/id", "-u")), throughSystemCall!.Value.Uid);
            Assert.Equal(uint.Parse(Run("/usr/bin/id", "-g")), throughSystemCall.Value.Gid);
        }
        finally
        {
            directory.Delete();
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
    public void Follow_StepsUpFromPhysicalLinkTarget_NotLexically()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var realNested = Directory.CreateDirectory(Path.Combine(sandbox.Root, "real", "nested")).FullName;
        var realLeaf = Directory.CreateDirectory(Path.Combine(sandbox.Root, "real", "leaf")).FullName;
        var link = Path.Combine(sandbox.Root, "link");
        if (!SymlinkSupport.TryCreateDirectory(link, realNested))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        // Lexically `link/../leaf` would look like `<sandbox>/leaf`, skipping `real`.
        var route = SharedLocationProbe.Follow(Path.Combine(sandbox.Root, "link", "..", "leaf"));

        Assert.NotNull(route);
        Assert.Contains(route!.Links, candidate => candidate.EndsWith("link", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(route.Directories, dir => dir.EndsWith(Path.Combine("real", "nested"), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(route.Directories, dir => dir.EndsWith(Path.Combine("real", "leaf"), StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith(Path.Combine("real", "leaf"), route.Destination, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(realLeaf));
    }

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"\\?\C:\", true)]
    [InlineData(@"\\?\Volume{0f3a9c1e-7b2d-4c55-9a10-6f2e8d4b1c33}\", true)]
    [InlineData(@"\\server\share", false)]
    [InlineData(@"\\?\UNC\server\share", false)]
    [InlineData(@"\\.\pipe", false)]
    [InlineData(@"\\?\Volume{not-a-guid}\", false)]
    public void IsLocalWindowsRoot_RejectsUncAndDevicePaths_AndAcceptsDriveAndVolumeGuid(string root, bool expected)
    {
        Assert.Equal(expected, SharedLocationProbe.IsLocalWindowsRoot(root));
    }

    [Fact]
    public void WindowsUncPath_IsAlwaysReportedAsShared()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(SharedLocationProbe.IsWritableByOthers(@"\\server.invalid\share\dotver"));
    }

    [Fact]
    public void IsPrivateGroupInTables_VerifiesExclusiveMembershipAndFailsClosed()
    {
        const string privatePasswd = "alice:x:1000:1000:Alice:/home/alice:/bin/bash\nbob:x:1001:1001:Bob:/home/bob:/bin/bash\n";
        const string privateGroup = "alice:x:1000:\nbob:x:1001:\n";
        Assert.True(SharedLocationProbe.IsPrivateGroupInTables(1000, 1000, privatePasswd, privateGroup));

        const string sharedPrimaryPasswd = "alice:x:1000:1000::/home/alice:/bin/bash\nbob:x:1001:1000::/home/bob:/bin/bash\n";
        Assert.False(SharedLocationProbe.IsPrivateGroupInTables(1000, 1000, sharedPrimaryPasswd, privateGroup));

        const string extraMemberGroup = "alice:x:1000:bob\n";
        Assert.False(SharedLocationProbe.IsPrivateGroupInTables(1000, 1000, privatePasswd, extraMemberGroup));

        // External directory user (not in /etc/passwd) or unreadable tables fail closed.
        Assert.False(SharedLocationProbe.IsPrivateGroupInTables(2000, 2000, privatePasswd, privateGroup));
        Assert.False(SharedLocationProbe.IsPrivateGroupInTables(1000, 1000, null, privateGroup));
        Assert.False(SharedLocationProbe.IsPrivateGroupInTables(1000, 1000, privatePasswd, null));

        // When group exclusivity is not proven, GroupWrite is treated as shared even if gid == uid.
        Assert.True(SharedLocationProbe.IsSharedUnixDirectory(GroupWritable, (1000, 1000), user: 1000, group: 1000, userGroupIsPrivate: false));
    }
}
