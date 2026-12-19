using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using DotVer.Application;

namespace DotVer.Tests;

/// <summary>
/// In-memory stand-in for the release metadata and archive hosts: fixed pages
/// and byte payloads per URL, every request recorded.
/// </summary>
internal sealed class FakeDotnetFeed : IHttpResourceClient
{
    public const string OfficialMetadata = "https://builds.dotnet.microsoft.com/dotnet/release-metadata";

    public Dictionary<string, string> Pages { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public List<string> Requests { get; } = [];

    public List<string> ScriptDownloads { get; } = [];

    public Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
    {
        Requests.Add(url);
        return Pages.TryGetValue(url, out var page)
            ? Task.FromResult(page)
            : throw new HttpRequestException("404 " + url);
    }

    public Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken)
    {
        ScriptDownloads.Add(url);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        File.WriteAllText(destinationPath, "# fake dotnet-install script");
        return Task.CompletedTask;
    }

    public async Task<long> DownloadToFileAsync(string url, string destinationPath, long maxBytes, Action<long, long?>? onProgress, CancellationToken cancellationToken)
    {
        Requests.Add(url);
        if (!Files.TryGetValue(url, out var bytes))
        {
            throw new HttpRequestException("404 " + url);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

        // Same contract as the real transport: never write into an existing path.
        await using var file = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, cancellationToken);
        onProgress?.Invoke(bytes.Length, bytes.Length);
        return bytes.Length;
    }

    public static string Sha512(byte[] bytes) => Convert.ToHexStringLower(SHA512.HashData(bytes));

    public static string IndexJson(string metadataBase, params (string Channel, string LatestSdk)[] channels) =>
        "{\"releases-index\":[" +
        string.Join(",", channels.Select(channel =>
            $"{{\"channel-version\":\"{channel.Channel}\",\"latest-sdk\":\"{channel.LatestSdk}\",\"support-phase\":\"active\",\"release-type\":\"lts\"," +
            $"\"releases.json\":\"{metadataBase}/{channel.Channel}/releases.json\"}}")) +
        "]}";

    public static string ReleasesJson(params string[] releases) =>
        "{\"releases\":[" + string.Join(",", releases) + "]}";

    public static string SdkReleaseJson(string sdkVersion, params string[] files) =>
        $"{{\"release-version\":\"{sdkVersion}\",\"sdks\":[{{\"version\":\"{sdkVersion}\",\"files\":[{string.Join(",", files)}]}}]}}";

    // `property` is the releases.json name of the runtime: "runtime" or "aspnetcore-runtime".
    public static string RuntimeReleaseJson(string property, string version, params string[] files) =>
        $"{{\"release-version\":\"{version}\",\"{property}\":{{\"version\":\"{version}\",\"files\":[{string.Join(",", files)}]}}}}";

    public static string FileJson(string name, string rid, string url, string? sha512) =>
        $"{{\"name\":\"{name}\",\"rid\":\"{rid}\",\"url\":\"{url}\"" + (sha512 is null ? string.Empty : $",\"hash\":\"{sha512}\"") + "}";

    /// <summary>A tar.gz with the layout of an official SDK archive.</summary>
    public static byte[] SdkTarGz(string version) => TarGz(
        ("dotnet", "host"),
        ($"sdk/{version}/dotnet.dll", "sdk"));

    /// <summary>A tar.gz with the layout of an official runtime archive.</summary>
    public static byte[] RuntimeTarGz(string framework, string version) => TarGz(
        ("dotnet", "host"),
        ($"shared/{framework}/{version}/{framework}.dll", "runtime"));

    /// <summary>A zip with the layout of an official Windows SDK archive.</summary>
    public static byte[] SdkZip(string version) => Zip(
        ("dotnet.exe", "host"),
        ($"sdk/{version}/dotnet.dll", "sdk"));

    /// <summary>A zip with the layout of an official Windows runtime archive (no root dotnet.exe).</summary>
    public static byte[] RuntimeZip(string framework, string version) => Zip(
        ($"shared/{framework}/{version}/{framework}.deps.json", "{}"));

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static byte[] TarGz(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            // Same shape as Microsoft's tarballs: a `./` root entry and every
            // name prefixed with `./`.
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./"));
            foreach (var (name, content) in entries)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "./" + name)
                {
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                           UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                    DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content))
                };
                tar.WriteEntry(entry);
            }
        }

        return buffer.ToArray();
    }
}
