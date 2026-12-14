using DotVer.Application;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DotVer.Cli;

/// <summary>
/// The single place a failed command reaches the terminal. Exception messages
/// quote file names, JSON property names, remote metadata and tool output, so
/// they are stripped of control characters (terminal escape sequences) and
/// never parsed as Spectre markup.
/// </summary>
internal static class ErrorRenderer
{
    /// <summary>The exit code Spectre.Console.Cli uses for an unhandled command error.</summary>
    public const int ExitCode = -1;

    public static int Render(IAnsiConsole console, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(exception);

        // Usage errors come with a prepared layout (the offending argument
        // underlined, the suggestion): keep it.
        if (exception is CommandAppException { Pretty: { } pretty })
        {
            console.Write(pretty);
            return ExitCode;
        }

        console.MarkupLine("[red]Error:[/] " + Markup.Escape(TerminalText.Sanitize(exception.Message)));
        return ExitCode;
    }
}
