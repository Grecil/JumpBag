<#
.SYNOPSIS
    Runs an acceptance test inside Windows Sandbox and reports the result: the tuning round trip
    (roundtrip.ps1), the network faults test (network-faults.ps1) or the repair pack test (repair.ps1).

.DESCRIPTION
    1. Publishes a self-contained CLI (the sandbox has no .NET) and copies the packs and the test.
    2. Writes a .wsb configuration: the build is mapped read-only, a results folder writable, and
       the test runs at logon. Networking is off, except for the network and repair tests, which need them.
    3. Starts Windows Sandbox and waits for the result file.

    Needs Windows Pro or higher with the Windows Sandbox feature turned on. Nothing runs on this PC
    itself: everything the test changes happens inside the sandbox, which is wiped when it closes.
#>
param(
    [ValidateSet('roundtrip', 'network-faults', 'repair')]
    [string] $Test = 'roundtrip',
    [int] $TimeoutMinutes = 30,
    # By default the sandbox shuts itself down after the test (only one sandbox can run at a time).
    [switch] $KeepOpen,
    # Not under AppData: recent Windows Sandbox builds run as a restricted app that may not read it.
    [string] $WorkFolder = (Join-Path $env:USERPROFILE 'agent-sandbox-test')
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$root = $WorkFolder
$app = Join-Path $root 'app'
$results = Join-Path $root 'results'

if (-not (Get-Command WindowsSandbox.exe -ErrorAction SilentlyContinue)) {
    throw 'Windows Sandbox is not available. Turn on the "Windows Sandbox" feature (Pro or higher) and restart first.'
}

$marker = '.jumpbag-sandbox-work'
if (Test-Path -LiteralPath $root) {
    $item = Get-Item -LiteralPath $root -Force
    if (-not $item.PSIsContainer) { throw "$root is a file, not a folder. Pick an empty folder or one made by this script." }
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$root is a link, not a folder. Nothing was deleted." }
    $entries = @(Get-ChildItem -LiteralPath $root -Force)
    if ($entries.Count -gt 0 -and -not (Test-Path -LiteralPath (Join-Path $root $marker) -PathType Leaf)) {
        throw "$root isn't empty and wasn't made by this script (no $marker file). Nothing was deleted. Pick another -WorkFolder or clear it yourself."
    }
    Remove-Item -LiteralPath $root -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $app, $results | Out-Null
Set-Content -LiteralPath (Join-Path $root $marker) -Value 'Created by tests/vm/run-in-sandbox.ps1. Safe to replace.' -NoNewline

Write-Host 'Publishing a self-contained CLI'
dotnet publish (Join-Path $repo 'src\JumpBag.Cli') --configuration Release --runtime win-x64 --self-contained --output (Join-Path $app 'cli') --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
Copy-Item -Path (Join-Path $repo 'packs') -Destination (Join-Path $app 'packs') -Recurse
Copy-Item -Path (Join-Path $PSScriptRoot "$Test.ps1") -Destination $app

$inside = 'C:\Users\WDAGUtilityAccount\Desktop'
# Everything the start-up command prints, errors included, goes to launch.log in the results folder,
# so a failure inside the sandbox is visible from here.
$command = "cmd.exe /c powershell.exe -NoProfile -ExecutionPolicy Bypass -File $inside\app\$Test.ps1 -JumpBag $inside\app\cli\jumpbag.exe -Packs $inside\app\packs -Output $inside\results > $inside\results\launch.log 2>&amp;1"
if (-not $KeepOpen) {
    # Shutting Windows down inside the sandbox closes it; the results are already in the mapped folder.
    $command += " &amp; shutdown.exe /s /t 5"
}
$wsb = @"
<Configuration>
  <Networking>$(if ($Test -in 'network-faults', 'repair') { 'Enable' } else { 'Disable' })</Networking>
  <MappedFolders>
    <MappedFolder><HostFolder>$app</HostFolder><SandboxFolder>$inside\app</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$results</HostFolder><SandboxFolder>$inside\results</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>$command</Command></LogonCommand>
</Configuration>
"@
$wsbPath = Join-Path $root "$Test.wsb"
# Without a byte-order mark, which some Windows Sandbox builds don't accept.
[IO.File]::WriteAllText($wsbPath, $wsb)

Write-Host 'Starting Windows Sandbox. The test runs by itself; close the sandbox when it finishes.'
# Pass the configuration to WindowsSandbox.exe directly: some Windows builds don't associate .wsb files.
Start-Process -FilePath (Get-Command WindowsSandbox.exe).Source -ArgumentList "`"$wsbPath`""

$resultFile = Join-Path $results "$Test-result.json"
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$launchLog = Join-Path $results 'launch.log'
while (-not (Test-Path $resultFile) -and (Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 10
    # Insider builds of Windows Sandbox can enforce Smart App Control's flight policy, which blocks unsigned
    # programs and DLLs, including this test build; it can't be lifted from inside the sandbox.
    if ((Test-Path $launchLog) -and (Select-String -LiteralPath $launchLog -Pattern 'Application Control|Device Guard' -Quiet)) {
        throw 'Windows Sandbox blocked the unsigned test build (an App Control policy, as on Insider builds). Run the test in a VM on a regular Windows build, or with signed builds.'
    }
}

if (-not (Test-Path $resultFile)) { throw "No result after $TimeoutMinutes minutes. See $results\$Test.log and launch.log." }
$result = Get-Content -Raw $resultFile | ConvertFrom-Json
$result | ConvertTo-Json -Depth 5
if ($result.passed) { Write-Host "PASSED: $Test" } else { Write-Host "FAILED: $Test (see the result above)"; exit 1 }
