using System.Text.Json;
using DotVer.Domain;

namespace DotVer.Application;

/// <summary>One runtime version of a channel and the archives published for it.</summary>
public sealed record RuntimeRelease(string Version, IReadOnlyList<SdkDownloadService.ArchiveFile> Files);

/// <summary>
/// What a channel's releases.json publishes: SDK archives by exact version and
/// runtime archives newest first.
/// </summary>
/// <param name="Sdks">SDK archives by exact SDK version.</param>
/// <param name="DotnetRuntimes">Microsoft.NETCore.App runtime releases, newest first.</param>
/// <param name="AspNetCoreRuntimes">Microsoft.AspNetCore.App runtime releases, newest first.</param>
/// <param name="HashesFromMirror">
/// True only when the user chose to trust a mirror's own metadata: the SHA-512
/// values then vouch for nothing beyond the transfer.
/// </param>
/// <param name="WindowsDesktopRuntimeList">Microsoft.WindowsDesktop.App runtime releases, newest first.</param>
public sealed record ChannelCatalog(
    IReadOnlyDictionary<string, IReadOnlyList<SdkDownloadService.ArchiveFile>> Sdks,
    IReadOnlyList<RuntimeRelease> DotnetRuntimes,
    IReadOnlyList<RuntimeRelease> AspNetCoreRuntimes,
    bool HashesFromMirror = false,
    IReadOnlyList<RuntimeRelease>? WindowsDesktopRuntimeList = null)
{
    public IReadOnlyList<RuntimeRelease> WindowsDesktopRuntimes => WindowsDesktopRuntimeList ?? [];
}

public interface IReleaseCatalog
{
    Task<ChannelCatalog> LoadAsync(ReleaseChannel channel, CancellationToken cancellationToken);
}

/// <summary>
/// Reads release metadata and decides which hashes may be trusted. A mirror
/// that serves both an archive and the digest that is supposed to verify it
/// proves nothing about the archive, so by default a mirrored index only
/// contributes download URLs: every SHA-512 is taken from Microsoft's own
/// releases.json, and a file Microsoft does not publish ends up without a hash
/// (which every consumer refuses). Networks that cannot reach Microsoft opt
/// in to the mirror's metadata explicitly with `dotver mirror set --trust-metadata`.
/// </summary>
public sealed class ReleaseCatalog : IReleaseCatalog
{
    private const string OfficialMetadataHost = "builds.dotnet.microsoft.com";
    private const int MaxReleases = 500;
    private const int MaxSdksPerRelease = 32;
    private const int MaxFilesPerProduct = 128;

    private readonly IHttpResourceClient _httpResourceClient;
    private readonly IDownloadSources? _downloadSources;

    public ReleaseCatalog(IHttpResourceClient httpResourceClient, IDownloadSources? downloadSources = null)
    {
        _httpResourceClient = httpResourceClient;
        _downloadSources = downloadSources;
    }

    public async Task<ChannelCatalog> LoadAsync(ReleaseChannel channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var url = channel.ReleasesJsonUrl
            ?? throw new InvalidOperationException($"The releases index has no releases.json link for channel {channel.Channel}.");

        // The transport only talks https to the allow-listed Microsoft hosts
        // (or the configured mirror), so a poisoned index cannot redirect this.
        var catalog = Parse(await _httpResourceClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false), channel.Channel);

        var sources = _downloadSources is null
            ? DownloadSources.Official
            : await _downloadSources.ResolveAsync(cancellationToken).ConfigureAwait(false);
        if (!sources.IsIndexMirrored)
        {
            return catalog;
        }

        if (sources.TrustMirrorMetadata)
        {
            return catalog with { HashesFromMirror = true };
        }

        return Anchor(catalog, await LoadOfficialAsync(channel.Channel, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ChannelCatalog> LoadOfficialAsync(string channelName, CancellationToken cancellationToken)
    {
        try
        {
            var index = ParseIndex(await _httpResourceClient.GetStringAsync(DownloadSources.OfficialReleasesIndexUrl, cancellationToken).ConfigureAwait(false));
            var official = index.FirstOrDefault(candidate => string.Equals(candidate.Channel, channelName, StringComparison.OrdinalIgnoreCase));
            if (official?.ReleasesJsonUrl is not { } url || !IsOfficialMetadataUrl(url))
            {
                throw new InvalidOperationException($"Microsoft's releases index does not list channel {channelName}.");
            }

            return Parse(await _httpResourceClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false), channelName);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or IOException)
        {
            throw new InvalidOperationException(
                $"The mirror's archive hashes for channel {channelName} could not be checked against Microsoft's release metadata ({TerminalText.Sanitize(exception.Message)}). " +
                "By default dotver takes only bytes from a mirror, never the hashes that vouch for them. " +
                $"If this network cannot reach {OfficialMetadataHost}, run 'dotver mirror set --trust-metadata' to trust the mirror's own metadata.",
                exception);
        }
    }

    private static bool IsOfficialMetadataUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.Host, OfficialMetadataHost, StringComparison.OrdinalIgnoreCase) &&
        uri.IsDefaultPort &&
        string.IsNullOrEmpty(uri.UserInfo);

    // Keep the mirror's URLs, replace every hash with Microsoft's for the same
    // file; a file Microsoft does not publish keeps no hash at all.
    private static ChannelCatalog Anchor(ChannelCatalog mirror, ChannelCatalog official)
    {
        var sdks = new Dictionary<string, IReadOnlyList<SdkDownloadService.ArchiveFile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (version, files) in mirror.Sdks)
        {
            official.Sdks.TryGetValue(version, out var officialFiles);
            sdks[version] = AnchorFiles(files, officialFiles);
        }

        return new ChannelCatalog(
            sdks,
            AnchorRuntimes(mirror.DotnetRuntimes, official.DotnetRuntimes),
            AnchorRuntimes(mirror.AspNetCoreRuntimes, official.AspNetCoreRuntimes),
            HashesFromMirror: false,
            WindowsDesktopRuntimeList: AnchorRuntimes(mirror.WindowsDesktopRuntimes, official.WindowsDesktopRuntimes));
    }

    private static List<RuntimeRelease> AnchorRuntimes(IReadOnlyList<RuntimeRelease> mirror, IReadOnlyList<RuntimeRelease> official) =>
        mirror
            .Select(release => release with
            {
                Files = AnchorFiles(
                    release.Files,
                    official.FirstOrDefault(candidate => string.Equals(candidate.Version, release.Version, StringComparison.OrdinalIgnoreCase))?.Files)
            })
            .ToList();

    private static List<SdkDownloadService.ArchiveFile> AnchorFiles(
        IReadOnlyList<SdkDownloadService.ArchiveFile> files,
        IReadOnlyList<SdkDownloadService.ArchiveFile>? officialFiles) =>
        files
            .Select(file => file with
            {
                Sha512 = officialFiles?.FirstOrDefault(candidate =>
                    string.Equals(candidate.Rid, file.Rid, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.Name, file.Name, StringComparison.Ordinal))?.Sha512
            })
            .ToList();

    /// <summary>The archive of <paramref name="platform"/> among the files of one version, if published.</summary>
    public static SdkDownloadService.ArchiveFile? Select(IReadOnlyList<SdkDownloadService.ArchiveFile> files, HostPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(platform);
        return files.FirstOrDefault(candidate =>
            string.Equals(candidate.Rid, platform.Rid, StringComparison.OrdinalIgnoreCase) &&
            candidate.Name.EndsWith(platform.ArchiveExtension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Parses releases-index.json; a malformed document fails with one clear error, a malformed entry is skipped.</summary>
    public static IReadOnlyList<ReleaseChannel> ParseIndex(string payload)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Release metadata is not valid JSON.", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("releases-index", out var index) ||
                index.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("Release metadata is malformed: expected an object with a releases-index array.");
            }

            var channels = new List<ReleaseChannel>();
            foreach (var node in index.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var channel = ReadString(node, "channel-version");
                var latestSdk = ReadString(node, "latest-sdk");
                if (channel is null || latestSdk is null || !IsValidChannelName(channel))
                {
                    continue;
                }

                channels.Add(new ReleaseChannel(
                    channel,
                    TerminalText.Sanitize(latestSdk),
                    TerminalText.Sanitize(ReadString(node, "support-phase") ?? "unknown"),
                    TerminalText.Sanitize(ReadString(node, "release-type") ?? "unknown"),
                    ReadString(node, "releases.json")));
            }

            return channels
                .OrderByDescending(static channel => channel.Channel, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public static bool IsValidChannelName(string? channel) =>
        channel is not null &&
        channel.Length is >= 3 and <= 16 &&
        channel.Count(c => c == '.') == 1 &&
        channel.All(static c => (c >= '0' && c <= '9') || c == '.') &&
        !channel.StartsWith('.') && !channel.EndsWith('.');

    /// <summary>Parses a channel's releases.json; remote metadata is untrusted and every field is re-validated.</summary>
    public static ChannelCatalog Parse(string payload, string channel)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"The releases.json of channel {channel} is not valid JSON.", exception);
        }

        var sdks = new Dictionary<string, IReadOnlyList<SdkDownloadService.ArchiveFile>>(StringComparer.OrdinalIgnoreCase);
        var dotnetRuntimes = new List<RuntimeRelease>();
        var aspNetCoreRuntimes = new List<RuntimeRelease>();
        var windowsDesktopRuntimes = new List<RuntimeRelease>();
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("releases", out var releases) ||
                releases.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"The releases.json of channel {channel} is malformed: expected an object with a releases array.");
            }

            var releaseCount = 0;
            foreach (var release in releases.EnumerateArray())
            {
                if (++releaseCount > MaxReleases)
                {
                    break;
                }

                if (release.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var sdkCount = 0;
                if (release.TryGetProperty("sdks", out var sdkNodes) && sdkNodes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sdk in sdkNodes.EnumerateArray())
                    {
                        if (++sdkCount > MaxSdksPerRelease)
                        {
                            break;
                        }

                        AddSdk(sdks, sdk);
                    }
                }

                // Older channels publish a singular `sdk` instead of `sdks`.
                if (release.TryGetProperty("sdk", out var singleSdk))
                {
                    AddSdk(sdks, singleSdk);
                }

                AddRuntime(dotnetRuntimes, release, "runtime");
                AddRuntime(aspNetCoreRuntimes, release, "aspnetcore-runtime");
                AddRuntime(windowsDesktopRuntimes, release, "windowsdesktop");
            }
        }

        return new ChannelCatalog(sdks, dotnetRuntimes, aspNetCoreRuntimes, WindowsDesktopRuntimeList: windowsDesktopRuntimes);
    }

    private static void AddSdk(Dictionary<string, IReadOnlyList<SdkDownloadService.ArchiveFile>> result, JsonElement sdk)
    {
        if (sdk.ValueKind != JsonValueKind.Object ||
            !SdkVersion.TryParse(ReadString(sdk, "version"), out var version) ||
            result.ContainsKey(version!.Raw) ||
            !sdk.TryGetProperty("files", out var files) ||
            files.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        result[version.Raw] = ParseFiles(files);
    }

    private static void AddRuntime(List<RuntimeRelease> result, JsonElement release, string property)
    {
        if (!release.TryGetProperty(property, out var runtime) ||
            runtime.ValueKind != JsonValueKind.Object ||
            !SdkVersion.TryParse(ReadString(runtime, "version"), out var version) ||
            result.Any(existing => string.Equals(existing.Version, version!.Raw, StringComparison.OrdinalIgnoreCase)) ||
            !runtime.TryGetProperty("files", out var files) ||
            files.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        result.Add(new RuntimeRelease(version!.Raw, ParseFiles(files)));
    }

    private static List<SdkDownloadService.ArchiveFile> ParseFiles(JsonElement files)
    {
        var archives = new List<SdkDownloadService.ArchiveFile>();
        foreach (var file in files.EnumerateArray())
        {
            if (archives.Count >= MaxFilesPerProduct)
            {
                break;
            }

            if (file.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = ReadString(file, "name");
            var rid = ReadString(file, "rid");
            var url = ReadString(file, "url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(rid) || string.IsNullOrWhiteSpace(url) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            archives.Add(new SdkDownloadService.ArchiveFile(name.Trim(), rid.Trim(), uri.AbsoluteUri, NormalizeSha512(ReadString(file, "hash"))));
        }

        return archives;
    }

    private static string? NormalizeSha512(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        var value = hash.Trim().ToLowerInvariant();
        return value.Length == 128 && value.All(static c => char.IsAsciiHexDigit(c)) ? value : null;
    }

    private static string? ReadString(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
