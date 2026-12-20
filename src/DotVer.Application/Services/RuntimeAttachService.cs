using DotVer.Domain;

namespace DotVer.Application;

public sealed class RuntimeAttachService : IRuntimeAttachService
{
    private readonly DotVerPaths _paths;
    private readonly IEnvironmentContext _environment;
    private readonly IHttpResourceClient _httpResourceClient;
    private readonly IInstallService _installService;
    private readonly IExecService _execService;
    private readonly ISelectionService _selectionService;
    private readonly IReleaseCatalog _catalog;

    public RuntimeAttachService(
        DotVerPaths paths,
        IEnvironmentContext environment,
        IHttpResourceClient httpResourceClient,
        IInstallService installService,
        IExecService execService,
        ISelectionService selectionService,
        IReleaseCatalog catalog)
    {
        _paths = paths;
        _environment = environment;
        _httpResourceClient = httpResourceClient;
        _installService = installService;
        _execService = execService;
        _selectionService = selectionService;
        _catalog = catalog;
    }

    public async Task<RuntimeAttachOutcome> AttachAsync(
        string runtimeVersionOrChannel,
        string? targetSdkToken,
        string? runtimeKind,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeVersionOrChannel);
        var kind = InstallService.NormalizeRuntime(runtimeKind ?? "dotnet", _environment.IsWindows);
        var frameworkName = InstallService.FrameworkDirectory(kind);
        var targetSdk = await ResolveManagedTargetSdkAsync(targetSdkToken, cancellationToken).ConfigureAwait(false);

        if (!targetSdk.IsManaged)
        {
            throw new InvalidOperationException(
                $"SDK {targetSdk.Version.Raw} at '{TerminalText.Sanitize(targetSdk.HostRoot)}' is external; runtime composition only modifies dotver-managed SDKs.");
        }

        if (GlobalJsonService.IsDirectoryLink(targetSdk.HostRoot))
        {
            throw new InvalidOperationException(
                $"Refusing to attach a runtime into symlinked SDK directory '{TerminalText.Sanitize(targetSdk.HostRoot)}'.");
        }

        var sharedRoot = Path.Combine(targetSdk.HostRoot, "shared");
        if (Directory.Exists(sharedRoot) && GlobalJsonService.IsDirectoryLink(sharedRoot))
        {
            throw new InvalidOperationException(
                $"Refusing to attach a runtime into symlinked shared directory '{TerminalText.Sanitize(sharedRoot)}'.");
        }

        var trimmed = runtimeVersionOrChannel.Trim();
        string? exactVersion = null;
        ReleaseChannel? releaseChannel = null;
        if (SdkVersion.TryParse(trimmed, out var parsed))
        {
            exactVersion = parsed!.Raw;
            var channelName = $"{parsed.Major}.{parsed.Minor}";
            var channels = await _installService.ListRemoteAsync(cancellationToken).ConfigureAwait(false);
            releaseChannel = channels.FirstOrDefault(candidate =>
                string.Equals(candidate.Channel, channelName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Channel {channelName} is not in the releases index.");
        }
        else
        {
            var plan = await _installService.ResolveInstallPlanAsync(trimmed, cancellationToken).ConfigureAwait(false);
            releaseChannel = plan.Channel
                ?? throw new InvalidOperationException($"Could not resolve '{TerminalText.Sanitize(trimmed)}' as a runtime version or channel.");
        }

        var catalog = await _catalog.LoadAsync(releaseChannel, cancellationToken).ConfigureAwait(false);
        var releases = kind switch
        {
            "aspnetcore" => catalog.AspNetCoreRuntimes,
            "windowsdesktop" => catalog.WindowsDesktopRuntimes,
            _ => catalog.DotnetRuntimes
        };

        var release = exactVersion is null
            ? releases.FirstOrDefault()
            : releases.FirstOrDefault(candidate => string.Equals(candidate.Version, exactVersion, StringComparison.OrdinalIgnoreCase));
        if (release is null)
        {
            throw new InvalidOperationException(
                $"The {releaseChannel.Channel} release metadata does not publish the {kind} runtime {exactVersion ?? "(latest)"}.");
        }

        var targetFrameworkDirectory = Path.Combine(sharedRoot, frameworkName);
        if (InstallService.HasRuntimePayload(targetFrameworkDirectory, release.Version, kind))
        {
            return new RuntimeAttachOutcome(targetSdk, kind, frameworkName, release.Version, WasAlreadyPresent: true);
        }

        var host = HostPlatformResolver.Resolve(_environment);
        var targetArchitecture = targetSdk.Architecture ?? _environment.RuntimeArchitecture;
        var platform = HostPlatformResolver.FromParts(host.Os, targetArchitecture);
        var file = ReleaseCatalog.Select(release.Files, platform)
            ?? throw new InvalidOperationException(
                $"The {releaseChannel.Channel} release metadata has no {platform.ArchiveExtension} archive of {kind} runtime {release.Version} for {platform.Rid}.");
        if (file.Sha512 is null)
        {
            throw new InvalidOperationException(
                $"{file.Name}: no trusted SHA-512 is published for this runtime archive; refusing to install it unverified.");
        }

        var cacheArchives = Path.Combine(_paths.Cache, "archives");
        Directory.CreateDirectory(cacheArchives);
        var archive = Path.Combine(cacheArchives, $".attach-{Guid.NewGuid():N}{platform.ArchiveExtension}");
        var staging = Path.Combine(cacheArchives, $".staging-{Guid.NewGuid():N}");
        try
        {
            await _httpResourceClient
                .DownloadToFileAsync(file.Url, archive, SdkDownloadService.MaxArchiveBytes, onProgress: null, cancellationToken)
                .ConfigureAwait(false);
            var actual = await SdkDownloadService.ComputeSha512Async(archive, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, file.Sha512, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Checksum mismatch for {file.Name}: expected sha512 {file.Sha512}, got {actual}. Nothing was attached.");
            }

            Directory.CreateDirectory(staging);
            await InstallService.ExtractArchiveToStagingAsync(archive, staging, _environment.IsWindows, cancellationToken)
                .ConfigureAwait(false);

            var stagedShared = Path.Combine(staging, "shared");
            var stagedFramework = Path.Combine(stagedShared, frameworkName);
            if (!Directory.Exists(stagedShared) || !InstallService.HasRuntimePayload(stagedFramework, release.Version, kind))
            {
                throw new InvalidOperationException(
                    $"{file.Name} is not a valid {kind} runtime {release.Version} archive (missing shared/{frameworkName}/{release.Version}).");
            }

            // Copy ONLY shared/ payloads into the SDK root so the target SDK's
            // own dotnet host binary, fxr, and sdk/ folders stay untouched.
            InstallService.MergeInto(stagedShared, sharedRoot);
        }
        finally
        {
            TryDeleteFile(archive);
            TryDeleteDirectory(staging);
        }

        if (!InstallService.HasRuntimePayload(targetFrameworkDirectory, release.Version, kind))
        {
            throw new InvalidOperationException(
                $"Could not validate attached runtime {frameworkName}/{release.Version} inside '{TerminalText.Sanitize(targetSdk.HostRoot)}'.");
        }

        return new RuntimeAttachOutcome(targetSdk, kind, frameworkName, release.Version, WasAlreadyPresent: false);
    }

    private async Task<SdkInstallation> ResolveManagedTargetSdkAsync(string? targetSdkToken, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(targetSdkToken))
        {
            return await _execService.ResolveSdkAsync(targetSdkToken, cancellationToken).ConfigureAwait(false);
        }

        var selection = await _selectionService.ResolveAsync(cancellationToken).ConfigureAwait(false);
        return selection.Installation
            ?? throw new InvalidOperationException("No SDK is currently selected. Pass --to <version> (e.g. 'dotver runtime attach 8.0 --to 10.0').");
    }

    private static void TryDeleteFile(string path)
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
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
