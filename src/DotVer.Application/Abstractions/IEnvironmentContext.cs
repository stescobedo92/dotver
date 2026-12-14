namespace DotVer.Application;

public interface IEnvironmentContext
{
    string HomeDirectory { get; }
    string DocumentsDirectory { get; }
    string CurrentDirectory { get; }
    string ProcessPath { get; }
    string EntryAssemblyPath { get; }
    bool IsWindows { get; }
    bool IsLinux { get; }
    bool IsMacOS { get; }
    string RuntimeArchitecture { get; }

    /// <summary>
    /// True when dotver runs as the self-contained single-file binary, i.e. the
    /// executable at <see cref="ProcessPath"/> is the whole program and can be
    /// copied under another name. False for `dotnet dotver.dll` and for the
    /// framework-dependent launcher of a dotnet tool.
    /// </summary>
    bool IsSingleFileExecutable { get; }

    /// <summary>
    /// True when users other than the current one can write to
    /// <paramref name="path"/> or to one of its ancestors (a home under /tmp,
    /// for example). Whoever can write there can replace what is stored in it,
    /// so such a location is never wired into PATH or shell profiles.
    /// </summary>
    bool IsWritableByOthers(string path);

    /// <summary>Informational version of the running dotver build (e.g. 0.4.0), without build metadata.</summary>
    string ProductVersion { get; }
    IReadOnlyList<string> GetPathEntries();
    IReadOnlyList<string> GetKnownDotnetRoots();
    string? GetEnvironmentVariable(string name);
    string? GetUserEnvironmentVariable(string name);
    void SetUserEnvironmentVariable(string name, string value);
    void DeleteUserEnvironmentVariable(string name);
}
