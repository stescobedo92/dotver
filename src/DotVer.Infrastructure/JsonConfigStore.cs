using System.Text.Json;
using System.Text.Json.Serialization;
using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Infrastructure;

public sealed class JsonConfigStore : IConfigStore
{
    private const long MaxConfigBytes = 1024 * 1024;

    private readonly DotVerPaths _paths;

    public JsonConfigStore(DotVerPaths paths)
    {
        _paths = paths;
    }

    public async Task<DotVerConfig> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Loading must stay read-only (audit/scan rely on it); Save creates dirs.
        if (!File.Exists(_paths.ConfigFile) && new FileInfo(_paths.ConfigFile).LinkTarget is null)
        {
            return DotVerConfig.Empty;
        }

        var directory = Path.GetDirectoryName(_paths.ConfigFile)!;
        if (GlobalJsonService.IsDirectoryLink(directory))
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(directory)}' is a symbolic link or junction; refusing to read configuration through it.");
        }

        using var stream = GlobalJsonService.OpenRegularFile(_paths.ConfigFile)
            ?? throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(_paths.ConfigFile)}' is a symbolic link or not a regular file; refusing to read it.");
        var bytes = GlobalJsonService.ReadBounded(stream, MaxConfigBytes)
            ?? throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(_paths.ConfigFile)}' exceeds the {MaxConfigBytes}-byte limit for config.json.");

        var payload = GlobalJsonService.StripUtf8Bom(bytes);
        await using var memory = new MemoryStream(payload.ToArray(), writable: false);
        var config = await JsonSerializer.DeserializeAsync(memory, DotVerJsonContext.Default.DotVerConfig, cancellationToken).ConfigureAwait(false);
        return config ?? DotVerConfig.Empty;
    }

    public async Task SaveAsync(DotVerConfig config, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_paths.ConfigFile)!;
        GlobalJsonService.EnsureNoLinkedDirectories(directory);
        Directory.CreateDirectory(directory);
        GlobalJsonService.EnsureNoLinkedDirectories(directory);

        UnixFileMode? mode = OperatingSystem.IsWindows()
            ? null
            : GlobalJsonService.OwnerOnlyOrRestrictedUnixMode(_paths.ConfigFile);

        // Atomic replace: never truncate the live config in place.
        var temp = Path.Combine(directory, $".config.json.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, config, DotVerJsonContext.Default.DotVerConfig, cancellationToken).ConfigureAwait(false);
            }

            if (mode is not null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, mode.Value);
            }

            File.Move(temp, _paths.ConfigFile, overwrite: true);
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
}

[JsonSerializable(typeof(DotVerConfig))]
internal sealed partial class DotVerJsonContext : JsonSerializerContext;
