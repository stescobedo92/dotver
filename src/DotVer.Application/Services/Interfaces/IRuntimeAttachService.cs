using DotVer.Domain;

namespace DotVer.Application;

public interface IRuntimeAttachService
{
    /// <summary>
    /// Downloads a SHA-512 verified .NET runtime archive and merges ONLY its
    /// <c>shared/</c> payload into a managed SDK root so multi-targeting projects
    /// can execute older target frameworks inside an isolated SDK.
    /// </summary>
    Task<RuntimeAttachOutcome> AttachAsync(
        string runtimeVersionOrChannel,
        string? targetSdkToken,
        string? runtimeKind,
        CancellationToken cancellationToken);
}
