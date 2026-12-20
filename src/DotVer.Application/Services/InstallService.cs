using System.Text.Json;
using DotVer.Domain;

namespace DotVer.Application;

public sealed partial class InstallService : IInstallService
{
    private readonly DotVerPaths _paths;
    private readonly IEnvironmentContext _environment;
    private readonly IHttpResourceClient _httpResourceClient;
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
        ArgumentNullException.ThrowIfNull(processRunner);
        _paths = paths;
        _environment = environment;
        _httpResourceClient = httpResourceClient;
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
        var rootInfo = new DirectoryInfo(Path.TrimEndingDirectorySeparator(installRoot));
        if (rootInfo.LinkTarget is not null || (rootInfo.Exists && (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidOperationException($"Refusing to install into a symlinked directory: '{TerminalText.Sanitize(installRoot)}'.");
        }

        // Every platform installs directly from the official release archive
        // (.zip on Windows, .tar.gz on Unix) after verifying its SHA-512 against
        // release metadata, avoiding remote script execution entirely.
        await InstallFromReleaseArchiveAsync(version, channel, runtime, architecture, installRoot, cancellationToken).ConfigureAwait(false);
    }

    private string ManagedLeaf(string version, string architecture) =>
        Architectures.MatchesHost(architecture, _environment.RuntimeArchitecture)
            ? version
            : $"{version}--{architecture}";

    internal string NormalizeRuntime(string runtime) => NormalizeRuntime(runtime, _environment.IsWindows);

    internal static string NormalizeRuntime(string runtime, bool isWindows)
    {
        var normalized = runtime.Trim().ToLowerInvariant();
        if (normalized is not ("dotnet" or "aspnetcore" or "windowsdesktop"))
        {
            throw new InvalidOperationException($"Unknown runtime '{TerminalText.Sanitize(runtime.Trim())}'. Supported: dotnet, aspnetcore, windowsdesktop.");
        }

        if (normalized == "windowsdesktop" && !isWindows)
        {
            throw new InvalidOperationException("The windowsdesktop runtime is only available on Windows.");
        }

        return normalized;
    }

    internal static string FrameworkDirectory(string runtime) => runtime switch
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

    internal static bool HasRuntimePayload(string frameworkDirectory, string version, string runtime)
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
