namespace DotVer.Domain;

/// <summary>Declared .NET workloads stored in ~/.dotver/workloads.json.</summary>
public sealed record WorkloadsManifest(IReadOnlyList<string> Workloads)
{
    public static WorkloadsManifest Empty { get; } = new([]);
}

public sealed record WorkloadSyncEntry(string Id, bool Succeeded, int ExitCode, string? Error);

public sealed record WorkloadSyncResult(SdkInstallation Sdk, IReadOnlyList<WorkloadSyncEntry> Workloads)
{
    public int Failed => Workloads.Count(static entry => !entry.Succeeded);
}
