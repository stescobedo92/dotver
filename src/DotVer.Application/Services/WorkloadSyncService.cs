using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotVer.Domain;

namespace DotVer.Application;

/// <summary>Persists ~/.dotver/workloads.json: the workloads to install after every managed SDK install.</summary>
public sealed class WorkloadsManifestStore : IWorkloadsManifestStore
{
    private const long MaxManifestBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly DotVerPaths _paths;

    public WorkloadsManifestStore(DotVerPaths paths)
    {
        _paths = paths;
    }

    public string FilePath => Path.Combine(_paths.Home, "workloads.json");

    public Task<WorkloadsManifest> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(FilePath) && new FileInfo(FilePath).LinkTarget is null)
        {
            return Task.FromResult(WorkloadsManifest.Empty);
        }

        GlobalJsonService.EnsureNoLinkedDirectories(_paths.Home);

        using var stream = GlobalJsonService.OpenRegularFile(FilePath)
            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(FilePath)}' is a symbolic link or not a regular file; refusing to read it.");
        var bytes = GlobalJsonService.ReadBounded(stream, MaxManifestBytes)
            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(FilePath)}' exceeds the {MaxManifestBytes}-byte limit.");

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(GlobalJsonService.StripUtf8Bom(bytes).Span) as JsonObject;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"'{TerminalText.Sanitize(FilePath)}' is not valid JSON. Fix or delete it. {TerminalText.Sanitize(exception.Message)}", exception);
        }

        var workloads = new List<string>();
        if (root?["workloads"] is JsonArray entries)
        {
            foreach (var entry in entries)
            {
                if (entry is JsonValue value &&
                    value.TryGetValue<string>(out var id) &&
                    WorkloadSyncService.IsValidWorkloadId(id) &&
                    !workloads.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    workloads.Add(id);
                }
            }
        }

        return Task.FromResult(new WorkloadsManifest(workloads));
    }

    public Task SaveAsync(WorkloadsManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        cancellationToken.ThrowIfCancellationRequested();

        var entries = new JsonArray();
        foreach (var workload in manifest.Workloads)
        {
            entries.Add(workload);
        }

        GlobalJsonService.EnsureNoLinkedDirectories(_paths.Home);
        Directory.CreateDirectory(_paths.Home);
        GlobalJsonService.EnsureNoLinkedDirectories(_paths.Home);
        UnixFileMode? mode = OperatingSystem.IsWindows()
            ? null
            : GlobalJsonService.OwnerOnlyOrRestrictedUnixMode(FilePath);
        GlobalJsonService.WriteAtomically(FilePath, new JsonObject { ["workloads"] = entries }.ToJsonString(WriteOptions) + Environment.NewLine, mode);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Keeps declarative .NET workloads synchronized across managed SDK installs,
/// executing directly in user space without elevating or invoking a shell.
/// </summary>
public sealed partial class WorkloadSyncService : IWorkloadSyncService
{
    private const int MaxCapturedChars = 16384;

    private readonly IWorkloadsManifestStore _store;
    private readonly IProcessRunner _processRunner;
    private readonly IEnvironmentContext _environment;

    public WorkloadSyncService(IWorkloadsManifestStore store, IProcessRunner processRunner, IEnvironmentContext environment)
    {
        _store = store;
        _processRunner = processRunner;
        _environment = environment;
    }

    public Task<WorkloadsManifest> ListAsync(CancellationToken cancellationToken) => _store.LoadAsync(cancellationToken);

    public async Task<WorkloadsManifest> AddAsync(string id, CancellationToken cancellationToken)
    {
        var workloadId = id?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!IsValidWorkloadId(workloadId))
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(workloadId)}' is not a valid workload id (letters, digits, '.', '_' and '-' only).");
        }

        var manifest = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (manifest.Workloads.Contains(workloadId, StringComparer.OrdinalIgnoreCase))
        {
            return manifest;
        }

        var updated = new WorkloadsManifest([.. manifest.Workloads, workloadId]);
        await _store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<bool> RemoveAsync(string id, CancellationToken cancellationToken)
    {
        var target = id?.Trim() ?? string.Empty;
        var manifest = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var remaining = manifest.Workloads
            .Where(workload => !string.Equals(workload, target, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (remaining.Count == manifest.Workloads.Count)
        {
            return false;
        }

        await _store.SaveAsync(new WorkloadsManifest(remaining), cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task<WorkloadSyncResult> SyncAsync(SdkInstallation sdk, CancellationToken cancellationToken) =>
        SyncAsync(sdk, updateManifests: false, cancellationToken);

    public async Task<WorkloadSyncResult> SyncAsync(SdkInstallation sdk, bool updateManifests, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var manifestPath = _store.FilePath;
        var manifestDirectory = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrEmpty(manifestDirectory) && _environment.IsWritableByOthers(manifestDirectory))
        {
            if (!File.Exists(manifestPath) && new FileInfo(manifestPath).LinkTarget is null)
            {
                return new WorkloadSyncResult(sdk, []);
            }

            return new WorkloadSyncResult(
                sdk,
                [
                    new WorkloadSyncEntry(
                        "workloads.json",
                        Succeeded: false,
                        ExitCode: 1,
                        $"Refusing to sync workloads from '{TerminalText.Sanitize(manifestPath)}' because other users can write to '{TerminalText.Sanitize(manifestDirectory)}'.")
                ]);
        }

        var manifest = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (manifest.Workloads.Count == 0)
        {
            return new WorkloadSyncResult(sdk, []);
        }

        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOTNET_ROOT"] = sdk.HostRoot,
            ["DOTVER_VERSION"] = sdk.Version.Raw
        };

        var results = new List<WorkloadSyncEntry>(manifest.Workloads.Count);
        foreach (var workload in manifest.Workloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = new List<string> { "workload", "install", workload };
            if (!updateManifests)
            {
                args.Add("--skip-manifest-update");
            }

            ProcessResult processResult;
            try
            {
                processResult = await _processRunner.RunAsync(
                    new ProcessSpec(
                        sdk.DotnetPath,
                        args,
                        WorkingDirectory: _environment.HomeDirectory,
                        EnvironmentVariables: environment,
                        MaxCapturedCharsPerStream: MaxCapturedChars),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                processResult = new ProcessResult(127, string.Empty, exception.Message);
            }

            var error = processResult.ExitCode == 0
                ? null
                : Tail(processResult.StandardError.Length > 0 ? processResult.StandardError : processResult.StandardOutput);
            results.Add(new WorkloadSyncEntry(workload, processResult.ExitCode == 0, processResult.ExitCode, error));
        }

        return new WorkloadSyncResult(sdk, results);
    }

    private static string Tail(string text)
    {
        var trimmed = TerminalText.Sanitize(text.Trim());
        return trimmed.Length <= 400 ? trimmed : trimmed[^400..];
    }

    public static bool IsValidWorkloadId(string? id) => id is not null && WorkloadIdPattern().IsMatch(id);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex WorkloadIdPattern();
}
