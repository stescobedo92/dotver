using DotVer.Domain;

namespace DotVer.Application;

public sealed class EnsureService : IEnsureService
{
    private readonly IGlobalJsonService _globalJsonService;
    private readonly IInventoryService _inventoryService;
    private readonly IInstallService _installService;
    private readonly IStateService _stateService;
    private readonly IEnvironmentContext _environment;
    private readonly IProjectSdkInferenceService? _inferenceService;

    public EnsureService(
        IGlobalJsonService globalJsonService,
        IInventoryService inventoryService,
        IInstallService installService,
        IStateService stateService,
        IEnvironmentContext environment,
        IProjectSdkInferenceService? inferenceService = null)
    {
        _globalJsonService = globalJsonService;
        _inventoryService = inventoryService;
        _installService = installService;
        _stateService = stateService;
        _environment = environment;
        _inferenceService = inferenceService;
    }

    public Task<EnsureOutcome> EnsureAsync(bool setCurrent, string? directory, CancellationToken cancellationToken) =>
        EnsureAsync(setCurrent, directory, inferIfMissing: false, cancellationToken);

    public async Task<EnsureOutcome> EnsureAsync(bool setCurrent, string? directory, bool inferIfMissing, CancellationToken cancellationToken)
    {
        var startDirectory = string.IsNullOrWhiteSpace(directory)
            ? _environment.CurrentDirectory
            : Path.GetFullPath(directory, _environment.CurrentDirectory);
        if (!Directory.Exists(startDirectory))
        {
            throw new InvalidOperationException($"Directory '{startDirectory}' does not exist.");
        }

        GlobalJsonService.EnsureNoLinkedDirectories(
            startDirectory,
            string.IsNullOrWhiteSpace(directory) ? null : _environment.CurrentDirectory);

        var request = _globalJsonService.TryFind(startDirectory);
        if (request is null)
        {
            if (!inferIfMissing || _inferenceService is null)
            {
                throw new InvalidOperationException(
                    $"No global.json pin found at or above '{startDirectory}'. Create one with 'dotver local <version>'.");
            }

            var inferred = await _inferenceService
                .InferAsync(startDirectory, resolveRemoteIfMissing: false, cancellationToken)
                .ConfigureAwait(false);
            var installedNowFromInference = false;
            string resolvedVersion;
            if (!string.IsNullOrWhiteSpace(inferred.MatchedInstalledVersion))
            {
                resolvedVersion = inferred.MatchedInstalledVersion;
            }
            else
            {
                var installOutcome = await _installService
                    .InstallAsync(inferred.RecommendedChannel, options: null, cancellationToken)
                    .ConfigureAwait(false);
                resolvedVersion = installOutcome.Installation.Version.Raw;
                installedNowFromInference = !installOutcome.WasAlreadyInstalled;
            }

            var inferredInventory = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);
            var inferredMatched = inferredInventory.FirstOrDefault(sdk =>
                    sdk.CanBeUsedDirectly &&
                    string.Equals(sdk.Version.Raw, resolvedVersion, StringComparison.OrdinalIgnoreCase) &&
                    Architectures.MatchesHost(sdk.Architecture, _environment.RuntimeArchitecture))
                ?? throw new InvalidOperationException($"Installed {resolvedVersion} but could not locate it in inventory.");

            if (setCurrent)
            {
                await _stateService.SetCurrentAsync(inferredMatched.Version.Raw, cancellationToken).ConfigureAwait(false);
            }

            return new EnsureOutcome(
                new GlobalJsonRequest(
                    inferredMatched.Version,
                    SdkRollForward.LatestFeature,
                    inferred.ProjectFiles.FirstOrDefault() ?? startDirectory),
                inferredMatched,
                installedNowFromInference);
        }

        var inventory = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);
        var matched = GlobalJsonMatcher.Match(request, inventory, _environment.RuntimeArchitecture);
        var installedNow = false;

        if (matched is null)
        {
            // request.Version was validated by SdkVersion.TryParse inside TryFind,
            // and InstallService passes it as a single process argument (no shell).
            await _installService.InstallAsync(request.Version.Raw, options: null, cancellationToken).ConfigureAwait(false);
            installedNow = true;

            inventory = await _inventoryService.ScanAsync(cancellationToken).ConfigureAwait(false);
            matched = GlobalJsonMatcher.Match(request, inventory, _environment.RuntimeArchitecture)
                ?? throw new InvalidOperationException(
                    $"Installed {request.Version.Raw} but it still does not satisfy global.json (rollForward: {request.RollForward}).");
        }

        if (setCurrent)
        {
            await _stateService.SetCurrentAsync(matched.Version.Raw, cancellationToken).ConfigureAwait(false);
        }

        return new EnsureOutcome(request, matched, installedNow);
    }
}

