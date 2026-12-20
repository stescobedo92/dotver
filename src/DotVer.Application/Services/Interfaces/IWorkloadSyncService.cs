using DotVer.Domain;

namespace DotVer.Application;

public interface IWorkloadsManifestStore
{
    string FilePath { get; }

    Task<WorkloadsManifest> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(WorkloadsManifest manifest, CancellationToken cancellationToken);
}

public interface IWorkloadSyncService
{
    Task<WorkloadsManifest> ListAsync(CancellationToken cancellationToken);

    Task<WorkloadsManifest> AddAsync(string id, CancellationToken cancellationToken);

    Task<bool> RemoveAsync(string id, CancellationToken cancellationToken);

    /// <summary>Installs every recorded workload for <paramref name="sdk"/>. Failures are reported, never thrown.</summary>
    Task<WorkloadSyncResult> SyncAsync(SdkInstallation sdk, CancellationToken cancellationToken);

    Task<WorkloadSyncResult> SyncAsync(SdkInstallation sdk, bool updateManifests, CancellationToken cancellationToken);
}
