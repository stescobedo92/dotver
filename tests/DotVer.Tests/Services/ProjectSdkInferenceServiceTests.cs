using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class ProjectSdkInferenceServiceTests
{
    [Fact]
    public async Task Infer_ReadsMultiTargetCsprojAndPicksHighestChannel()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        sandbox.CreateSdkInstall("9.0.200", isManaged: true);
        var repo = sandbox.CreateDirectory("app");
        File.WriteAllText(
            Path.Combine(repo, "App.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net8.0;net9.0-windows</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);

        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var inventory = new InventoryService(paths, environment, new InMemoryConfigStore(DotVerConfig.Empty));
        var install = new InstallService(paths, environment, new FakeDotnetFeed(), new FakeProcessRunner(), inventory);
        var service = new ProjectSdkInferenceService(inventory, install, environment);

        var inferred = await service.InferAsync(repo, resolveRemoteIfMissing: false, CancellationToken.None);

        Assert.Equal("9.0", inferred.RecommendedChannel);
        Assert.Equal("9.0.200", inferred.MatchedInstalledVersion);
        Assert.Contains("net8.0", inferred.TargetFrameworks);
        Assert.Contains("net9.0-windows", inferred.TargetFrameworks);
    }

    [Fact]
    public async Task Infer_WalksUpwardForDirectoryBuildPropsAndMapsNetStandardToBaselineLts()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var parent = sandbox.CreateDirectory("solution");
        var sub = Directory.CreateDirectory(Path.Combine(parent, "src", "Lib")).FullName;
        File.WriteAllText(
            Path.Combine(parent, "Directory.Build.props"),
            "<Project><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(sub, "Lib.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");

        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var inventory = new InventoryService(paths, environment, new InMemoryConfigStore(DotVerConfig.Empty));
        var install = new InstallService(paths, environment, new FakeDotnetFeed(), new FakeProcessRunner(), inventory);
        var service = new ProjectSdkInferenceService(inventory, install, environment);

        var inferred = await service.InferAsync(sub, resolveRemoteIfMissing: false, CancellationToken.None);

        Assert.Equal("8.0", inferred.RecommendedChannel);
        Assert.Contains("netstandard2.0", inferred.TargetFrameworks);
    }

    [Fact]
    public async Task Infer_RejectsDtdAndSymlinkedProjectFiles()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var repo = sandbox.CreateDirectory("untrusted");
        File.WriteAllText(
            Path.Combine(repo, "Evil.csproj"),
            """
            <?xml version="1.0"?>
            <!DOCTYPE Project [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>
            """);

        var environment = sandbox.CreateEnvironment();
        var paths = DotVerPaths.From(environment);
        var inventory = new InventoryService(paths, environment, new InMemoryConfigStore(DotVerConfig.Empty));
        var install = new InstallService(paths, environment, new FakeDotnetFeed(), new FakeProcessRunner(), inventory);
        var service = new ProjectSdkInferenceService(inventory, install, environment);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InferAsync(repo, resolveRemoteIfMissing: false, CancellationToken.None));

        File.Delete(Path.Combine(repo, "Evil.csproj"));
        var target = Path.Combine(sandbox.Root, "target.xml");
        File.WriteAllText(target, "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        var link = Path.Combine(repo, "Linked.csproj");
        if (SymlinkSupport.TryCreateFile(link, target))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.InferAsync(repo, resolveRemoteIfMissing: false, CancellationToken.None));
        }
    }
}
