using DotVer.Domain;

namespace DotVer.Application;

public interface ILockfileService
{
    Task<(string LockfilePath, DotVerLockfile Lockfile)> GenerateAsync(
        string directory,
        string? lockfilePath,
        IReadOnlyList<string>? rids,
        bool fromWorkspace,
        CancellationToken cancellationToken);

    DotVerLockfile Read(string lockfilePath);

    Task<LockVerifyResult> VerifyAsync(string? lockfilePath, CancellationToken cancellationToken);

    Task<LockSyncResult> SyncAsync(
        string? lockfilePath,
        bool syncTools,
        bool syncWorkloads,
        CancellationToken cancellationToken);
}
