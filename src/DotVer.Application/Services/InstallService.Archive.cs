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
    public const long DefaultMaxExtractedBytes = 8L * 1024 * 1024 * 1024;
    public const int DefaultMaxArchiveEntries = 100_000;

    // rwxr-xr-x at most: setuid/setgid/sticky never survive extraction, and
    // neither do group/other write bits (an SDK other users could rewrite).
    private const UnixFileMode PermissionBits =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    internal long MaxExtractedBytes { get; init; } = DefaultMaxExtractedBytes;
    internal int MaxArchiveEntries { get; init; } = DefaultMaxArchiveEntries;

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

    /// <summary>
    /// Network install without a remote script: resolve the archive of this
    /// platform in the channel's release metadata, download it into dotver's
    /// cache, extract it only after its SHA-512 matches, and merge it into
    /// <paramref name="installRoot"/>. Exactly one of version/channel is set;
    /// a null runtime means the SDK.
    /// </summary>
    private async Task InstallFromReleaseArchiveAsync(
        string? version,
        string? channel,
        string? runtime,
        string? architecture,
        string installRoot,
        CancellationToken cancellationToken)
    {
        var host = HostPlatformResolver.Resolve(_environment);
        var platform = architecture is null ? host : HostPlatformResolver.FromParts(host.Os, architecture);

        var channelName = channel;
        if (channelName is null)
        {
            var parsed = SdkVersion.Parse(version!);
            channelName = $"{parsed.Major}.{parsed.Minor}";
        }

        var channels = await ListRemoteAsync(cancellationToken).ConfigureAwait(false);
        var releaseChannel = channels.FirstOrDefault(candidate => string.Equals(candidate.Channel, channelName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Channel {channelName} is not in the releases index; run 'dotver list-remote' to see what is available.");
        var catalog = await _catalog.LoadAsync(releaseChannel, cancellationToken).ConfigureAwait(false);

        var product = runtime is null ? "SDK" : $"{runtime} runtime";
        IReadOnlyList<SdkDownloadService.ArchiveFile> files;
        string resolvedVersion;
        if (runtime is null)
        {
            resolvedVersion = version!;
            if (!catalog.Sdks.TryGetValue(resolvedVersion, out files!))
            {
                throw new InvalidOperationException(
                    $"The {channelName} release metadata does not publish SDK {resolvedVersion}; run 'dotver list-remote' to see what is available.");
            }
        }
        else
        {
            var releases = runtime switch
            {
                "aspnetcore" => catalog.AspNetCoreRuntimes,
                "windowsdesktop" => catalog.WindowsDesktopRuntimes,
                _ => catalog.DotnetRuntimes
            };
            var release = version is null
                ? releases.FirstOrDefault()
                : releases.FirstOrDefault(candidate => string.Equals(candidate.Version, version, StringComparison.OrdinalIgnoreCase));
            if (release is null)
            {
                throw new InvalidOperationException(
                    $"The {channelName} release metadata does not publish the {product} {version ?? "(latest)"}.");
            }

            resolvedVersion = release.Version;
            files = release.Files;
        }

        var file = ReleaseCatalog.Select(files, platform)
            ?? throw new InvalidOperationException(
                $"The {channelName} release metadata has no {platform.ArchiveExtension} archive of the {product} {resolvedVersion} for {platform.Rid}.");
        if (file.Sha512 is null)
        {
            throw new InvalidOperationException(
                $"{file.Name}: no SHA-512 that can be trusted is published for this archive; refusing to install it unverified.");
        }

        var downloads = Path.Combine(_paths.Cache, "archives");
        Directory.CreateDirectory(downloads);
        var archive = Path.Combine(downloads, $".{Guid.NewGuid():N}{platform.ArchiveExtension}");
        var parent = Path.GetDirectoryName(installRoot)!;
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, $".staging-{Guid.NewGuid():N}");
        try
        {
            await _httpResourceClient.DownloadToFileAsync(file.Url, archive, SdkDownloadService.MaxArchiveBytes, onProgress: null, cancellationToken).ConfigureAwait(false);
            var actual = await SdkDownloadService.ComputeSha512Async(archive, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, file.Sha512, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Checksum mismatch for {file.Name}: expected sha512 {file.Sha512}, got {actual}. Nothing was installed.");
            }

            Directory.CreateDirectory(staging);
            await ExtractArchiveAsync(archive, staging, cancellationToken).ConfigureAwait(false);

            var hostFile = Path.Combine(staging, _environment.IsWindows ? "dotnet.exe" : "dotnet");
            if (runtime is null)
            {
                if (!File.Exists(hostFile) || !Directory.Exists(Path.Combine(staging, "sdk", resolvedVersion)))
                {
                    throw new InvalidOperationException($"{file.Name} is not a .NET SDK {resolvedVersion} archive (missing dotnet host or sdk/{resolvedVersion}).");
                }
            }
            else if (!Directory.Exists(Path.Combine(staging, "shared", FrameworkDirectory(runtime), resolvedVersion)))
            {
                throw new InvalidOperationException(
                    $"{file.Name} is not a {runtime} runtime {resolvedVersion} archive (missing shared/{FrameworkDirectory(runtime)}/{resolvedVersion}).");
            }

            if (!OperatingSystem.IsWindows() && File.Exists(hostFile))
            {
                File.SetUnixFileMode(hostFile, File.GetUnixFileMode(hostFile) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            if (Directory.Exists(installRoot))
            {
                // A runtime root collects several versions over time, and a root
                // left by an interrupted install is completed rather than refused.
                MergeInto(staging, installRoot);
            }
            else
            {
                Directory.Move(staging, installRoot);
            }
        }
        finally
        {
            DeleteFileQuietly(archive);
            if (Directory.Exists(staging))
            {
                try
                {
                    Directory.Delete(staging, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Best effort: the inventory ignores dot-prefixed work areas.
                }
            }
        }
    }

    // The staging tree was just extracted with link entries refused, so it
    // holds regular files and directories only.
    internal static void MergeInto(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            MergeInto(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Move(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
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

    private Task ExtractArchiveAsync(string archive, string staging, CancellationToken cancellationToken) =>
        ExtractArchiveToStagingAsync(archive, staging, _environment.IsWindows, cancellationToken, MaxExtractedBytes, MaxArchiveEntries);

    internal static async Task ExtractArchiveToStagingAsync(
        string archive,
        string staging,
        bool isWindows,
        CancellationToken cancellationToken,
        long maxExtractedBytes = DefaultMaxExtractedBytes,
        int maxArchiveEntries = DefaultMaxArchiveEntries)
    {
        var name = Path.GetFileName(archive);
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ExtractZip(archive, staging, isWindows, maxExtractedBytes, maxArchiveEntries, cancellationToken);
            return;
        }

        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            await ExtractTarGzAsync(archive, staging, isWindows, maxExtractedBytes, maxArchiveEntries, cancellationToken).ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException("Supported archive formats: .zip, .tar.gz, .tgz.");
    }

    private static void ExtractZip(
        string archive,
        string staging,
        bool isWindows,
        long maxExtractedBytes,
        int maxArchiveEntries,
        CancellationToken cancellationToken)
    {
        using var zip = ZipFile.OpenRead(archive);
        long totalExtractedBytes = 0;
        var entryCount = 0;
        var buffer = new byte[1 << 16];
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++entryCount > maxArchiveEntries)
            {
                throw new InvalidOperationException($"Refusing to extract archive: entry count exceeds the {maxArchiveEntries}-entry limit.");
            }

            var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
            if ((unixMode & 0xF000) == 0xA000)
            {
                throw new InvalidOperationException($"Refusing to extract '{TerminalText.Sanitize(entry.FullName)}': symbolic links are not allowed in an SDK archive.");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                if (ResolveEntryPath(staging, entry.FullName, isWindows) is { } directory)
                {
                    Directory.CreateDirectory(directory);
                }

                continue;
            }

            var destination = ResolveEntryPath(staging, entry.FullName, isWindows) ?? throw NotAFileName(entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var source = entry.Open())
            using (var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalExtractedBytes += read;
                    if (totalExtractedBytes > maxExtractedBytes)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to extract archive: uncompressed size exceeds the {maxExtractedBytes}-byte limit.");
                    }

                    target.Write(buffer, 0, read);
                }
            }

            if (!OperatingSystem.IsWindows() && (unixMode & 0x1FF) != 0)
            {
                File.SetUnixFileMode(destination, (UnixFileMode)(unixMode & 0x1FF) & PermissionBits);
            }
        }
    }

    private static async Task ExtractTarGzAsync(
        string archive,
        string staging,
        bool isWindows,
        long maxExtractedBytes,
        int maxArchiveEntries,
        CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await using var reader = new TarReader(gzip, leaveOpen: false);

        long totalExtractedBytes = 0;
        var entryCount = 0;
        var buffer = new byte[1 << 16];
        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
        {
            if (++entryCount > maxArchiveEntries)
            {
                throw new InvalidOperationException($"Refusing to extract archive: entry count exceeds the {maxArchiveEntries}-entry limit.");
            }

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    if (ResolveEntryPath(staging, entry.Name, isWindows) is { } directory)
                    {
                        Directory.CreateDirectory(directory);
                    }

                    break;

                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                case TarEntryType.ContiguousFile:
                {
                    var destination = ResolveEntryPath(staging, entry.Name, isWindows) ?? throw NotAFileName(entry.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await using (var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        if (entry.DataStream is not null)
                        {
                            int read;
                            while ((read = await entry.DataStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                            {
                                totalExtractedBytes += read;
                                if (totalExtractedBytes > maxExtractedBytes)
                                {
                                    throw new InvalidOperationException(
                                        $"Refusing to extract archive: uncompressed size exceeds the {maxExtractedBytes}-byte limit.");
                                }

                                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            }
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

    private static InvalidOperationException NotAFileName(string entryName) =>
        new($"Refusing to extract '{TerminalText.Sanitize(entryName)}': it does not name a file inside the archive.");

    // Every entry must land strictly inside the staging directory: no rooted
    // names, no '..' segments, no drive-relative tricks (zip slip). Returns
    // null for an entry that names the archive root itself.
    private static string? ResolveEntryPath(string staging, string entryName, bool isWindows)
    {
        var normalized = entryName.Replace('\\', '/');

        // `.` goes nowhere: official tarballs start with a `./` entry and prefix
        // every name with `./`. `..` is what escapes, and it stays refused.
        var segments = normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(static segment => segment != ".")
            .ToArray();
        if (Path.IsPathRooted(normalized) || normalized.StartsWith('/') ||
            segments.Any(static segment => segment == ".." || segment.Contains(':')))
        {
            throw new InvalidOperationException($"Refusing to extract '{TerminalText.Sanitize(entryName)}': it escapes the install directory.");
        }

        if (segments.Length == 0)
        {
            return null;
        }

        var root = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!destination.StartsWith(root, comparison))
        {
            throw new InvalidOperationException($"Refusing to extract '{TerminalText.Sanitize(entryName)}': it escapes the install directory.");
        }

        return destination;
    }
}
