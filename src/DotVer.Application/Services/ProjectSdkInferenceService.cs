using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using DotVer.Domain;

namespace DotVer.Application;

/// <summary>
/// Infers the minimum required .NET SDK channel from <c>*.csproj</c>,
/// <c>*.fsproj</c>, <c>*.vbproj</c>, and <c>Directory.Build.props</c> files using
/// bounded, link-safe, DTD-prohibited XML reading (never executing MSBuild).
/// </summary>
public sealed partial class ProjectSdkInferenceService : IProjectSdkInferenceService
{
    private const long MaxProjectFileBytes = 512 * 1024;
    private const int MaxProjectFiles = 100;
    private const int MaxDirectoriesVisited = 5000;
    private const int MaxDepth = 8;

    private static readonly string[] SkippedDirectories =
        [".git", ".vs", "bin", "obj", "node_modules", "artifacts", "TestResults", ".dotver"];

    private readonly IInventoryService _inventoryService;
    private readonly IInstallService _installService;
    private readonly IEnvironmentContext _environment;

    public ProjectSdkInferenceService(
        IInventoryService inventoryService,
        IInstallService installService,
        IEnvironmentContext environment)
    {
        _inventoryService = inventoryService;
        _installService = installService;
        _environment = environment;
    }

    public async Task<InferredProjectPin> InferAsync(string directory, bool resolveRemoteIfMissing, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var fullDirectory = Path.GetFullPath(directory.Trim(), _environment.CurrentDirectory);
        if (!Directory.Exists(fullDirectory))
        {
            throw new InvalidOperationException($"Directory '{TerminalText.Sanitize(fullDirectory)}' does not exist.");
        }

        GlobalJsonService.EnsureNoLinkedDirectories(fullDirectory, _environment.CurrentDirectory);

        var projectFiles = DiscoverProjectFiles(fullDirectory, cancellationToken);
        if (projectFiles.Count == 0)
        {
            throw new InvalidOperationException(
                $"No .csproj, .fsproj, .vbproj, or Directory.Build.props files found under '{TerminalText.Sanitize(fullDirectory)}'.");
        }

        var tfms = new List<string>();
        foreach (var file in projectFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExtractTargetFrameworks(file, tfms);
        }

        var parsedChannels = new List<(string Tfm, int Major, int Minor)>();
        foreach (var tfm in tfms)
        {
            if (TryMapTfmToChannel(tfm, out var major, out var minor))
            {
                parsedChannels.Add((tfm, major, minor));
            }
        }

        if (parsedChannels.Count == 0)
        {
            throw new InvalidOperationException(
                $"Found project files under '{TerminalText.Sanitize(fullDirectory)}', but could not determine a literal <TargetFramework> or <TargetFrameworks>.");
        }

        var highest = parsedChannels
            .OrderByDescending(static entry => entry.Major)
            .ThenByDescending(static entry => entry.Minor)
            .First();
        var recommendedChannel = $"{highest.Major}.{highest.Minor}";

        var inventory = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);
        var hostSdks = inventory
            .Where(sdk => Architectures.MatchesHost(sdk.Architecture, _environment.RuntimeArchitecture))
            .OrderByDescending(static sdk => sdk.CanBeUsedDirectly)
            .ThenByDescending(static sdk => sdk.Version)
            .ToList();

        var exactMatch = hostSdks.FirstOrDefault(sdk => sdk.Version.Major == highest.Major && sdk.Version.Minor == highest.Minor);
        var higherMatch = exactMatch ?? hostSdks.FirstOrDefault(sdk =>
            sdk.Version.Major > highest.Major ||
            (sdk.Version.Major == highest.Major && sdk.Version.Minor >= highest.Minor));

        string? resolvedRemote = null;
        if (exactMatch is null && resolveRemoteIfMissing)
        {
            try
            {
                var plan = await _installService.ResolveInstallPlanAsync(recommendedChannel, cancellationToken).ConfigureAwait(false);
                resolvedRemote = plan.ResolvedVersion;
            }
            catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException)
            {
                // Offline or channel unavailable: keep local match / recommended channel.
            }
        }

        var distinctTfms = tfms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new InferredProjectPin(
            fullDirectory,
            projectFiles,
            distinctTfms,
            recommendedChannel,
            (exactMatch ?? higherMatch)?.Version.Raw,
            resolvedRemote);
    }

    private static List<string> DiscoverProjectFiles(string startDirectory, CancellationToken cancellationToken)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // Walk upward for shared Directory.Build.props, stopping at any link.
        var cursor = new DirectoryInfo(startDirectory);
        while (cursor is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GlobalJsonService.IsDirectoryLink(cursor.FullName))
            {
                break;
            }

            var props = Path.Combine(cursor.FullName, "Directory.Build.props");
            if (File.Exists(props) && seen.Add(props))
            {
                files.Add(props);
            }

            cursor = cursor.Parent;
        }

        // Bounded downward walk inside startDirectory, refusing symlinks/junctions.
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((startDirectory, 0));
        var visitedDirs = 1;

        while (queue.Count > 0 && files.Count < MaxProjectFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, depth) = queue.Dequeue();

            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(current).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Directory.Exists(entry))
                    {
                        var dirName = Path.GetFileName(entry);
                        if (depth >= MaxDepth ||
                            SkippedDirectories.Contains(dirName, StringComparer.OrdinalIgnoreCase) ||
                            GlobalJsonService.IsDirectoryLink(entry) ||
                            ++visitedDirs > MaxDirectoriesVisited)
                        {
                            continue;
                        }

                        queue.Enqueue((entry, depth + 1));
                    }
                    else if (IsSupportedProjectFile(entry) && seen.Add(entry))
                    {
                        files.Add(entry);
                        if (files.Count >= MaxProjectFiles)
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable subdirectories cleanly.
            }
        }

        return files;
    }

    private static bool IsSupportedProjectFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
    }

    private static void ExtractTargetFrameworks(string path, List<string> sink)
    {
        using var stream = GlobalJsonService.OpenRegularFile(path)
            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(path)}' is a symbolic link or not a regular file; refusing to read it.");
        var bytes = GlobalJsonService.ReadBounded(stream, MaxProjectFileBytes)
            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(path)}' exceeds the {MaxProjectFileBytes}-byte limit.");

        var payload = GlobalJsonService.StripUtf8Bom(bytes);
        using var memory = new MemoryStream(payload.ToArray(), writable: false);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = MaxProjectFileBytes
        };

        try
        {
            using var reader = XmlReader.Create(memory, settings);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (!string.Equals(reader.LocalName, "TargetFramework", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(reader.LocalName, "TargetFrameworks", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var raw = reader.ReadElementContentAsString();
                foreach (var token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!token.Contains('$', StringComparison.Ordinal))
                    {
                        sink.Add(token);
                    }
                }
            }
        }
        catch (XmlException exception)
        {
            throw new InvalidOperationException(
                $"Refusing to parse '{TerminalText.Sanitize(path)}' as a project file (invalid XML or prohibited DTD): {TerminalText.Sanitize(exception.Message)}",
                exception);
        }
    }

    internal static bool TryMapTfmToChannel(string tfm, out int major, out int minor)
    {
        var trimmed = tfm.Trim();
        var modern = ModernTfmPattern().Match(trimmed);
        if (modern.Success)
        {
            major = int.Parse(modern.Groups["major"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            minor = int.Parse(modern.Groups["minor"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            return true;
        }

        var coreApp = NetCoreAppPattern().Match(trimmed);
        if (coreApp.Success)
        {
            major = int.Parse(coreApp.Groups["major"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            minor = int.Parse(coreApp.Groups["minor"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            return true;
        }

        if (LegacyTfmPattern().IsMatch(trimmed))
        {
            // netstandard / classic net4x SDK-style projects compile cleanly on an active LTS SDK.
            major = 8;
            minor = 0;
            return true;
        }

        major = 0;
        minor = 0;
        return false;
    }

    [GeneratedRegex(@"\Anet(?<major>[5-9]|[1-9][0-9]+)\.(?<minor>[0-9]+)(?:-[A-Za-z0-9._-]+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModernTfmPattern();

    [GeneratedRegex(@"\Anetcoreapp(?<major>[1-9][0-9]*)\.(?<minor>[0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetCoreAppPattern();

    [GeneratedRegex(@"\A(?:netstandard[0-9]+\.[0-9]+|net4[0-9]{1,2})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyTfmPattern();
}
