using DotVer.Domain;

namespace DotVer.Application;

public sealed class ShimService : IShimService
{
    private readonly DotVerPaths _paths;
    private readonly IEnvironmentContext _environment;

    public ShimService(DotVerPaths paths, IEnvironmentContext environment)
    {
        _paths = paths;
        _environment = environment;
    }

    public Task<ShimInstallResult> InstallAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        EnsureDirectoryNotLinked(_paths.Home);
        EnsureDirectoryNotLinked(_paths.Shims);
        EnsureDirectoryNotLinked(_paths.Env);

        Directory.CreateDirectory(_paths.Shims);
        Directory.CreateDirectory(_paths.Env);
        if (new FileInfo(_paths.HomeMarker) is not { Exists: true, LinkTarget: null })
        {
            GlobalJsonService.WriteAtomically(
                _paths.HomeMarker,
                "This directory is managed by dotver. `dotver self-uninstall` removes what dotver created in it." + Environment.NewLine);
        }

        var files = new List<string>();
        var launcher = BuildLauncher();

        if (_environment.IsWindows)
        {
            // A batch shim hands every argument to cmd.exe, which parses it again:
            // `dotnet pack -p:Branch=main&calc` would run calc. The standalone
            // binary can stand in for dotnet.exe itself (see ShimIdentity), so
            // arguments stay an argument vector end to end.
            if (TryInstallNativeShim() is { } nativeShim)
            {
                files.Add(nativeShim);
                DeleteQuietly(Path.Combine(_paths.Shims, "dotnet.cmd"));
            }
            else
            {
                // `dotnet dotver.dll` and the dotnet-tool launcher cannot be copied
                // under another name. The batch file is all that is left; it is
                // not safe for arguments that carry untrusted text.
                files.Add(WriteFile("dotnet.cmd", $"@echo off{Environment.NewLine}{launcher.WindowsInterceptCommand}%*{Environment.NewLine}"));
            }

            files.Add(WriteFile("dotver.ps1", $"{launcher.PowerShellInvoke} @args{Environment.NewLine}"));

            // Single-quoted literals: nothing in a path is ever expanded.
            var psEnv = $"$env:PATH = {ShellQuoting.PowerShellSingleQuoted(_paths.Shims + ";")} + $env:PATH{Environment.NewLine}" +
                        $"function global:dotnet {{ {launcher.PowerShellInterceptInvoke} @args }}{Environment.NewLine}";

            files.Add(WriteEnvFile("dotver.ps1", psEnv));
            // Quoted `set "X=..."`: an unquoted assignment leaves & | < > in the
            // path live for cmd.exe (same form EnvScript already uses).
            files.Add(WriteEnvFile("dotver.cmd", $"@echo off{Environment.NewLine}set \"PATH={EscapeCmdBatchValue(_paths.Shims)};%PATH%\"{Environment.NewLine}"));
        }
        else
        {
            files.Add(WriteExecutableFile("dotnet", $"#!/usr/bin/env bash{Environment.NewLine}{launcher.ShellInterceptCommand}\"$@\"{Environment.NewLine}"));
            files.Add(WriteEnvFile("dotver.sh", $"export PATH=\"{EscapeBashDoubleQuoted(_paths.Shims)}:$PATH\"{Environment.NewLine}"));
            files.Add(WriteEnvFile("dotver.fish", $"set -gx PATH \"{EscapeBashDoubleQuoted(_paths.Shims)}\" $PATH{Environment.NewLine}"));
        }

        return Task.FromResult(new ShimInstallResult(_paths.Shims, files));
    }

    public string RenderEnvSnippet(ShellKind shellKind) =>
        shellKind switch
        {
            // These lines go into shell profiles: the path is a literal, never
            // a double-quoted string in which $(...) or a backtick would run.
            ShellKind.PowerShell => ". " + ShellQuoting.PowerShellSingleQuoted(Path.Combine(_paths.Env, "dotver.ps1")),
            ShellKind.Cmd => $"call \"{Path.Combine(_paths.Env, "dotver.cmd")}\"",
            ShellKind.Fish => "source " + ShellQuoting.FishSingleQuoted(Path.Combine(_paths.Env, "dotver.fish")),
            _ => "source " + ShellQuoting.PosixSingleQuoted(Path.Combine(_paths.Env, "dotver.sh"))
        };

    private string? TryInstallNativeShim()
    {
        var source = _environment.ProcessPath;
        if (!_environment.IsSingleFileExecutable || !File.Exists(source))
        {
            return null;
        }

        var target = Path.Combine(_paths.Shims, "dotnet.exe");
        var comparison = StringComparison.OrdinalIgnoreCase;
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), comparison))
        {
            // Running as the shim itself: nothing to copy onto itself.
            return target;
        }

        foreach (var leftover in Directory.EnumerateFiles(_paths.Shims, "dotnet.exe.*.old"))
        {
            DeleteQuietly(leftover);
        }

        var sourceInfo = new FileInfo(source);
        var targetInfo = new FileInfo(target);
        if (targetInfo is { Exists: true, LinkTarget: null } &&
            targetInfo.Length == sourceInfo.Length &&
            targetInfo.LastWriteTimeUtc == sourceInfo.LastWriteTimeUtc)
        {
            return target;
        }

        // Copy next to the target, then swap: the shim is never half-written.
        var temp = Path.Combine(_paths.Shims, $".dotnet.{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, temp);
            try
            {
                File.Move(temp, target, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A running image cannot be overwritten on Windows, but it can
                // be renamed aside (the same trick self-update uses).
                var parked = $"{target}.{Guid.NewGuid():N}.old";
                File.Move(target, parked);
                File.Move(temp, target);
                DeleteQuietly(parked);
            }

            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(temp);

            // An older copy that is still in place keeps working (it is a whole
            // dotver); with none at all, fall back to the batch shim.
            return File.Exists(target) ? target : null;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Still in use; the next run removes it.
        }
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_paths.Shims, name);
        WriteTextIfChanged(path, content);
        return path;
    }

    private string WriteEnvFile(string name, string content)
    {
        var path = Path.Combine(_paths.Env, name);
        WriteTextIfChanged(path, content);
        return path;
    }

    private string WriteExecutableFile(string name, string content)
    {
        var path = Path.Combine(_paths.Shims, name);
        UnixFileMode? mode = !OperatingSystem.IsWindows()
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
              UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
              UnixFileMode.OtherRead | UnixFileMode.OtherExecute
            : null;
        WriteTextIfChanged(path, content, mode);
        return path;
    }

    private static void WriteTextIfChanged(string path, string content, UnixFileMode? explicitUnixMode = null)
    {
        if (new FileInfo(path) is { Exists: true, LinkTarget: null })
        {
            var existing = File.ReadAllText(path);
            if (string.Equals(existing, content, StringComparison.Ordinal))
            {
                if (explicitUnixMode is not null && !OperatingSystem.IsWindows() &&
                    File.GetUnixFileMode(path) != explicitUnixMode.Value)
                {
                    File.SetUnixFileMode(path, explicitUnixMode.Value);
                }

                return;
            }
        }

        GlobalJsonService.WriteAtomically(path, content, explicitUnixMode);
    }

    private static void EnsureDirectoryNotLinked(string path)
    {
        var info = new DirectoryInfo(Path.TrimEndingDirectorySeparator(path));
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidOperationException(
                $"Refusing to write shims through symbolic link or junction '{TerminalText.Sanitize(path)}'.");
        }
    }

    private ShimLauncher BuildLauncher()
    {
        var processPath = _environment.ProcessPath;
        var entryAssemblyPath = _environment.EntryAssemblyPath;

        var runsAsManagedDll = Path.GetExtension(entryAssemblyPath).Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                               Path.GetFileName(processPath).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase);

        // Paths are embedded inside double quotes in shell scripts: escape any
        // character that could break out of the quoted string in each shell.
        var shellProcess = _environment.IsWindows ? EscapeCmdBatchValue(processPath) : EscapeBashDoubleQuoted(processPath);
        var shellEntry = _environment.IsWindows ? EscapeCmdBatchValue(entryAssemblyPath) : EscapeBashDoubleQuoted(entryAssemblyPath);
        var psProcess = ShellQuoting.PowerShellSingleQuoted(processPath);
        var psEntry = ShellQuoting.PowerShellSingleQuoted(entryAssemblyPath);

        if (runsAsManagedDll)
        {
            return new ShimLauncher(
                $"\"{shellProcess}\" \"{shellEntry}\" ",
                $"& {psProcess} {psEntry}",
                $"\"{shellProcess}\" \"{shellEntry}\" intercept -- ",
                $"& {psProcess} {psEntry} intercept --");
        }

        return new ShimLauncher(
            $"\"{shellProcess}\" ",
            $"& {psProcess}",
            $"\"{shellProcess}\" intercept -- ",
            $"& {psProcess} intercept --");
    }

    private static string EscapeBashDoubleQuoted(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal);

    private static string EscapeCmdBatchValue(string value) =>
        value
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal);

    private sealed record ShimLauncher(string ShellInvokePrefix, string PowerShellInvoke, string ShellInterceptCommand, string PowerShellInterceptInvoke)
    {
        public string WindowsInterceptCommand => ShellInterceptCommand;
    }
}
