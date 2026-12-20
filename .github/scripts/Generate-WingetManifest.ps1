param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [Parameter(Mandatory = $true)]
    [string]$Repository,
    [Parameter(Mandatory = $true)]
    [string]$PackageIdentifier,
    # SHA-256 of dotver-win-x64-portable.zip as built by the release run. Mandatory:
    # a manifest without the hash of the build artifact must never be produced.
    [Parameter(Mandatory = $true)]
    [string]$InstallerSha256,
    [Parameter(Mandatory = $false)]
    [string]$InstallerArm64Sha256 = "",
    [Parameter(Mandatory = $false)]
    [string]$ReleaseDate = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
)

$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$') {
    throw "Version must be valid SemVer (e.g. 1.2.3 or 1.2.3-rc.1)."
}

if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "Repository must look like owner/repo."
}

if ($PackageIdentifier -notmatch '^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$') {
    throw "PackageIdentifier must look like Publisher.Package."
}

if ($InstallerSha256 -notmatch '^[0-9A-Fa-f]{64}$') {
    throw "InstallerSha256 must be 64 hexadecimal characters."
}

if (-not [string]::IsNullOrWhiteSpace($InstallerArm64Sha256) -and $InstallerArm64Sha256 -notmatch '^[0-9A-Fa-f]{64}$') {
    throw "InstallerArm64Sha256 must be 64 hexadecimal characters."
}

if ($ReleaseDate -notmatch '^\d{4}-\d{2}-\d{2}$') {
    throw "ReleaseDate must look like YYYY-MM-DD."
}

function Write-WingetYaml {
    param(
        [Parameter(Mandatory = $true)]
        [string]$FilePath,
        [Parameter(Mandatory = $true)]
        [string]$Content
    )

    $lines = ($Content -replace "`r`n", "`n") -split "`n" | ForEach-Object { $_.TrimEnd() }
    $normalized = (($lines -join "`r`n").TrimEnd("`r", "`n")) + "`r`n"
    [System.IO.File]::WriteAllText($FilePath, $normalized, [System.Text.UTF8Encoding]::new($false))
}

$manifestRoot = Join-Path $PSScriptRoot "..\..\artifacts\winget\$Version"
New-Item -ItemType Directory -Force -Path $manifestRoot | Out-Null

$owner = ($Repository -split '/')[0]
$installerUrl = "https://github.com/$Repository/releases/download/v$Version/dotver-win-x64-portable.zip"
$installerArm64Url = "https://github.com/$Repository/releases/download/v$Version/dotver-win-arm64-portable.zip"

$versionManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.1.28.0.schema.json

PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: 1.28.0
"@
Write-WingetYaml -FilePath (Join-Path $manifestRoot "$PackageIdentifier.yaml") -Content $versionManifest

$localeManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.1.28.0.schema.json

PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
PackageLocale: en-US
Publisher: DotVer
PublisherUrl: https://github.com/$owner
PublisherSupportUrl: https://github.com/$Repository/issues
Author: Sergio Triana Escobedo
PackageName: dotver
PackageUrl: https://github.com/$Repository
License: MIT
ShortDescription: Cross-platform .NET SDK version manager with Spectre.Console TUI.
Description: Cross-platform .NET SDK version manager with Spectre.Console TUI, per-project global.json pins, lockfiles, and dotnet shims.
Moniker: dotver
Tags:
- cli
- dotnet
- dotnet-sdk
- tui
- version-manager
ReleaseNotesUrl: https://github.com/$Repository/releases/tag/v$Version
ManifestType: defaultLocale
ManifestVersion: 1.28.0
"@
Write-WingetYaml -FilePath (Join-Path $manifestRoot "$PackageIdentifier.locale.en-US.yaml") -Content $localeManifest

$arm64Block = ""
if (-not [string]::IsNullOrWhiteSpace($InstallerArm64Sha256)) {
    $arm64Block = @"

- Architecture: arm64
  InstallerUrl: $installerArm64Url
  InstallerSha256: $($InstallerArm64Sha256.ToUpperInvariant())
"@
}

# The asset is a zip that contains the portable executable: the installer type
# is `zip` and the executable is declared as a nested portable file. (A zip URL
# with InstallerType `portable` does not validate.)
$installerManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.1.28.0.schema.json

PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
- RelativeFilePath: dotver.exe
  PortableCommandAlias: dotver
ReleaseDate: $ReleaseDate
Installers:
- Architecture: x64
  InstallerUrl: $installerUrl
  InstallerSha256: $($InstallerSha256.ToUpperInvariant())$arm64Block
ManifestType: installer
ManifestVersion: 1.28.0
"@
Write-WingetYaml -FilePath (Join-Path $manifestRoot "$PackageIdentifier.installer.yaml") -Content $installerManifest
