namespace DotVer.Domain;

/// <summary>SDK channel/version recommendation derived safely from .NET project files without executing MSBuild.</summary>
public sealed record InferredProjectPin(
    string Directory,
    IReadOnlyList<string> ProjectFiles,
    IReadOnlyList<string> TargetFrameworks,
    string RecommendedChannel,
    string? MatchedInstalledVersion,
    string? ResolvedRemoteVersion);
