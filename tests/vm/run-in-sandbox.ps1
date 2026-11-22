<#
.SYNOPSIS
    Runs the Phase 3 round-trip test (roundtrip.ps1) inside Windows Sandbox and reports the result.

.DESCRIPTION
    1. Publishes a self-contained CLI (the sandbox has no .NET) and copies the packs and the test.
    2. Writes a .wsb configuration: the build is mapped read-only, a results folder writable,
       networking off, and the test runs at logon.
    3. Starts Windows Sandbox and waits for the result file.

    Needs Windows Pro or higher with the Windows Sandbox feature turned on. Nothing runs on this PC
    itself: everything the test changes happens inside the sandbox, which is wiped when it closes.
#>
param(
    [int] $TimeoutMinutes = 30
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$root = Join-Path $env:TEMP 'agent-sandbox-test'
$app = Join-Path $root 'app'
$results = Join-Path $root 'results'

if (-not (Get-Command WindowsSandbox.exe -ErrorAction SilentlyContinue)) {
    throw 'Windows Sandbox is not available. Turn on the "Windows Sandbox" feature (Pro or higher) and restart first.'
}

if (Test-Path $root) { Remove-Item -LiteralPath $root -Recurse -Force }
New-Item -ItemType Directory -Force -Path $app, $results | Out-Null

Write-Host 'Publishing a self-contained CLI'
dotnet publish (Join-Path $repo 'src\Agent.Cli') --configuration Release --runtime win-x64 --self-contained --output (Join-Path $app 'cli') --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
Copy-Item -Path (Join-Path $repo 'packs') -Destination (Join-Path $app 'packs') -Recurse
Copy-Item -Path (Join-Path $PSScriptRoot 'roundtrip.ps1') -Destination $app

$inside = 'C:\Users\WDAGUtilityAccount\Desktop'
$command = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File $inside\app\roundtrip.ps1 -Agent $inside\app\cli\agent.exe -Packs $inside\app\packs -Output $inside\results"
$wsb = @"
<Configuration>
  <Networking>Disable</Networking>
  <MappedFolders>
    <MappedFolder><HostFolder>$app</HostFolder><SandboxFolder>$inside\app</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$results</HostFolder><SandboxFolder>$inside\results</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>$command</Command></LogonCommand>
</Configuration>
"@
$wsbPath = Join-Path $root 'roundtrip.wsb'
Set-Content -Path $wsbPath -Value $wsb -Encoding utf8

Write-Host 'Starting Windows Sandbox. The test runs by itself; close the sandbox when it finishes.'
Start-Process -FilePath $wsbPath

$resultFile = Join-Path $results 'roundtrip-result.json'
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
while (-not (Test-Path $resultFile) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 10 }

if (-not (Test-Path $resultFile)) { throw "No result after $TimeoutMinutes minutes. See $results\roundtrip.log." }
$result = Get-Content -Raw $resultFile | ConvertFrom-Json
$result | ConvertTo-Json -Depth 5
if ($result.passed) { Write-Host 'PASSED: everything was restored from the journal.' } else { Write-Host 'FAILED: see the differences above.'; exit 1 }
