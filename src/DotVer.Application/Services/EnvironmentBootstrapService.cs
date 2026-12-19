using System.Text.Json;
using System.Text.Json.Nodes;
using DotVer.Domain;

namespace DotVer.Application;

public sealed class EnvironmentBootstrapService : IEnvironmentBootstrapService
{
    /// <summary>Set to 1/true to keep dotver from touching PATH, shell profiles and the registry.</summary>
    public const string OptOutVariable = "DOTVER_NO_BOOTSTRAP";

    private const string MarkerStart = "# >>> dotver >>>";
    private const string MarkerEnd = "# <<< dotver <<<";

    private readonly DotVerPaths _paths;
    private readonly IEnvironmentContext _environment;
    private readonly IShimService _shimService;

    public EnvironmentBootstrapService(DotVerPaths paths, IEnvironmentContext environment, IShimService shimService)
    {
        _paths = paths;
        _environment = environment;
        _shimService = shimService;
    }

    private string RecordPath => Path.Combine(_paths.Home, "bootstrap.json");

    public Task<EnvironmentBootstrapResult> EnsureConfiguredAsync(CancellationToken cancellationToken) =>
        EnsureConfiguredAsync(adoptThisHome: false, cancellationToken);

    public async Task<EnvironmentBootstrapResult> EnsureConfiguredAsync(bool adoptThisHome, CancellationToken cancellationToken)
    {
        // A location other users can write to is never modified or persisted:
        // planted links could redirect writes or hijack shims before persistence checks run.
        if (_environment.IsWritableByOthers(_paths.Home))
        {
            return new EnvironmentBootstrapResult(
                _paths.Shims,
                PersistentPathUpdated: false,
                ProcessPathUpdated: false,
                [],
                [
                    $"DOTVER_HOME ({_paths.Home}) is in a location other users can write to, so shims, PATH and shell profiles were not configured. " +
                    "Use a directory only you can write to."
                ]);
        }

        if (UnsafeLauncherReason() is { } launcherReason)
        {
            return new EnvironmentBootstrapResult(
                _paths.Shims,
                PersistentPathUpdated: false,
                ProcessPathUpdated: false,
                [],
                [launcherReason]);
        }

        // Shims live inside DOTVER_HOME, the one directory dotver owns. Everything
        // below mutates user-owned state and is subject to the opt-out.
        await _shimService.InstallAsync(cancellationToken).ConfigureAwait(false);

        if (IsOptedOut())
        {
            return new EnvironmentBootstrapResult(
                _paths.Shims,
                PersistentPathUpdated: false,
                ProcessPathUpdated: false,
                [],
                [
                    $"Bootstrap skipped: {OptOutVariable} is set, so PATH, shell profiles and the registry were left untouched. " +
                    $"Add {_paths.Shims} to PATH yourself (see the snippets in {_paths.Env}) or unset the variable."
                ]);
        }

        var profilesUpdated = new List<string>();
        var notes = new List<string>();
        var record = BootstrapRecord.Load(RecordPath);

        var processPathUpdated = EnsureProcessPath();

        // Wiring a directory into PATH and shell profiles makes every future
        // shell run what is in it. DOTVER_HOME is only an environment variable,
        // so its value alone never earns that (see DecidePersistence).
        var persistence = DecidePersistence(adoptThisHome, notes);
        var persistentPathUpdated = _environment.IsWindows
            ? EnsureWindowsIntegration(profilesUpdated, notes, record, persistence)
            : EnsureUnixProfiles(profilesUpdated, record, persistence);

        EnsureDotVerHome(persistUserVariable: persistence.AddNew);
        record.SaveIfChanged(RecordPath);

        if (persistentPathUpdated)
        {
            notes.Add("Persistent environment configuration was updated.");
        }

        notes.Add(_environment.IsWindows
            ? "On Windows, dotver updates PATH and PowerShell profiles; open a new terminal for the shim to take priority over the system dotnet."
            : "Open a new terminal if your current shell does not automatically reload the profile.");

        return new EnvironmentBootstrapResult(_paths.Shims, persistentPathUpdated, processPathUpdated, profilesUpdated, notes);
    }

    public IReadOnlyList<string> FindConfiguredProfiles()
    {
        var record = BootstrapRecord.Load(RecordPath);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in record.Profiles)
        {
            candidates.Add(profile);
        }

        foreach (var profile in CandidateProfiles())
        {
            candidates.Add(profile);
        }

        return candidates
            .Where(ContainsBlock)
            .OrderBy(static profile => profile, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Task<EnvironmentRemovalResult> RemoveAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cleaned = new List<string>();
        var notes = new List<string>();

        foreach (var profile in FindConfiguredProfiles())
        {
            if (RemoveBlock(profile))
            {
                cleaned.Add(profile);
            }
        }

        var pathUpdated = false;
        var variablesRemoved = false;
        if (_environment.IsWindows)
        {
            var userPath = _environment.GetUserEnvironmentVariable("PATH") ?? string.Empty;
            var entries = userPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var kept = entries.Where(entry => !IsShimsDirectory(Environment.ExpandEnvironmentVariables(entry))).ToList();
            if (kept.Count != entries.Length)
            {
                if (kept.Count == 0)
                {
                    _environment.DeleteUserEnvironmentVariable("PATH");
                }
                else
                {
                    _environment.SetUserEnvironmentVariable("PATH", string.Join(Path.PathSeparator, kept));
                }

                pathUpdated = true;
            }

            if (string.Equals(_environment.GetUserEnvironmentVariable("DOTVER_HOME"), _paths.Home, StringComparison.OrdinalIgnoreCase))
            {
                _environment.DeleteUserEnvironmentVariable("DOTVER_HOME");
                variablesRemoved = true;
            }

            notes.Add("Open a new terminal for the PATH change to apply.");
        }

        try
        {
            if (File.Exists(RecordPath))
            {
                File.Delete(RecordPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            notes.Add($"Could not delete {RecordPath}: {exception.Message}");
        }

        return Task.FromResult(new EnvironmentRemovalResult(cleaned, pathUpdated, variablesRemoved, notes));
    }

    private IEnumerable<string> CandidateProfiles()
    {
        if (_environment.IsWindows)
        {
            yield return Path.Combine(_environment.DocumentsDirectory, "PowerShell", "Microsoft.PowerShell_profile.ps1");
            yield return Path.Combine(_environment.DocumentsDirectory, "WindowsPowerShell", "Microsoft.PowerShell_profile.ps1");
            yield break;
        }

        yield return Path.Combine(_environment.HomeDirectory, ".profile");
        yield return Path.Combine(_environment.HomeDirectory, ".bashrc");
        yield return Path.Combine(_environment.HomeDirectory, ".zshrc");
        yield return Path.Combine(_environment.HomeDirectory, ".config", "fish", "config.fish");
    }

    // Only a block that points at THIS DOTVER_HOME counts: with a custom
    // DOTVER_HOME, blocks of another dotver installation are left alone.
    private bool ContainsBlock(string profile)
    {
        var target = ResolveWriteTarget(profile);
        try
        {
            return File.Exists(target) && FindOwnBlock(File.ReadAllText(target), out _, out _);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool FindOwnBlock(string existing, out int startIdx, out int endIdx)
    {
        startIdx = existing.IndexOf(MarkerStart, StringComparison.Ordinal);
        endIdx = startIdx < 0 ? -1 : existing.IndexOf(MarkerEnd, startIdx, StringComparison.Ordinal);
        if (startIdx < 0 || endIdx < 0)
        {
            return false;
        }

        var comparison = _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return existing[startIdx..endIdx].Contains(_paths.Env, comparison);
    }

    private bool RemoveBlock(string profile)
    {
        var target = ResolveWriteTarget(profile);
        string existing;
        try
        {
            existing = File.Exists(target) ? File.ReadAllText(target) : string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (!FindOwnBlock(existing, out var startIdx, out var endIdx))
        {
            return false;
        }

        var endOfBlock = endIdx + MarkerEnd.Length;
        if (endOfBlock < existing.Length && existing[endOfBlock] == '\r') endOfBlock++;
        if (endOfBlock < existing.Length && existing[endOfBlock] == '\n') endOfBlock++;

        // The block was appended after a separator newline when the file did
        // not end with one: drop that blank line too, never the user's own.
        var before = existing[..startIdx];
        if (TrailingNewlineLength(before) is > 0 and var separator && TrailingNewlineLength(before[..^separator]) > 0)
        {
            before = before[..^separator];
        }

        WriteAtomically(target, before + existing[endOfBlock..]);
        return true;
    }

    private static int TrailingNewlineLength(string text) =>
        text.EndsWith("\r\n", StringComparison.Ordinal) ? 2 : text.EndsWith('\n') ? 1 : 0;

    private bool IsOptedOut()
    {
        var value = _environment.GetEnvironmentVariable(OptOutVariable)?.Trim();
        return value is not null &&
               (value == "1" ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase));
    }

    private bool EnsureProcessPath()
    {
        var currentPath = _environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var entries = currentPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Any(IsShimsDirectory))
        {
            return false;
        }

        var updated = string.IsNullOrWhiteSpace(currentPath)
            ? _paths.Shims
            : _paths.Shims + Path.PathSeparator + currentPath;

        Environment.SetEnvironmentVariable("PATH", updated, EnvironmentVariableTarget.Process);
        return true;
    }

    /// <param name="AddNew">Add what is missing: new profile blocks, the user PATH entry, the persisted DOTVER_HOME.</param>
    /// <param name="AdoptForeignBlocks">Rewrite a profile block that points at another home.</param>
    private readonly record struct Persistence(bool AddNew, bool AdoptForeignBlocks);

    private string? UnsafeLauncherReason()
    {
        var processPath = _environment.ProcessPath;
        var entryPath = _environment.EntryAssemblyPath;
        var runsAsManagedDll = Path.GetExtension(entryPath).Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                               Path.GetFileName(processPath).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase);

        if (IsWritableLauncherPath(processPath) || (runsAsManagedDll && IsWritableLauncherPath(entryPath)))
        {
            return $"The running dotver executable ({TerminalText.Sanitize(runsAsManagedDll ? entryPath : processPath)}) is in a location other users can write to, so shims, PATH and shell profiles were not pointed at it.";
        }

        var tempRoot = Path.GetTempPath();
        if (!IsInDirectory(_paths.Home, tempRoot, _environment.IsWindows) &&
            (IsInDirectory(processPath, tempRoot, _environment.IsWindows) ||
             (runsAsManagedDll && IsInDirectory(entryPath, tempRoot, _environment.IsWindows))))
        {
            return $"The running dotver executable ({TerminalText.Sanitize(runsAsManagedDll ? entryPath : processPath)}) is inside a temporary directory, so existing shims and shell profiles were left untouched.";
        }

        return null;
    }

    private bool IsWritableLauncherPath(string path) =>
        Path.IsPathFullyQualified(path) && _environment.IsWritableByOthers(path);

    private static bool IsInDirectory(string candidatePath, string directoryPath, bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath) ||
            string.IsNullOrWhiteSpace(directoryPath) || !Path.IsPathFullyQualified(directoryPath))
        {
            return false;
        }

        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(fullCandidate, fullDirectory, comparison) ||
               fullCandidate.StartsWith(fullDirectory + Path.DirectorySeparatorChar, comparison);
    }

    private Persistence DecidePersistence(bool adoptThisHome, List<string> notes)
    {
        // 1. A location other users can write to is never persisted, not even on
        //    request: they could replace the scripts every new shell would source.
        if (_environment.IsWritableByOthers(_paths.Home))
        {
            notes.Add(
                $"DOTVER_HOME ({_paths.Home}) is in a location other users can write to, so PATH and shell profiles were not pointed at it. " +
                "Use a directory only you can write to.");
            return new Persistence(AddNew: false, AdoptForeignBlocks: false);
        }

        // 2. The user asked for this home to be the configured one.
        if (adoptThisHome)
        {
            return new Persistence(AddNew: true, AdoptForeignBlocks: true);
        }

        // 3. On Windows the persisted user variable is the authority: when it
        //    names this home, this IS the configured setup.
        var persistedHome = _environment.IsWindows ? _environment.GetUserEnvironmentVariable("DOTVER_HOME") : null;
        if (!string.IsNullOrWhiteSpace(persistedHome) &&
            string.Equals(persistedHome, _paths.Home, StringComparison.OrdinalIgnoreCase))
        {
            return new Persistence(AddNew: true, AdoptForeignBlocks: true);
        }

        // 4. A machine already set up for another home is left alone: a home
        //    that only this process uses (DOTVER_HOME=/tmp/try dotver list)
        //    must not get a foothold, not even in a profile that has no block.
        if (FindOtherSetup(persistedHome) is { } other)
        {
            notes.Add(
                $"This run uses DOTVER_HOME={_paths.Home}, but this user is set up for another DOTVER_HOME ({other}). " +
                "PATH, shell profiles and persisted variables were left as they are. " +
                "To make this home the configured one, run 'dotver doctor --fix' with this DOTVER_HOME.");
            return new Persistence(AddNew: false, AdoptForeignBlocks: false);
        }

        return new Persistence(AddNew: true, AdoptForeignBlocks: false);
    }

    private string? FindOtherSetup(string? persistedHome)
    {
        if (!string.IsNullOrWhiteSpace(persistedHome))
        {
            return persistedHome;
        }

        foreach (var profile in CandidateProfiles())
        {
            try
            {
                var target = ResolveWriteTarget(profile);
                if (File.Exists(target) && HasForeignBlock(File.ReadAllText(target)))
                {
                    return $"the dotver block in {profile}";
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Unreadable profile: it cannot be edited either.
            }
        }

        // The default home exists and is dotver's, while this run uses another.
        var comparison = _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var defaultHome = Path.Combine(_environment.HomeDirectory, ".dotver");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(_paths.Home), defaultHome, comparison) &&
            (File.Exists(Path.Combine(defaultHome, ".dotver-home")) || File.Exists(Path.Combine(defaultHome, "bootstrap.json"))))
        {
            return defaultHome;
        }

        return null;
    }

    private bool HasForeignBlock(string content)
    {
        var startIdx = content.IndexOf(MarkerStart, StringComparison.Ordinal);
        var endIdx = startIdx < 0 ? -1 : content.IndexOf(MarkerEnd, startIdx, StringComparison.Ordinal);
        if (startIdx < 0 || endIdx < 0)
        {
            return false;
        }

        var comparison = _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return !content[startIdx..endIdx].Contains(_paths.Env, comparison);
    }

    private bool EnsureWindowsIntegration(List<string> profilesUpdated, List<string> notes, BootstrapRecord record, Persistence persistence)
    {
        var pathChanged = persistence.AddNew && EnsureWindowsUserPath(notes);
        var profilesChanged = EnsureWindowsPowerShellProfiles(profilesUpdated, record, persistence);
        return pathChanged || profilesChanged;
    }

    private bool EnsureWindowsUserPath(List<string> notes)
    {
        // The user PATH is read unexpanded (REG_EXPAND_SZ text such as
        // %USERPROFILE%\.dotver\shims), so compare expanded entries and leave
        // the stored text untouched when nothing is missing.
        var userPath = _environment.GetUserEnvironmentVariable("PATH") ?? string.Empty;
        var entries = userPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Any(entry => IsShimsDirectory(Environment.ExpandEnvironmentVariables(entry))))
        {
            return false;
        }

        var updated = string.IsNullOrWhiteSpace(userPath)
            ? _paths.Shims
            : _paths.Shims + Path.PathSeparator + userPath;

        _environment.SetUserEnvironmentVariable("PATH", updated);
        notes.Add($"Added {_paths.Shims} to user PATH.");
        return true;
    }

    private bool IsShimsDirectory(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var comparison = _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            _paths.Shims.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    private bool EnsureWindowsPowerShellProfiles(List<string> profilesUpdated, BootstrapRecord record, Persistence persistence)
    {
        var profiles = new[]
        {
            Path.Combine(_environment.DocumentsDirectory, "PowerShell", "Microsoft.PowerShell_profile.ps1"),
            Path.Combine(_environment.DocumentsDirectory, "WindowsPowerShell", "Microsoft.PowerShell_profile.ps1")
        };

        var changed = false;
        var snippet = _shimService.RenderEnvSnippet(ShellKind.PowerShell);
        foreach (var profile in profiles)
        {
            if (EnsureProfileContains(profile, snippet, record, persistence))
            {
                profilesUpdated.Add(profile);
                changed = true;
            }
        }

        return changed;
    }

    private bool EnsureUnixProfiles(List<string> profilesUpdated, BootstrapRecord record, Persistence persistence)
    {
        var targets = new List<string>
        {
            Path.Combine(_environment.HomeDirectory, ".profile"),
            Path.Combine(_environment.HomeDirectory, ".bashrc"),
            Path.Combine(_environment.HomeDirectory, ".zshrc")
        };

        // fish creates its config directory on first run: configure it only
        // for users who actually have fish instead of planting ~/.config/fish.
        var fishDirectory = Path.Combine(_environment.HomeDirectory, ".config", "fish");
        if (Directory.Exists(fishDirectory))
        {
            targets.Add(Path.Combine(fishDirectory, "config.fish"));
        }

        var changed = false;
        foreach (var profile in targets)
        {
            var sourceSnippet = _shimService.RenderEnvSnippet(
                profile.EndsWith("config.fish", StringComparison.OrdinalIgnoreCase) ? ShellKind.Fish : ShellKind.Bash);
            if (EnsureProfileContains(profile, sourceSnippet, record, persistence))
            {
                profilesUpdated.Add(profile);
                changed = true;
            }
        }

        return changed;
    }

    private bool EnsureProfileContains(string profile, string sourceSnippet, BootstrapRecord record, Persistence persistence)
    {
        var block = $"{MarkerStart}{Environment.NewLine}{sourceSnippet}{Environment.NewLine}{MarkerEnd}{Environment.NewLine}";

        // Dotfile setups symlink profiles into a repository: edit the real file
        // so the link survives. The home directory is trusted, so following is fine.
        var target = ResolveWriteTarget(profile);
        string existing;
        try
        {
            existing = File.Exists(target) ? File.ReadAllText(target) : string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var startIdx = existing.IndexOf(MarkerStart, StringComparison.Ordinal);
        if (startIdx >= 0)
        {
            var endIdx = existing.IndexOf(MarkerEnd, startIdx, StringComparison.Ordinal);
            if (endIdx >= 0)
            {
                record.Remember(profile);
                var endOfBlock = endIdx + MarkerEnd.Length;
                if (endOfBlock < existing.Length && existing[endOfBlock] == '\r') endOfBlock++;
                if (endOfBlock < existing.Length && existing[endOfBlock] == '\n') endOfBlock++;

                var currentBlock = existing[startIdx..endOfBlock];
                if (string.Equals(currentBlock, block, StringComparison.Ordinal))
                {
                    return false;
                }

                // A block that points at a different home belongs to another
                // dotver setup: rewriting it would redirect every future shell.
                var comparison = _environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!persistence.AdoptForeignBlocks && !currentBlock.Contains(_paths.Env, comparison))
                {
                    return false;
                }

                WriteAtomically(target, existing[..startIdx] + block + existing[endOfBlock..]);
                return true;
            }
        }

        // The block was added once and is gone now: the user removed it on
        // purpose, so never re-add it behind their back.
        if (record.Contains(profile))
        {
            return false;
        }

        // Nothing new unless this home has earned it (see DecidePersistence).
        if (!persistence.AddNew)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var separator = existing.Length == 0 || existing.EndsWith(Environment.NewLine, StringComparison.Ordinal)
            ? string.Empty
            : Environment.NewLine;
        WriteAtomically(target, existing + separator + block);
        record.Remember(profile);
        return true;
    }

    private static string ResolveWriteTarget(string profile)
    {
        var info = new FileInfo(profile);
        if (info.LinkTarget is null)
        {
            return profile;
        }

        try
        {
            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? profile;
        }
        catch (IOException)
        {
            return profile;
        }
    }

    private static void WriteAtomically(string target, string content)
    {
        var directory = Path.GetDirectoryName(target)!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows() && File.Exists(target))
        {
            mode = File.GetUnixFileMode(target);
        }

        try
        {
            // CreateNew: never write through a pre-planted file at the temp path.
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(content);
            }

            if (mode is not null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, mode.Value);
            }

            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            throw;
        }
    }

    private void EnsureDotVerHome(bool persistUserVariable)
    {
        Environment.SetEnvironmentVariable("DOTVER_HOME", _paths.Home, EnvironmentVariableTarget.Process);
        if (persistUserVariable &&
            _environment.IsWindows &&
            !string.Equals(_environment.GetUserEnvironmentVariable("DOTVER_HOME"), _paths.Home, StringComparison.OrdinalIgnoreCase))
        {
            _environment.SetUserEnvironmentVariable("DOTVER_HOME", _paths.Home);
        }
    }

    /// <summary>
    /// Remembers which profiles dotver has configured so a block the user
    /// deleted is not silently re-added on the next command.
    /// </summary>
    private sealed class BootstrapRecord
    {
        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        private readonly HashSet<string> _configuredProfiles = new(StringComparer.OrdinalIgnoreCase);
        private bool _dirty;

        public static BootstrapRecord Load(string path)
        {
            var record = new BootstrapRecord();
            if (!File.Exists(path))
            {
                return record;
            }

            try
            {
                var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                if (root?["configuredProfiles"] is JsonArray profiles)
                {
                    foreach (var entry in profiles)
                    {
                        if (entry is JsonValue value && value.TryGetValue<string>(out var profile) && !string.IsNullOrWhiteSpace(profile))
                        {
                            record._configuredProfiles.Add(profile);
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
                // A corrupt record only loses the "do not re-add" memory.
            }

            return record;
        }

        public IEnumerable<string> Profiles => _configuredProfiles;

        public bool Contains(string profile) => _configuredProfiles.Contains(profile);

        public void Remember(string profile)
        {
            if (_configuredProfiles.Add(profile))
            {
                _dirty = true;
            }
        }

        public void SaveIfChanged(string path)
        {
            if (!_dirty)
            {
                return;
            }

            var profiles = new JsonArray();
            foreach (var profile in _configuredProfiles.OrderBy(static p => p, StringComparer.Ordinal))
            {
                profiles.Add(profile);
            }

            var root = new JsonObject { ["configuredProfiles"] = profiles };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteAtomically(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
            _dirty = false;
        }
    }
}
