using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotVer.Domain;
using Microsoft.Win32.SafeHandles;

namespace DotVer.Application;

public sealed partial class GlobalJsonService : IGlobalJsonService
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    // Reading a pin stays as lenient as the .NET host. Rewriting a file is
    // different: a repeated property name makes the mutable JSON tree throw an
    // ArgumentException that carries the name verbatim (control characters
    // included), and writing back would silently pick one of the duplicates.
    private static readonly JsonDocumentOptions RewriteOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private const long MaxGlobalJsonBytes = 1024 * 1024;

    public GlobalJsonRequest? TryFind(string workingDirectory)
    {
        var candidate = FindFileUpward(workingDirectory);
        return candidate is null ? null : TryRead(candidate);
    }

    public string? FindNearest(string workingDirectory) => FindFileUpward(Path.GetFullPath(workingDirectory));

    public GlobalJsonRequest? TryRead(string filePath) => Read(filePath).Request;

    public GlobalJsonReadResult Read(string filePath)
    {
        var candidate = Path.GetFullPath(filePath);
        if (!File.Exists(candidate))
        {
            return new GlobalJsonReadResult(GlobalJsonReadStatus.NoPin, null);
        }

        try
        {
            var parent = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrEmpty(parent) && IsDirectoryLink(parent))
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.Invalid, null);
            }

            // Open without following links and validate the opened handle
            // itself (no check-then-open race): links and special files
            // (FIFO/device) are rejected instead of followed or blocked on.
            using var stream = OpenRegularFile(candidate);
            if (stream is null)
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.Invalid, null);
            }

            var bytes = ReadBounded(stream);
            if (bytes is null)
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.Invalid, null);
            }

            using var document = JsonDocument.Parse(StripUtf8Bom(bytes), DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.Invalid, null);
            }

            if (!root.TryGetProperty("sdk", out var sdkNode))
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.NoPin, null);
            }

            if (sdkNode.ValueKind != JsonValueKind.Object)
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.Invalid, null);
            }

            if (!sdkNode.TryGetProperty("version", out var versionNode))
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.NoPin, null);
            }

            if (versionNode.ValueKind != JsonValueKind.String ||
                !SdkVersion.TryParse(versionNode.GetString(), out var version))
            {
                return new GlobalJsonReadResult(GlobalJsonReadStatus.Invalid, null);
            }

            var rollForward = sdkNode.TryGetProperty("rollForward", out var rollForwardNode) &&
                              rollForwardNode.ValueKind == JsonValueKind.String
                ? ParseRollForward(rollForwardNode.GetString())
                : SdkRollForward.Default;

            return new GlobalJsonReadResult(
                GlobalJsonReadStatus.Pin,
                new GlobalJsonRequest(version!, rollForward, candidate));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
        {
            // A malformed global.json must not break every intercepted dotnet call.
            return new GlobalJsonReadResult(GlobalJsonReadStatus.Invalid, null);
        }
    }

    // Shared with other services that edit files inside a (possibly untrusted) repository.
    internal static FileStream? OpenRegularFile(string path)
    {
        // First line of defence, independent of any per-ABI constant: lstat the
        // path and refuse a link outright. The no-follow open below then closes
        // the window between this check and the open itself.
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return null;
            }
        }
        catch (IOException)
        {
            return null;
        }

        return OperatingSystem.IsWindows() ? OpenRegularFileWindows(path) : OpenRegularFileUnix(path);
    }

    private static FileStream? OpenRegularFileWindows(string path)
    {
        const uint genericRead = 0x80000000;
        const uint fileShareRead = 0x00000001;
        const uint openExisting = 3;
        const uint fileFlagOpenReparsePoint = 0x00200000;
        const uint fileAttributeReparsePoint = 0x00000400;

        var handle = CreateFileW(path, genericRead, fileShareRead, 0, openExisting, fileFlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        if (!GetFileInformationByHandle(handle, out var info) ||
            (info.FileAttributes & fileAttributeReparsePoint) != 0 ||
            (info.FileAttributes & (uint)FileAttributes.Directory) != 0)
        {
            handle.Dispose();
            return null;
        }

        return new FileStream(handle, FileAccess.Read);
    }

    private static FileStream? OpenRegularFileUnix(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            // Unknown Unix platform: fail closed instead of guessing layouts.
            return null;
        }

        // O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC. O_NOFOLLOW differs per
        // OS and, on Linux, per architecture; O_NONBLOCK/O_CLOEXEC are the same
        // on every Linux ABI listed in LinuxNoFollowFlag.
        int flags;
        if (OperatingSystem.IsMacOS())
        {
            flags = 0x0100 | 0x0004 | 0x1000000;
        }
        else if (LinuxNoFollowFlag(RuntimeInformation.ProcessArchitecture) is { } noFollow)
        {
            flags = noFollow | 0x0800 | 0x80000;
        }
        else
        {
            // Unverified ABI: fail closed rather than open with a guessed bit.
            return null;
        }

        var fd = UnixOpen(path, flags);
        if (fd < 0)
        {
            return null;
        }

        SafeFileHandle? handle = null;
        try
        {
            if (!IsRegularFileDescriptor(fd))
            {
                _ = UnixClose(fd);
                fd = -1;
                return null;
            }

            handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            fd = -1;
            var stream = new FileStream(handle, FileAccess.Read);
            handle = null;
            return stream;
        }
        catch
        {
            handle?.Dispose();
            if (fd >= 0)
            {
                _ = UnixClose(fd);
            }

            throw;
        }
    }

    /// <summary>
    /// O_NOFOLLOW for the Linux ABI of <paramref name="architecture"/>, or null
    /// when that ABI was never verified. The value is NOT portable: arm, arm64
    /// and powerpc define their own O_* block, and a wrong bit is accepted by
    /// open() without error while the link is silently followed (0x20000 is
    /// O_LARGEFILE on arm64).
    /// </summary>
    public static int? LinuxNoFollowFlag(Architecture architecture) => architecture switch
    {
        // include/uapi/asm-generic/fcntl.h
        Architecture.X64 or Architecture.X86 or Architecture.S390x or Architecture.RiscV64 or Architecture.LoongArch64 => 0x20000,
        // arch/{arm,arm64,powerpc}/include/uapi/asm/fcntl.h
        Architecture.Arm or Architecture.Armv6 or Architecture.Arm64 or Architecture.Ppc64le => 0x8000,
        _ => null
    };

    private static bool IsRegularFileDescriptor(int fd)
    {
        const uint sIfmt = 0xF000;
        const uint sIfReg = 0x8000;

        if (OperatingSystem.IsLinux())
        {
            // struct statx has a fixed layout on every Linux architecture:
            // stx_mode is a ushort at offset 28. AT_EMPTY_PATH stats the fd.
            const int atSymlinkNoFollow = 0x0100;
            const int atEmptyPath = 0x1000;
            const uint statxTypeAndMode = 0x0003;
            var statx = new byte[256];
            return LinuxStatx(fd, string.Empty, atSymlinkNoFollow | atEmptyPath, statxTypeAndMode, statx) == 0 &&
                   (BitConverter.ToUInt16(statx, 28) & sIfmt) == sIfReg;
        }

        // macOS INODE64 stat layout: st_dev (int32) at 0, st_mode (ushort) at 4.
        // x64 needs the $INODE64 symbol explicitly; arm64 only ships INODE64.
        var stat = new byte[144];
        var result = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => MacInode64Fstat(fd, stat),
            Architecture.Arm64 => UnixFstat(fd, stat),
            _ => -1
        };

        return result == 0 && (BitConverter.ToUInt16(stat, 4) & sIfmt) == sIfReg;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int UnixOpen(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static partial int UnixFstat(int fd, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static partial int MacInode64Fstat(int fd, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinuxStatx(int directoryFd, string pathname, int flags, uint mask, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int UnixClose(int fd);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    // Utf8JsonReader does not skip a byte-order mark (File.ReadAllText did).
    internal static ReadOnlyMemory<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsMemory(3)
            : bytes.AsMemory();

    internal static byte[]? ReadBounded(Stream stream, long maxBytes = MaxGlobalJsonBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    public GlobalJsonWriteResult WritePin(string directory, SdkVersion version, SdkRollForward? rollForward)
    {
        ArgumentNullException.ThrowIfNull(version);

        var fullDirectory = Path.GetFullPath(directory);
        if (!Directory.Exists(fullDirectory))
        {
            throw new DirectoryNotFoundException($"Directory '{fullDirectory}' does not exist.");
        }

        EnsureNoLinkedDirectories(fullDirectory);

        var target = Path.Combine(fullDirectory, "global.json");
        var existed = File.Exists(target);
        var root = existed ? ReadRootObject(target) : new JsonObject();

        JsonObject sdk;
        if (root["sdk"] is JsonObject existingSdk)
        {
            sdk = existingSdk;
        }
        else if (root["sdk"] is null)
        {
            sdk = new JsonObject();
            root["sdk"] = sdk;
        }
        else
        {
            throw new InvalidOperationException($"The 'sdk' property in '{target}' is not a JSON object; refusing to overwrite it.");
        }

        sdk["version"] = version.Raw;
        if (rollForward is null)
        {
            sdk.Remove("rollForward");
        }
        else
        {
            sdk["rollForward"] = FormatRollForward(rollForward.Value);
        }

        WriteAtomically(target, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return new GlobalJsonWriteResult(target, version.Raw, rollForward, existed, Cleared: false, FileDeleted: false);
    }

    public GlobalJsonWriteResult ClearPin(string workingDirectory, bool allowParent = false)
    {
        var fullDirectory = Path.GetFullPath(workingDirectory);
        EnsureNoLinkedDirectories(fullDirectory);
        var localTarget = Path.Combine(fullDirectory, "global.json");
        string target;
        if (File.Exists(localTarget))
        {
            target = localTarget;
        }
        else if (allowParent)
        {
            target = FindFileUpward(fullDirectory)
                ?? throw new InvalidOperationException($"No global.json found at or above '{fullDirectory}'.");
        }
        else
        {
            var parent = FindFileUpward(fullDirectory);
            throw new InvalidOperationException(parent is null
                ? $"No global.json found in '{fullDirectory}'."
                : $"No global.json in '{fullDirectory}'; the effective pin lives at '{parent}'. Re-run with --parent to modify that file.");
        }

        EnsureNoLinkedDirectories(Path.GetDirectoryName(target)!);
        var root = ReadRootObject(target);
        if (root["sdk"] is not JsonObject sdk)
        {
            return new GlobalJsonWriteResult(target, null, null, FileExisted: true, Cleared: false, FileDeleted: false);
        }

        var hadPin = sdk.Remove("version");
        var hadRollForward = sdk.Remove("rollForward");
        if (!hadPin && !hadRollForward)
        {
            // Nothing to clear: leave the file byte-for-byte untouched.
            return new GlobalJsonWriteResult(target, null, null, FileExisted: true, Cleared: false, FileDeleted: false);
        }

        if (sdk.Count == 0)
        {
            root.Remove("sdk");
        }

        if (root.Count == 0)
        {
            File.Delete(target);
            return new GlobalJsonWriteResult(target, null, null, FileExisted: true, Cleared: hadPin, FileDeleted: true);
        }

        WriteAtomically(target, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return new GlobalJsonWriteResult(target, null, null, FileExisted: true, Cleared: hadPin, FileDeleted: false);
    }

    public static bool TryParseRollForward(string? raw, out SdkRollForward rollForward)
    {
        rollForward = raw?.Trim().ToLowerInvariant() switch
        {
            "disable" => SdkRollForward.Disable,
            "patch" => SdkRollForward.Patch,
            "feature" => SdkRollForward.Feature,
            "minor" => SdkRollForward.Minor,
            "major" => SdkRollForward.Major,
            "latestpatch" => SdkRollForward.LatestPatch,
            "latestfeature" => SdkRollForward.LatestFeature,
            "latestminor" => SdkRollForward.LatestMinor,
            "latestmajor" => SdkRollForward.LatestMajor,
            _ => SdkRollForward.Default
        };

        return rollForward != SdkRollForward.Default;
    }

    public static string FormatRollForward(SdkRollForward rollForward) =>
        rollForward switch
        {
            SdkRollForward.Disable => "disable",
            SdkRollForward.Patch => "patch",
            SdkRollForward.Feature => "feature",
            SdkRollForward.Minor => "minor",
            SdkRollForward.Major => "major",
            SdkRollForward.LatestPatch => "latestPatch",
            SdkRollForward.LatestFeature => "latestFeature",
            SdkRollForward.LatestMinor => "latestMinor",
            SdkRollForward.LatestMajor => "latestMajor",
            _ => throw new ArgumentOutOfRangeException(nameof(rollForward), rollForward, "The default roll-forward is expressed by omitting 'rollForward'.")
        };

    private static SdkRollForward ParseRollForward(string? raw) =>
        TryParseRollForward(raw, out var rollForward) ? rollForward : SdkRollForward.Default;

    private static string? FindFileUpward(string workingDirectory)
    {
        var cursor = new DirectoryInfo(workingDirectory);
        while (cursor is not null)
        {
            if (IsDirectoryLink(cursor.FullName))
            {
                return null;
            }

            var candidate = Path.Combine(cursor.FullName, "global.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            cursor = cursor.Parent;
        }

        return null;
    }

    internal static bool IsDirectoryLink(string directoryPath)
    {
        try
        {
            var trimmed = Path.TrimEndingDirectorySeparator(directoryPath);
            if (string.IsNullOrEmpty(trimmed))
            {
                return false;
            }

            var info = new DirectoryInfo(trimmed);
            return info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static void EnsureNoLinkedDirectories(string targetDirectory, string? anchorDirectory = null)
    {
        var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        if (IsDirectoryLink(fullTarget))
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(fullTarget)}' is a symbolic link or junction; refusing to access files through it.");
        }

        if (string.IsNullOrWhiteSpace(anchorDirectory))
        {
            return;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullAnchor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchorDirectory));
        if (!fullTarget.StartsWith(fullAnchor + Path.DirectorySeparatorChar, comparison))
        {
            return;
        }

        var current = fullTarget;
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, fullAnchor, comparison))
        {
            if (IsDirectoryLink(current))
            {
                throw new InvalidOperationException(
                    $"'{TerminalText.Sanitize(current)}' is a symbolic link or junction; refusing to access files through it.");
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private static JsonObject ReadRootObject(string path)
    {
        // Same link-safe, bounded open as Read(): the file lives in a possibly
        // untrusted repository, and whatever is read here gets written back as
        // the new global.json. Following a symlink would copy its target
        // (e.g. a credentials file) into the repo.
        byte[]? bytes;
        try
        {
            using var stream = OpenRegularFile(path)
                ?? throw new InvalidOperationException($"'{path}' is a symbolic link or not a regular file; refusing to modify it.");
            bytes = ReadBounded(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException)
        {
            throw new InvalidOperationException($"'{path}' could not be read safely; refusing to modify it. {exception.Message}", exception);
        }

        if (bytes is null)
        {
            throw new InvalidOperationException($"'{path}' exceeds the {MaxGlobalJsonBytes}-byte limit for global.json; refusing to modify it.");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(StripUtf8Bom(bytes).Span, documentOptions: RewriteOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(path)}' is not valid JSON or repeats a property name; refusing to overwrite it. {TerminalText.Sanitize(exception.Message)}",
                exception);
        }

        return node as JsonObject
            ?? throw new InvalidOperationException($"'{path}' does not contain a JSON object; refusing to overwrite it.");
    }

    internal static void WriteAtomically(string target, string content, UnixFileMode? explicitUnixMode = null) =>
        WriteBytesAtomically(target, Encoding.UTF8.GetBytes(content), explicitUnixMode);

    internal static void WriteBytesAtomically(string target, ReadOnlySpan<byte> content, UnixFileMode? explicitUnixMode = null)
    {
        var directory = Path.GetDirectoryName(target)!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");

        // A rewrite must not widen permissions: a 0600 settings file stays 0600
        // instead of falling back to the umask default of the new temp file.
        UnixFileMode? mode = explicitUnixMode;
        if (mode is null && !OperatingSystem.IsWindows() && new FileInfo(target) is { Exists: true, LinkTarget: null })
        {
            mode = File.GetUnixFileMode(target);
        }

        try
        {
            // CreateNew: never write through a pre-planted file/symlink at the temp path.
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
            }

            if (mode is not null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, mode.Value);
            }

            // Move replaces the target itself (a symlink at target is replaced, not followed).
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            throw;
        }
    }

    [UnsupportedOSPlatform("windows")]
    internal static UnixFileMode OwnerOnlyOrRestrictedUnixMode(string existingPath)
    {
        const UnixFileMode ownerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var info = new FileInfo(existingPath);
        if (!info.Exists || info.LinkTarget is not null)
        {
            return ownerReadWrite;
        }

        return (File.GetUnixFileMode(existingPath) | ownerReadWrite) &
               ~(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
    }
}
