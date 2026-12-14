using System.Text.Json;
using DotVer.Domain;

namespace DotVer.Application;

public sealed partial class InstallService : IInstallService
{
    private readonly DotVerPaths _paths;
    private readonly IEnvironmentContext _environment;
    private readonly IHttpResourceClient _httpResourceClient;
    private readonly IProcessRunner _processRunner;
    private readonly IInventoryService _inventoryService;
    private readonly IDownloadSources? _downloadSources;
    private readonly IReleaseCatalog _catalog;

    public InstallService(
        DotVerPaths paths,
        IEnvironmentContext environment,
        IHttpResourceClient httpResourceClient,
        IProcessRunner processRunner,
        IInventoryService inventoryService,
        IDownloadSources? downloadSources = null,
        IReleaseCatalog? catalog = null)
    {
        _paths = paths;
        _environment = environment;
        _httpResourceClient = httpResourceClient;
        _processRunner = processRunner;
        _inventoryService = inventoryService;
        _downloadSources = downloadSources;
        _catalog = catalog ?? new ReleaseCatalog(httpResourceClient, downloadSources);
    }

    private async Task<DownloadSources> ResolveSourcesAsync(CancellationToken cancellationToken) =>
        _downloadSources is null
            ? DownloadSources.Official
            : await _downloadSources.ResolveAsync(cancellationToken).ConfigureAwait(false);

    public async Task<InstallPlan> ResolveInstallPlanAsync(string token, CancellationToken cancellationToken)
    {
        if (SdkVersion.TryParse(token, out var exactVersion))
        {
            return new InstallPlan(token, exactVersion!.Raw, "Exact version requested by the user.", null);
        }

        var channels = await ListRemoteAsync(cancellationToken).ConfigureAwait(false);
        var normalized = token.Trim().ToLowerInvariant();

        ReleaseChannel? selectedChannel = normalized switch
        {
            "latest" => channels
                .Where(static channel => !string.Equals(channel.SupportPhase, "preview", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(ParseChannelVersion)
                .FirstOrDefault(),
            "lts" => channels
                .Where(channel => string.Equals(channel.ReleaseType, "lts", StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(channel.SupportPhase, "active", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(ParseChannelVersion)
                .FirstOrDefault(),
            "sts" => channels
                .Where(channel => string.Equals(channel.ReleaseType, "sts", StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(channel.SupportPhase, "active", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(ParseChannelVersion)
                .FirstOrDefault(),
            _ => channels.FirstOrDefault(channel =>
                string.Equals(channel.Channel, normalized, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(channel.Channel, NormalizeChannelToken(normalized), StringComparison.OrdinalIgnoreCase))
        };

        if (selectedChannel is null)
        {
            throw new InvalidOperationException($"Could not resolve '{token}' as a version or channel.");
        }

        // Remote metadata is untrusted input for path construction and for
        // installer arguments: fail closed on BOTH the version and the channel.
        if (!ReleaseCatalog.IsValidChannelName(selectedChannel.Channel))
        {
            throw new InvalidOperationException(
                $"Release metadata returned an invalid channel name '{TerminalText.Sanitize(selectedChannel.Channel)}'.");
        }

        if (!SdkVersion.TryParse(selectedChannel.LatestSdkVersion, out var latest))
        {
            throw new InvalidOperationException(
                $"Release metadata for channel {selectedChannel.Channel} returned an invalid SDK version '{TerminalText.Sanitize(selectedChannel.LatestSdkVersion)}'.");
        }

        // The parsed value, never the metadata string it was parsed from:
        // validation trims, so the raw string may still carry padding that
        // would end up in a directory name and an installer argument.
        return new InstallPlan(token, latest!.Raw, $"Channel {selectedChannel.Channel} resolved to {latest.Raw}.", selectedChannel);
    }

    public async Task<InstallOutcome> InstallAsync(string versionOrChannel, InstallOptions? options, CancellationToken cancellationToken)
    {
        var architecture = Architectures.Normalize(options?.Architecture, _environment.RuntimeArchitecture);
        var explicitArchitecture = options?.Architecture is null ? null : architecture;
        var plan = await ResolveInstallPlanAsync(versionOrChannel, cancellationToken).ConfigureAwait(false);

        var alreadyInstalled = (await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(sdk => sdk.IsManaged &&
                                   string.Equals(sdk.Version.Raw, plan.ResolvedVersion, StringComparison.OrdinalIgnoreCase) &&
                                   Architectures.MatchesHost(sdk.Architecture ?? _environment.RuntimeArchitecture, architecture));

        if (alreadyInstalled is not null)
        {
            return new InstallOutcome(plan, alreadyInstalled, true);
        }

        if (!SdkVersion.TryParse(plan.ResolvedVersion, out _))
        {
            throw new InvalidOperationException($"Refusing to install invalid SDK version '{plan.ResolvedVersion}'.");
        }

        Directory.CreateDirectory(_paths.ManagedInstalls);
        var installRoot = ResolveManagedInstallRoot(ManagedLeaf(plan.ResolvedVersion, architecture));
        await RunInstallScriptAsync(
            version: plan.ResolvedVersion,
            channel: null,
            runtime: null,
            explicitArchitecture,
            installRoot,
            cancellationToken).ConfigureAwait(false);

        var installed = (await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(sdk => sdk.IsManaged &&
                                   string.Equals(sdk.Version.Raw, plan.ResolvedVersion, StringComparison.OrdinalIgnoreCase) &&
                                   Architectures.MatchesHost(sdk.Architecture ?? _environment.RuntimeArchitecture, architecture));

        return new InstallOutcome(
            plan,
            installed ?? throw new InvalidOperationException($"Could not validate the installation of {plan.ResolvedVersion} ({architecture})."),
            false);
    }

    public async Task<MultiInstallResult> InstallManyAsync(
        IReadOnlyList<string> tokens,
        InstallOptions? options,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var architecture = Architectures.Normalize(options?.Architecture, _environment.RuntimeArchitecture);
        var requested = tokens
            .Select(static token => token?.Trim() ?? string.Empty)
            .Where(static token => token.Length > 0)
            .ToList();
        if (requested.Count == 0)
        {
            throw new InvalidOperationException("Pass at least one version or channel: dotver install 8.0 9.0 lts");
        }

        var entries = new List<MultiInstallEntry>(requested.Count);
        var produced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                progress?.Report($"Resolving {token}");
                var plan = await ResolveInstallPlanAsync(token, cancellationToken).ConfigureAwait(false);
                if (!produced.Add(plan.ResolvedVersion))
                {
                    // `8.0` and `8.0.412` can name the same SDK: install it once.
                    entries.Add(new MultiInstallEntry(token, plan, null, null, Duplicate: true));
                    continue;
                }

                progress?.Report($"Installing {plan.ResolvedVersion} ({architecture})");
                var outcome = await InstallAsync(token, options, cancellationToken).ConfigureAwait(false);
                entries.Add(new MultiInstallEntry(token, plan, outcome, null));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException or JsonException)
            {
                // One bad token must not abort the others; the caller reports it.
                entries.Add(new MultiInstallEntry(token, null, null, exception.Message));
            }
        }

        return new MultiInstallResult(entries);
    }

    public async Task<RuntimeInstallOutcome> InstallRuntimeAsync(
        string versionOrChannel,
        string runtime,
        string? architecture,
        CancellationToken cancellationToken)
    {
        var normalizedRuntime = NormalizeRuntime(runtime);
        var arch = Architectures.Normalize(architecture, _environment.RuntimeArchitecture);
        var explicitArchitecture = architecture is null ? null : arch;

        string? version = null;
        string? channel = null;
        string label;
        if (SdkVersion.TryParse(versionOrChannel.Trim(), out var exact))
        {
            version = exact!.Raw;
            label = version;
        }
        else
        {
            var plan = await ResolveInstallPlanAsync(versionOrChannel, cancellationToken).ConfigureAwait(false);
            channel = plan.Channel?.Channel
                ?? throw new InvalidOperationException($"Could not resolve '{TerminalText.Sanitize(versionOrChannel)}' as a runtime version or channel.");
            label = channel;
        }

        var leaf = $"{normalizedRuntime}-{label}" +
                   (Architectures.MatchesHost(arch, _environment.RuntimeArchitecture) ? string.Empty : $"--{arch}");
        var installRoot = ResolveContainedRoot(_paths.ManagedRuntimes, leaf);
        var frameworkDirectory = Path.Combine(installRoot, "shared", FrameworkDirectory(normalizedRuntime));

        var existing = ListVersionDirectories(frameworkDirectory);
        if (version is not null &&
            existing.Contains(version, StringComparer.OrdinalIgnoreCase) &&
            HasRuntimePayload(frameworkDirectory, version, normalizedRuntime))
        {
            return new RuntimeInstallOutcome(normalizedRuntime, label, installRoot, existing, WasAlreadyInstalled: true);
        }

        await RunInstallScriptAsync(version, channel, normalizedRuntime, explicitArchitecture, installRoot, cancellationToken)
            .ConfigureAwait(false);

        var installedVersions = ListVersionDirectories(frameworkDirectory);
        if (installedVersions.Count == 0 ||
            (version is not null &&
             (!installedVersions.Contains(version, StringComparer.OrdinalIgnoreCase) ||
              !HasRuntimePayload(frameworkDirectory, version, normalizedRuntime))) ||
            (version is null && !installedVersions.Any(v => HasRuntimePayload(frameworkDirectory, v, normalizedRuntime))))
        {
            throw new InvalidOperationException($"Could not validate the {normalizedRuntime} runtime installation in '{TerminalText.Sanitize(installRoot)}'.");
        }

        return new RuntimeInstallOutcome(normalizedRuntime, label, installRoot, installedVersions, WasAlreadyInstalled: false);
    }

    private async Task RunInstallScriptAsync(
        string? version,
        string? channel,
        string? runtime,
        string? architecture,
        string installRoot,
        CancellationToken cancellationToken)
    {
        // Never extract through a pre-planted link/junction in the target leaf.
        if (Directory.Exists(installRoot) && (File.GetAttributes(installRoot) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException($"Refusing to install into a symlinked directory: '{TerminalText.Sanitize(installRoot)}'.");
        }

        if (!_environment.IsWindows)
        {
            // No remote script on Linux/macOS: dotnet-install.sh carries no
            // signature dotver could check (Windows has Authenticode), and it
            // downloads the payload without verifying it. The archive is fetched
            // here instead and extracted only after its SHA-512 matches the
            // release metadata.
            await InstallFromReleaseArchiveAsync(version, channel, runtime, architecture, installRoot, cancellationToken).ConfigureAwait(false);
            return;
        }

        Directory.CreateDirectory(_paths.Scripts);
        Directory.CreateDirectory(installRoot);
        var sources = await ResolveSourcesAsync(cancellationToken).ConfigureAwait(false);

        var scriptPath = Path.Combine(_paths.Scripts, "dotnet-install.ps1");
        await _httpResourceClient.DownloadFileAsync(sources.PowerShellInstallScriptUrl, scriptPath, cancellationToken).ConfigureAwait(false);

        // Never resolve pwsh through the current directory (may be an untrusted repo).
        var powerShell = ExecutableLocator.FindOnPath(_environment, "pwsh.exe")
            ?? throw new InvalidOperationException("Could not find pwsh.exe on PATH (the current directory is intentionally excluded).");

        // TLS authenticates the CDN; Authenticode authenticates the publisher.
        await VerifyAuthenticodeSignatureAsync(powerShell, scriptPath, cancellationToken).ConfigureAwait(false);

        var args = new List<string> { "-NoProfile", "-File", scriptPath, "-InstallDir", installRoot, "-NoPath" };
        if (version is not null)
        {
            args.AddRange(["-Version", version]);
        }
        else
        {
            args.AddRange(["-Channel", channel!]);
        }

        if (runtime is not null)
        {
            args.AddRange(["-Runtime", runtime]);
        }

        if (architecture is not null)
        {
            args.AddRange(["-Architecture", architecture]);
        }

        // The home directory, not the caller's: the current directory may be a
        // cloned repository and the script resolves relative things against it.
        var result = await _processRunner.RunAsync(
            new ProcessSpec(powerShell, args, WorkingDirectory: _environment.HomeDirectory),
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(DescribeScriptFailure(result.StandardError));
        }
    }

    // The script's stderr is remote-influenced text on its way to the terminal:
    // no control characters, and only the tail (where the reason is).
    private static string DescribeScriptFailure(string standardError)
    {
        const int maxLength = 2000;
        var text = TerminalText.Sanitize(standardError).Trim();
        if (text.Length == 0)
        {
            return "The install script failed without an error message.";
        }

        return text.Length <= maxLength ? text : "[...] " + text[^maxLength..];
    }

    // Runs under -Command with the script path supplied through the environment,
    // so no quoting rule of PowerShell can be confused by the path itself.
    private const string AuthenticodeCheck =
        "$ErrorActionPreference = 'Stop'; " +
        "$signature = Get-AuthenticodeSignature -LiteralPath $env:DOTVER_SCRIPT; " +
        "if ($signature.Status -ne 'Valid') { Write-Error ('Signature status: ' + $signature.Status); exit 1 }; " +
        "if ($signature.SignerCertificate.Subject -notmatch '(^|, )CN=Microsoft Corporation(,|$)') { Write-Error ('Unexpected signer: ' + $signature.SignerCertificate.Subject); exit 2 }; " +
        "exit 0";

    private async Task VerifyAuthenticodeSignatureAsync(string powerShell, string scriptPath, CancellationToken cancellationToken)
    {
        var spec = new ProcessSpec(
            powerShell,
            ["-NoProfile", "-NonInteractive", "-Command", AuthenticodeCheck],
            WorkingDirectory: _environment.HomeDirectory,
            EnvironmentVariables: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["DOTVER_SCRIPT"] = scriptPath });

        var result = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            return;
        }

        // Do not leave an unverified script lying around in the cache.
        try
        {
            File.Delete(scriptPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup; the refusal below is what matters.
        }

        throw new InvalidOperationException(
            "Refusing to run dotnet-install.ps1: its Authenticode signature is missing, invalid or not issued to Microsoft Corporation. " +
            TerminalText.Sanitize(result.StandardError.Trim()));
    }

    private string ManagedLeaf(string version, string architecture) =>
        Architectures.MatchesHost(architecture, _environment.RuntimeArchitecture)
            ? version
            : $"{version}--{architecture}";

    private string NormalizeRuntime(string runtime)
    {
        var normalized = runtime.Trim().ToLowerInvariant();
        if (normalized is not ("dotnet" or "aspnetcore" or "windowsdesktop"))
        {
            throw new InvalidOperationException($"Unknown runtime '{TerminalText.Sanitize(runtime.Trim())}'. Supported: dotnet, aspnetcore, windowsdesktop.");
        }

        if (normalized == "windowsdesktop" && !_environment.IsWindows)
        {
            throw new InvalidOperationException("The windowsdesktop runtime is only available on Windows.");
        }

        return normalized;
    }

    private static string FrameworkDirectory(string runtime) => runtime switch
    {
        "aspnetcore" => "Microsoft.AspNetCore.App",
        "windowsdesktop" => "Microsoft.WindowsDesktop.App",
        _ => "Microsoft.NETCore.App"
    };

    private static IReadOnlyList<string> ListVersionDirectories(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateDirectories(directory)
                .Select(Path.GetFileName)
                .Where(static name => name is not null && SdkVersion.TryParse(name, out _))
                .Select(static name => name!)
                .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];

    private static bool HasRuntimePayload(string frameworkDirectory, string version, string runtime)
    {
        var versionDirectory = Path.Combine(frameworkDirectory, version);
        if (!Directory.Exists(versionDirectory))
        {
            return false;
        }

        var frameworkName = FrameworkDirectory(runtime);
        return File.Exists(Path.Combine(versionDirectory, frameworkName + ".dll")) ||
               File.Exists(Path.Combine(versionDirectory, frameworkName + ".deps.json"));
    }

    public async Task<IReadOnlyList<ReleaseChannel>> ListRemoteAsync(CancellationToken cancellationToken)
    {
        var sources = await ResolveSourcesAsync(cancellationToken).ConfigureAwait(false);
        var payload = await _httpResourceClient.GetStringAsync(sources.ReleasesIndexUrl, cancellationToken).ConfigureAwait(false);

        // Remote metadata is untrusted input: a malformed document fails with one
        // clear error and a malformed entry is skipped.
        return ReleaseCatalog.ParseIndex(payload);
    }

    private string ResolveManagedInstallRoot(string leaf) => ResolveContainedRoot(_paths.ManagedInstalls, leaf);

    private string ResolveContainedRoot(string baseDirectory, string leaf)
    {
        // The leaf must be a single directory name: no separators, no traversal.
        if (string.IsNullOrWhiteSpace(leaf) || !string.Equals(Path.GetFileName(leaf), leaf, StringComparison.Ordinal) ||
            leaf.Contains(Path.DirectorySeparatorChar) || leaf.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new InvalidOperationException($"Refusing to use '{leaf}' as a managed install directory.");
        }

        var managedRoot = Path.GetFullPath(baseDirectory);
        var candidate = Path.GetFullPath(Path.Combine(managedRoot, leaf));
        var comparison = _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(managedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
        {
            throw new InvalidOperationException($"Refusing to install outside the managed directory: '{TerminalText.Sanitize(candidate)}'.");
        }

        return candidate;
    }

    private static Version ParseChannelVersion(ReleaseChannel channel)
    {
        var value = channel.Channel.Contains('.', StringComparison.Ordinal) ? channel.Channel : channel.Channel + ".0";
        return Version.TryParse(value, out var version) ? version : new Version(0, 0);
    }

    private static string NormalizeChannelToken(string token) =>
        token.EndsWith(".0", StringComparison.OrdinalIgnoreCase)
            ? token
            : token.Contains('.', StringComparison.Ordinal) ? token : token + ".0";
}
