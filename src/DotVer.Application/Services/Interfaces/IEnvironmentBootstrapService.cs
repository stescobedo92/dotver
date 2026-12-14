using DotVer.Domain;

namespace DotVer.Application;

public interface IEnvironmentBootstrapService
{
    Task<EnvironmentBootstrapResult> EnsureConfiguredAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Like the overload above. With <paramref name="adoptThisHome"/> the caller
    /// states that the user asked for the current DOTVER_HOME to become the
    /// configured one (`dotver doctor --fix`): profile blocks of another home
    /// are rewritten. Without it, a machine set up for another home is left alone.
    /// </summary>
    Task<EnvironmentBootstrapResult> EnsureConfiguredAsync(bool adoptThisHome, CancellationToken cancellationToken);

    /// <summary>Profiles that currently carry a dotver block (recorded ones plus the standard candidates).</summary>
    IReadOnlyList<string> FindConfiguredProfiles();

    /// <summary>Removes dotver blocks from profiles and, on Windows, the shims PATH entry and DOTVER_HOME from the user environment.</summary>
    Task<EnvironmentRemovalResult> RemoveAsync(CancellationToken cancellationToken);
}
