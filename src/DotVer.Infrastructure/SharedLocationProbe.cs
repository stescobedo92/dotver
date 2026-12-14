using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DotVer.Infrastructure;

/// <summary>
/// Answers one question: can a user other than the current one change what is
/// stored at a path, now or once it is created? dotver asks it before wiring a
/// directory into PATH and shell profiles, because every later shell runs what
/// that directory holds.
///
/// The path is examined together with every ancestor, and so is the real
/// location behind every symbolic link on the way (a link in a private
/// directory can lead into a shared one). Anything that cannot be inspected
/// counts as shared.
/// </summary>
internal static partial class SharedLocationProbe
{
    private const int MaxComponents = 512;

    public static bool IsWritableByOthers(string path)
    {
        try
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var seen = new HashSet<string>(comparer);
            var pending = new Queue<string>();
            pending.Enqueue(Path.GetFullPath(path));
            var components = 0;

            while (pending.Count > 0)
            {
                // The first existing component of a chain is the directory itself,
                // or the one it will be created in: what it grants is what the
                // path gets. Above it, only the power to replace a child matters.
                var isLeaf = true;
                for (var current = new DirectoryInfo(pending.Dequeue()); current is not null; current = current.Parent)
                {
                    if (++components > MaxComponents)
                    {
                        return true;
                    }

                    if (!seen.Add(current.FullName))
                    {
                        break; // the rest of this chain was already examined
                    }

                    if (current.LinkTarget is not null)
                    {
                        // Follow the link as well, ONE hop at a time: its target is
                        // where the data really lives, and a link in the middle of a
                        // chain sits in a directory that has to be examined too.
                        // Cycles end at the `seen` set and the component budget.
                        var target = current.ResolveLinkTarget(returnFinalTarget: false)
                            ?? throw new IOException("Unresolvable link.");
                        pending.Enqueue(target.FullName);
                    }

                    if (!current.Exists)
                    {
                        continue;
                    }

                    bool open;
                    if (OperatingSystem.IsWindows())
                    {
                        open = WindowsGrantsOthers(current, isLeaf);
                    }
                    else
                    {
                        open = UnixGrantsOthers(current.FullName);
                    }

                    if (open)
                    {
                        return true;
                    }

                    isLeaf = false;
                }
            }

            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or System.Security.SecurityException or InvalidOperationException or NotSupportedException)
        {
            // Cannot tell: a location that could not be inspected is not persisted.
            return true;
        }
    }

    // ------------------------------------------------------------------ Unix

    // The same rule OpenSSH applies to a home directory (StrictModes): every
    // component belongs to the user or to root, and nobody else can write to it.
    [UnsupportedOSPlatform("windows")]
    private static bool UnixGrantsOthers(string directory)
    {
        var mode = File.GetUnixFileMode(directory);
        if ((mode & UnixFileMode.OtherWrite) != 0)
        {
            return true;
        }

        if (TryGetOwner(directory) is not { } owner)
        {
            // An older libc without statx: ownership cannot be read, so the one
            // thing that needs it (whose group this is) is answered strictly.
            return (mode & UnixFileMode.GroupWrite) != 0;
        }

        var user = geteuid();
        if (owner.Uid != 0 && owner.Uid != user)
        {
            return true;
        }

        // Group write is harmless only for the user's own private group
        // (the gid == uid convention); any other group has other members.
        return (mode & UnixFileMode.GroupWrite) != 0 && !(owner.Gid == getegid() && owner.Gid == user);
    }

    private static (uint Uid, uint Gid)? TryGetOwner(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // struct statx has one layout on every Linux architecture:
                // stx_uid is a u32 at offset 20, stx_gid a u32 at offset 24.
                const int atFdCwd = -100;
                const uint statxUidAndGid = 0x0008 | 0x0010;
                var statx = new byte[256];
                return LinuxStatx(atFdCwd, path, 0, statxUidAndGid, statx) == 0
                    ? (BitConverter.ToUInt32(statx, 20), BitConverter.ToUInt32(statx, 24))
                    : throw new IOException("Could not read the owner of a directory.");
            }

            if (OperatingSystem.IsMacOS())
            {
                // INODE64 struct stat: st_uid is a u32 at offset 16, st_gid at 20.
                // x64 needs the $INODE64 symbol explicitly; arm64 only ships that layout.
                var stat = new byte[144];
                var result = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => MacInode64Stat(path, stat),
                    Architecture.Arm64 => MacStat(path, stat),
                    _ => -1
                };
                return result == 0
                    ? (BitConverter.ToUInt32(stat, 16), BitConverter.ToUInt32(stat, 20))
                    : throw new IOException("Could not read the owner of a directory.");
            }
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            // The symbol does not exist in this libc: reported as "unknown".
            // A call that exists and fails is an IOException (shared).
            return null;
        }

        // Neither Linux nor macOS: nothing here knows this platform's layout.
        throw new IOException("Directory ownership cannot be read on this platform.");
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinuxStatx(int directoryFd, string pathname, int flags, uint mask, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "stat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MacStat(string pathname, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "stat$INODE64", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MacInode64Stat(string pathname, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint geteuid();

    [LibraryImport("libc", EntryPoint = "getegid")]
    private static partial uint getegid();

    // --------------------------------------------------------------- Windows

    // GENERIC_ALL and GENERIC_WRITE are stored unmapped in inherit-only entries.
    private const int GenericAllOrWrite = 0x10000000 | 0x40000000;

    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    [SupportedOSPlatform("windows")]
    private static bool WindowsGrantsOthers(DirectoryInfo directory, bool isLeaf)
    {
        // Rights that change what a directory holds.
        const FileSystemRights ContentRights =
            FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

        // Rights on an ancestor that let someone swap out a component of the
        // path: delete or rename its children, or the ancestor itself (every
        // component is in turn a child of the one above it).
        const FileSystemRights ReplaceChildRights =
            FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

        var security = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        using var identity = WindowsIdentity.GetCurrent();

        // The owner can rewrite the ACL at any time, whatever it says now.
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !IsTrustedPrincipal(owner, identity.User))
        {
            return true;
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow ||
                IsTrustedGrantee((SecurityIdentifier)rule.IdentityReference, identity.User))
            {
                continue;
            }

            var rights = rule.FileSystemRights;
            if (((int)rights & GenericAllOrWrite) != 0)
            {
                rights |= ContentRights;
            }

            if (isLeaf)
            {
                // Entries that apply to this directory, and inherit-only ones
                // that will apply to whatever is created in it.
                if ((rights & ContentRights) != 0)
                {
                    return true;
                }
            }
            else if ((rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 && (rights & ReplaceChildRights) != 0)
            {
                return true;
            }
        }

        return false;
    }

    // The user and the principals that already control the whole machine.
    [SupportedOSPlatform("windows")]
    private static bool IsTrustedPrincipal(SecurityIdentifier sid, SecurityIdentifier? currentUser) =>
        (currentUser is not null && sid.Equals(currentUser)) ||
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        string.Equals(sid.Value, TrustedInstallerSid, StringComparison.Ordinal);

    // In an access entry, CREATOR OWNER / OWNER RIGHTS stand for the owner of
    // the object, and the owner is checked separately. They are placeholders,
    // never an owner themselves.
    [SupportedOSPlatform("windows")]
    private static bool IsTrustedGrantee(SecurityIdentifier sid, SecurityIdentifier? currentUser) =>
        IsTrustedPrincipal(sid, currentUser) ||
        sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid) ||
        sid.IsWellKnown(WellKnownSidType.WinCreatorOwnerRightsSid);
}
