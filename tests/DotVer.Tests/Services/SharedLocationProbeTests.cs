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
}
