<#
.SYNOPSIS
    Builds JumpBag's release zips: one per Windows architecture, self-contained (no .NET needed), with checksums.

.DESCRIPTION
    For each runtime (win-x64 and win-arm64 by default) it publishes the CLI (jumpbag.exe), the MCP server
    (jumpbag-mcp.exe), the service (jumpbag-service.exe) and the tray (jumpbag-tray.exe) as single files (or
    sharing one .NET runtime in the same folder with -SharedRuntime), adds the packs, the skill, the licence, the
    notices of the libraries inside (New-ThirdPartyNotices.ps1) and the README, and zips the folder as
    jumpbag-<version>-<runtime>.zip. SHA256SUMS.txt lists every zip's SHA-256.

    PowerShell's module manifests can't go inside a single file; they ship beside jumpbag.exe in
    runtimes\win\lib\<tfm>\Modules, which is where the hosted PowerShell looks for them. PowerShell's four native
    DLLs ship beside the programs too, not inside them: a single file would unpack them to TEMP, where another
    account could put its own.

    The release workflow runs it in two steps (-Build, then signing, then -Package); locally, one run does both.

.PARAMETER Version
    The version to stamp, such as 0.2.0. Default: the <Version> in Directory.Build.props.

.PARAMETER Runtime
    Runtime identifiers. Default: win-x64 and win-arm64.

.PARAMETER Out
    Output folder. Default: artifacts\release under the repository.

.PARAMETER Build
    Only publish the folders (no zips), so the programs can be signed before packaging.

.PARAMETER Package
    Only zip the folders an earlier -Build made, and write SHA256SUMS.txt.

.PARAMETER SharedRuntime
    Applies with -Build (including the default full run): publish all four programs into one folder sharing a single .NET runtime instead of four single-file executables.
#>
param(
    [string] $Version,
    [string[]] $Runtime = @('win-x64', 'win-arm64'),
    [string] $Out,
    [switch] $Build,
    [switch] $Package,
    [switch] $SharedRuntime
)

$ErrorActionPreference = 'Stop'
if (-not $Build -and -not $Package) { $Build = $true; $Package = $true }
$repo = Split-Path $PSScriptRoot -Parent
if (-not $Out) { $Out = Join-Path $repo 'artifacts\release' }
if (-not $Version) {
    $Version = ([xml] (Get-Content (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Select-Object -First 1
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "Version must look like 1.2.3 or 1.2.3-beta.1 (got '$Version')." }

$projects = 'JumpBag.Cli', 'JumpBag.Mcp', 'JumpBag.Service', 'JumpBag.Tray'
$marker = '.jumpbag-release-out'
if ($Build) {
    if (Test-Path -LiteralPath $Out) {
        $item = Get-Item -LiteralPath $Out -Force
        if (-not $item.PSIsContainer) { throw "$Out is a file, not a folder. Pick an empty folder or one made by this script." }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$Out is a link, not a folder. Nothing was deleted." }
        $entries = @(Get-ChildItem -LiteralPath $Out -Force)
        if ($entries.Count -gt 0 -and -not (Test-Path -LiteralPath (Join-Path $Out $marker) -PathType Leaf)) {
            throw "$Out isn't empty and wasn't made by this script (no $marker file). Nothing was deleted. Pick another folder or clear it yourself."
        }
        Remove-Item -LiteralPath $Out -Recurse -Force
    }
    New-Item -ItemType Directory -Path $Out | Out-Null
    Set-Content -LiteralPath (Join-Path $Out $marker) -Value 'Created by build/Publish-Release.ps1. Safe to replace.' -NoNewline
}

foreach ($rid in $Runtime) {
    $name = "jumpbag-$Version-$rid"
    $stage = Join-Path $Out $name

    if ($Build) {
        Write-Host "== $name"
        $singleFileArgs = if ($SharedRuntime) { @() } else {
            @('-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true')
        }
        foreach ($project in $projects) {
            & dotnet publish (Join-Path $repo "src\$project") --configuration Release --runtime $rid --self-contained `
                @singleFileArgs `
                -p:DebugType=none -p:Version=$Version -p:JumpBagRelease=true --output $stage --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish of $project for $rid failed." }
        }

        # PowerShell's other-platform modules and the SDK's build manifests aren't needed on Windows.
        Remove-Item -LiteralPath (Join-Path $stage 'runtimes\unix') -Recurse -Force -ErrorAction SilentlyContinue
        Get-ChildItem -LiteralPath $stage -Filter 'build.manifest*' | Remove-Item -Force

        Copy-Item -Path (Join-Path $repo 'packs') -Destination (Join-Path $stage 'packs') -Recurse
        New-Item -ItemType Directory -Path (Join-Path $stage 'skill') | Out-Null
        Copy-Item -Path (Join-Path $repo 'skill\jumpbag') -Destination (Join-Path $stage 'skill\jumpbag') -Recurse
        Copy-Item -Path (Join-Path $repo 'LICENSE'), (Join-Path $repo 'README.md') -Destination $stage
        & (Join-Path $PSScriptRoot 'New-ThirdPartyNotices.ps1') -Runtime $rid -Out (Join-Path $stage 'THIRD-PARTY-NOTICES.txt')
    }
    elseif (-not (Test-Path (Join-Path $stage 'jumpbag.exe'))) {
        throw "$stage isn't built; run with -Build first."
    }

    if ($Package) {
        $zip = Join-Path $Out "$name.zip"
        if (Test-Path $zip) { Remove-Item -LiteralPath $zip -Force }
        Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
        Write-Host ("   {0}: {1:N0} MB" -f (Split-Path $zip -Leaf), ((Get-Item $zip).Length / 1MB))
    }
}

if ($Package) {
    $sums = Get-ChildItem -LiteralPath $Out -Filter '*.zip' | Sort-Object Name |
        ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name }
    # Unix line endings, so sha256sum -c reads it as well as Get-FileHash does.
    [IO.File]::WriteAllText((Join-Path $Out 'SHA256SUMS.txt'), (($sums | ForEach-Object { "$_`n" }) -join ''))
}
Write-Host "Done: $Out"
