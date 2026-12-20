using DotVer.Domain;

namespace DotVer.Application;

public interface IPruneService
{
    Task<PruneResult> PruneAsync(bool keepLatestPerChannel, bool execute, CancellationToken cancellationToken);

    Task<PruneResult> PruneAsync(
        bool keepLatestPerChannel,
        bool execute,
        IReadOnlyList<string>? workspaceDirectories,
        CancellationToken cancellationToken);
}
