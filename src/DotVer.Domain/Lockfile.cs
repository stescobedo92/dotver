namespace DotVer.Domain;

public sealed record LockedArtifact(string Rid, string FileName, string Url, string Sha512);

public sealed record LockedSdk(string Version, string Channel, IReadOnlyDictionary<string, LockedArtifact> Artifacts);

public sealed record DotVerLockfile(
    int SchemaVersion,
    IReadOnlyList<LockedSdk> Sdks,
    IReadOnlyList<ToolEntry> Tools,
    IReadOnlyList<string> Workloads);

public sealed record LockVerifyEntry(string Version, string Rid, string ExpectedSha512, bool Installed);

public sealed record LockVerifyResult(string LockfilePath, string HostRid, IReadOnlyList<LockVerifyEntry> Entries)
{
    public bool AllSatisfied => Entries.All(static entry => entry.Installed);
}

public sealed record LockSyncResult(
    string LockfilePath,
    string HostRid,
    IReadOnlyList<string> InstalledVersions,
    IReadOnlyList<string> AlreadyPresentVersions,
    int ToolsSynced,
    int WorkloadsSynced);
