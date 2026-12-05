<#
.SYNOPSIS
    Writes the winget manifests for a published JumpBag release, ready to submit to microsoft/winget-pkgs.

.DESCRIPTION
    Reads SHA256SUMS.txt from the release folder and writes the three manifest files (version, default
    locale, installer) for Grecil.JumpBag under <Out>\manifests\g\Grecil\JumpBag\<version>. winget installs
    the zip as a portable app with the command "jumpbag"; the person then runs "jumpbag setup".

    The release must already be published on GitHub: winget downloads the zips from their release URLs and
    checks them against these hashes. Check the files with "winget validate <folder>" before submitting.

.PARAMETER Version
    The release version, such as 0.2.0.

.PARAMETER Release
    The folder holding SHA256SUMS.txt. Default: artifacts\release.

.PARAMETER Out
    Default: artifacts\winget.
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $Release,
    [string] $Out
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $Release) { $Release = Join-Path $repo 'artifacts\release' }
if (-not $Out) { $Out = Join-Path $repo 'artifacts\winget' }

$id = 'Grecil.JumpBag'
$owner = 'Grecil'
$project = 'jumpbag'
$sums = @{}
foreach ($line in Get-Content (Join-Path $Release 'SHA256SUMS.txt')) {
    $hash, $file = $line -split '\s+', 2
    $sums[$file.Trim()] = $hash.ToUpperInvariant()
}

$installers = foreach ($arch in 'x64', 'arm64') {
    $file = "jumpbag-$Version-win-$arch.zip"
    if (-not $sums.ContainsKey($file)) { throw "SHA256SUMS.txt has no $file." }
    @"
  - Architecture: $arch
    InstallerUrl: https://github.com/$owner/$project/releases/download/v$Version/$file
    InstallerSha256: $($sums[$file])
"@
}

$folder = Join-Path $Out "manifests\g\Grecil\JumpBag\$Version"
New-Item -ItemType Directory -Force -Path $folder | Out-Null
$noBom = New-Object System.Text.UTF8Encoding($false)

[IO.File]::WriteAllText((Join-Path $folder "$id.yaml"), @"
PackageIdentifier: $id
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: 1.6.0
"@, $noBom)

[IO.File]::WriteAllText((Join-Path $folder "$id.locale.en-US.yaml"), @"
PackageIdentifier: $id
PackageVersion: $Version
PackageLocale: en-US
Publisher: $owner
PublisherUrl: https://github.com/$owner
PackageName: JumpBag
PackageUrl: https://github.com/$owner/$project
License: Apache-2.0
LicenseUrl: https://github.com/$owner/$project/blob/main/LICENSE
ShortDescription: Give your AI agent admin on Windows. Keep the undo.
Description: Diagnosis tools that explain why something on a Windows PC broke, with nothing masked, and reversible changes that save an undo first. Risky changes are named in the plan and wait for your yes. Run "jumpbag setup" after installing to register it with every AI client it finds (Claude Code, the Claude app's chat, Cursor, VS Code, Codex) and put it on your PATH.
Tags:
  - windows
  - diagnostics
  - troubleshooting
  - mcp
ReleaseNotesUrl: https://github.com/$owner/$project/releases/tag/v$Version
ManifestType: defaultLocale
ManifestVersion: 1.6.0
"@, $noBom)

[IO.File]::WriteAllText((Join-Path $folder "$id.installer.yaml"), @"
PackageIdentifier: $id
PackageVersion: $Version
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
  - RelativeFilePath: jumpbag.exe
    PortableCommandAlias: jumpbag
Installers:
$($installers -join "`n")
ManifestType: installer
ManifestVersion: 1.6.0
"@, $noBom)

Write-Host "Wrote $folder"
if (Get-Command winget -ErrorAction SilentlyContinue) { & winget validate $folder }
