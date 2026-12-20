using System.Text.Json;
using System.Text.Json.Nodes;
using DotVer.Domain;

namespace DotVer.Application;

/// <summary>
/// Generates, reads, verifies, and synchronizes reproducible multi-platform
/// <c>dotver.lock.json</c> manifests with Microsoft-anchored SHA-512 digests.
/// </summary>
public sealed class LockfileService : ILockfileService
{
    public const string DefaultFileName = "dotver.lock.json";
    private const int CurrentSchemaVersion = 1;
    private const long MaxLockfileBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static IReadOnlyList<string> DefaultRids { get; } =
    [
        "win-x64", "win-arm64",
        "linux-x64", "linux-arm64",
        "linux-musl-x64", "linux-musl-arm64",
        "osx-arm64", "osx-x64"
    ];

    private readonly ISdkDownloadService _downloadService;
    private readonly IWorkspaceService _workspaceService;
    private readonly IGlobalJsonService _globalJsonService;
    private readonly IInventoryService _inventoryService;
    private readonly IInstallService _installService;
    private readonly IReleaseCatalog _catalog;
    private readonly IToolSyncService _toolSyncService;
    private readonly IWorkloadSyncService _workloadSyncService;
    private readonly IEnvironmentContext _environment;

    public LockfileService(
        ISdkDownloadService downloadService,
        IWorkspaceService workspaceService,
        IGlobalJsonService globalJsonService,
        IInventoryService inventoryService,
        IInstallService installService,
        IReleaseCatalog catalog,
        IToolSyncService toolSyncService,
        IWorkloadSyncService workloadSyncService,
        IEnvironmentContext environment)
    {
        _downloadService = downloadService;
        _workspaceService = workspaceService;
        _globalJsonService = globalJsonService;
        _inventoryService = inventoryService;
        _installService = installService;
        _catalog = catalog;
        _toolSyncService = toolSyncService;
        _workloadSyncService = workloadSyncService;
        _environment = environment;
    }

    public async Task<(string LockfilePath, DotVerLockfile Lockfile)> GenerateAsync(
        string directory,
        string? lockfilePath,
        IReadOnlyList<string>? rids,
        bool fromWorkspace,
        CancellationToken cancellationToken)
    {
        var baseDir = Path.GetFullPath(
            string.IsNullOrWhiteSpace(directory) ? _environment.CurrentDirectory : directory.Trim(),
            _environment.CurrentDirectory);
        if (!Directory.Exists(baseDir))
        {
            throw new InvalidOperationException($"Directory '{TerminalText.Sanitize(baseDir)}' does not exist.");
        }

        GlobalJsonService.EnsureNoLinkedDirectories(baseDir, _environment.CurrentDirectory);
        var destination = ResolveLockfilePath(baseDir, lockfilePath);
        EnsureLockfileLocationSafe(destination);

        var tokens = await CollectTargetTokensAsync(baseDir, fromWorkspace, cancellationToken).ConfigureAwait(false);
        var targetRids = rids is { Count: > 0 } ? rids : DefaultRids;
        var batch = await _downloadService.PlanAsync(tokens, targetRids, baseDir, cancellationToken).ConfigureAwait(false);

        var firstFailure = batch.Entries.FirstOrDefault(static entry => entry.Error is not null || entry.Archive?.Sha512 is null);
        if (firstFailure is not null)
        {
            throw new InvalidOperationException(
                firstFailure.Error ??
                $"Could not resolve a trusted SHA-512 for {firstFailure.RequestedToken} ({firstFailure.Rid}).");
        }

        var sdks = batch.Entries
            .GroupBy(static entry => entry.ResolvedVersion!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static group => SdkVersion.Parse(group.Key))
            .Select(group =>
            {
                var parsed = SdkVersion.Parse(group.Key);
                var channel = $"{parsed.Major}.{parsed.Minor}";
                var artifacts = group
                    .OrderBy(static entry => entry.Rid, StringComparer.Ordinal)
                    .ToDictionary(
                        static entry => entry.Rid,
                        static entry => new LockedArtifact(entry.Rid, entry.Archive!.FileName, entry.Archive.Url, entry.Archive.Sha512!),
                        StringComparer.Ordinal);
                return new LockedSdk(parsed.Raw, channel, artifacts);
            })
            .ToList();

        var tools = (await _toolSyncService.ListAsync(cancellationToken).ConfigureAwait(false)).Tools;
        var workloads = (await _workloadSyncService.ListAsync(cancellationToken).ConfigureAwait(false)).Workloads;
        var lockfile = new DotVerLockfile(CurrentSchemaVersion, sdks, tools, workloads);

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        GlobalJsonService.EnsureNoLinkedDirectories(Path.GetDirectoryName(destination)!);
        GlobalJsonService.WriteAtomically(destination, Serialize(lockfile));

        return (destination, lockfile);
    }

    public DotVerLockfile Read(string lockfilePath)
    {
        var fullPath = ResolveLockfilePath(_environment.CurrentDirectory, lockfilePath);
        EnsureLockfileLocationSafe(fullPath);

        if (!File.Exists(fullPath) && new FileInfo(fullPath).LinkTarget is null)
        {
            throw new InvalidOperationException($"Lockfile '{TerminalText.Sanitize(fullPath)}' does not exist.");
        }

        using var stream = GlobalJsonService.OpenRegularFile(fullPath)
            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(fullPath)}' is a symbolic link or not a regular file; refusing to read it.");
        var bytes = GlobalJsonService.ReadBounded(stream, MaxLockfileBytes)
            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(fullPath)}' exceeds the {MaxLockfileBytes}-byte limit.");

        return ParseAndValidate(fullPath, GlobalJsonService.StripUtf8Bom(bytes).Span);
    }

    public async Task<LockVerifyResult> VerifyAsync(string? lockfilePath, CancellationToken cancellationToken)
    {
        var fullPath = ResolveLockfilePath(_environment.CurrentDirectory, lockfilePath);
        var lockfile = Read(fullPath);
        var hostRid = HostPlatformResolver.Resolve(_environment).Rid;
        var inventory = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);

        var entries = new List<LockVerifyEntry>(lockfile.Sdks.Count);
        foreach (var sdk in lockfile.Sdks)
        {
            if (!sdk.Artifacts.TryGetValue(hostRid, out var artifact))
            {
                entries.Add(new LockVerifyEntry(sdk.Version, hostRid, string.Empty, Installed: false));
                continue;
            }

            var installed = inventory.Any(candidate =>
                string.Equals(candidate.Version.Raw, sdk.Version, StringComparison.OrdinalIgnoreCase) &&
                Architectures.MatchesHost(candidate.Architecture, _environment.RuntimeArchitecture) &&
                candidate.CanBeUsedDirectly);
            entries.Add(new LockVerifyEntry(sdk.Version, hostRid, artifact.Sha512, installed));
        }

        return new LockVerifyResult(fullPath, hostRid, entries);
    }

    public async Task<LockSyncResult> SyncAsync(
        string? lockfilePath,
        bool syncTools,
        bool syncWorkloads,
        CancellationToken cancellationToken)
    {
        var fullPath = ResolveLockfilePath(_environment.CurrentDirectory, lockfilePath);
        var lockfile = Read(fullPath);
        var hostPlatform = HostPlatformResolver.Resolve(_environment);
        var hostRid = hostPlatform.Rid;
        var inventory = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);

        var missing = new List<LockedSdk>();
        var alreadyPresent = new List<string>();
        foreach (var sdk in lockfile.Sdks)
        {
            if (!sdk.Artifacts.ContainsKey(hostRid))
            {
                throw new InvalidOperationException(
                    $"Lockfile '{TerminalText.Sanitize(fullPath)}' contains no artifact entry for host RID '{hostRid}' on SDK {sdk.Version}.");
            }

            var exists = inventory.Any(candidate =>
                candidate.IsManaged &&
                string.Equals(candidate.Version.Raw, sdk.Version, StringComparison.OrdinalIgnoreCase) &&
                Architectures.MatchesHost(candidate.Architecture, _environment.RuntimeArchitecture));
            if (exists)
            {
                alreadyPresent.Add(sdk.Version);
            }
            else
            {
                missing.Add(sdk);
            }
        }

        if (missing.Count > 0)
        {
            var channels = await _installService.ListRemoteAsync(cancellationToken).ConfigureAwait(false);
            var catalogs = new Dictionary<string, ChannelCatalog>(StringComparer.OrdinalIgnoreCase);

            foreach (var lockedSdk in missing)
            {
                if (!catalogs.TryGetValue(lockedSdk.Channel, out var catalog))
                {
                    var releaseChannel = channels.FirstOrDefault(c => string.Equals(c.Channel, lockedSdk.Channel, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"Channel {lockedSdk.Channel} is not in the releases index.");
                    catalog = await _catalog.LoadAsync(releaseChannel, cancellationToken).ConfigureAwait(false);
                    catalogs[lockedSdk.Channel] = catalog;
                }

                if (!catalog.Sdks.TryGetValue(lockedSdk.Version, out var files) ||
                    ReleaseCatalog.Select(files, hostPlatform) is not { } officialFile ||
                    officialFile.Sha512 is null)
                {
                    throw new InvalidOperationException(
                        $"Official release metadata does not publish a trusted SHA-512 for locked SDK {lockedSdk.Version} ({hostRid}).");
                }

                var lockedArtifact = lockedSdk.Artifacts[hostRid];
                if (!string.Equals(officialFile.Sha512, lockedArtifact.Sha512, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Refusing to sync locked SDK {lockedSdk.Version} ({hostRid}): lockfile SHA-512 ({lockedArtifact.Sha512}) does not match trusted release metadata ({officialFile.Sha512}).");
                }
            }
        }

        var installed = new List<string>(missing.Count);
        foreach (var lockedSdk in missing)
        {
            var outcome = await _installService.InstallAsync(lockedSdk.Version, options: null, cancellationToken).ConfigureAwait(false);
            installed.Add(outcome.Installation.Version.Raw);
        }

        var toolsSynced = 0;
        var workloadsSynced = 0;
        if ((syncTools && lockfile.Tools.Count > 0) || (syncWorkloads && lockfile.Workloads.Count > 0))
        {
            var refreshed = await _inventoryService.ScanAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
            var primaryVersion = lockfile.Sdks
                .Select(static s => SdkVersion.Parse(s.Version))
                .OrderByDescending(static v => v)
                .FirstOrDefault()?.Raw;
            var primarySdk = primaryVersion is null
                ? null
                : refreshed.FirstOrDefault(sdk =>
                    sdk.CanBeUsedDirectly &&
                    string.Equals(sdk.Version.Raw, primaryVersion, StringComparison.OrdinalIgnoreCase) &&
                    Architectures.MatchesHost(sdk.Architecture, _environment.RuntimeArchitecture));

            if (primarySdk is not null)
            {
                if (syncTools && lockfile.Tools.Count > 0)
                {
                    foreach (var tool in lockfile.Tools)
                    {
                        await _toolSyncService.AddAsync(tool.Id, tool.Version, cancellationToken).ConfigureAwait(false);
                    }

                    var toolResult = await _toolSyncService.SyncAsync(primarySdk, cancellationToken).ConfigureAwait(false);
                    toolsSynced = toolResult.Tools.Count(static t => t.Succeeded);
                }

                if (syncWorkloads && lockfile.Workloads.Count > 0)
                {
                    foreach (var workload in lockfile.Workloads)
                    {
                        await _workloadSyncService.AddAsync(workload, cancellationToken).ConfigureAwait(false);
                    }

                    var workloadResult = await _workloadSyncService.SyncAsync(primarySdk, cancellationToken).ConfigureAwait(false);
                    workloadsSynced = workloadResult.Workloads.Count(static w => w.Succeeded);
                }
            }
        }

        return new LockSyncResult(fullPath, hostRid, installed, alreadyPresent, toolsSynced, workloadsSynced);
    }

    private async Task<IReadOnlyList<string>> CollectTargetTokensAsync(string baseDir, bool fromWorkspace, CancellationToken cancellationToken)
    {
        if (fromWorkspace)
        {
            var scan = await _workspaceService.ScanAsync(baseDir, cancellationToken).ConfigureAwait(false);
            var pinned = scan.Entries
                .Where(static entry => !entry.Invalid && !string.IsNullOrWhiteSpace(entry.RequestedVersion))
                .Select(static entry => entry.RequestedVersion!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (pinned.Count == 0)
            {
                throw new InvalidOperationException($"No valid global.json pins found under '{TerminalText.Sanitize(baseDir)}'.");
            }

            return pinned;
        }

        if (_globalJsonService.TryFind(baseDir) is { } localPin)
        {
            return [localPin.Version.Raw];
        }

        var inventory = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);
        var managed = inventory
            .Where(sdk => sdk.IsManaged && Architectures.MatchesHost(sdk.Architecture, _environment.RuntimeArchitecture))
            .Select(static sdk => sdk.Version.Raw)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (managed.Count == 0)
        {
            throw new InvalidOperationException("No global.json pin or managed SDK found to lock. Install or pin an SDK first.");
        }

        return managed;
    }

    private string ResolveLockfilePath(string baseDir, string? lockfilePath) =>
        string.IsNullOrWhiteSpace(lockfilePath)
            ? Path.Combine(baseDir, DefaultFileName)
            : Path.GetFullPath(lockfilePath.Trim(), _environment.CurrentDirectory);

    private static void EnsureLockfileLocationSafe(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        if (Directory.Exists(directory))
        {
            GlobalJsonService.EnsureNoLinkedDirectories(directory);
        }

        var info = new FileInfo(fullPath);
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidOperationException($"'{TerminalText.Sanitize(fullPath)}' is a symbolic link or reparse point; refusing to use it.");
        }
    }

    private static string Serialize(DotVerLockfile lockfile)
    {
        var sdksNode = new JsonArray();
        foreach (var sdk in lockfile.Sdks)
        {
            var artifactsNode = new JsonObject();
            foreach (var (rid, artifact) in sdk.Artifacts.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                artifactsNode[rid] = new JsonObject
                {
                    ["fileName"] = artifact.FileName,
                    ["url"] = artifact.Url,
                    ["sha512"] = artifact.Sha512
                };
            }

            sdksNode.Add(new JsonObject
            {
                ["version"] = sdk.Version,
                ["channel"] = sdk.Channel,
                ["artifacts"] = artifactsNode
            });
        }

        var toolsNode = new JsonArray();
        foreach (var tool in lockfile.Tools)
        {
            var entry = new JsonObject { ["id"] = tool.Id };
            if (tool.Version is not null)
            {
                entry["version"] = tool.Version;
            }

            toolsNode.Add(entry);
        }

        var workloadsNode = new JsonArray();
        foreach (var workload in lockfile.Workloads)
        {
            workloadsNode.Add(workload);
        }

        var root = new JsonObject
        {
            ["schemaVersion"] = lockfile.SchemaVersion,
            ["sdks"] = sdksNode,
            ["tools"] = toolsNode,
            ["workloads"] = workloadsNode
        };

        return root.ToJsonString(WriteOptions) + Environment.NewLine;
    }

    private static DotVerLockfile ParseAndValidate(string fullPath, ReadOnlySpan<byte> payload)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(payload, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(fullPath)}' is not valid JSON: {TerminalText.Sanitize(exception.Message)}",
                exception);
        }

        if (root is null ||
            root["schemaVersion"] is not JsonValue schemaValue ||
            !schemaValue.TryGetValue<int>(out var schemaVersion) ||
            schemaVersion != CurrentSchemaVersion ||
            root["sdks"] is not JsonArray sdksArray)
        {
            throw new InvalidOperationException($"'{TerminalText.Sanitize(fullPath)}' is not a valid v{CurrentSchemaVersion} dotver lockfile.");
        }

        var sdks = new List<LockedSdk>(sdksArray.Count);
        foreach (var node in sdksArray)
        {
            if (node is not JsonObject sdkObj ||
                sdkObj["version"] is not JsonValue versionValue || !versionValue.TryGetValue<string>(out var rawVersion) ||
                !SdkVersion.TryParse(rawVersion, out var parsedVersion) ||
                sdkObj["channel"] is not JsonValue channelValue || !channelValue.TryGetValue<string>(out var channel) ||
                !ReleaseCatalog.IsValidChannelName(channel) ||
                sdkObj["artifacts"] is not JsonObject artifactsObj)
            {
                throw new InvalidOperationException($"Lockfile '{TerminalText.Sanitize(fullPath)}' contains an invalid SDK entry.");
            }

            var artifacts = new Dictionary<string, LockedArtifact>(StringComparer.Ordinal);
            foreach (var (ridKey, artifactNode) in artifactsObj)
            {
                var platform = HostPlatformResolver.FromRid(ridKey);
                if (artifactNode is not JsonObject artifactObj ||
                    artifactObj["fileName"] is not JsonValue fileNameVal || !fileNameVal.TryGetValue<string>(out var fileName) ||
                    !SdkDownloadService.IsSafeArchiveName(fileName, platform.ArchiveExtension) ||
                    artifactObj["url"] is not JsonValue urlVal || !urlVal.TryGetValue<string>(out var rawUrl) ||
                    !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                    !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                    !uri.IsDefaultPort ||
                    !string.IsNullOrEmpty(uri.UserInfo) ||
                    artifactObj["sha512"] is not JsonValue shaVal || !shaVal.TryGetValue<string>(out var rawSha) ||
                    rawSha.Length != 128 || !rawSha.All(char.IsAsciiHexDigit))
                {
                    throw new InvalidOperationException(
                        $"Lockfile '{TerminalText.Sanitize(fullPath)}' contains an invalid artifact entry for '{TerminalText.Sanitize(ridKey)}'.");
                }

                artifacts[platform.Rid] = new LockedArtifact(platform.Rid, fileName, uri.AbsoluteUri, rawSha.ToLowerInvariant());
            }

            sdks.Add(new LockedSdk(parsedVersion!.Raw, channel, artifacts));
        }

        var tools = new List<ToolEntry>();
        if (root["tools"] is JsonArray toolsArray)
        {
            foreach (var node in toolsArray)
            {
                if (node is not JsonObject toolObj ||
                    toolObj["id"] is not JsonValue idVal || !idVal.TryGetValue<string>(out var toolId) ||
                    !ToolSyncService.IsValidToolId(toolId))
                {
                    throw new InvalidOperationException($"Lockfile '{TerminalText.Sanitize(fullPath)}' contains an invalid tool entry.");
                }

                string? toolVersion = null;
                if (toolObj["version"] is JsonValue verVal && verVal.TryGetValue<string>(out var rawToolVersion))
                {
                    if (!ToolSyncService.IsValidToolVersion(rawToolVersion))
                    {
                        throw new InvalidOperationException($"Lockfile '{TerminalText.Sanitize(fullPath)}' contains an invalid tool version.");
                    }

                    toolVersion = rawToolVersion;
                }

                tools.Add(new ToolEntry(toolId, toolVersion));
            }
        }

        var workloads = new List<string>();
        if (root["workloads"] is JsonArray workloadsArray)
        {
            foreach (var node in workloadsArray)
            {
                if (node is not JsonValue val || !val.TryGetValue<string>(out var workload) ||
                    !WorkloadSyncService.IsValidWorkloadId(workload))
                {
                    throw new InvalidOperationException($"Lockfile '{TerminalText.Sanitize(fullPath)}' contains an invalid workload entry.");
                }

                workloads.Add(workload);
            }
        }

        return new DotVerLockfile(schemaVersion, sdks, tools, workloads);
    }
}
