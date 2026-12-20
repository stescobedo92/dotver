using DotVer.Domain;

namespace DotVer.Application;

public sealed class PruneService : IPruneService
{
    private readonly IInventoryService _inventoryService;
    private readonly IStateService _stateService;
    private readonly IGlobalJsonService _globalJsonService;
    private readonly IEnvironmentContext _environment;
    private readonly IWorkspaceService? _workspaceService;

    public PruneService(
        IInventoryService inventoryService,
        IStateService stateService,
        IGlobalJsonService globalJsonService,
        IEnvironmentContext environment,
        IWorkspaceService? workspaceService = null)
    {
        _inventoryService = inventoryService;
        _stateService = stateService;
        _globalJsonService = globalJsonService;
        _environment = environment;
        _workspaceService = workspaceService;
    }

    public Task<PruneResult> PruneAsync(bool keepLatestPerChannel, bool execute, CancellationToken cancellationToken) =>
        PruneAsync(keepLatestPerChannel, execute, workspaceDirectories: null, cancellationToken);

    public async Task<PruneResult> PruneAsync(
        bool keepLatestPerChannel,
        bool execute,
        IReadOnlyList<string>? workspaceDirectories,
        CancellationToken cancellationToken)
    {
        var inventory = await _inventoryService.ScanAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        var config = await _stateService.GetConfigAsync(cancellationToken).ConfigureAwait(false);
        var managed = inventory.Where(static sdk => sdk.IsManaged).ToList();

        // Latest is computed per (channel, architecture): a foreign build must
        // never become the channel representative that condemns the native one.
        var latestByChannel = managed
            .GroupBy(sdk => ChannelArchKey(sdk), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group.OrderByDescending(static sdk => sdk.Version).First().Version.Raw,
                StringComparer.OrdinalIgnoreCase);

        var pin = _globalJsonService.TryFind(_environment.CurrentDirectory);
        var pinMatched = pin is null ? null : GlobalJsonMatcher.Match(pin, inventory, _environment.RuntimeArchitecture);
        var pinMatchedVersion = pinMatched?.Version.Raw;
        var pinMatchedRoot = pinMatched?.HostRoot;
        var workspacePins = await CollectWorkspaceProtectionsAsync(config, inventory, workspaceDirectories, cancellationToken)
            .ConfigureAwait(false);

        var entries = new List<PruneEntry>();
        long total = 0;
        long reclaimable = 0;

        foreach (var sdk in managed.OrderByDescending(static sdk => sdk.Version))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var size = ComputeSizeBytes(sdk.HostRoot, cancellationToken);
            total += size;
            var channel = ChannelOf(sdk);
            var version = sdk.Version.Raw;

            var protectedReason = ProtectedReason(config, pin, pinMatchedVersion, version, pinMatchedRoot, sdk.HostRoot, workspacePins);

            var isLatest = string.Equals(latestByChannel[ChannelArchKey(sdk)], version, StringComparison.OrdinalIgnoreCase);
            if (!keepLatestPerChannel || isLatest)
            {
                entries.Add(new PruneEntry(version, channel, size, sdk.HostRoot, PruneAction.Keep,
                    isLatest && keepLatestPerChannel ? "latest in channel" : null, sdk.Architecture));
                continue;
            }

            if (protectedReason is not null)
            {
                entries.Add(new PruneEntry(version, channel, size, sdk.HostRoot, PruneAction.Skipped, protectedReason, sdk.Architecture));
                continue;
            }

            reclaimable += size;
            if (!execute)
            {
                entries.Add(new PruneEntry(version, channel, size, sdk.HostRoot, PruneAction.WouldRemove, null, sdk.Architecture));
                continue;
            }

            try
            {
                // Re-validate against fresh config/pins right before deleting:
                // another terminal may have pointed current/default/an alias at
                // this version since the initial snapshot. A residual race with
                // the delete itself remains (no cross-process lock in dotver).
                var freshConfig = await _stateService.GetConfigAsync(cancellationToken).ConfigureAwait(false);
                var freshPin = _globalJsonService.TryFind(_environment.CurrentDirectory);
                var freshMatchedSdk = freshPin is null ? null : GlobalJsonMatcher.Match(freshPin, inventory, _environment.RuntimeArchitecture);
                var freshWorkspacePins = await CollectWorkspaceProtectionsAsync(freshConfig, inventory, workspaceDirectories, cancellationToken)
                    .ConfigureAwait(false);
                var nowProtected = ProtectedReason(
                    freshConfig,
                    freshPin,
                    freshMatchedSdk?.Version.Raw,
                    version,
                    freshMatchedSdk?.HostRoot,
                    sdk.HostRoot,
                    freshWorkspacePins);
                if (nowProtected is not null)
                {
                    reclaimable -= size;
                    entries.Add(new PruneEntry(version, channel, size, sdk.HostRoot, PruneAction.Skipped, nowProtected, sdk.Architecture));
                    continue;
                }

                // Delete by installation identity, never by version string:
                // with multi-arch builds a version does not identify a build.
                await _stateService.UninstallManagedAsync(sdk, cancellationToken).ConfigureAwait(false);
                entries.Add(new PruneEntry(version, channel, size, sdk.HostRoot, PruneAction.Removed, null, sdk.Architecture));
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                entries.Add(new PruneEntry(version, channel, size, sdk.HostRoot, PruneAction.Failed, Sanitize(exception.Message), sdk.Architecture));
            }
        }

        return new PruneResult(entries, total, reclaimable, DryRun: !execute);
    }

    private sealed record WorkspaceProtections(HashSet<string> Versions, HashSet<string> Roots);

    private async Task<WorkspaceProtections> CollectWorkspaceProtectionsAsync(
        DotVerConfig config,
        IReadOnlyList<SdkInstallation> inventory,
        IReadOnlyList<string>? extraWorkspaces,
        CancellationToken cancellationToken)
    {
        var pathComparer = _environment.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var roots = (config.ProtectedWorkspaces ?? [])
            .Concat(extraWorkspaces ?? [])
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim(), _environment.CurrentDirectory)))
            .Distinct(pathComparer)
            .ToList();

        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostRoots = new HashSet<string>(pathComparer);

        foreach (var root in roots)
        {
            if (!Directory.Exists(root) || GlobalJsonService.IsDirectoryLink(root))
            {
                continue;
            }

            if (_workspaceService is not null)
            {
                var scan = await _workspaceService.ScanAsync(root, cancellationToken).ConfigureAwait(false);
                foreach (var entry in scan.Entries)
                {
                    if (entry.Invalid)
                    {
                        continue;
                    }

                    if (_globalJsonService.TryRead(entry.FilePath) is { } request)
                    {
                        RecordPin(request, inventory, versions, hostRoots);
                    }
                    else if (!string.IsNullOrWhiteSpace(entry.MatchedVersion))
                    {
                        versions.Add(entry.MatchedVersion);
                    }
                }
            }
            else if (_globalJsonService.TryFind(root) is { } direct)
            {
                RecordPin(direct, inventory, versions, hostRoots);
            }
        }

        return new WorkspaceProtections(versions, hostRoots);
    }

    private void RecordPin(
        GlobalJsonRequest request,
        IReadOnlyList<SdkInstallation> inventory,
        HashSet<string> versions,
        HashSet<string> hostRoots)
    {
        versions.Add(request.Version.Raw);
        var matched = GlobalJsonMatcher.Match(request, inventory, _environment.RuntimeArchitecture);
        if (matched is not null)
        {
            versions.Add(matched.Version.Raw);
            hostRoots.Add(matched.HostRoot);
        }
    }

    private static string? ProtectedReason(
        DotVerConfig config,
        GlobalJsonRequest? pin,
        string? pinMatchedVersion,
        string version,
        string? pinMatchedRoot = null,
        string? candidateRoot = null,
        WorkspaceProtections? workspacePins = null)
    {
        if (string.Equals(config.CurrentVersion, version, StringComparison.OrdinalIgnoreCase))
        {
            return "current version";
        }

        if (string.Equals(config.DefaultVersion, version, StringComparison.OrdinalIgnoreCase))
        {
            return "default version";
        }

        if (config.Aliases.Values.Contains(version, StringComparer.OrdinalIgnoreCase))
        {
            return "targeted by an alias";
        }

        if (pin is not null &&
            (string.Equals(pin.Version.Raw, version, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(pinMatchedVersion, version, StringComparison.OrdinalIgnoreCase) ||
             // Identity check: the exact installation the pin resolves to is
             // protected even if another build shares its version string.
             (pinMatchedRoot is not null && candidateRoot is not null &&
              string.Equals(pinMatchedRoot, candidateRoot, StringComparison.OrdinalIgnoreCase))))
        {
            return "pinned by global.json";
        }

        if (workspacePins is not null &&
            (workspacePins.Versions.Contains(version) ||
             (candidateRoot is not null && workspacePins.Roots.Contains(candidateRoot))))
        {
            return "pinned in workspace";
        }

        return null;
    }

    private static string ChannelOf(SdkInstallation sdk) => $"{sdk.Version.Major}.{sdk.Version.Minor}";

    private string ChannelArchKey(SdkInstallation sdk) =>
        $"{ChannelOf(sdk)}|{sdk.Architecture ?? _environment.RuntimeArchitecture}";

    private static string Sanitize(string value) =>
        new(value.Where(static c => !char.IsControl(c)).ToArray());

    private static long ComputeSizeBytes(string root, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        // Never measure through a linked install root itself.
        var rootInfo = new DirectoryInfo(root);
        if (rootInfo.LinkTarget is not null || (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return 0;
        }

        long total = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // Never follow links/junctions while measuring.
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A vanishing/locked file must not fail the whole report.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return total;
        }

        return total;
    }
}
