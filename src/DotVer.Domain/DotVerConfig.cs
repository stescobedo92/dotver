using System.Text.Json.Serialization;

namespace DotVer.Domain;

[JsonConverter(typeof(JsonStringEnumConverter<UnmatchedPinPolicy>))]
public enum UnmatchedPinPolicy
{
    Fallback,
    Fail,
    Prompt,
    AutoInstall
}

public sealed record DotVerConfig(
    string? CurrentVersion,
    string? DefaultVersion,
    Dictionary<string, string> Aliases,
    List<string> RegisteredRoots,
    MirrorConfig? Mirror = null,
    UnmatchedPinPolicy UnmatchedPinPolicy = UnmatchedPinPolicy.Fallback,
    List<string>? ProtectedWorkspaces = null)
{
    // A fresh instance per call: the collections are mutable, so a shared
    // singleton would leak state between callers.
    public static DotVerConfig Empty => new(null, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
}

/// <summary>
/// Corporate mirror for downloads. Both URLs are optional and must be plain
/// https; their hosts are added to the download allow-list explicitly.
/// </summary>
/// <param name="InstallScriptBaseUrl">Directory that serves dotnet-install.ps1 (only used on Windows).</param>
/// <param name="ReleasesIndexUrl">A mirrored releases-index.json.</param>
/// <param name="TrustMetadata">
/// False (default): archive hashes are taken from Microsoft's own release
/// metadata and the mirror only serves bytes. True: the mirror's metadata is
/// trusted as is, for networks that cannot reach Microsoft at all.
/// </param>
public sealed record MirrorConfig(string? InstallScriptBaseUrl, string? ReleasesIndexUrl, bool TrustMetadata = false);
