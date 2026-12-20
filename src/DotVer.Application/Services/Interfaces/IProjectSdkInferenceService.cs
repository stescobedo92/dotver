using DotVer.Domain;

namespace DotVer.Application;

public interface IProjectSdkInferenceService
{
    Task<InferredProjectPin> InferAsync(string directory, bool resolveRemoteIfMissing, CancellationToken cancellationToken);
}
