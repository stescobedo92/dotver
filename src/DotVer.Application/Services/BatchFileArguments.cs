namespace DotVer.Application;

/// <summary>
/// Windows starts .cmd/.bat files through cmd.exe, which parses the command
/// line again with its own rules. The argument-vector quoting every process
/// API applies does not cover those rules, so a single argument such as
/// <c>x&amp;calc</c> becomes a second command. There is no escaping that is
/// correct for every batch file, so values that cmd.exe would interpret are
/// refused instead of passed along.
/// </summary>
public static class BatchFileArguments
{
    public static bool IsBatchFile(string path) =>
        path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when cmd.exe treats every character of the value as data.</summary>
    public static bool IsInert(string value) =>
        !value.Any(static c => c is '&' or '|' or '<' or '>' or '^' or '%' or '!' or '"' || char.IsControl(c));
}
