<#
.SYNOPSIS
    Repair pack acceptance test: run the repair pack for real inside a disposable Windows (Windows Sandbox
    with networking, or a VM): reset the Windows Update cache and undo it, then SFC, then DISM
    RestoreHealth, and check what each left behind.

.DESCRIPTION
    Refuses to run unless it is inside Windows Sandbox (user WDAGUtilityAccount) or -IAmInADisposableVm
    is given. Writes repair-result.json and repair.log to -Output and exits 0 when every step passed.
#>
param(
    [Parameter(Mandatory)] [string] $JumpBag,
    [Parameter(Mandatory)] [string] $Packs,
    [Parameter(Mandatory)] [string] $Output,
    [switch] $IAmInADisposableVm
)

$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -and -not $IAmInADisposableVm) {
    throw 'This test runs SFC and DISM and resets Windows Update. Run it only in Windows Sandbox or a disposable VM (pass -IAmInADisposableVm in a VM).'
}

New-Item -ItemType Directory -Force -Path $Output | Out-Null
$journal = Join-Path $Output 'journal'
$log = Join-Path $Output 'repair.log'
function Log([string] $text) { $text | Tee-Object -FilePath $log -Append | Out-Host }

function Invoke-JumpBag([string[]] $Arguments) {
    $lines = & $JumpBag @Arguments --packs $Packs --journal $journal 2>&1 | ForEach-Object { "$_" }
    $lines | ForEach-Object { Log "    $_" }
    return [pscustomobject]@{ Exit = $LASTEXITCODE; Lines = $lines }
}

function Get-EntryId($run) { (@($run.Lines) | Select-Object -First 1) -replace '\s.*$', '' }

$results = [ordered]@{}
$cache = Join-Path $env:windir 'SoftwareDistribution'
$backup = Join-Path $env:windir 'SoftwareDistribution.agent-backup'

Log '== Status before'
$before = (& $JumpBag repair-status) -join "`n" | ConvertFrom-Json
Log "   component store: $($before.componentStore); restart pending: $($before.restartPending)"
$marker = Join-Path $cache 'agent-test-marker.txt'
'kept by the old cache' | Set-Content -Path $marker

Log '== Reset the Windows Update cache, then undo'
$reset = Invoke-JumpBag @('run', 'repair.wu-cache.reset', '--yes', '--reason', 'repair test')
$afterReset = (Test-Path $backup) -and (Test-Path $cache) -and -not (Test-Path $marker)
$undo = Invoke-JumpBag @('undo', (Get-EntryId $reset), '--yes')
$afterUndo = (Test-Path $marker) -and -not (Test-Path $backup)
$results['wu-cache.reset'] = [ordered]@{ passed = $reset.Exit -eq 0 -and $afterReset -and $undo.Exit -eq 0 -and $afterUndo; reset = $reset.Exit; cacheSetAside = $afterReset; undo = $undo.Exit; oldCacheBack = $afterUndo }
Log "   passed: $($results['wu-cache.reset'].passed)"

Log '== SFC'
$watch = [Diagnostics.Stopwatch]::StartNew()
$sfc = Invoke-JumpBag @('run', 'repair.sfc', '--yes', '--reason', 'repair test')
$results['sfc'] = [ordered]@{ passed = $sfc.Exit -eq 0; exit = $sfc.Exit; minutes = [math]::Round($watch.Elapsed.TotalMinutes, 1) }
Log "   passed: $($results['sfc'].passed) in $($results['sfc'].minutes) min"

Log '== DISM RestoreHealth'
$watch.Restart()
$dism = Invoke-JumpBag @('run', 'repair.dism-restorehealth', '--yes', '--reason', 'repair test')
$after = (& $JumpBag repair-status) -join "`n" | ConvertFrom-Json
$results['dism-restorehealth'] = [ordered]@{ passed = $dism.Exit -eq 0 -and $after.componentStore -eq 'healthy'; exit = $dism.Exit; componentStore = $after.componentStore; minutes = [math]::Round($watch.Elapsed.TotalMinutes, 1) }
Log "   passed: $($results['dism-restorehealth'].passed) in $($results['dism-restorehealth'].minutes) min"

$result = [ordered]@{
    passed = @($results.Values | Where-Object { -not $_.passed }).Count -eq 0
    componentStoreBefore = $before.componentStore
    steps = $results
}
$result | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $Output 'repair-result.json') -Encoding utf8
Log ($result | ConvertTo-Json -Depth 5)
if ($result.passed) { exit 0 } else { exit 1 }
