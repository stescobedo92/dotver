using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class ArchiveInstallTests
{
    [Fact]
    public async Task InstallFromArchive_ExtractsVerifiedZipIntoTheManagedRoot()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = CreateZip(sandbox, "dotnet-sdk-8.0.412-win-x64.zip", zip =>
        {
            AddText(zip, "dotnet.exe", "host");
            AddText(zip, "sdk/8.0.412/dotnet.dll", "sdk");
            AddText(zip, "shared/Microsoft.NETCore.App/8.0.12/x.dll", "runtime");
        });
        var harness = new Harness(sandbox);

        var outcome = await harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha256", Sha256(archive)), options: null, CancellationToken.None);

        Assert.False(outcome.WasAlreadyInstalled);
        Assert.Equal("8.0.412", outcome.Installation.Version.Raw);
        Assert.True(outcome.Installation.IsManaged);
        var root = Path.Combine(harness.Paths.ManagedInstalls, "8.0.412");
        Assert.True(File.Exists(Path.Combine(root, "dotnet.exe")));
        Assert.True(File.Exists(Path.Combine(root, "sdk", "8.0.412", "dotnet.dll")));
        Assert.Empty(Directory.EnumerateDirectories(harness.Paths.ManagedInstalls, ".staging-*"));
        Assert.Empty(harness.Process.Invocations);
    }

    [Fact]
    public async Task InstallFromArchive_WithWrongChecksum_ExtractsNothing()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = CreateZip(sandbox, "sdk.zip", zip =>
        {
            AddText(zip, "dotnet.exe", "host");
            AddText(zip, "sdk/8.0.412/dotnet.dll", "sdk");
        });
        var harness = new Harness(sandbox);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha256", new string('0', 64)), options: null, CancellationToken.None));

        Assert.Contains("checksum", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412")));
        Assert.False(Directory.Exists(harness.Paths.ManagedInstalls) && Directory.EnumerateDirectories(harness.Paths.ManagedInstalls).Any());
    }

    [Fact]
    public async Task InstallFromArchive_RejectsEntriesThatEscapeTheInstallRoot()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = CreateZip(sandbox, "evil.zip", zip =>
        {
            AddText(zip, "dotnet.exe", "host");
            AddText(zip, "sdk/8.0.412/dotnet.dll", "sdk");
            AddText(zip, "../evil.txt", "escaped");
        });
        var harness = new Harness(sandbox);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha256", Sha256(archive)), options: null, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(harness.Paths.ManagedInstalls)!, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(harness.Paths.ManagedInstalls, "evil.txt")));
        Assert.False(Directory.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412")));
    }

    [Fact]
    public async Task InstallFromArchive_RejectsArchivesWithoutTheSdkLayout()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = CreateZip(sandbox, "notsdk.zip", zip => AddText(zip, "readme.txt", "nope"));
        var harness = new Harness(sandbox);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha256", Sha256(archive)), options: null, CancellationToken.None));

        Assert.False(Directory.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412")));
    }

    [Fact]
    public async Task InstallFromArchive_ExtractsTarGzAndRejectsLinkEntries()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var good = CreateTarGz(sandbox, "dotnet-sdk-8.0.412-linux-x64.tar.gz", tar =>
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "sdk/"));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "sdk/8.0.412/"));
            tar.WriteEntry(RegularFile("dotnet", "host", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            tar.WriteEntry(RegularFile("sdk/8.0.412/dotnet.dll", "sdk", UnixFileMode.UserRead | UnixFileMode.UserWrite));
        });
        var harness = new Harness(sandbox);

        var outcome = await harness.Service.InstallFromArchiveAsync(
            "8.0.412", good, new ArchiveChecksum("sha512", Sha512(good)), options: null, CancellationToken.None);

        Assert.Equal("8.0.412", outcome.Installation.Version.Raw);
        Assert.True(File.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412", "dotnet")));

        var evil = CreateTarGz(sandbox, "evil.tar.gz", tar =>
        {
            tar.WriteEntry(RegularFile("dotnet", "host", UnixFileMode.UserRead | UnixFileMode.UserExecute));
            tar.WriteEntry(RegularFile("sdk/9.0.100/dotnet.dll", "sdk", UnixFileMode.UserRead));
            var link = new PaxTarEntry(TarEntryType.SymbolicLink, "sdk/9.0.100/link") { LinkName = "/etc/passwd" };
            tar.WriteEntry(link);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.InstallFromArchiveAsync(
            "9.0.100", evil, new ArchiveChecksum("sha256", Sha256(evil)), options: null, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(harness.Paths.ManagedInstalls, "9.0.100")));
    }

    [Fact]
    public async Task VerifyIntoPrivateCopy_HashesTheBytesItCopies_SoALaterSwapOfTheSourceCannotReachExtraction()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var source = Path.Combine(sandbox.CreateDirectory("share"), "sdk.tar.gz");
        var original = System.Text.Encoding.UTF8.GetBytes("the archive whose digest the operator checked");
        File.WriteAllBytes(source, original);
        var copy = Path.Combine(sandbox.CreateDirectory("private"), "verified.tar.gz");

        await InstallService.VerifyIntoPrivateCopyAsync(
            source, copy, new ArchiveChecksum("sha256", Sha256(source)), CancellationToken.None);

        // Whoever can write to the share swaps the archive right after the check.
        File.WriteAllText(source, "trojaned archive");
        Assert.Equal(original, File.ReadAllBytes(copy));
    }

    [Fact]
    public async Task VerifyIntoPrivateCopy_WithAWrongDigest_LeavesNoCopyBehind()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var source = Path.Combine(sandbox.CreateDirectory("share"), "sdk.tar.gz");
        File.WriteAllText(source, "content");
        var copy = Path.Combine(sandbox.CreateDirectory("private"), "verified.tar.gz");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => InstallService.VerifyIntoPrivateCopyAsync(
            source, copy, new ArchiveChecksum("sha256", new string('0', 64)), CancellationToken.None));

        Assert.Contains("Checksum mismatch", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public async Task InstallFromArchive_LeavesNoPrivateCopyOrStagingBehind()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = CreateZip(sandbox, "dotnet-sdk-8.0.412-win-x64.zip", zip =>
        {
            AddText(zip, "dotnet.exe", "host");
            AddText(zip, "sdk/8.0.412/dotnet.dll", "sdk");
        });
        var harness = new Harness(sandbox);

        await harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha256", Sha256(archive)), options: null, CancellationToken.None);

        Assert.Equal(["8.0.412"], Directory.EnumerateFileSystemEntries(harness.Paths.ManagedInstalls).Select(Path.GetFileName));
        Assert.True(File.Exists(archive));
    }

    [Fact]
    public async Task InstallFromArchive_DropsGroupAndOtherWriteBits()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix permission bits only
        }

        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var worldWritable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
        var archive = CreateTarGz(sandbox, "dotnet-sdk-8.0.412-linux-x64.tar.gz", tar =>
        {
            tar.WriteEntry(RegularFile("dotnet", "host", worldWritable));
            tar.WriteEntry(RegularFile("sdk/8.0.412/dotnet.dll", "sdk", worldWritable));
        });
        var harness = new Harness(sandbox);

        await harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha512", Sha512(archive)), options: null, CancellationToken.None);

        var mode = File.GetUnixFileMode(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412", "sdk", "8.0.412", "dotnet.dll"));
        Assert.Equal((UnixFileMode)0, mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
    }

    [Fact]
    public async Task InstallFromArchive_AcceptsTheDotSlashLayoutOfOfficialTarballs()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        // Microsoft's tarballs start with a `./` directory entry and prefix every
        // name with `./` (tar -C <dir> .). A `.` segment goes nowhere; `..` does.
        var archive = CreateTarGz(sandbox, "dotnet-sdk-8.0.412-linux-x64.tar.gz", tar =>
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./"));
            tar.WriteEntry(RegularFile("./dotnet", "host", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./sdk/"));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./sdk/8.0.412/"));
            tar.WriteEntry(RegularFile("./sdk/8.0.412/dotnet.dll", "sdk", UnixFileMode.UserRead | UnixFileMode.UserWrite));
        });
        var harness = new Harness(sandbox);

        var outcome = await harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha512", Sha512(archive)), options: null, CancellationToken.None);

        Assert.Equal("8.0.412", outcome.Installation.Version.Raw);
        Assert.True(File.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412", "dotnet")));
        Assert.True(File.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412", "sdk", "8.0.412", "dotnet.dll")));
    }

    [Fact]
    public async Task InstallFromArchive_StillRejectsParentSegmentsBehindADotSlashPrefix()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var archive = CreateTarGz(sandbox, "evil.tar.gz", tar =>
        {
            tar.WriteEntry(RegularFile("./dotnet", "host", UnixFileMode.UserRead | UnixFileMode.UserExecute));
            tar.WriteEntry(RegularFile("./sdk/8.0.412/dotnet.dll", "sdk", UnixFileMode.UserRead));
            tar.WriteEntry(RegularFile("./../escaped.txt", "escaped", UnixFileMode.UserRead));
        });
        var harness = new Harness(sandbox);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.InstallFromArchiveAsync(
            "8.0.412", archive, new ArchiveChecksum("sha256", Sha256(archive)), options: null, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(harness.Paths.ManagedInstalls, "escaped.txt")));
        Assert.False(Directory.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412")));
    }

    [Fact]
    public async Task InstallFromArchive_RequiresAnExactVersion()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var archive = CreateZip(sandbox, "sdk.zip", zip => AddText(zip, "dotnet.exe", "host"));
        var harness = new Harness(sandbox);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.InstallFromArchiveAsync(
            "8.0", archive, new ArchiveChecksum("sha256", Sha256(archive)), options: null, CancellationToken.None));
    }

    [Fact]
    public async Task InstallFromArchive_RefusesArchiveExceedingMaxExtractedBytes()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var payload = new string('A', 128);
        var zipPath = CreateZip(sandbox, "bomb.zip", zip =>
        {
            AddText(zip, "dotnet.exe", "host");
            AddText(zip, "sdk/8.0.412/dotnet.dll", payload);
        });
        var zipHarness = new Harness(sandbox, maxBytes: 64);

        var zipEx = await Assert.ThrowsAsync<InvalidOperationException>(() => zipHarness.Service.InstallFromArchiveAsync(
            "8.0.412", zipPath, new ArchiveChecksum("sha256", Sha256(zipPath)), options: null, CancellationToken.None));
        Assert.Contains("uncompressed size", zipEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(zipHarness.Paths.ManagedInstalls, "8.0.412")));
        Assert.Empty(Directory.EnumerateDirectories(zipHarness.Paths.ManagedInstalls, ".staging-*"));

        using var linuxSandbox = new TestSandbox(TestPlatform.Linux);
        var tarPath = CreateTarGz(linuxSandbox, "bomb.tar.gz", tar =>
        {
            tar.WriteEntry(RegularFile("dotnet", "host", UnixFileMode.UserRead | UnixFileMode.UserExecute));
            tar.WriteEntry(RegularFile("sdk/8.0.412/dotnet.dll", payload, UnixFileMode.UserRead));
        });
        var tarHarness = new Harness(linuxSandbox, maxBytes: 64);

        var tarEx = await Assert.ThrowsAsync<InvalidOperationException>(() => tarHarness.Service.InstallFromArchiveAsync(
            "8.0.412", tarPath, new ArchiveChecksum("sha512", Sha512(tarPath)), options: null, CancellationToken.None));
        Assert.Contains("uncompressed size", tarEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(tarHarness.Paths.ManagedInstalls, "8.0.412")));
        Assert.Empty(Directory.EnumerateDirectories(tarHarness.Paths.ManagedInstalls, ".staging-*"));
    }

    [Fact]
    public async Task InstallFromArchive_RefusesArchiveExceedingMaxArchiveEntries()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var zipPath = CreateZip(sandbox, "many.zip", zip =>
        {
            AddText(zip, "dotnet.exe", "host");
            AddText(zip, "sdk/8.0.412/dotnet.dll", "sdk");
            AddText(zip, "sdk/8.0.412/extra.txt", "3rd");
        });
        var harness = new Harness(sandbox, maxEntries: 2);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.InstallFromArchiveAsync(
            "8.0.412", zipPath, new ArchiveChecksum("sha256", Sha256(zipPath)), options: null, CancellationToken.None));

        Assert.Contains("entry count", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(harness.Paths.ManagedInstalls, "8.0.412")));
    }

    private static PaxTarEntry RegularFile(string name, string content, UnixFileMode mode)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = mode };
        entry.DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        return entry;
    }

    private static string CreateZip(TestSandbox sandbox, string name, Action<ZipArchive> fill)
    {
        var path = Path.Combine(sandbox.CreateDirectory("downloads"), name);
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            fill(zip);
        }

        return path;
    }

    private static string CreateTarGz(TestSandbox sandbox, string name, Action<TarWriter> fill)
    {
        var path = Path.Combine(sandbox.CreateDirectory("downloads"), name);
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            fill(tar);
        }

        return path;
    }

    private static void AddText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string Sha512(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA512.HashData(stream));
    }

    private sealed class Harness
    {
        public Harness(TestSandbox sandbox, int? maxEntries = null, long? maxBytes = null)
        {
            var environment = sandbox.CreateEnvironment();
            Paths = DotVerPaths.From(environment);
            var config = new InMemoryConfigStore(DotVerConfig.Empty);
            var inventory = new InventoryService(Paths, environment, config);
            Process = new FakeProcessRunner();
            Service = new InstallService(Paths, environment, new NoHttp(), Process, inventory)
            {
                MaxArchiveEntries = maxEntries ?? InstallService.DefaultMaxArchiveEntries,
                MaxExtractedBytes = maxBytes ?? InstallService.DefaultMaxExtractedBytes
            };
        }

        public DotVerPaths Paths { get; }
        public FakeProcessRunner Process { get; }
        public InstallService Service { get; }
    }

    private sealed class NoHttp : IHttpResourceClient
    {
        public Task<string> GetStringAsync(string url, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Offline installs must not touch the network.");

        public Task<long> DownloadToFileAsync(string url, string destinationPath, long maxBytes, Action<long, long?>? onProgress, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Streaming downloads are not used by this test.");

        public Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Offline installs must not touch the network.");
    }
}
