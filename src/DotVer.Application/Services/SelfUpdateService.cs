using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DotVer.Domain;

namespace DotVer.Application;

public interface IReleaseFeed
{
    Task<ReleaseInfo> GetLatestAsync(string repository, CancellationToken cancellationToken);

    Task<ReleaseInfo> GetByTagAsync(string repository, string tag, CancellationToken cancellationToken);

    Task<byte[]> DownloadAssetAsync(string url, long maxBytes, CancellationToken cancellationToken);
}

public interface ISelfUpdateService
{
    Task<SelfUpdateCheck> CheckAsync(string? version, CancellationToken cancellationToken);

    Task<SelfUpdateOutcome> UpdateAsync(string? version, CancellationToken cancellationToken);

    /// <summary>
    /// allowUnofficialSource is required when DOTVER_UPDATE_REPOSITORY names another repository:
    /// an environment variable alone must never decide where the binary that replaces dotver comes from.
    /// </summary>
    Task<SelfUpdateCheck> CheckAsync(string? version, bool allowUnofficialSource, CancellationToken cancellationToken);

    Task<SelfUpdateOutcome> UpdateAsync(string? version, bool allowUnofficialSource, CancellationToken cancellationToken);

    Task<SelfUpdateOutcome> UpdateAsync(string? version, bool allowUnofficialSource, bool requireAttestation, CancellationToken cancellationToken);

    Task<SelfUpdateOutcome> UpdateAsync(
        string? version,
        bool allowUnofficialSource,
        bool requireAttestation,
        bool skipAttestation,
        CancellationToken cancellationToken);
}

/// <summary>
/// Replaces the running standalone binary with a published release asset after
/// verifying it against the release's checksums.txt. Package-manager installs
/// (npm, WinGet) keep working but are better updated through their manager.
/// </summary>
public sealed partial class SelfUpdateService : ISelfUpdateService
{
    public const string DefaultRepository = "stescobedo92/dotver";
    public const string RepositoryVariable = "DOTVER_UPDATE_REPOSITORY";
    public const string RequireAttestationVariable = "DOTVER_REQUIRE_ATTESTATION";

    private const long MaxAssetBytes = 256L * 1024 * 1024;
    private const long MaxChecksumsBytes = 1024 * 1024;

    private readonly IReleaseFeed _feed;
    private readonly IEnvironmentContext _environment;
    private readonly IProcessRunner? _processRunner;
    private readonly DotVerPaths? _paths;

    internal Func<string, bool>? FileExistsProbe { get; init; }

    public SelfUpdateService(
        IReleaseFeed feed,
        IEnvironmentContext environment,
        IProcessRunner? processRunner = null,
        DotVerPaths? paths = null)
    {
        _feed = feed;
        _environment = environment;
        _processRunner = processRunner;
        _paths = paths;
    }

    private enum AttestationMode
    {
        Opportunistic,
        Required,
        Skipped
    }

    public Task<SelfUpdateCheck> CheckAsync(string? version, CancellationToken cancellationToken) =>
        CheckAsync(version, allowUnofficialSource: false, cancellationToken);

    public Task<SelfUpdateOutcome> UpdateAsync(string? version, CancellationToken cancellationToken) =>
        UpdateAsync(version, allowUnofficialSource: false, requireAttestation: false, skipAttestation: false, cancellationToken);

    public Task<SelfUpdateOutcome> UpdateAsync(string? version, bool allowUnofficialSource, CancellationToken cancellationToken) =>
        UpdateAsync(version, allowUnofficialSource, requireAttestation: false, skipAttestation: false, cancellationToken);

    public Task<SelfUpdateOutcome> UpdateAsync(string? version, bool allowUnofficialSource, bool requireAttestation, CancellationToken cancellationToken) =>
        UpdateAsync(version, allowUnofficialSource, requireAttestation, skipAttestation: false, cancellationToken);

    public async Task<SelfUpdateCheck> CheckAsync(string? version, bool allowUnofficialSource, CancellationToken cancellationToken)
    {
        var repository = ResolveRepository();
        if (RefuseUnofficial(repository, allowUnofficialSource) is { } refusal)
        {
            return refusal;
        }

        var release = await ResolveReleaseAsync(repository, version, cancellationToken).ConfigureAwait(false);
        return BuildCheck(release, repository, version is not null);
    }

    public async Task<SelfUpdateOutcome> UpdateAsync(
        string? version,
        bool allowUnofficialSource,
        bool requireAttestation,
        bool skipAttestation,
        CancellationToken cancellationToken)
    {
        var attestationMode = ResolveAttestationMode(requireAttestation, skipAttestation);

        var repository = ResolveRepository();
        if (RefuseUnofficial(repository, allowUnofficialSource) is { } refusal)
        {
            throw new InvalidOperationException(refusal.Reason);
        }

        var release = await ResolveReleaseAsync(repository, version, cancellationToken).ConfigureAwait(false);
        var check = BuildCheck(release, repository, version is not null);
        if (!check.CanSelfUpdate)
        {
            throw new InvalidOperationException(check.Reason);
        }

        var assetName = check.AssetName!;
        if (!check.UpdateAvailable)
        {
            return new SelfUpdateOutcome(check.CurrentVersion, release.Version, check.ExecutablePath, assetName, null, Updated: false, "Already up to date.");
        }

        if (!release.AssetUrls.TryGetValue("checksums.txt", out var checksumsUrl))
        {
            throw new InvalidOperationException($"Release {release.Tag} publishes no checksums.txt; refusing to install an unverifiable binary.");
        }

        if (!release.AssetUrls.TryGetValue(assetName, out var assetUrl))
        {
            throw new InvalidOperationException($"Release {release.Tag} has no asset named {assetName} for this platform.");
        }

        var checksums = Encoding.UTF8.GetString(await _feed.DownloadAssetAsync(checksumsUrl, MaxChecksumsBytes, cancellationToken).ConfigureAwait(false));
        var expected = ParseChecksum(checksums, assetName)
            ?? throw new InvalidOperationException($"checksums.txt of release {release.Tag} has no SHA-256 for {assetName}; refusing to install.");

        var bytes = await _feed.DownloadAssetAsync(assetUrl, MaxAssetBytes, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Checksum mismatch for {assetName}: expected {expected}, got {actual}. The binary was not replaced.");
        }

        var (attestationVerified, attestationNote) = await ReplaceExecutableAsync(
            check.ExecutablePath,
            bytes,
            repository,
            attestationMode,
            cancellationToken).ConfigureAwait(false);

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(attestationNote))
        {
            notes.Add(attestationNote);
        }

        if (_environment.IsWindows)
        {
            notes.Add($"The previous binary was kept as {check.ExecutablePath}.old (a running image cannot be deleted); the next self-update removes it.");
        }

        var note = notes.Count == 0 ? null : string.Join(" ", notes);
        return new SelfUpdateOutcome(check.CurrentVersion, release.Version, check.ExecutablePath, assetName, actual, Updated: true, note, attestationVerified);
    }

    // The gate runs before any network call: a refused source is never even contacted.
    private SelfUpdateCheck? RefuseUnofficial(string repository, bool allowUnofficialSource)
    {
        if (allowUnofficialSource || string.Equals(repository, DefaultRepository, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new SelfUpdateCheck(
            _environment.ProductVersion,
            "unknown",
            "unknown",
            UpdateAvailable: false,
            AssetNameForHost(),
            _environment.ProcessPath,
            CanSelfUpdate: false,
            $"{RepositoryVariable} points updates at '{repository}' instead of the official {DefaultRepository}. " +
            "Its checksums.txt is only as trustworthy as that repository, so re-run with --allow-unofficial-source if this is intended, or unset the variable.",
            repository);
    }

    private async Task<ReleaseInfo> ResolveReleaseAsync(string repository, string? version, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return await _feed.GetLatestAsync(repository, cancellationToken).ConfigureAwait(false);
        }

        var trimmed = version.Trim();
        if (!VersionPattern().IsMatch(trimmed))
        {
            throw new InvalidOperationException($"'{TerminalText.Sanitize(trimmed)}' is not a release version (expected e.g. 0.4.0 or v0.4.0).");
        }

        var tag = trimmed.StartsWith('v') ? trimmed : "v" + trimmed;
        return await _feed.GetByTagAsync(repository, tag, cancellationToken).ConfigureAwait(false);
    }

    private SelfUpdateCheck BuildCheck(ReleaseInfo release, string repository, bool explicitVersion)
    {
        var current = _environment.ProductVersion;
        var assetName = AssetNameForHost();
        var executable = _environment.ProcessPath;
        var (canSelfUpdate, reason) = Capability(executable, assetName);
        var updateAvailable = explicitVersion
            ? CompareVersions(release.Version, current) != 0
            : CompareVersions(release.Version, current) > 0;

        return new SelfUpdateCheck(current, release.Version, release.Tag, updateAvailable, assetName, executable, canSelfUpdate, reason, repository);
    }

    private (bool CanSelfUpdate, string? Reason) Capability(string executable, string? assetName)
    {
        var processName = Path.GetFileNameWithoutExtension(executable);
        if (!string.Equals(processName, "dotver", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"self-update only works for the standalone dotver binary; this process is '{TerminalText.Sanitize(processName)}' (for example 'dotnet dotver.dll'). Update dotver the way it was installed.");
        }

        // The process is called dotver in these cases too, but the file belongs
        // to a package manager with its own integrity record (the SHA-256 pinned
        // in the npm tarball, the NuGet package, the WinGet manifest). Replacing
        // it here would swap that for a checksum published next to the binary.
        if (PackageManagerHint(executable) is { } hint)
        {
            return (false, $"This dotver was installed by a package manager; update it with: {hint}");
        }

        if (assetName is null)
        {
            return (false, $"No release asset is published for this platform ({_environment.RuntimeArchitecture}).");
        }

        if (!File.Exists(executable))
        {
            return (false, $"The running executable was not found at '{TerminalText.Sanitize(executable)}'.");
        }

        return (true, null);
    }

    private static string? PackageManagerHint(string executable)
    {
        var path = executable.Replace('\\', '/');
        if (path.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase))
        {
            return "npm install -g dotver@latest";
        }

        if (path.Contains("/.dotnet/tools/", StringComparison.OrdinalIgnoreCase))
        {
            return "dotnet tool update -g dotver";
        }

        if (path.Contains("/WinGet/", StringComparison.OrdinalIgnoreCase))
        {
            return "winget upgrade DotVer.DotVer";
        }

        return null;
    }

    private string? AssetNameForHost()
    {
        HostPlatform platform;
        try
        {
            platform = HostPlatformResolver.Resolve(_environment, FileExistsProbe);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return platform.Rid switch
        {
            "win-x64" => "dotver-win-x64.exe",
            "win-arm64" => "dotver-win-arm64.exe",
            "linux-x64" => "dotver-linux-x64",
            "linux-arm64" => "dotver-linux-arm64",
            "linux-musl-x64" => "dotver-linux-musl-x64",
            "linux-musl-arm64" => "dotver-linux-musl-arm64",
            "osx-arm64" => "dotver-osx-arm64",
            "osx-x64" => "dotver-osx-x64",
            _ => null
        };
    }

    private string ResolveRepository()
    {
        var configured = _environment.GetEnvironmentVariable(RepositoryVariable)?.Trim();
        if (string.IsNullOrEmpty(configured))
        {
            return DefaultRepository;
        }

        return RepositoryPattern().IsMatch(configured)
            ? configured
            : throw new InvalidOperationException($"{RepositoryVariable} must look like owner/repo.");
    }

    private AttestationMode ResolveAttestationMode(bool requireAttestation, bool skipAttestation)
    {
        if (requireAttestation && skipAttestation)
        {
            throw new InvalidOperationException("--require-attestation and --skip-attestation are mutually exclusive.");
        }

        var requiredByEnvironment = IsAttestationRequiredByEnvironment();
        if (skipAttestation)
        {
            if (requiredByEnvironment)
            {
                throw new InvalidOperationException(
                    $"{RequireAttestationVariable} is set in the environment, so --skip-attestation is not allowed.");
            }

            return AttestationMode.Skipped;
        }

        return requireAttestation || requiredByEnvironment
            ? AttestationMode.Required
            : AttestationMode.Opportunistic;
    }

    private bool IsAttestationRequiredByEnvironment()
    {
        var value = _environment.GetEnvironmentVariable(RequireAttestationVariable)?.Trim();
        return value is not null &&
               (value == "1" ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(bool AttestationVerified, string? AttestationNote)> ReplaceExecutableAsync(
        string target,
        byte[] bytes,
        string repository,
        AttestationMode attestationMode,
        CancellationToken cancellationToken)
    {
        var targetInfo = new FileInfo(target);
        var resolvedTarget = targetInfo.LinkTarget is not null
            ? targetInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? target
            : target;

        if (_environment.IsWritableByOthers(target) || _environment.IsWritableByOthers(resolvedTarget))
        {
            throw new InvalidOperationException(
                $"Refusing to replace '{TerminalText.Sanitize(resolvedTarget)}': it is in a location other users can write to.");
        }

        var directory = Path.GetDirectoryName(resolvedTarget)!;
        var temp = Path.Combine(directory, $".dotver-update-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            var (attestationVerified, attestationNote) = await VerifyAttestationAsync(
                temp,
                repository,
                attestationMode,
                cancellationToken).ConfigureAwait(false);

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.Exists(resolvedTarget)
                    ? (File.GetUnixFileMode(resolvedTarget) | UnixFileMode.UserRead | UnixFileMode.UserExecute) &
                      ~(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                      UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                      UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(temp, mode);
            }

            if (_environment.IsWindows)
            {
                // A running image can be renamed but not overwritten or deleted.
                var old = resolvedTarget + ".old";
                TryDelete(old);
                if (File.Exists(old))
                {
                    old = $"{resolvedTarget}.{Guid.NewGuid():N}.old";
                }

                File.Move(resolvedTarget, old);
                File.Move(temp, resolvedTarget);
                return (attestationVerified, attestationNote);
            }

            File.Move(temp, resolvedTarget, overwrite: true);
            return (attestationVerified, attestationNote);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private async Task<(bool Verified, string? Note)> VerifyAttestationAsync(
        string artifactPath,
        string repository,
        AttestationMode mode,
        CancellationToken cancellationToken)
    {
        if (mode == AttestationMode.Skipped)
        {
            return (false, "Build provenance attestation check was skipped (--skip-attestation); verified SHA-256 against checksums.txt only.");
        }

        if (_processRunner is null)
        {
            if (mode == AttestationMode.Required)
            {
                throw new InvalidOperationException("Build provenance attestation verification requires a process runner.");
            }

            return (false, "Build provenance attestation was not verified because no process runner was available (verified SHA-256 against checksums.txt only).");
        }

        var ghName = _environment.IsWindows ? "gh.exe" : "gh";
        var excluded = _paths is null ? null : new[] { _paths.Shims };
        var ghPath = ExecutableLocator.FindOnPath(_environment, ghName, excluded);
        if (ghPath is null)
        {
            if (mode == AttestationMode.Required)
            {
                throw new InvalidOperationException(
                    "GitHub CLI ('gh') was not found on PATH (the current directory is intentionally excluded); cannot verify build provenance attestation.");
            }

            return (false, "Build provenance attestation was not verified because GitHub CLI ('gh') was not found on PATH (verified SHA-256 against checksums.txt only; install 'gh' or pass --require-attestation to enforce provenance).");
        }

        var result = await _processRunner.RunAsync(
            new ProcessSpec(
                ghPath,
                ["attestation", "verify", artifactPath, "--repo", repository, "--signer-workflow", $"{repository}/.github/workflows/release.yml"],
                WorkingDirectory: _environment.HomeDirectory,
                MaxCapturedCharsPerStream: 8192),
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            var detail = TerminalText.Sanitize((result.StandardError.Length > 0 ? result.StandardError : result.StandardOutput).Trim());
            var guidance = mode == AttestationMode.Opportunistic
                ? " Authenticate GitHub CLI ('gh auth login' or GH_TOKEN), or pass --skip-attestation to rely on checksums.txt only."
                : string.Empty;
            throw new InvalidOperationException(
                $"Build provenance attestation verification failed for {Path.GetFileName(artifactPath)} ({repository})." +
                (detail.Length == 0 ? string.Empty : " " + detail) +
                guidance);
        }

        return (true, null);
    }

    private static void TryDelete(string path)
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
            // Still in use by a previous instance; leave it.
        }
    }

    internal static string? ParseChecksum(string checksums, string assetName)
    {
        foreach (var rawLine in checksums.Split('\n'))
        {
            var parts = rawLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            // Both "name  hash" (ours) and "hash  name" (sha256sum) layouts.
            var (name, hash) = parts[0].Length == 64 && parts[0].All(char.IsAsciiHexDigit)
                ? (parts[1].TrimStart('*'), parts[0])
                : (parts[0], parts[1]);
            if (string.Equals(name, assetName, StringComparison.OrdinalIgnoreCase) &&
                hash.Length == 64 && hash.All(char.IsAsciiHexDigit))
            {
                return hash.ToLowerInvariant();
            }
        }

        return null;
    }

    /// <summary>Compares release versions by SemVer 2.0 rules (numeric core, then dot-separated prerelease identifiers).</summary>
    internal static int CompareVersions(string left, string right)
    {
        var (leftCore, leftPre) = Split(left);
        var (rightCore, rightPre) = Split(right);
        var byCore = leftCore.CompareTo(rightCore);
        if (byCore != 0)
        {
            return byCore;
        }

        if (leftPre is null && rightPre is null)
        {
            return 0;
        }

        if (leftPre is null)
        {
            return 1;
        }

        if (rightPre is null)
        {
            return -1;
        }

        return ComparePrerelease(leftPre, rightPre);

        static (Version Core, string? Prerelease) Split(string value)
        {
            var trimmed = value.Trim().TrimStart('v', 'V');
            var plus = trimmed.IndexOf('+');
            if (plus >= 0)
            {
                trimmed = trimmed[..plus];
            }

            var dash = trimmed.IndexOf('-');
            var prerelease = dash >= 0 && dash + 1 < trimmed.Length ? trimmed[(dash + 1)..] : null;
            var core = dash >= 0 ? trimmed[..dash] : trimmed;
            if (core.Count(static c => c == '.') == 1)
            {
                core += ".0";
            }

            return (Version.TryParse(core, out var parsed) ? parsed : new Version(0, 0, 0), prerelease);
        }

        static int ComparePrerelease(string leftIdentifiers, string rightIdentifiers)
        {
            var leftParts = leftIdentifiers.Split('.');
            var rightParts = rightIdentifiers.Split('.');
            for (var i = 0; i < Math.Min(leftParts.Length, rightParts.Length); i++)
            {
                var a = leftParts[i];
                var b = rightParts[i];
                var aNumeric = long.TryParse(a, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var aValue);
                var bNumeric = long.TryParse(b, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bValue);
                var comparison = (aNumeric, bNumeric) switch
                {
                    (true, true) => aValue.CompareTo(bValue),
                    (true, false) => -1,
                    (false, true) => 1,
                    _ => string.Compare(a, b, StringComparison.OrdinalIgnoreCase)
                };

                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return leftParts.Length.CompareTo(rightParts.Length);
        }
    }

    [GeneratedRegex(@"\A[vV]?[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();
}
