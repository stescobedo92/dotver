namespace DotVer.Application;

/// <summary>
/// Busybox-style identity: the standalone dotver binary, copied into the shims
/// directory as <c>dotnet.exe</c>, behaves as <c>dotver intercept -- &lt;args&gt;</c>.
/// That gives Windows a native shim, so arguments reach the real host as an
/// argument vector instead of going through a batch file that cmd.exe re-parses.
/// </summary>
public static class ShimIdentity
{
    /// <param name="processPath">Path of the running executable.</param>
    /// <param name="isSingleFileExecutable">
    /// Must be true: the real .NET host running <c>dotnet dotver.dll</c> is also
    /// called dotnet and is never the shim.
    /// </param>
    public static bool IsDotnetShim(string? processPath, bool isSingleFileExecutable)
    {
        if (!isSingleFileExecutable || string.IsNullOrWhiteSpace(processPath))
        {
            return false;
        }

        // Split on both separators: the answer must not depend on the host OS.
        var name = processPath[(processPath.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase);
    }
}
