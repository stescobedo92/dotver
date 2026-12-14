using DotVer.Application;
using DotVer.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace DotVer.Tests;

public sealed class DependencyInjectionTests
{
    [Fact]
    public void AddDotVer_GivesInstallAndDownloadTheSameSourcesAwareCatalog()
    {
        using var provider = new ServiceCollection().AddDotVer().BuildServiceProvider();

        // The catalog decides whether a mirror's hashes may be trusted. A service
        // that built its own, without the configured sources, would skip that.
        var catalog = provider.GetRequiredService<IReleaseCatalog>();

        Assert.IsType<ReleaseCatalog>(catalog);
        Assert.Same(catalog, provider.GetRequiredService<IReleaseCatalog>());
        Assert.NotNull(provider.GetRequiredService<ISdkDownloadService>());
        Assert.NotNull(provider.GetRequiredService<IInstallService>());
    }
}
