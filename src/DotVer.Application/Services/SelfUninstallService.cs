using DotVer.Domain;

namespace DotVer.Application;

public interface ISelfUninstallService
{
    /// <summary>What <see cref="UninstallAsync"/> would do. Never changes anything.</summary>
    Task<SelfUninstallPlan> PlanAsync(bool keepSdks, CancellationToken cancellationToken);

    Task<SelfUninstallOutcome> UninstallAsync(bool keepSdks, CancellationToken cancellationToken);
}

/// <summary>
/// Reverses everything dotver did to the machine: profile blocks, the user
/// PATH entry and DOTVER_HOME on Windows, and what dotver created under
/// DOTVER_HOME (optionally keeping the SDK payloads). The binary is left for
/// the user or the package manager that installed it, because a running image
/// cannot delete itself.
///
/// DOTVER_HOME is only an environment variable, so its value is never enough
/// to decide what gets erased: the directory must be one dotver set up (the
/// default ~/.dotver, or one carrying dotver's marker), it must not be a
/// filesystem root or the user profile, and only the entries dotver itself
/// creates are deleted. Anything else found there is left in place.
/// </summary>
public sealed class SelfUninstallService : ISelfUninstallService
{
    private static readonly string[] SdkDirectories = ["installs", "runtimes"];
    private static readonly string[] OwnedDirectories = ["installs", "runtimes", "shims", "env", "cache", "hooks"];
    private static readonly string[] OwnedFiles = ["config.json", "config.json.bak", "tools.json", "bootstrap.json", ".dotver-home"];

    private readonly DotVerPaths _paths;
    private readonly IEnvironmentContext _environment;
    private readonly IEnvironmentBootstrapService _bootstrap;

    public SelfUninstallService(DotVerPaths paths, IEnvironmentContext environment, IEnvironmentBootstrapService bootstrap)
    {
        _paths = paths;
        _environment = environment;
        _bootstrap = bootstrap;
    }

    private StringComparison PathComparison =>
        _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public Task<SelfUninstallPlan> PlanAsync(bool keepSdks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var directories = new List<string>();
        var files = new List<string>();
        var leftInPlace = new List<string>();
        var refusal = RefusalFor(_paths.Home);
        if (refusal is null && Directory.Exists(_paths.Home))
        {
            var comparer = _environment.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var entry in Directory.EnumerateFileSystemEntries(_paths.Home).OrderBy(static e => e, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(entry);
                var isDirectory = Directory.Exists(entry);
                if (isDirectory && OwnedDirectories.Contains(name, comparer))
                {
                    if (!keepSdks || !SdkDirectories.Contains(name, comparer))
                    {
                        directories.Add(entry);
                    }
                }
                else if (!isDirectory && OwnedFiles.Contains(name, comparer))
                {
                    files.Add(entry);
                }
                else
                {
                    leftInPlace.Add(entry);
                }
            }

            // Nothing foreign inside and nothing to keep: the directory itself goes.
            if (!keepSdks && leftInPlace.Count == 0)
            {
                directories = [_paths.Home];
                files = [];
            }
        }

        var removePath = false;
        var removeVariables = false;
        if (_environment.IsWindows)
        {
            var userPath = _environment.GetUserEnvironmentVariable("PATH") ?? string.Empty;
            removePath = userPath
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(entry => IsShims(Environment.ExpandEnvironmentVariables(entry)));
            // Only the variable that points at this home: a custom DOTVER_HOME
            // must not uninstall another dotver installation's setting.
            removeVariables = string.Equals(_environment.GetUserEnvironmentVariable("DOTVER_HOME"), _paths.Home, StringComparison.OrdinalIgnoreCase);
        }

        var binary = _environment.ProcessPath;
        return Task.FromResult(new SelfUninstallPlan(
            _bootstrap.FindConfiguredProfiles(),
            directories,
            files,
            removePath,
            removeVariables,
            binary,
            BinaryRemovalHint(binary),
            leftInPlace,
            refusal));
    }

    public async Task<SelfUninstallOutcome> UninstallAsync(bool keepSdks, CancellationToken cancellationToken)
    {
        var plan = await PlanAsync(keepSdks, cancellationToken).ConfigureAwait(false);
        if (plan.Refusal is not null)
        {
            // Before anything is touched: not the profiles, not the PATH.
            throw new InvalidOperationException(plan.Refusal);
        }

        var removal = await _bootstrap.RemoveAsync(cancellationToken).ConfigureAwait(false);

        var deleted = new List<string>();
        var errors = new List<string>();
        foreach (var file in plan.FilesToDelete)
        {
            try
            {
                File.Delete(file);
                deleted.Add(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{TerminalText.Sanitize(file)}: {TerminalText.Sanitize(exception.Message)}");
            }
        }

        foreach (var directory in plan.DirectoriesToDelete)
        {
            try
            {
                DeleteDirectory(directory);
                deleted.Add(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{TerminalText.Sanitize(directory)}: {TerminalText.Sanitize(exception.Message)}");
            }
        }

        // Children were removed one by one: drop the home too once it is empty.
        try
        {
            if (Directory.Exists(_paths.Home) && !Directory.EnumerateFileSystemEntries(_paths.Home).Any())
            {
                Directory.Delete(_paths.Home);
                deleted.Add(_paths.Home);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{TerminalText.Sanitize(_paths.Home)}: {TerminalText.Sanitize(exception.Message)}");
        }

        return new SelfUninstallOutcome(plan, Executed: true, removal, deleted, errors);
    }

    private string? RefusalFor(string home)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        var shown = TerminalText.Sanitize(full);
        var root = Path.GetPathRoot(full);
        if (root is not null && string.Equals(Path.TrimEndingDirectorySeparator(root), full, PathComparison))
        {
            return $"DOTVER_HOME is '{shown}', a filesystem root; refusing to uninstall from it. Remove dotver's files there yourself.";
        }

        var userHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_environment.HomeDirectory));
        if (string.Equals(full, userHome, PathComparison) ||
            userHome.StartsWith(full + Path.DirectorySeparatorChar, PathComparison))
        {
            return $"DOTVER_HOME is '{shown}', which is your home directory or contains it; refusing to uninstall from it. Remove dotver's files there yourself.";
        }

        var isDefaultHome = string.Equals(full, Path.Combine(userHome, ".dotver"), PathComparison);
        if (!isDefaultHome && Directory.Exists(full) && !File.Exists(_paths.HomeMarker))
        {
            return $"DOTVER_HOME is '{shown}', and dotver never set that directory up (it has no {Path.GetFileName(_paths.HomeMarker)} marker); refusing to delete anything in it. " +
                   "Check the DOTVER_HOME variable, or remove the directory yourself if it really is a dotver home.";
        }

        return null;
    }

    // A link or junction at any of these paths is removed as a link, never
    // followed into whatever it points at.
    private static void DeleteDirectory(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists)
        {
            return;
        }

        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            info.Delete();
            return;
        }

        Directory.Delete(directory, recursive: true);
    }

    private bool IsShims(string entry) =>
        string.Equals(
            entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            _paths.Shims.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            PathComparison);

    private static string BinaryRemovalHint(string binary)
    {
        var name = Path.GetFileNameWithoutExtension(binary);
        if (!string.Equals(name, "dotver", StringComparison.OrdinalIgnoreCase))
        {
            return $"dotver runs through the dotnet host ({binary}); delete the directory that holds dotver.dll.";
        }

        if (binary.Contains("node_modules", StringComparison.OrdinalIgnoreCase))
        {
            return $"Installed through npm: run 'npm uninstall -g dotver' to remove {binary}.";
        }

        if (binary.Contains("WinGet", StringComparison.OrdinalIgnoreCase))
        {
            return $"Installed through WinGet: run 'winget uninstall DotVer.DotVer' to remove {binary}.";
        }

        return $"Delete the binary yourself: {binary} (a running executable cannot delete itself).";
    }
}
