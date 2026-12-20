<#
.SYNOPSIS
    Tuning round-trip acceptance test: apply every tuning action, undo everything from the journal, and check
    the system is back where it started. Runs INSIDE a disposable Windows (Windows Sandbox or a VM).

.DESCRIPTION
    Refuses to run unless it is inside Windows Sandbox (user WDAGUtilityAccount) or -IAmInADisposableVm
    is given, because it really changes registry settings, apps, services and power settings.

    Writes roundtrip-result.json and roundtrip.log to -Output, and exits 0 when everything was restored.
#>
param(
    [Parameter(Mandatory)] [string] $JumpBag,
    [Parameter(Mandatory)] [string] $Packs,
    [Parameter(Mandatory)] [string] $Output,
    [switch] $IAmInADisposableVm
)

$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -and -not $IAmInADisposableVm) {
    throw 'This test changes the system. Run it only in Windows Sandbox or a disposable VM (pass -IAmInADisposableVm in a VM).'
}

New-Item -ItemType Directory -Force -Path $Output | Out-Null
$journal = Join-Path $Output 'journal'
$log = Join-Path $Output 'roundtrip.log'
function Log([string] $text) { $text | Tee-Object -FilePath $log -Append | Out-Host }

function Invoke-JumpBag([string[]] $Arguments) {
    $output = & $JumpBag @Arguments --packs $Packs --journal $journal 2>&1 | ForEach-Object { "$_" }
    $output | ForEach-Object { Log "    $_" }
    return $LASTEXITCODE
}

# ----- what gets compared -----

function Get-TweakValues {
    # Every registry value the declarative tweaks touch, read straight from the manifests.
    $values = [ordered]@{}
    foreach ($file in Get-ChildItem -Path $Packs -Recurse -Filter *.yaml) {
        $text = Get-Content -Raw -LiteralPath $file.FullName
        foreach ($m in [regex]::Matches($text, "- path: '(?<path>[^']+)'\s+name: '(?<name>[^']*)'")) {
            $path = $m.Groups['path'].Value; $name = $m.Groups['name'].Value
            $valueName = if ($name -eq '(default)') { '' } else { $name }
            $key = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
            $values["$path\$name"] = if ($null -eq $key) { '<no key>' } elseif ($null -eq $key.GetValue($valueName, $null)) { '<no value>' } else { "$($key.GetValueKind($valueName)):$($key.GetValue($valueName) -join ',')" }
        }
    }
    return $values
}

function Get-State {
    return [ordered]@{
        tweaks = Get-TweakValues
        apps = @(Get-AppxPackage | Select-Object -ExpandProperty Name | Sort-Object -Unique)
        spooler = (Get-Service -Name Spooler -ErrorAction SilentlyContinue).StartType.ToString()
        plan = ((powercfg /getactivescheme) -join ' ')
    }
}

# ----- run -----

Log "== Recording the starting state"
$before = Get-State

Log "== Applying every declarative tweak"
$tweakIds = @(& $JumpBag actions --packs $Packs | ForEach-Object { ($_ -split '\s+')[0] } |
    Where-Object { $_ -match '^(privacy|gaming|explorer)\.' })
foreach ($id in $tweakIds) {
    Log "-- $id"
    Invoke-JumpBag @('run', $id, '--yes', '--reason', 'tuning round trip') | Out-Null
}

Log "== Removing each preinstalled app that can be removed with undo"
foreach ($app in 'clipchamp','news','weather','solitaire','get-help','tips','feedback-hub','todo','power-automate','microsoft-365-hub','maps','teams-personal','outlook-new','xbox-app','phone-link','people','skype','mixed-reality-portal','3d-viewer','dev-home','copilot','family','quick-assist') {
    Log "-- debloat $app"
    Invoke-JumpBag @('run', 'debloat.app.remove', "app=$app", '--yes') | Out-Null
}

Log "== Service and power changes"
Invoke-JumpBag @('run', 'services.start-type.set', 'name=Spooler', 'start_type=Manual', '--yes') | Out-Null
Invoke-JumpBag @('run', 'power.plan.set', 'plan=power-saver', '--yes') | Out-Null

$middle = Get-State

Log "== Undoing every committed change, newest first"
$entries = Get-ChildItem -Path $journal -Filter *.json | Sort-Object Name -Descending |
    ForEach-Object { Get-Content -Raw -LiteralPath $_.FullName | ConvertFrom-Json } |
    Where-Object { $_.outcome -eq 'committed' -and -not $_.undoneBy -and -not $_.undoOf }
foreach ($entry in $entries) {
    Log "-- undo $($entry.id) $($entry.actionId)"
    Invoke-JumpBag @('undo', $entry.id, '--yes') | Out-Null
}

Log "== Comparing"
$after = Get-State
$differences = @()
foreach ($k in $before.tweaks.Keys) {
    if ($before.tweaks[$k] -ne $after.tweaks[$k]) { $differences += "tweak $k : before '$($before.tweaks[$k])', after '$($after.tweaks[$k])'" }
}
$missingApps = @($before.apps | Where-Object { $after.apps -notcontains $_ })
$missingApps | ForEach-Object { $differences += "app not restored: $_" }
if ($before.spooler -ne $after.spooler) { $differences += "Spooler start type: before $($before.spooler), after $($after.spooler)" }
if ($before.plan -ne $after.plan) { $differences += "power plan: before '$($before.plan)', after '$($after.plan)'" }

$changedInMiddle = @($before.tweaks.Keys | Where-Object { $before.tweaks[$_] -ne $middle.tweaks[$_] }).Count
$result = [ordered]@{
    passed = $differences.Count -eq 0
    committedChanges = $entries.Count
    tweakValuesChangedThenRestored = $changedInMiddle
    appsRemovedThenRestored = @($before.apps | Where-Object { $middle.apps -notcontains $_ }).Count
    differences = $differences
}
$result | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $Output 'roundtrip-result.json') -Encoding utf8
Log ($result | ConvertTo-Json -Depth 5)
if ($result.passed) { exit 0 } else { exit 1 }
