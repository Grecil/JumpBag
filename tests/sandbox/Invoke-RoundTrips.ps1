<#
.SYNOPSIS
    Runs every pack action for real, then undoes it, inside Windows Sandbox: jumpbag pack roundtrip.

.DESCRIPTION
    Windows Sandbox is a throwaway Windows: whatever the actions change there is gone when it closes, and
    this PC is untouched. The script publishes jumpbag.dll, stages it
    with the packs, starts a Sandbox that runs the round trips and shuts itself down, waits for the results
    and prints them.

    Needs Windows Sandbox (Windows Pro, Enterprise or Education: Settings, System, Optional features, More
    Windows features, Windows Sandbox) and the .NET 10 SDK. Only one Sandbox can run at a time.

.PARAMETER Pack
    Only this pack.

.PARAMETER Action
    Only this action (with -Scenarios: only this scenario id).

.PARAMETER Scenarios
    Run the broken-PC scenarios (tests\scenarios\scenarios.yaml) instead of the round trips: each plants a
    fault and checks that the tool a person's question leads to names the cause and the fix.

.PARAMETER Checkup
    With -Scenarios: check each fault against jumpbag checkup instead, and report where its finding ranked.

.PARAMETER TimeMachine
    Run the time machine's acceptance test (tests\sandbox\time-machine.ps1) instead: a checkpoint, 50
    debloat-style changes made outside JumpBag, then diff must list them all and rollback must put them all back.

.PARAMETER TweakTool
    Run a real third-party tweak tool (tests\sandbox\tweak-tools.ps1) inside Windows Sandbox under a
    default checkpoint and a wide registry checkpoint: None, WinUtil, Win11Debloat, or Sophia.

.PARAMETER TimeoutMinutes
    How long to wait for the Sandbox before giving up. Default 40.

.PARAMETER Release
    A release folder (unzipped jumpbag-<version>-win-x64) or zip to test instead of building: its own
    self-contained jumpbag.exe and packs run in a Sandbox that has no .NET, as on a user's PC.

.PARAMETER DisableAppControlInSandbox
    On some Windows builds the Sandbox enforces Smart App Control, which blocks JumpBag's unsigned code
    ("An Application Control policy has blocked this file"). This switch turns it off inside the Sandbox only,
    before the run; the Sandbox is discarded when it closes, and this PC is not touched. It's a switch so
    turning off a security control is always a choice someone made.
#>
param(
    [string] $Pack,
    [string] $Action,
    [int] $TimeoutMinutes = 40,
    [string] $Release,
    [switch] $DisableAppControlInSandbox,
    [switch] $Scenarios,
    [switch] $Checkup,
    [switch] $TimeMachine,
    [ValidateSet('None', 'WinUtil', 'Win11Debloat', 'Sophia')]
    [string] $TweakTool
)

$ErrorActionPreference = 'Stop'
if (($Scenarios, $TimeMachine, [bool]$TweakTool | Where-Object { $_ }).Count -gt 1) {
    throw 'Pass at most one of -Scenarios, -TimeMachine, or -TweakTool.'
}
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$sandbox = Join-Path $env:SystemRoot 'System32\WindowsSandbox.exe'
if (-not (Test-Path $sandbox)) {
    throw 'Windows Sandbox is not installed. Turn it on in Settings, System, Optional features, More Windows features.'
}
if (Get-Process -Name 'WindowsSandbox*' -ErrorAction SilentlyContinue) {
    throw 'A Windows Sandbox is already running; close it first (only one can run at a time).'
}

$stage = Join-Path ([IO.Path]::GetTempPath()) ('jumpbag-roundtrip-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$results = Join-Path $stage 'results'
New-Item -ItemType Directory -Force -Path $results | Out-Null

if ($Release) {
    # A self-contained release: its own jumpbag.exe and packs, and no .NET in the Sandbox.
    if ($Release -like '*.zip') {
        $unzipped = Join-Path $stage 'release'
        Expand-Archive -LiteralPath $Release -DestinationPath $unzipped
        $Release = $unzipped
    }
    if (-not (Test-Path (Join-Path $Release 'jumpbag.exe'))) { throw "$Release has no jumpbag.exe; pass an unzipped release folder or its zip." }
    Write-Host "Testing the release in $Release"
    Copy-Item -Path $Release -Destination (Join-Path $stage 'cli') -Recurse
    Copy-Item -Path (Join-Path $Release 'packs') -Destination (Join-Path $stage 'packs') -Recurse
    $dotnet = $null
}
else {
    # Windows Sandbox has no .NET. So the Sandbox gets this PC's .NET (read-only) and runs jumpbag.dll
    # through Microsoft's signed dotnet.exe.
    $dotnet = Split-Path (Get-Command dotnet -ErrorAction Stop).Source -Parent
    Write-Host "Publishing jumpbag.dll to $stage\cli (run in the Sandbox with the .NET in $dotnet)"
    & dotnet publish (Join-Path $repo 'src\JumpBag.Cli') --configuration Release --output (Join-Path $stage 'cli') --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    Copy-Item -Path (Join-Path $repo 'packs') -Destination (Join-Path $stage 'packs') -Recurse
}
$exeInside = if ($Release) { 'C:\jumpbag\cli\jumpbag.exe' } else { 'C:\dotnet\dotnet.exe' }
$firstArgument = if ($Release) { '' } else { "'C:\jumpbag\cli\jumpbag.dll'," }
$dotnetFolder = if ($dotnet) {
    @"
    <MappedFolder>
      <HostFolder>$dotnet</HostFolder>
      <SandboxFolder>C:\dotnet</SandboxFolder>
      <ReadOnly>true</ReadOnly>
    </MappedFolder>

"@
} else { '' }

# Inside the Sandbox the staging folder is C:\jumpbag. The run writes its results there, then shuts the Sandbox down.
$filter = ''
if ($Scenarios) {
    # The broken-PC scenarios instead of the round trips: plant each fault, check the findings name it.
    Copy-Item -Path (Join-Path $repo 'tests\scenarios') -Destination (Join-Path $stage 'scenarios') -Recurse
    $verbs = "'scenario','run','C:\jumpbag\scenarios\scenarios.yaml'"
    $resultFile = 'scenarios.json'
    if ($Action) { $filter += ",'--only','$Action'" }
    if ($Checkup) { $filter += ",'--checkup'"; $resultFile = 'scenarios-checkup.json' }
}
elseif ($TimeMachine) {
    Copy-Item -Path (Join-Path $PSScriptRoot 'time-machine.ps1') -Destination $stage
    $resultFile = 'time-machine.json'
}
elseif ($TweakTool) {
    Copy-Item -Path (Join-Path $PSScriptRoot 'tweak-tools.ps1') -Destination $stage
    $resultFile = "tweak-tools-$TweakTool.json"
}
else {
    $verbs = "'pack','roundtrip','C:\jumpbag\packs'"
    $resultFile = 'roundtrip.json'
    if ($Pack) { $filter += ",'--pack','$Pack'" }
    if ($Action) { $filter += ",'--action','$Action'" }
}
$appControl = if ($DisableAppControlInSandbox) {
    @"
# Inside the Sandbox only: record the code integrity policies, then turn Smart App Control off and refresh.
& CiTool.exe --list-policies --json 2>&1 | Out-File "`$results\policies-before.json" -Encoding utf8
"Smart App Control state before: `$((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -ErrorAction SilentlyContinue).VerifiedAndReputablePolicyState)" | Out-File "`$results\diagnostics.txt" -Append -Encoding ascii
& reg.exe add HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy /v VerifiedAndReputablePolicyState /t REG_DWORD /d 0 /f | Out-Null
& CiTool.exe --refresh --json 2>&1 | Out-File "`$results\diagnostics.txt" -Append -Encoding ascii
"@
} else { '' }

$launch = if ($TimeMachine) {
    $dllArgument = if ($Release) { '' } else { "'-Dll','C:\jumpbag\cli\jumpbag.dll'," }
    "`$launchExe = 'powershell.exe'; `$arguments = @('-NoProfile','-ExecutionPolicy','Bypass','-File','C:\jumpbag\time-machine.ps1','-Exe',`$exe,$dllArgument'-Results',`$results)"
} elseif ($TweakTool) {
    $dllArgument = if ($Release) { '' } else { "'-Dll','C:\jumpbag\cli\jumpbag.dll'," }
    "`$launchExe = 'powershell.exe'; `$arguments = @('-NoProfile','-ExecutionPolicy','Bypass','-File','C:\jumpbag\tweak-tools.ps1','-Tool','$TweakTool','-Exe',`$exe,$dllArgument'-Results',`$results)"
} else {
    "`$launchExe = `$exe; `$arguments = @($firstArgument$verbs,'--out',`"`$results\$resultFile`"$filter)"
}

$waitLaunch = if ($TweakTool) {
    # Tools restart Explorer or leave Windows helpers running that inherit redirected pipes, so wait on the PID only.
    @'
    $process = Start-Process -FilePath $launchExe -ArgumentList $arguments -PassThru -WindowStyle Hidden
    $handle = $process.Handle
    while (-not $process.HasExited) { Start-Sleep -Seconds 2 }
    $process.Refresh()
    $code = $process.ExitCode
'@
} else {
    @'
    $process = Start-Process -FilePath $launchExe -ArgumentList $arguments -Wait -PassThru -NoNewWindow `
        -RedirectStandardOutput "$results\roundtrip.log" -RedirectStandardError "$results\roundtrip.err"
    $code = $process.ExitCode
'@
}

$run = @"
`$ErrorActionPreference = 'Continue'
`$results = 'C:\jumpbag\results'
"started" | Out-File "`$results\started.txt" -Encoding ascii
$appControl
Start-Sleep -Seconds 10  # let networking settle after sign-in
# This script was started with scripts allowed, which programs inherit. A person's PC has Windows' default, which blocks them.
Remove-Item Env:PSExecutionPolicyPreference -ErrorAction SilentlyContinue
`$code = 99
try {
    `$exe = '$exeInside'
    "user: `$env:USERNAME; program present: `$(Test-Path `$exe) (`$exe); .NET installed: `$(Test-Path 'C:\Program Files\dotnet\dotnet.exe')" | Out-File "`$results\diagnostics.txt" -Append -Encoding ascii
    $launch
$waitLaunch
}
catch {
    `$_ | Out-String | Out-File "`$results\diagnostics.txt" -Append -Encoding ascii
}
"exit `$code" | Out-File "`$results\done.txt" -Encoding ascii
shutdown.exe /s /t 5
"@

$wsb = @"
<Configuration>
  <VGpu>Disable</VGpu>
  <Networking>Enable</Networking>
  <MemoryInMB>4096</MemoryInMB>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$stage</HostFolder>
      <SandboxFolder>C:\jumpbag</SandboxFolder>
      <ReadOnly>false</ReadOnly>
    </MappedFolder>
$dotnetFolder  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\jumpbag\run.ps1</Command>
  </LogonCommand>
</Configuration>
"@

# Windows PowerShell's UTF-8 adds a byte-order mark, and Windows Sandbox then ignores the configuration
# (its start-up command never runs). Write both files without one.
$noBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $stage 'run.ps1'), $run, $noBom)
[IO.File]::WriteAllText((Join-Path $stage 'roundtrip.wsb'), $wsb, $noBom)

Write-Host 'Starting Windows Sandbox. It closes by itself when the round trips are done.'
Start-Process -FilePath $sandbox -ArgumentList "`"$(Join-Path $stage 'roundtrip.wsb')`""

$started = Join-Path $results 'started.txt'
$done = Join-Path $results 'done.txt'
$startBy = (Get-Date).AddMinutes(5)
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
while (-not (Test-Path $done) -and (Get-Date) -lt $deadline) {
    if (-not (Test-Path $started) -and (Get-Date) -gt $startBy) {
        Write-Warning "The Sandbox opened but didn't run its start-up command within 5 minutes. Close it; the files are in $stage."
        exit 1
    }
    Start-Sleep -Seconds 10
}

foreach ($name in 'roundtrip.log', 'roundtrip.err', 'diagnostics.txt') {
    $file = Join-Path $results $name
    if ((Test-Path $file) -and (Get-Item $file).Length -gt 0) { Get-Content $file }
}
if (-not (Test-Path $done)) {
    Write-Warning "The Sandbox didn't finish within $TimeoutMinutes minutes. Results so far: $results"
    exit 1
}

# A run that never reported an exit code failed, whatever else it says.
$digits = (Get-Content $done) -replace '[^\d-]', ''
$exit = if ($digits) { [int]$digits } else { 1 }
Write-Host "Results: $results\$resultFile"
exit $exit
