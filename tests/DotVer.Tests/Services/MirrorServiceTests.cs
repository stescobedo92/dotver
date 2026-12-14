using DotVer.Application;
using DotVer.Domain;

namespace DotVer.Tests;

public sealed class MirrorServiceTests
{
    [Fact]
    public async Task Set_StoresHttpsMirrorAndSourcesResolveFromIt()
    {
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var service = new MirrorService(config);

        var mirror = await service.SetAsync("https://mirror.corp.example/dotnet/scripts/", "https://mirror.corp.example/dotnet/releases-index.json", CancellationToken.None);

        Assert.Equal("https://mirror.corp.example/dotnet/scripts", mirror.InstallScriptBaseUrl);
        var sources = await new ConfigDownloadSources(config).ResolveAsync(CancellationToken.None);
        Assert.True(sources.IsMirrored);
        Assert.Equal("https://mirror.corp.example/dotnet/scripts/dotnet-install.ps1", sources.PowerShellInstallScriptUrl);
        Assert.Equal("https://mirror.corp.example/dotnet/scripts/dotnet-install.sh", sources.ShellInstallScriptUrl);
        Assert.Equal("https://mirror.corp.example/dotnet/releases-index.json", sources.ReleasesIndexUrl);
        Assert.Equal(["mirror.corp.example"], sources.ExtraAllowedHosts);
    }

    [Theory]
    [InlineData("http://mirror.corp.example/dotnet")]
    [InlineData("https://user:pw@mirror.corp.example/dotnet")]
    [InlineData("ftp://mirror.corp.example/dotnet")]
    [InlineData("not a url")]
    public async Task Set_RejectsAnythingButPlainHttps(string url)
    {
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var service = new MirrorService(config);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetAsync(url, null, CancellationToken.None));

        Assert.Null((await config.LoadAsync(CancellationToken.None)).Mirror);
    }

    [Fact]
    public async Task Set_TrustMetadata_IsAnExplicitChoiceThatReachesTheSources()
    {
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var service = new MirrorService(config);

        await service.SetAsync(null, "https://mirror.corp.example/releases-index.json", CancellationToken.None);
        var byDefault = await new ConfigDownloadSources(config).ResolveAsync(CancellationToken.None);
        await service.SetAsync(null, null, trustMetadata: true, CancellationToken.None);
        var trusted = await new ConfigDownloadSources(config).ResolveAsync(CancellationToken.None);
        await service.SetAsync(null, null, trustMetadata: false, CancellationToken.None);
        var revoked = await new ConfigDownloadSources(config).ResolveAsync(CancellationToken.None);

        Assert.True(byDefault.IsIndexMirrored);
        Assert.False(byDefault.TrustMirrorMetadata);
        Assert.True(trusted.TrustMirrorMetadata);
        Assert.Equal("https://mirror.corp.example/releases-index.json", trusted.ReleasesIndexUrl);
        Assert.False(revoked.TrustMirrorMetadata);
    }

    [Fact]
    public async Task Set_TrustMetadata_WithoutAMirroredIndex_IsRefused()
    {
        var config = new InMemoryConfigStore(DotVerConfig.Empty);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new MirrorService(config).SetAsync(null, null, trustMetadata: true, CancellationToken.None));
    }

    [Fact]
    public async Task Set_RejectsAPortTheTransportWouldRefuseLater()
    {
        var config = new InMemoryConfigStore(DotVerConfig.Empty);

        // The download transport only talks to the default https port, so a
        // mirror saved with another port would fail on every later command.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new MirrorService(config).SetAsync("https://mirror.corp.example:8443/dotnet", null, CancellationToken.None));

        Assert.Null((await config.LoadAsync(CancellationToken.None)).Mirror);
    }

    [Fact]
    public async Task Clear_RestoresTheOfficialSources()
    {
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var service = new MirrorService(config);
        await service.SetAsync("https://mirror.corp.example/dotnet", null, CancellationToken.None);

        Assert.True(await service.ClearAsync(CancellationToken.None));
        Assert.False(await service.ClearAsync(CancellationToken.None));

        var sources = await new ConfigDownloadSources(config).ResolveAsync(CancellationToken.None);
        Assert.False(sources.IsMirrored);
        Assert.Equal("https://dot.net/v1/dotnet-install.ps1", sources.PowerShellInstallScriptUrl);
        Assert.Equal("https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json", sources.ReleasesIndexUrl);
        Assert.Empty(sources.ExtraAllowedHosts);
    }

    [Fact]
    public async Task Set_WithOnlyTheReleasesIndex_KeepsTheOfficialInstallScript()
    {
        var config = new InMemoryConfigStore(DotVerConfig.Empty);
        var service = new MirrorService(config);

        await service.SetAsync(null, "https://mirror.corp.example/releases-index.json", CancellationToken.None);

        var sources = await new ConfigDownloadSources(config).ResolveAsync(CancellationToken.None);
        Assert.Equal("https://dot.net/v1/dotnet-install.sh", sources.ShellInstallScriptUrl);
        Assert.Equal("https://mirror.corp.example/releases-index.json", sources.ReleasesIndexUrl);
    }
}
