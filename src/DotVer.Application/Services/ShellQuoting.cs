namespace DotVer.Application;

/// <summary>
/// Turns a value into a string literal of a shell dialect, so that nothing in
/// it is ever evaluated: no variable or command substitution, no escape
/// processing. Paths end up in profiles and sourced scripts; a directory name
/// must never become code there.
/// </summary>
public static class ShellQuoting
{
    /// <summary>
    /// A PowerShell single-quoted literal. PowerShell closes such a string at
    /// the ASCII apostrophe AND at four typographic variants (U+2018, U+2019,
    /// U+201A, U+201B), all legal in file names; each is escaped by doubling
    /// it, as PowerShell's own CodeGeneration.EscapeSingleQuotedStringContent does.
    /// </summary>
    public static string PowerShellSingleQuoted(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new System.Text.StringBuilder(value.Length + 2).Append('\'');
        foreach (var c in value)
        {
            builder.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛')
            {
                builder.Append(c);
            }
        }

        return builder.Append('\'').ToString();
    }

    /// <summary>A POSIX (sh, bash, zsh) single-quoted literal.</summary>
    public static string PosixSingleQuoted(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    /// <summary>A fish single-quoted literal (backslash and apostrophe are the only escapes).</summary>
    public static string FishSingleQuoted(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return "'" + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal) + "'";
    }
}
