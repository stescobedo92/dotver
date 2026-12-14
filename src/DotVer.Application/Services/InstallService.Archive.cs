using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using DotVer.Domain;

namespace DotVer.Application;

/// <summary>
/// Offline installs: an official SDK archive (.zip or .tar.gz) already on
/// disk, verified against a digest the user obtained out of band, extracted
/// with the same containment rules as every other write under ~/.dotver.
/// </summary>
public sealed partial class InstallService
{
    // rwxr-xr-x at most: setuid/setgid/sticky never survive extraction, and
    // neither do group/other write bits (an SDK other users could rewrite).
    private const UnixFileMode PermissionBits =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public async Task<InstallOutcome> InstallFromArchiveAsync(
        string version,
        string archivePath,
        ArchiveChecksum checksum,
        InstallOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checksum);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        var token = version?.Trim() ?? string.Empty;
        if (!SdkVersion.TryParse(token, out var parsed))
        {
            throw new InvalidOperationException(
                $"--from needs the exact SDK version contained in the archive (e.g. 8.0.412), not '{TerminalText.Sanitize(token)}'.");
        }

        var architecture = Architectures.Normalize(options?.Architecture, _environment.RuntimeArchitecture);
        var fullArchive = Path.GetFullPath(archivePath, _environment.CurrentDirectory);
        if (!File.Exists(fullArchive))
        {
            throw new InvalidOperationException($"Archive '{TerminalText.Sanitize(fullArchive)}' does not exist.");
        }

        var extension = SupportedArchiveExtension(fullArchive);
        Directory.CreateDirectory(_paths.ManagedInstalls);

        // The digest must describe the bytes that get extracted, not the bytes
        // that were at this path a moment earlier: the archive may live on a
        // share or a removable drive someone else can write to. It is copied
        // into dotver's own directory while it is hashed, and only that private
        // copy is ever opened again.
        var privateCopy = ResolveContainedRoot(_paths.ManagedInstalls, $".staging-{Guid.NewGuid():N}{extension}");
        try
        {
            await VerifyIntoPrivateCopyAsync(fullArchive, privateCopy, checksum, cancellationToken).ConfigureAwait(false);
            return await InstallVerifiedArchiveAsync(token, parsed!, fullArchive, privateCopy, checksum, architecture, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteFileQuietly(privateCopy);
        }
    }

    private async Task<InstallOutcome> InstallVerifiedArchiveAsync(
        string token,
        SdkVersion parsed,
        string fullArchive,
        string privateCopy,
        ArchiveChecksum checksum,
        string architecture,
        CancellationToken cancellationToken)
    {
        var hostFileName = _environment.IsWindows ? "dotnet.exe" : "dotnet";
        var plan = new InstallPlan(
            token,
            parsed.Raw,
            $"Installed from local archive {Path.GetFileName(fullArchive)} ({checksum.Algorithm.ToLowerInvariant()} verified).",
            null);

        var installRoot = ResolveManagedInstallRoot(ManagedLeaf(parsed.Raw, architecture));
        if (Directory.Exists(installRoot))
        {
            var existing = await FindManagedAsync(parsed.Raw, architecture, cancellationToken).ConfigureAwait(false);
            return existing is not null
                ? new InstallOutcome(plan, existing, true)
                : throw new InvalidOperationException(
                    $"'{TerminalText.Sanitize(installRoot)}' exists but is not a complete SDK install; remove it first.");
        }

        // Extract next to the final location, validate the layout, then move:
        // the managed root never holds a half-extracted SDK.
        var staging = ResolveContainedRoot(_paths.ManagedInstalls, $".staging-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(staging);
            await ExtractArchiveAsync(privateCopy, staging, cancellationToken).ConfigureAwait(false);

            if (!File.Exists(Path.Combine(staging, hostFileName)) || !Directory.Exists(Path.Combine(staging, "sdk", parsed.Raw)))
            {
                throw new InvalidOperationException(
                    $"The archive is not a .NET SDK {parsed.Raw} layout (expected {hostFileName} and sdk/{parsed.Raw} at its root).");
            }

            if (!OperatingSystem.IsWindows())
            {
                var host = Path.Combine(staging, hostFileName);
                File.SetUnixFileMode(host, File.GetUnixFileMode(host) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            Directory.Move(staging, installRoot);
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            throw;
        }

        var installed = await FindManagedAsync(parsed.Raw, architecture, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Could not validate the installation of {parsed.Raw} ({architecture}) from the archive.");
        return new InstallOutcome(plan, installed, false);
    }

    /// <summary>
    /// Copies <paramref name="sourcePath"/> into <paramref name="privateCopyPath"/>
    /// while hashing exactly the bytes it writes, and keeps the copy only when
    /// the digest matches. Hash-then-reopen would let whoever can write to the
    /// source swap it between the check and the extraction.
    /// </summary>
    public static async Task VerifyIntoPrivateCopyAsync(string sourcePath, string privateCopyPath, ArchiveChecksum checksum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checksum);
        var algorithm = checksum.Algorithm.Trim().ToLowerInvariant();
        var expected = checksum.Hex.Trim().ToLowerInvariant();
        var (hashName, expectedLength) = algorithm switch
        {
            "sha256" => (HashAlgorithmName.SHA256, 64),
            "sha512" => (HashAlgorithmName.SHA512, 128),
            _ => throw new InvalidOperationException("Supported checksum algorithms: sha256, sha512.")
        };

        if (expected.Length != expectedLength || !expected.All(static c => char.IsAsciiHexDigit(c)))
        {
            throw new InvalidOperationException($"The {algorithm} value must be {expectedLength} hexadecimal characters.");
        }

        var copyOptions = new FileStreamOptions
        {
            // CreateNew: the copy never lands on something that is already there.
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 1 << 16,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
        {
            copyOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        string actual;
        try
        {
            using var hash = IncrementalHash.CreateHash(hashName);
            await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
            await using (var copy = new FileStream(privateCopyPath, copyOptions))
            {
                var buffer = new byte[1 << 16];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await copy.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch
        {
            DeleteFileQuietly(privateCopyPath);
            throw;
        }

        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            DeleteFileQuietly(privateCopyPath);
            throw new InvalidOperationException(
                $"Checksum mismatch for {Path.GetFileName(sourcePath)}: expected {algorithm} {expected}, got {actual}. Nothing was extracted.");
        }
    }

    private static string SupportedArchiveExtension(string archive)
    {
        var name = Path.GetFileName(archive);
        foreach (var extension in new[] { ".zip", ".tar.gz", ".tgz" })
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return extension;
            }
        }

        throw new InvalidOperationException("Supported archive formats: .zip, .tar.gz, .tgz.");
    }

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover private copy is never read again.
        }
    }

    private async Task<SdkInstallation?> FindManagedAsync(string version, string architecture, CancellationToken cancellationToken)
    {
        var inventory = await _inventoryService.ScanAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        return inventory.FirstOrDefault(sdk => sdk.IsManaged &&
                                               string.Equals(sdk.Version.Raw, version, StringComparison.OrdinalIgnoreCase) &&
                                               Architectures.MatchesHost(sdk.Architecture ?? _environment.RuntimeArchitecture, architecture));
    }

    private async Task ExtractArchiveAsync(string archive, string staging, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(archive);
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ExtractZip(archive, staging, cancellationToken);
            return;
        }

        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            await ExtractTarGzAsync(archive, staging, cancellationToken).ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException("Supported archive formats: .zip, .tar.gz, .tgz.");
    }

    private void ExtractZip(string archive, string staging, CancellationToken cancellationToken)
    {
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
            if ((unixMode & 0xF000) == 0xA000)
            {
                throw new InvalidOperationException($"Refusing to extract '{TerminalText.Sanitize(entry.FullName)}': symbolic links are not allowed in an SDK archive.");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(ResolveEntryPath(staging, entry.FullName));
                continue;
            }

            var destination = ResolveEntryPath(staging, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var source = entry.Open())
            using (var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(target);
            }

            if (!OperatingSystem.IsWindows() && (unixMode & 0x1FF) != 0)
            {
                File.SetUnixFileMode(destination, (UnixFileMode)(unixMode & 0x1FF) & PermissionBits);
            }
        }
    }

    private async Task ExtractTarGzAsync(string archive, string staging, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await using var reader = new TarReader(gzip, leaveOpen: false);

        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
        {
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(ResolveEntryPath(staging, entry.Name));
                    break;

                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                case TarEntryType.ContiguousFile:
                {
                    var destination = ResolveEntryPath(staging, entry.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await using (var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        if (entry.DataStream is not null)
                        {
                            await entry.DataStream.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(destination, entry.Mode & PermissionBits);
                    }

                    break;
                }

                case TarEntryType.ExtendedAttributes:
                case TarEntryType.GlobalExtendedAttributes:
                case TarEntryType.LongLink:
                case TarEntryType.LongPath:
                    break;

                default:
                    throw new InvalidOperationException(
                        $"Refusing to extract '{TerminalText.Sanitize(entry.Name)}': links and special files ({entry.EntryType}) are not allowed in an SDK archive.");
            }
        }
    }

    // Every entry must land strictly inside the staging directory: no rooted
    // names, no '..' segments, no drive-relative tricks (zip slip).
    private string ResolveEntryPath(string staging, string entryName)
    {
        var normalized = entryName.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || Path.IsPathRooted(normalized) || normalized.StartsWith('/') ||
            segments.Any(static segment => segment == ".." || segment == "." || segment.Contains(':')))
        {
            throw new InvalidOperationException($"Refusing to extract '{TerminalText.Sanitize(entryName)}': it escapes the install directory.");
        }

        var root = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        var comparison = _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!destination.StartsWith(root, comparison))
        {
            throw new InvalidOperationException($"Refusing to extract '{TerminalText.Sanitize(entryName)}': it escapes the install directory.");
        }

        return destination;
    }
}
