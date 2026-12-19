using System.Text.Json;
using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class GlobalJsonServiceTests
{
    [Fact]
    public void FindsGlobalJsonWalkingUpDirectoryTree()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var src = Directory.CreateDirectory(Path.Combine(repo, "src", "app"));
        File.WriteAllText(
            Path.Combine(repo, "global.json"),
            """
            {
              "sdk": {
                "version": "8.0.412",
                "rollForward": "feature"
              }
            }
            """);

        var service = new GlobalJsonService();

        var request = service.TryFind(src.FullName);

        Assert.NotNull(request);
        Assert.Equal("8.0.412", request!.Version.Raw);
        Assert.Equal(SdkRollForward.Feature, request.RollForward);
        Assert.Equal(Path.Combine(repo, "global.json"), request.FilePath);
    }

    [Fact]
    public void WritePin_CreatePreservesUnknownProperties()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        File.WriteAllText(
            Path.Combine(repo, "global.json"),
            """
            {
              "msbuild-sdks": { "MySdk": "1.0.0" },
              "sdk": { "allowPrerelease": false }
            }
            """);

        var service = new GlobalJsonService();
        var result = service.WritePin(repo, SdkVersion.Parse("8.0.412"), SdkRollForward.LatestFeature);

        Assert.True(result.FileExisted);
        using var doc = JsonDocument.Parse(File.ReadAllText(result.FilePath));
        Assert.Equal("1.0.0", doc.RootElement.GetProperty("msbuild-sdks").GetProperty("MySdk").GetString());
        var sdk = doc.RootElement.GetProperty("sdk");
        Assert.Equal("8.0.412", sdk.GetProperty("version").GetString());
        Assert.Equal("latestFeature", sdk.GetProperty("rollForward").GetString());
        Assert.False(sdk.GetProperty("allowPrerelease").GetBoolean());
        Assert.Empty(Directory.EnumerateFiles(repo, "*.tmp"));
    }

    [Fact]
    public void WritePin_OnMalformedFile_RefusesToOverwrite()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var path = Path.Combine(repo, "global.json");
        File.WriteAllText(path, "{ broken");
        var service = new GlobalJsonService();

        Assert.Throws<InvalidOperationException>(
            () => service.WritePin(repo, SdkVersion.Parse("8.0.412"), null));
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    [Fact]
    public void ClearPin_RemovesSdkPinAndKeepsOtherProperties()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        File.WriteAllText(
            Path.Combine(repo, "global.json"),
            """
            {
              "tools": { "dotnet": "8.0.412" },
              "sdk": { "version": "8.0.412", "rollForward": "feature" }
            }
            """);
        var service = new GlobalJsonService();

        var result = service.ClearPin(repo);

        Assert.True(result.Cleared);
        Assert.False(result.FileDeleted);
        using var doc = JsonDocument.Parse(File.ReadAllText(result.FilePath));
        Assert.False(doc.RootElement.TryGetProperty("sdk", out _));
        Assert.Equal("8.0.412", doc.RootElement.GetProperty("tools").GetProperty("dotnet").GetString());
    }

    [Fact]
    public void ClearPin_WhenFileOnlyHadPin_DeletesFile()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var service = new GlobalJsonService();
        service.WritePin(repo, SdkVersion.Parse("8.0.412"), null);

        var result = service.ClearPin(repo);

        Assert.True(result.Cleared);
        Assert.True(result.FileDeleted);
        Assert.False(File.Exists(Path.Combine(repo, "global.json")));
    }

    [Fact]
    public void TryFind_OnMalformedJson_ReturnsNull()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        File.WriteAllText(Path.Combine(repo, "global.json"), "{ no");

        Assert.Null(new GlobalJsonService().TryFind(repo));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"sdk":"x"}""")]
    [InlineData("""{"sdk":{"version":123}}""")]
    [InlineData("""{"sdk":{"version":"8.0.412","rollForward":1}}""")]
    [InlineData("""{"sdk":{"version":"99999999999.0.0"}}""")]
    public void TryFind_OnSemanticallyMalformedJson_ReturnsNullOrDefaults(string content)
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        File.WriteAllText(Path.Combine(repo, "global.json"), content);

        var request = new GlobalJsonService().TryFind(repo);

        // rollForward:1 keeps the valid version with default policy; the rest yield no pin.
        if (content.Contains("\"rollForward\":1", StringComparison.Ordinal))
        {
            Assert.NotNull(request);
            Assert.Equal(SdkRollForward.Default, request!.RollForward);
        }
        else
        {
            Assert.Null(request);
        }
    }

    [Fact]
    public void ClearPin_FromSubdirectoryWithoutParentFlag_DoesNotMutateParent()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var child = Directory.CreateDirectory(Path.Combine(repo, "src"));
        var service = new GlobalJsonService();
        service.WritePin(repo, SdkVersion.Parse("8.0.412"), null);
        var before = File.ReadAllText(Path.Combine(repo, "global.json"));

        Assert.Throws<InvalidOperationException>(() => service.ClearPin(child.FullName));
        Assert.Equal(before, File.ReadAllText(Path.Combine(repo, "global.json")));

        var result = service.ClearPin(child.FullName, allowParent: true);
        Assert.True(result.Cleared);
    }

    [Fact]
    public void ClearPin_WhenNoPinPresent_LeavesFileUntouched()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var path = Path.Combine(repo, "global.json");
        const string content = """{"sdk":{"allowPrerelease":true}}""";
        File.WriteAllText(path, content);

        var result = new GlobalJsonService().ClearPin(repo);

        Assert.False(result.Cleared);
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void WritePin_WhenGlobalJsonIsSymlink_RefusesAndNeverCopiesTargetContent()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var secret = Path.Combine(sandbox.CreateDirectory("victim-home"), "docker-config.json");
        const string secretContent = """{"auths":{"registry.example":{"auth":"c2VjcmV0"}}}""";
        File.WriteAllText(secret, secretContent);
        var link = Path.Combine(repo, "global.json");
        if (!SymlinkSupport.TryCreateFile(link, secret))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        var service = new GlobalJsonService();

        var exception = Assert.Throws<InvalidOperationException>(
            () => service.WritePin(repo, SdkVersion.Parse("8.0.412"), null));

        Assert.Contains("symbolic link", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal(secretContent, File.ReadAllText(secret));
        Assert.Empty(Directory.EnumerateFiles(repo, "*.tmp"));
    }

    [Fact]
    public void ClearPin_WhenGlobalJsonIsSymlink_RefusesAndLeavesLinkIntact()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var target = Path.Combine(sandbox.CreateDirectory("elsewhere"), "pinned.json");
        const string content = """{"sdk":{"version":"8.0.412"}}""";
        File.WriteAllText(target, content);
        var link = Path.Combine(repo, "global.json");
        if (!SymlinkSupport.TryCreateFile(link, target))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        Assert.Throws<InvalidOperationException>(() => new GlobalJsonService().ClearPin(repo));

        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal(content, File.ReadAllText(target));
    }

    // O_NOFOLLOW is not one number on Linux: arm, arm64 and ppc64le define
    // their own O_* block (0x8000), everything else uses the generic 0x20000.
    // A wrong constant is silently accepted by open() and follows the link.
    [Theory]
    [InlineData(System.Runtime.InteropServices.Architecture.X64, 0x20000)]
    [InlineData(System.Runtime.InteropServices.Architecture.X86, 0x20000)]
    [InlineData(System.Runtime.InteropServices.Architecture.S390x, 0x20000)]
    [InlineData(System.Runtime.InteropServices.Architecture.RiscV64, 0x20000)]
    [InlineData(System.Runtime.InteropServices.Architecture.LoongArch64, 0x20000)]
    [InlineData(System.Runtime.InteropServices.Architecture.Arm64, 0x8000)]
    [InlineData(System.Runtime.InteropServices.Architecture.Arm, 0x8000)]
    [InlineData(System.Runtime.InteropServices.Architecture.Armv6, 0x8000)]
    [InlineData(System.Runtime.InteropServices.Architecture.Ppc64le, 0x8000)]
    public void LinuxNoFollowFlag_MatchesTheKernelAbiOfEachArchitecture(System.Runtime.InteropServices.Architecture architecture, int expected)
    {
        Assert.Equal(expected, GlobalJsonService.LinuxNoFollowFlag(architecture));
    }

    [Fact]
    public void LinuxNoFollowFlag_IsUnknownForAnArchitectureWhoseAbiWasNotVerified()
    {
        // Unknown ABI: the caller must fail closed instead of guessing a bit.
        Assert.Null(GlobalJsonService.LinuxNoFollowFlag(System.Runtime.InteropServices.Architecture.Wasm));
    }

    // A repeated property name makes JsonObject throw an ArgumentException whose
    // message carries the name verbatim; JSON escapes let that name hold raw
    // terminal control sequences.
    [Theory]
    [InlineData("""{"sdk":{"version":"8.0.100"},"k\u001b]0;owned\u0007":1,"k\u001b]0;owned\u0007":2}""")]
    [InlineData("""{"sdk":{"version":"8.0.100","k\u001b[2J":1,"k\u001b[2J":2}}""")]
    public void WritePin_OnDuplicatePropertyNames_RefusesWithoutEchoingControlCharacters(string content)
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var path = Path.Combine(repo, "global.json");
        File.WriteAllText(path, content);

        var exception = Assert.Throws<InvalidOperationException>(
            () => new GlobalJsonService().WritePin(repo, SdkVersion.Parse("9.0.100"), null));

        Assert.DoesNotContain(exception.Message, static c => char.IsControl(c));
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void ClearPin_OnDuplicatePropertyNames_RefusesWithoutEchoingControlCharacters()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var path = Path.Combine(repo, "global.json");
        const string content = """{"sdk":{"version":"8.0.100"},"k\u001b]0;owned\u0007":1,"k\u001b]0;owned\u0007":2}""";
        File.WriteAllText(path, content);

        var exception = Assert.Throws<InvalidOperationException>(() => new GlobalJsonService().ClearPin(repo));

        Assert.DoesNotContain(exception.Message, static c => char.IsControl(c));
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void TryFind_StillReadsAPinFromAFileWithDuplicateNames()
    {
        // Selection stays as lenient as the .NET host: only rewriting is refused.
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        File.WriteAllText(Path.Combine(repo, "global.json"), """{"sdk":{"version":"8.0.100"},"a":1,"a":2}""");

        Assert.Equal("8.0.100", new GlobalJsonService().TryFind(repo)?.Version.Raw);
    }

    [Fact]
    public void WritePin_OnUtf8BomPrefixedFile_PreservesExistingProperties()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        var path = Path.Combine(repo, "global.json");
        File.WriteAllText(path, """{"msbuild-sdks":{"MySdk":"1.0.0"}}""", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var result = new GlobalJsonService().WritePin(repo, SdkVersion.Parse("8.0.412"), null);

        using var doc = JsonDocument.Parse(File.ReadAllText(result.FilePath));
        Assert.Equal("1.0.0", doc.RootElement.GetProperty("msbuild-sdks").GetProperty("MySdk").GetString());
        Assert.Equal("8.0.412", doc.RootElement.GetProperty("sdk").GetProperty("version").GetString());
    }

    [Fact]
    public void TryFind_OnUtf8BomPrefixedFile_ReadsPin()
    {
        using var sandbox = new TestSandbox();
        var repo = sandbox.CreateDirectory("repo");
        File.WriteAllText(Path.Combine(repo, "global.json"), """{"sdk":{"version":"8.0.412"}}""", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var request = new GlobalJsonService().TryFind(repo);

        Assert.NotNull(request);
        Assert.Equal("8.0.412", request!.Version.Raw);
    }

    [Fact]
    public void WritePin_RefusesSymlinkedProjectDirectory()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var victim = sandbox.CreateDirectory("victim-dir");
        var link = Path.Combine(sandbox.Root, "linked-repo");
        if (!SymlinkSupport.TryCreateDirectory(link, victim))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        var service = new GlobalJsonService();

        var ex = Assert.Throws<InvalidOperationException>(
            () => service.WritePin(link, SdkVersion.Parse("8.0.412"), null));

        Assert.Contains("symbolic link", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(victim, "global.json")));
    }
}
