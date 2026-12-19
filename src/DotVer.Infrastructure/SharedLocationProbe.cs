using System.Buffers.Binary;
using System.Globalization;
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
/// The path is walked the way the system walks it: component by component from
/// the root, replacing every link with its target at the place the walk has
/// really reached, so ".." steps up from the physical directory and not from
/// the text of the path. Every directory entered on the way is examined (owner,
/// mode and ACLs on Unix; owner and access control list on Windows), and on
/// Windows so is every link, which is an object with permissions of its own.
/// Anything that cannot be inspected counts as shared.
/// </summary>
internal static partial class SharedLocationProbe
{
    // The Linux kernel gives up after 40 links in one path (ELOOP); so does this.
    private const int MaxLinks = 40;

    private const int MaxSteps = 4096;

    public static bool IsWritableByOthers(string path)
    {
        try
        {
            if (Follow(path) is not { } route)
            {
                return true; // more links than any real path has
            }

            if (OperatingSystem.IsWindows())
            {
                return WindowsRouteIsShared(route);
            }
            else
            {
                return UnixRouteIsShared(route);
            }
        }
        catch (Exception)
        {
            // Cannot tell: a location that could not be inspected is not persisted.
            return true;
        }
    }

    // ------------------------------------------------------------- The route

    /// <summary>
    /// What the system goes through to reach a path: the directories it really
    /// enters (those that exist), the links it reads, and where it ends up.
    /// </summary>
    internal sealed record Route(IReadOnlyList<string> Directories, IReadOnlyList<string> Links, string Destination);

    /// <summary>Null when the path holds more links than <see cref="MaxLinks"/> (a loop).</summary>
    internal static Route? Follow(string path)
    {
        var (root, remainder) = AnchorPath(path);
        var directories = new List<string>();
        var entered = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var links = new List<string>();
        var pending = new Stack<string>();
        Push(pending, remainder);

        var physical = root;
        Enter(root);

        for (var steps = 0; pending.TryPop(out var name); steps++)
        {
            if (steps == MaxSteps)
            {
                return null;
            }

            if (name == ".")
            {
                continue;
            }

            if (name == "..")
            {
                // One real step up from where the walk is, which is what the
                // system does with a ".." it finds inside a link target.
                physical = Path.GetDirectoryName(physical) ?? physical;
                continue;
            }

            var candidate = Path.Combine(physical, name);
            var target = new DirectoryInfo(candidate).LinkTarget;
            if (target is null)
            {
                physical = candidate;
                if (Exists(candidate))
                {
                    Enter(candidate);
                }

                continue;
            }

            if (links.Count == MaxLinks)
            {
                return null;
            }

            links.Add(candidate);
            var (targetRoot, rest) = SplitLinkTarget(target, physical);
            if (targetRoot is not null)
            {
                physical = targetRoot;
                Enter(targetRoot);
            }

            // The target is not trusted to be normalized: its own components
            // (links and ".." included) are walked like any others.
            Push(pending, rest);
        }

        return new Route(directories, links, physical);

        void Enter(string directory)
        {
            if (entered.Add(directory))
            {
                directories.Add(directory);
            }
        }
    }

    private static void Push(Stack<string> pending, string path)
    {
        var names = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var index = names.Length - 1; index >= 0; index--)
        {
            pending.Push(names[index]);
        }
    }

    // "It is not there" is the only harmless reason for not seeing a directory.
    // Access denied, or a file where a directory should be, is an error.
    private static bool Exists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
            {
                throw new IOException("A file is in the way.");
            }

            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    // Anchors relative paths against cwd without lexically collapsing `..`
    // before links are walked, and rejects Windows UNC/device roots.
    private static (string Root, string Remainder) AnchorPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new IOException("Not an absolute path.");
        }

        if (!OperatingSystem.IsWindows())
        {
            var anchoredUnix = path.StartsWith('/')
                ? path
                : Directory.GetCurrentDirectory().TrimEnd('/') + "/" + path;
            return ("/", anchoredUnix[1..]);
        }

        var candidate = path.Replace('/', '\\');
        string anchored;
        if (Path.IsPathFullyQualified(candidate))
        {
            anchored = candidate;
        }
        else if (candidate[0] == '\\')
        {
            var currentRoot = Path.GetPathRoot(Directory.GetCurrentDirectory())
                ?? throw new IOException("Not an absolute path.");
            anchored = currentRoot.TrimEnd('\\') + candidate;
        }
        else if (!string.IsNullOrEmpty(Path.GetPathRoot(candidate)))
        {
            throw new IOException("Unsupported drive-relative path.");
        }
        else
        {
            anchored = Directory.GetCurrentDirectory().TrimEnd('\\') + "\\" + candidate;
        }

        var root = Path.GetPathRoot(anchored);
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(anchored))
        {
            throw new IOException("Not an absolute path.");
        }

        if (!IsLocalWindowsRoot(root))
        {
            throw new IOException("Network or device paths cannot be verified as private.");
        }

        return (root, anchored[root.Length..]);
    }

    internal static bool IsLocalWindowsRoot(string root)
    {
        if (root.Length == 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\')
        {
            return true;
        }

        if (root.Length == 7 && root.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            char.IsAsciiLetter(root[4]) && root[5] == ':' && root[6] == '\\')
        {
            return true;
        }

        // \\?\Volume{<guid>}\
        return root.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) &&
               root.EndsWith(@"}\", StringComparison.Ordinal) &&
               root.Length == 49 &&
               Guid.TryParse(root.AsSpan(11, 36), out _);
    }

    // Root is null for a relative target, which continues from where the walk is.
    internal static (string? Root, string Remainder) SplitLinkTarget(string target, string from)
    {
        if (!OperatingSystem.IsWindows())
        {
            return target.StartsWith('/') ? ("/", target) : (null, target);
        }

        if (target.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
        {
            // What a folder with another volume mounted on it reports. It leads
            // to the root directory of that volume, and that is the directory
            // whose permissions count: the folder itself only holds the mount.
            target = @"\\?\" + target;
        }

        var normalized = target.Replace('/', '\\');
        if (Path.IsPathFullyQualified(normalized))
        {
            var root = Path.GetPathRoot(normalized)!;
            if (!IsLocalWindowsRoot(root))
            {
                throw new IOException("Network or device link targets cannot be verified as private.");
            }

            return (root, normalized[root.Length..]);
        }

        if (normalized.Length > 0 && normalized[0] == '\\')
        {
            // "\dir": the root of the volume the walk is on.
            return (Path.GetPathRoot(from), normalized);
        }

        if (!string.IsNullOrEmpty(Path.GetPathRoot(normalized)))
        {
            // "C:dir" depends on a per-drive current directory nobody can vouch for.
            throw new IOException("Unsupported link target.");
        }

        return (null, normalized);
    }

    // ------------------------------------------------------------------ Unix

    [UnsupportedOSPlatform("windows")]
    private static bool UnixRouteIsShared(Route route)
    {
        // Links themselves are not examined: replacing one takes write access
        // to the directory it is in, and that directory is on the route.
        var user = geteuid();
        var group = getegid();
        var userGroupIsPrivate = user == group &&
                                 IsPrivateGroupInTables(user, group, TryReadText("/etc/passwd"), TryReadText("/etc/group"));
        foreach (var directory in route.Directories)
        {
            var owner = ReadOwner(directory);
            if (IsSharedUnixDirectory(File.GetUnixFileMode(directory), owner, user, group, userGroupIsPrivate))
            {
                return true;
            }

            // An ACL grants what the mode bits do not show.
            if (OperatingSystem.IsLinux())
            {
                if (LinuxAclsGrantOthersWrite(directory, owner!.Value.Gid, user, group, userGroupIsPrivate))
                {
                    return true;
                }
            }
            else if (OperatingSystem.IsMacOS() && MacAclGrantsOthersWrite(directory))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Confirms from local account tables that <paramref name="group"/> is
    /// exclusive to <paramref name="user"/> (no other primary users in passwd,
    /// no other members in group, and the user is actually defined locally).
    /// Fails closed when the user or tables cannot be inspected.
    /// </summary>
    internal static bool IsPrivateGroupInTables(uint user, uint group, string? passwdContent, string? groupContent)
    {
        if (user != group || passwdContent is null || groupContent is null)
        {
            return false;
        }

        var ownUserNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in passwdContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var fields = line.Split(':');
            if (fields.Length < 4 ||
                !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var entryUid) ||
                !uint.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var entryGid))
            {
                return false;
            }

            if (entryUid == user)
            {
                if (string.IsNullOrEmpty(fields[0]))
                {
                    return false;
                }

                ownUserNames.Add(fields[0]);
            }
            else if (entryGid == group)
            {
                return false;
            }
        }

        if (ownUserNames.Count == 0)
        {
            return false;
        }

        foreach (var rawLine in groupContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var fields = line.Split(':');
            if (fields.Length < 4 ||
                !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var entryGid))
            {
                return false;
            }

            if (entryGid != group)
            {
                continue;
            }

            foreach (var member in fields[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!ownUserNames.Contains(member))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool LinuxAclsGrantOthersWrite(string directory, uint owningGroup, uint user, uint group, bool userGroupIsPrivate = true)
    {
        var buffer = new byte[64 * 1024];
        return LinuxAclAttributesGrantOthersWrite(
            attribute =>
            {
                var length = LinuxGetExtendedAttribute(directory, attribute, buffer, (nuint)buffer.Length);
                return length < 0 ? (null, Marshal.GetLastPInvokeError()) : (buffer[..(int)length], 0);
            },
            owningGroup,
            user,
            group,
            userGroupIsPrivate);
    }

    /// <summary>
    /// Goes through every kind of ACL a Linux file system may keep for a
    /// directory, by the attribute that holds it. <paramref name="read"/>
    /// returns the attribute's value, or null and the errno of the failure.
    /// </summary>
    internal static bool LinuxAclAttributesGrantOthersWrite(
        Func<string, (byte[]? Value, int Error)> read, uint owningGroup, uint user, uint group, bool userGroupIsPrivate = true)
    {
        const int noSuchAttribute = 61;   // ENODATA: there is no such ACL
        const int notSupported = 95;      // ENOTSUP: this file system does not keep that kind

        // The POSIX access ACL is about the directory itself (with one in place
        // the group bits are only its mask); the default ACL is what everything
        // created in it starts with. "Not supported" for one kind says nothing
        // about the others: NFSv4 has no POSIX ACLs and always has its own.
        string[] attributes =
        [
            "system.posix_acl_access", "system.posix_acl_default", "system.nfs4_acl",
            "system.cifs_acl", "system.smb3_acl", "system.richacl"
        ];

        foreach (var attribute in attributes)
        {
            var (value, error) = read(attribute);
            if (value is null)
            {
                if (error is noSuchAttribute or notSupported)
                {
                    continue;
                }

                return true; // unreadable, or larger than any sane ACL: cannot tell
            }

            var shared = attribute switch
            {
                "system.posix_acl_access" or "system.posix_acl_default" => PosixAclGrantsOthersWrite(value, owningGroup, user, group, userGroupIsPrivate),
                "system.nfs4_acl" => Nfs4AclGrantsOthersWrite(value, owningGroup, user, group, userGroupIsPrivate),

                // A Windows security descriptor (CIFS/SMB) or a rich ACL decides
                // access here, in a form this code does not interpret.
                _ => true
            };
            if (shared)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads an NFSv4 ACL in its stored form: big-endian, a count, then
    /// { type, flags, access mask, who } per entry, with the who string padded
    /// to four bytes. An NFS server reports one for every file, mirroring the
    /// mode when nobody set anything else.
    /// </summary>
    internal static bool Nfs4AclGrantsOthersWrite(ReadOnlySpan<byte> acl, uint owningGroup, uint user, uint group, bool userGroupIsPrivate = true)
    {
        const int fixedPart = 16;
        const uint allow = 0, lastKnownType = 3, whoIsAGroup = 0x40;

        // add file, add subdirectory, delete child, delete, write ACL, write owner
        const uint dangerous = 0x2 | 0x4 | 0x40 | 0x10000 | 0x40000 | 0x80000;

        if (acl.Length < 4)
        {
            return true; // not a form this code knows
        }

        var count = BinaryPrimitives.ReadUInt32BigEndian(acl);
        var rest = acl[4..];
        for (uint index = 0; index < count; index++)
        {
            if (rest.Length < fixedPart)
            {
                return true;
            }

            var type = BinaryPrimitives.ReadUInt32BigEndian(rest);
            var flags = BinaryPrimitives.ReadUInt32BigEndian(rest[4..]);
            var mask = BinaryPrimitives.ReadUInt32BigEndian(rest[8..]);
            var whoLength = BinaryPrimitives.ReadUInt32BigEndian(rest[12..]);
            var available = (uint)(rest.Length - fixedPart);
            if (type > lastKnownType || whoLength > available || ((whoLength + 3) & ~3u) > available)
            {
                return true;
            }

            var who = rest.Slice(fixedPart, (int)whoLength);
            rest = rest[(fixedPart + (int)((whoLength + 3) & ~3u))..];

            if (type != allow || (mask & dangerous) == 0)
            {
                continue; // entries that deny or audit take nothing away from the answer
            }

            bool trusted;
            if (who.SequenceEqual("OWNER@"u8))
            {
                trusted = true; // judged by who the owner is
            }
            else if (who.SequenceEqual("GROUP@"u8))
            {
                trusted = userGroupIsPrivate && owningGroup == group && owningGroup == user;
            }
            else if (who.SequenceEqual("EVERYONE@"u8))
            {
                trusted = false;
            }
            else
            {
                // A server that maps no names sends numbers. A name ("alice@example.org")
                // cannot be matched to an account from here, so it is someone else.
                trusted = uint.TryParse(who, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                          ((flags & whoIsAGroup) != 0 ? userGroupIsPrivate && id == group && id == user : id == 0 || id == user);
            }

            if (!trusted)
            {
                return true;
            }
        }

        return !rest.IsEmpty; // bytes left over: not the form this code knows
    }

    // macOS keeps NFSv4-style entries ("chmod +a"). Any entry that ALLOWS
    // someone to add, delete or re-permission counts, whoever it names: telling
    // the user's own entry apart takes a directory service lookup, and a home
    // has no reason to carry one. Entries that deny (every home folder has
    // "everyone deny delete") and entries that only allow reading do not count.
    private static bool MacAclGrantsOthersWrite(string directory)
    {
        const int extendedAcl = 0x100, firstEntry = 0, nextEntry = -1, allow = 1, maximumEntries = 128;
        const int noSuchEntry = 2; // ENOENT for a directory that exists: it has no ACL

        // write data / add file, delete, append / add subdirectory, delete
        // child, write security, change owner
        const ulong dangerous = (1UL << 2) | (1UL << 4) | (1UL << 5) | (1UL << 6) | (1UL << 12) | (1UL << 13);

        var acl = MacAclGetFile(directory, extendedAcl);
        if (acl == 0)
        {
            return Marshal.GetLastPInvokeError() != noSuchEntry;
        }

        try
        {
            var which = firstEntry;
            for (var read = 0; MacAclGetEntry(acl, which, out var entry) == 0; read++, which = nextEntry)
            {
                if (read == maximumEntries ||
                    MacAclGetTagType(entry, out var tag) != 0 ||
                    MacAclGetPermissionMask(entry, out var permissions) != 0)
                {
                    return true; // cannot tell
                }

                if (tag == allow && (permissions & dangerous) != 0)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            _ = MacAclFree(acl);
        }
    }

    /// <summary>
    /// Reads a POSIX ACL in its stored form: a little-endian version word (2),
    /// then one { tag, permissions, id } record of eight bytes per entry.
    /// </summary>
    internal static bool PosixAclGrantsOthersWrite(ReadOnlySpan<byte> acl, uint owningGroup, uint user, uint group, bool userGroupIsPrivate = true)
    {
        const int headerSize = 4, entrySize = 8, version = 2, write = 2;
        const ushort namedUser = 0x02, owningGroupEntry = 0x04, namedGroup = 0x08, maskEntry = 0x10, everyoneElse = 0x20;

        if (acl.Length < headerSize || BinaryPrimitives.ReadUInt32LittleEndian(acl) != version || (acl.Length - headerSize) % entrySize != 0)
        {
            return true; // not a form this code knows
        }

        var entries = acl[headerSize..];

        // The mask caps every entry except the owner's and "everyone else".
        var mask = 7;
        for (var offset = 0; offset < entries.Length; offset += entrySize)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(entries[offset..]) == maskEntry)
            {
                mask = BinaryPrimitives.ReadUInt16LittleEndian(entries[(offset + 2)..]);
            }
        }

        for (var offset = 0; offset < entries.Length; offset += entrySize)
        {
            var tag = BinaryPrimitives.ReadUInt16LittleEndian(entries[offset..]);
            var permissions = BinaryPrimitives.ReadUInt16LittleEndian(entries[(offset + 2)..]);
            var id = BinaryPrimitives.ReadUInt32LittleEndian(entries[(offset + 4)..]);

            var shared = tag switch
            {
                namedUser => (permissions & mask & write) != 0 && id != 0 && id != user,
                owningGroupEntry => (permissions & mask & write) != 0 && !(userGroupIsPrivate && owningGroup == group && owningGroup == user),
                namedGroup => (permissions & mask & write) != 0 && !(userGroupIsPrivate && id == group && id == user),
                everyoneElse => (permissions & write) != 0,
                _ => false // the owner (judged by who it is) and the mask itself
            };
            if (shared)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The rule OpenSSH applies to a home directory (StrictModes): it belongs
    /// to the user or to root, and nobody else can write to it.
    /// </summary>
    internal static bool IsSharedUnixDirectory(UnixFileMode mode, (uint Uid, uint Gid)? owner, uint user, uint group, bool userGroupIsPrivate = true)
    {
        if ((mode & UnixFileMode.OtherWrite) != 0)
        {
            return true;
        }

        // The owner can change the mode whenever they like. If who that is
        // cannot be read, nothing can be said about the directory.
        if (owner is not { } known || (known.Uid != 0 && known.Uid != user))
        {
            return true;
        }

        // Group write is harmless only for a group proven exclusive to the user.
        return (mode & UnixFileMode.GroupWrite) != 0 && !(userGroupIsPrivate && known.Gid == group && known.Gid == user);
    }

    private const int AtFdCwd = -100;

    private const uint StatxUidAndGid = 0x0008 | 0x0010;

    /// <summary>The owner and group of a path, or null when they cannot be read.</summary>
    internal static (uint Uid, uint Gid)? ReadOwner(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var statx = new byte[256];
                return LinuxStatx(AtFdCwd, path, 0, StatxUidAndGid, statx) == 0 ? OwnerInStatx(statx) : null;
            }
            catch (EntryPointNotFoundException)
            {
                // musl before 1.2.5 and glibc before 2.28 ship no statx()
                // function. The system call behind it is older than both.
                return ReadLinuxOwnerWithSystemCall(path);
            }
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
            return result == 0 ? (BitConverter.ToUInt32(stat, 16), BitConverter.ToUInt32(stat, 20)) : null;
        }

        // Nothing here knows this platform's layout.
        return null;
    }

    internal static (uint Uid, uint Gid)? ReadLinuxOwnerWithSystemCall(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        // __NR_statx. The generic table (arm64, riscv64, loongarch64) says 291;
        // the older architectures each numbered it themselves.
        var number = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 332,
            Architecture.X86 => 383,
            Architecture.Arm or Architecture.Armv6 => 397,
            Architecture.Arm64 or Architecture.RiscV64 or Architecture.LoongArch64 => 291,
            Architecture.S390x => 379,
            Architecture.Ppc64le => 383,
            _ => -1
        };
        if (number < 0)
        {
            return null;
        }

        var statx = new byte[256];
        return LinuxSystemCall(number, AtFdCwd, path, 0, (nint)StatxUidAndGid, statx) == 0 ? OwnerInStatx(statx) : null;
    }

    // struct statx has one layout on every Linux architecture: stx_mask is a
    // u32 at offset 0 (which fields the kernel filled in), stx_uid a u32 at
    // offset 20, stx_gid a u32 at offset 24.
    private static (uint Uid, uint Gid)? OwnerInStatx(byte[] statx) =>
        (BitConverter.ToUInt32(statx, 0) & StatxUidAndGid) == StatxUidAndGid
            ? (BitConverter.ToUInt32(statx, 20), BitConverter.ToUInt32(statx, 24))
            : null;

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinuxStatx(int directoryFd, string pathname, int flags, uint mask, byte[] buffer);

    // syscall() takes longs: every argument is passed at the native word size.
    [LibraryImport("libc", EntryPoint = "syscall", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint LinuxSystemCall(nint number, nint directoryFd, string pathname, nint flags, nint mask, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "getxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint LinuxGetExtendedAttribute(string pathname, string name, byte[] value, nuint size);

    [LibraryImport("libc", EntryPoint = "acl_get_file", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint MacAclGetFile(string pathname, int type);

    [LibraryImport("libc", EntryPoint = "acl_get_entry")]
    private static partial int MacAclGetEntry(nint acl, int entryId, out nint entry);

    [LibraryImport("libc", EntryPoint = "acl_get_tag_type")]
    private static partial int MacAclGetTagType(nint entry, out int tag);

    [LibraryImport("libc", EntryPoint = "acl_get_permset_mask_np")]
    private static partial int MacAclGetPermissionMask(nint entry, out ulong mask);

    [LibraryImport("libc", EntryPoint = "acl_free")]
    private static partial int MacAclFree(nint acl);

    [LibraryImport("libc", EntryPoint = "stat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MacStat(string pathname, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "stat$INODE64", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MacInode64Stat(string pathname, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint geteuid();

    [LibraryImport("libc", EntryPoint = "getegid")]
    private static partial uint getegid();

    // --------------------------------------------------------------- Windows

    private enum Role
    {
        /// <summary>The directory itself, or the deepest existing one it will be created in.</summary>
        Destination,

        /// <summary>Any other directory the route goes through.</summary>
        OnTheWay,

        /// <summary>A link the route reads.</summary>
        Link
    }

    // GENERIC_ALL and GENERIC_WRITE are stored unmapped in inherit-only entries.
    private const int GenericAllOrWrite = 0x10000000 | 0x40000000;

    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    [SupportedOSPlatform("windows")]
    private static bool WindowsRouteIsShared(Route route)
    {
        // What the destination grants is what the path gets, so it is held to
        // the strictest rule. Every existing directory above it is on the route.
        string? destination = null;
        for (var current = route.Destination; current is not null && destination is null; current = Path.GetDirectoryName(current))
        {
            destination = route.Directories.FirstOrDefault(directory => string.Equals(directory, current, StringComparison.OrdinalIgnoreCase));
        }

        using var identity = WindowsIdentity.GetCurrent();
        foreach (var directory in route.Directories)
        {
            var role = ReferenceEquals(directory, destination) ? Role.Destination : Role.OnTheWay;
            if (WindowsGrantsOthers(directory, role, identity.User))
            {
                return true;
            }
        }

        foreach (var link in route.Links)
        {
            if (WindowsGrantsOthers(link, Role.Link, identity.User))
            {
                return true;
            }
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool WindowsGrantsOthers(string path, Role role, SecurityIdentifier? user)
    {
        // Rights that change what a directory holds.
        const FileSystemRights ChangeContent =
            FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

        // Rights on a directory the route goes through that let someone swap
        // out the next component: delete or rename its children, or the
        // directory itself (it is in turn a child of the one above it).
        const FileSystemRights ReplaceChild =
            FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

        // A link is re-pointed with FSCTL_SET_REPARSE_POINT, which only asks
        // for write-data or write-attributes access to the link itself.
        const FileSystemRights Retarget =
            ChangeContent | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;

        // Read by name, the security descriptor of a link is the link's own,
        // not its target's: the target is on the route as a directory.
        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);

        // The owner can rewrite the ACL at any time, whatever it says now.
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrustedPrincipal(owner, user))
        {
            return true;
        }

        var dangerous = role switch
        {
            Role.Destination => ChangeContent,
            Role.Link => Retarget,
            _ => ReplaceChild
        };

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow ||
                IsTrustedGrantee((SecurityIdentifier)rule.IdentityReference, user))
            {
                continue;
            }

            // Inherit-only entries do not apply to the object that carries
            // them. They matter for the destination alone: they are what
            // everything created in it will get.
            if (role != Role.Destination && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0)
            {
                continue;
            }

            var rights = rule.FileSystemRights;
            if (((int)rights & GenericAllOrWrite) != 0)
            {
                rights |= ChangeContent;
            }

            if ((rights & dangerous) != 0)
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
